using DnsCore.Configuration;
using DnsCore.Models;
using DnsCore.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using System.Net;

namespace DnsCore.Tests.Services;

/// <summary>
/// 域名转发规则存储的校验、匹配、持久化与缓存联动测试。
/// </summary>
public class ForwardRuleStoreTests : IDisposable
{
    private readonly string _tempDir;

    public ForwardRuleStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dnscore-forward-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 清理临时目录失败忽略
        }
    }

    private (ForwardRuleStore store, DnsCache cache, DnsServerOptions options, string rulesPath) Create(
        List<DomainForwardRule>? initialOptionsRules = null,
        string? customDir = null)
    {
        var dir = customDir ?? _tempDir;
        var options = new DnsServerOptions
        {
            Persistence = new PersistenceOptions
            {
                FilePath = Path.Combine(dir, "dns-records.json")
            },
            ForwardRules = initialOptionsRules ?? []
        };

        var cache = new DnsCache(new Mock<ILogger<DnsCache>>().Object);
        var store = new ForwardRuleStore(
            new Mock<ILogger<ForwardRuleStore>>().Object,
            options,
            cache);

        return (store, cache, options, Path.Combine(dir, "forward-rules.json"));
    }

    [Fact]
    public async Task AddAsync_ShouldNormalizeDomainAndRejectDuplicatesAndInvalidInputs()
    {
        var (store, _, _, _) = Create();

        var added = await store.AddAsync("  Sub.Example.COM.  ", ["223.5.5.5", "119.29.29.29"], enabled: true, remark: "  公有云  ");
        added.Id.Should().NotBeNullOrWhiteSpace();
        added.Domain.Should().Be("sub.example.com");
        added.UpstreamDnsServers.Should().Equal("223.5.5.5", "119.29.29.29");
        added.Enabled.Should().BeTrue();
        added.Remark.Should().Be("公有云");

        // 大小写与尾点不同的同一域名必须判重
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AddAsync("sub.example.com", ["8.8.8.8"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AddAsync("SUB.EXAMPLE.COM.", []));

        // 非法域名与畸形通配符
        foreach (var badDomain in new[] { "", "   ", "*", "*.", "*.*.example.com", "*example.com", "a.*.example.com", "bad domain.com" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.AddAsync(badDomain, []));
        }

        // 非法上游 IP（inet_aton 简写、前导零八进制、域名、回环含 IPv4-mapped IPv6、通配监听、重复、超限）
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["223.5.5"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["010.0.0.1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["dns.alidns.com"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["127.0.0.1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["::1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["::ffff:127.0.0.1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["0.0.0.0"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["::"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["::ffff:0.0.0.0"]));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", ["223.5.5.5", "223.5.5.5"]));

        var tooMany = Enumerable.Range(1, 17).Select(i => $"1.1.1.{i}").ToList();
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("a.example.com", tooMany));
    }

    [Fact]
    public async Task Match_ShouldPreferMostSpecificEnabledRuleAndIgnoreDisabled()
    {
        var (store, _, _, _) = Create();

        await store.AddAsync("*.example.com", ["1.1.1.1"]);
        await store.AddAsync("*.cloud.example.com", ["8.8.8.8"]);
        var exact = await store.AddAsync("sub.cloud.example.com", ["223.5.5.5"]);

        // 精确匹配最高优先级
        var m1 = store.Match("SUB.cloud.example.com.");
        m1.Should().NotBeNull();
        m1!.Rule.Domain.Should().Be("sub.cloud.example.com");
        m1.Specificity.Should().Be(int.MaxValue);
        m1.ParsedServers.Should().Equal(IPAddress.Parse("223.5.5.5"));

        // 最具体泛域名优先
        var m2 = store.Match("api.cloud.example.com");
        m2.Should().NotBeNull();
        m2!.Rule.Domain.Should().Be("*.cloud.example.com");
        m2.Specificity.Should().Be(3);
        m2.ParsedServers.Should().Equal(IPAddress.Parse("8.8.8.8"));

        // 较宽泛泛域名
        var m3 = store.Match("app.example.com");
        m3.Should().NotBeNull();
        m3!.Rule.Domain.Should().Be("*.example.com");
        m3.Specificity.Should().Be(2);

        // 泛域名不匹配基础域名本身
        store.Match("example.com").Should().BeNull();

        // 停用精确规则后自动回落到更宽泛的启用规则
        var toggled = await store.SetEnabledAsync(exact.Id, false);
        toggled.Should().BeTrue();

        var m4 = store.Match("sub.cloud.example.com");
        m4.Should().NotBeNull();
        m4!.Rule.Domain.Should().Be("*.cloud.example.com");
        m4.Specificity.Should().Be(3);
    }

    [Fact]
    public async Task Mutations_ShouldClearDnsCacheAndPersistAtomically()
    {
        var (store, cache, _, _) = Create();

        void SeedCache() => cache.Set("sub.example.com", DnsRecordType.A,
            [new DnsRecord { Domain = "sub.example.com", Type = DnsRecordType.A, Value = "192.168.1.100", TTL = 300 }]);

        SeedCache();
        var rule = await store.AddAsync("sub.example.com", ["223.5.5.5"]);
        cache.Get("sub.example.com", DnsRecordType.A).Should().BeNull();

        SeedCache();
        var updated = await store.UpdateAsync(rule.Id, "api.example.com", ["119.29.29.29"], enabled: true, remark: "updated");
        updated.Should().NotBeNull();
        updated!.Domain.Should().Be("api.example.com");
        cache.Get("sub.example.com", DnsRecordType.A).Should().BeNull();

        SeedCache();
        (await store.SetEnabledAsync(rule.Id, false)).Should().BeTrue();
        cache.Get("sub.example.com", DnsRecordType.A).Should().BeNull();

        // 重新实例加载应保留最新持久化状态
        var (reloaded, _, _, _) = Create();
        await reloaded.LoadAsync();
        reloaded.GetAll().Should().ContainSingle(r =>
            r.Id == rule.Id &&
            r.Domain == "api.example.com" &&
            !r.Enabled &&
            r.Remark == "updated" &&
            r.UpstreamDnsServers.SequenceEqual(new[] { "119.29.29.29" }));

        SeedCache();
        (await store.RemoveAsync(rule.Id)).Should().BeTrue();
        cache.Get("sub.example.com", DnsRecordType.A).Should().BeNull();
        store.GetAll().Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateAndDelete_ShouldHandleNotFoundAndDuplicateDomain()
    {
        var (store, _, _, _) = Create();
        var r1 = await store.AddAsync("a.example.com", []);
        var r2 = await store.AddAsync("b.example.com", []);

        (await store.UpdateAsync("non-existent", "c.example.com", [], true, null)).Should().BeNull();
        (await store.SetEnabledAsync("non-existent", false)).Should().BeFalse();
        (await store.RemoveAsync("non-existent")).Should().BeFalse();

        // 更新成其他已存在规则的域名必须拒绝
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpdateAsync(r2.Id, "A.EXAMPLE.COM.", [], true, null));

        // 原规则保持完整
        store.Get(r1.Id)!.Domain.Should().Be("a.example.com");
        store.Get(r2.Id)!.Domain.Should().Be("b.example.com");
    }

    [Fact]
    public async Task LoadAsync_WhenPersistedFileIsEmptyArray_ShouldNotReseedFromOptions()
    {
        var initial = new List<DomainForwardRule>
        {
            new() { Domain = "sub.example.com", UpstreamDnsServers = ["223.5.5.5"] }
        };
        var (store, _, _, rulesPath) = Create(initialOptionsRules: initial);

        await File.WriteAllTextAsync(rulesPath, "[]");
        await store.LoadAsync();

        store.GetAll().Should().BeEmpty();
        store.Match("sub.example.com").Should().BeNull();
    }

    [Fact]
    public async Task LoadAsync_WhenPersistedFileMissing_ShouldSeedFromOptionsAndGenerateIds()
    {
        var initial = new List<DomainForwardRule>
        {
            new() { Domain = "Sub.Example.COM.", UpstreamDnsServers = ["223.5.5.5"], Enabled = true, Remark = "公有云" },
            new() { Domain = "*.*.bad.com", UpstreamDnsServers = ["223.5.5.5"] },
            new() { Domain = "loop.example.com", UpstreamDnsServers = ["127.0.0.1"] }
        };
        var (store, _, _, _) = Create(initialOptionsRules: initial);

        await store.LoadAsync();

        var all = store.GetAll();
        all.Should().ContainSingle();
        all[0].Id.Should().NotBeNullOrWhiteSpace();
        all[0].Domain.Should().Be("sub.example.com");
        store.Match("sub.example.com").Should().NotBeNull();
    }

    [Fact]
    public async Task LoadAsync_WhenPersistedFileCorrupted_ShouldFallbackToOptionsWithoutThrowing()
    {
        var initial = new List<DomainForwardRule>
        {
            new() { Domain = "fallback.example.com", UpstreamDnsServers = ["8.8.8.8"] }
        };
        var (store, _, _, rulesPath) = Create(initialOptionsRules: initial);

        await File.WriteAllTextAsync(rulesPath, "{not valid json");
        await store.LoadAsync();

        store.GetAll().Should().ContainSingle(r => r.Domain == "fallback.example.com");
    }

    [Fact]
    public async Task Mutations_WhenPersistenceFails_ShouldRollbackMemoryAndThrow()
    {
        var blockedDir = Path.Combine(_tempDir, "blocked");
        Directory.CreateDirectory(blockedDir);
        // 把目标文件路径建为目录，制造跨平台确定性 IO 失败
        Directory.CreateDirectory(Path.Combine(blockedDir, "forward-rules.json"));

        var (store, _, _, _) = Create(customDir: blockedDir);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.AddAsync("sub.example.com", ["223.5.5.5"]));

        store.GetAll().Should().BeEmpty();
        store.Match("sub.example.com").Should().BeNull();
    }
}
