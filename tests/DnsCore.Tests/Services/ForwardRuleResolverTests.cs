using DnsCore.Configuration;
using DnsCore.Models;
using DnsCore.Protocol;
using DnsCore.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using System.Net;
using System.Net.Sockets;

namespace DnsCore.Tests.Services;

/// <summary>
/// CustomRecordStore 具体度查询与 UpstreamDnsResolver 按次覆盖上游测试。
/// </summary>
public class ForwardRuleResolverTests
{
    [Fact]
    public void GetMostSpecificMatchLevel_ShouldDistinguishExactMultiWildcardAndBaseDomain()
    {
        var store = new CustomRecordStore(new Mock<ILogger<CustomRecordStore>>().Object);

        store.GetMostSpecificMatchLevel("app.example.com").Should().Be(0);

        store.AddRecord(new DnsRecord
        {
            Domain = "*.example.com",
            Type = DnsRecordType.A,
            Value = "192.168.1.100",
            TTL = 300
        });

        store.GetMostSpecificMatchLevel("app.example.com").Should().Be(2);
        store.GetMostSpecificMatchLevel("a.b.example.com").Should().Be(2);
        store.GetMostSpecificMatchLevel("example.com").Should().Be(0);

        store.AddRecord(new DnsRecord
        {
            Domain = "*.dev.example.com",
            Type = DnsRecordType.A,
            Value = "10.0.0.1",
            TTL = 300
        });

        store.GetMostSpecificMatchLevel("api.dev.example.com").Should().Be(3);

        store.AddRecord(new DnsRecord
        {
            Domain = "exact.dev.example.com",
            Type = DnsRecordType.A,
            Value = "10.0.0.2",
            TTL = 300
        });

        store.GetMostSpecificMatchLevel("EXACT.dev.example.com.").Should().Be(int.MaxValue);
    }

    [Fact]
    public async Task QueryAsync_WithOverrideServers_ShouldQueryOverrideInsteadOfGlobalUpstream()
    {
        using var mockUpstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var mockPort = ((IPEndPoint)mockUpstream.Client.LocalEndPoint!).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = ServeSingleARecordAsync(mockUpstream, "203.0.113.42", cts.Token);

        var options = new DnsServerOptions
        {
            Upstream = new UpstreamOptions { TimeoutMilliseconds = 1000 }
        };
        var cache = new DnsCache(new Mock<ILogger<DnsCache>>().Object);
        using var resolver = new UpstreamDnsResolver(
            new Mock<ILogger<UpstreamDnsResolver>>().Object,
            cache,
            options)
        {
            UpstreamPort = mockPort
        };

        // 全局上游指向一个不可达地址（RFC 5737 TEST-NET-1 保留段），确保走 overrideServers 才能成功
        resolver.SetUpstreamServers(["192.0.2.1"]);

        var response = await resolver.QueryAsync(
            "sub.example.com",
            DnsRecordType.A,
            classValue: 1,
            cancellationToken: cts.Token,
            overrideServers: [IPAddress.Loopback]);

        await serverTask;

        response.Should().NotBeNull();
        response!.ResponseCode.Should().Be(DnsResponseCode.NoError);
        response.Answers.Should().ContainSingle(r => r.Type == DnsRecordType.A && r.Value == "203.0.113.42");

        // 应答也应正常写入缓存
        cache.Get("sub.example.com", DnsRecordType.A).Should().NotBeNull();
    }

    [Fact]
    public async Task QueryAsync_WithEmptyOverrideServers_ShouldUseGlobalUpstream()
    {
        using var mockUpstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var mockPort = ((IPEndPoint)mockUpstream.Client.LocalEndPoint!).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = ServeSingleARecordAsync(mockUpstream, "198.51.100.7", cts.Token);

        var options = new DnsServerOptions
        {
            Upstream = new UpstreamOptions { TimeoutMilliseconds = 1000 }
        };
        var cache = new DnsCache(new Mock<ILogger<DnsCache>>().Object);
        using var resolver = new UpstreamDnsResolver(
            new Mock<ILogger<UpstreamDnsResolver>>().Object,
            cache,
            options)
        {
            UpstreamPort = mockPort
        };
        resolver.SetUpstreamServers(["127.0.0.1"]);

        var response = await resolver.QueryAsync(
            "global.example.com",
            DnsRecordType.A,
            classValue: 1,
            cancellationToken: cts.Token,
            overrideServers: []);

        await serverTask;

        response.Should().NotBeNull();
        response!.Answers.Should().ContainSingle(r => r.Value == "198.51.100.7");
    }

    [Fact]
    public async Task QueryAsync_WhenCacheClearedWhileInFlight_ShouldNotWriteStaleResultBackToCache()
    {
        using var mockUpstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var mockPort = ((IPEndPoint)mockUpstream.Client.LocalEndPoint!).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queryReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            var received = await mockUpstream.ReceiveAsync(cts.Token);
            queryReceived.TrySetResult(true);
            await releaseReply.Task.WaitAsync(cts.Token);

            var query = DnsMessageParser.Parse(received.Buffer);
            var q = query.Questions[0];
            var answer = new DnsRecord
            {
                Domain = q.Name,
                Type = DnsRecordType.A,
                Value = "198.51.100.99",
                TTL = 120
            };
            var reply = DnsMessageParser.BuildResponse(
                query.Header,
                query.Questions,
                [answer],
                DnsResponseCode.NoError,
                isAuthoritative: false,
                maxSize: 1232,
                includeEdnsOpt: query.Edns is not null,
                ednsPayloadSize: DnsLimits.MaxEdnsPayloadSize);
            await mockUpstream.SendAsync(reply, received.RemoteEndPoint, cts.Token);
        }, cts.Token);

        var options = new DnsServerOptions
        {
            Upstream = new UpstreamOptions { TimeoutMilliseconds = 2000 }
        };
        var cache = new DnsCache(new Mock<ILogger<DnsCache>>().Object);
        using var resolver = new UpstreamDnsResolver(
            new Mock<ILogger<UpstreamDnsResolver>>().Object,
            cache,
            options)
        {
            UpstreamPort = mockPort
        };
        resolver.SetUpstreamServers(["127.0.0.1"]);

        var queryTask = resolver.QueryAsync("race.example.com", DnsRecordType.A, 1, cts.Token);

        // 等待上游已收到请求但尚未回复，此时清空缓存（模拟转发规则/上游配置变更）
        await queryReceived.Task.WaitAsync(cts.Token);
        cache.Clear();
        releaseReply.TrySetResult(true);

        var response = await queryTask;
        await serverTask;

        response.Should().NotBeNull();
        response!.Answers.Should().ContainSingle(r => r.Value == "198.51.100.99");

        // 清空缓存前发出的在途查询不得把旧上游结果回写进缓存
        cache.Get("race.example.com", DnsRecordType.A).Should().BeNull();
    }

    private static async Task ServeSingleARecordAsync(UdpClient server, string ip, CancellationToken ct)
    {
        var received = await server.ReceiveAsync(ct);
        var query = DnsMessageParser.Parse(received.Buffer);
        var q = query.Questions[0];
        var answer = new DnsRecord
        {
            Domain = q.Name,
            Type = DnsRecordType.A,
            Value = ip,
            TTL = 120
        };
        var reply = DnsMessageParser.BuildResponse(
            query.Header,
            query.Questions,
            [answer],
            DnsResponseCode.NoError,
            isAuthoritative: false,
            maxSize: 1232,
            includeEdnsOpt: query.Edns is not null,
            ednsPayloadSize: DnsLimits.MaxEdnsPayloadSize);
        await server.SendAsync(reply, received.RemoteEndPoint, ct);
    }
}
