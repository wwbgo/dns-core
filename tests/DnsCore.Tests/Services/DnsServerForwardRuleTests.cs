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
/// DnsServer 域名转发规则的端到端回归测试：
/// 覆盖泛域名放行、非 A 记录不返回本地 NODATA、全局开关隔离、上游失败不回落、嵌套优先级与缓存失效。
/// </summary>
public sealed class DnsServerForwardRuleTests : IDisposable
{
    private readonly string _tempDir;

    public DnsServerForwardRuleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dnscore-server-fwd-{Guid.NewGuid():N}");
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
            // 忽略临时目录清理异常
        }
    }

    [Fact]
    public async Task WildcardWithExactForwardRule_ShouldForwardExactSubdomainAndKeepWildcardForOthers()
    {
        await using var mockUpstream = new MockUdpDnsServer(q => q.Name.Equals("sub.example.com", StringComparison.OrdinalIgnoreCase) && q.Type == DnsRecordType.A
            ? (DnsResponseCode.NoError, [new DnsRecord { Domain = q.Name, Type = DnsRecordType.A, Value = "203.0.113.10", TTL = 120 }])
            : (DnsResponseCode.NxDomain, []));

        await using var env = await TestDnsEnv.StartAsync(_tempDir, mockUpstream.Port, enableUpstream: true);
        env.RecordStore.AddRecord(new DnsRecord
        {
            Domain = "*.example.com",
            Type = DnsRecordType.A,
            Value = "192.168.1.100",
            TTL = 300
        });
        await env.ForwardStore.AddAsync("sub.example.com", ["127.0.0.1"]);

        var subResp = await env.QueryAsync("sub.example.com", DnsRecordType.A);
        subResp.Header.ResponseCode.Should().Be(DnsResponseCode.NoError);
        subResp.Header.IsAuthoritative.Should().BeFalse();
        subResp.Answers.Should().ContainSingle(r => r.Type == DnsRecordType.A && r.Value == "203.0.113.10");

        var otherResp = await env.QueryAsync("other.example.com", DnsRecordType.A);
        otherResp.Header.ResponseCode.Should().Be(DnsResponseCode.NoError);
        otherResp.Header.IsAuthoritative.Should().BeTrue();
        otherResp.Answers.Should().ContainSingle(r => r.Type == DnsRecordType.A && r.Value == "192.168.1.100");
    }

    [Fact]
    public async Task WildcardWithExactForwardRule_ShouldForwardNonARecordTypesWithoutLocalNodata()
    {
        await using var mockUpstream = new MockUdpDnsServer(q => q.Type switch
        {
            DnsRecordType.AAAA => (DnsResponseCode.NoError, [new DnsRecord { Domain = q.Name, Type = DnsRecordType.AAAA, Value = "2001:db8::10", TTL = 120 }]),
            DnsRecordType.TXT => (DnsResponseCode.NoError, [new DnsRecord { Domain = q.Name, Type = DnsRecordType.TXT, Value = "v=cloud-service", TTL = 120 }]),
            _ => (DnsResponseCode.NoError, [])
        });

        await using var env = await TestDnsEnv.StartAsync(_tempDir, mockUpstream.Port, enableUpstream: true);
        env.RecordStore.AddRecord(new DnsRecord
        {
            Domain = "*.example.com",
            Type = DnsRecordType.A,
            Value = "192.168.1.100",
            TTL = 300
        });
        await env.ForwardStore.AddAsync("sub.example.com", ["127.0.0.1"]);

        // 审查重点：仅配置了 *.example.com A 记录时，查 sub.example.com 的 AAAA/TXT 绝不能被本地 ContainsDomain 截成 NODATA
        var aaaaResp = await env.QueryAsync("sub.example.com", DnsRecordType.AAAA);
        aaaaResp.Header.ResponseCode.Should().Be(DnsResponseCode.NoError);
        aaaaResp.Header.IsAuthoritative.Should().BeFalse();
        aaaaResp.Answers.Should().ContainSingle(r => r.Type == DnsRecordType.AAAA && r.Value == "2001:db8::10");

        var txtResp = await env.QueryAsync("sub.example.com", DnsRecordType.TXT);
        txtResp.Header.ResponseCode.Should().Be(DnsResponseCode.NoError);
        txtResp.Header.IsAuthoritative.Should().BeFalse();
        txtResp.Answers.Should().ContainSingle(r => r.Type == DnsRecordType.TXT && r.Value == "v=cloud-service");
    }

    [Fact]
    public async Task ForwardRule_WhenGlobalUpstreamDisabled_ShouldDistinguishExplicitAndGlobalRules()
    {
        await using var mockUpstream = new MockUdpDnsServer(q =>
            (DnsResponseCode.NoError, [new DnsRecord { Domain = q.Name, Type = DnsRecordType.A, Value = "203.0.113.20", TTL = 120 }]));

        await using var env = await TestDnsEnv.StartAsync(_tempDir, mockUpstream.Port, enableUpstream: false);
        env.RecordStore.AddRecord(new DnsRecord
        {
            Domain = "*.example.com",
            Type = DnsRecordType.A,
            Value = "192.168.1.100",
            TTL = 300
        });
        // 显式上游：即使全局转发关闭，仍应转发至规则指定的上游
        await env.ForwardStore.AddAsync("pub.example.com", ["127.0.0.1"]);
        // 留空上游（复用全局上游）：全局转发关闭时必须返回 SERVFAIL，绝不回落内网泛域名
        await env.ForwardStore.AddAsync("global.example.com", []);

        var pubResp = await env.QueryAsync("pub.example.com", DnsRecordType.A);
        pubResp.Header.ResponseCode.Should().Be(DnsResponseCode.NoError);
        pubResp.Header.IsAuthoritative.Should().BeFalse();
        pubResp.Answers.Should().ContainSingle(r => r.Value == "203.0.113.20");

        var globalResp = await env.QueryAsync("global.example.com", DnsRecordType.A);
        globalResp.Header.ResponseCode.Should().Be(DnsResponseCode.ServFail);
        globalResp.Answers.Should().BeEmpty();
    }

    [Fact]
    public async Task ForwardRule_WhenUpstreamFails_ShouldReturnServFailWithoutFallingBackToWildcard()
    {
        // 启动一个不回复的 UDP 端口模拟上游超时
        using var silentSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var silentPort = ((IPEndPoint)silentSocket.Client.LocalEndPoint!).Port;

        await using var env = await TestDnsEnv.StartAsync(_tempDir, silentPort, enableUpstream: true, upstreamTimeoutMs: 250);
        env.RecordStore.AddRecord(new DnsRecord
        {
            Domain = "*.example.com",
            Type = DnsRecordType.A,
            Value = "192.168.1.100",
            TTL = 300
        });
        await env.ForwardStore.AddAsync("sub.example.com", ["127.0.0.1"]);

        var resp = await env.QueryAsync("sub.example.com", DnsRecordType.A);
        resp.Header.ResponseCode.Should().Be(DnsResponseCode.ServFail);
        resp.Answers.Should().BeEmpty();
    }

    [Fact]
    public async Task NestedWildcardsAndExactLocalOverride_ShouldFollowMostSpecificWins()
    {
        await using var mockUpstream = new MockUdpDnsServer(q =>
            (DnsResponseCode.NoError, [new DnsRecord { Domain = q.Name, Type = DnsRecordType.A, Value = "203.0.113.88", TTL = 120 }]));

        await using var env = await TestDnsEnv.StartAsync(_tempDir, mockUpstream.Port, enableUpstream: true);
        // 本地宽泛泛域名（具体度 2）
        env.RecordStore.AddRecord(new DnsRecord
        {
            Domain = "*.example.com",
            Type = DnsRecordType.A,
            Value = "192.168.1.100",
            TTL = 300
        });
        // 更具体的泛域名转发规则（具体度 3）
        await env.ForwardStore.AddAsync("*.cloud.example.com", ["127.0.0.1"]);
        // 更具体的本地精确记录（具体度 int.MaxValue）
        env.RecordStore.AddRecord(new DnsRecord
        {
            Domain = "internal.cloud.example.com",
            Type = DnsRecordType.A,
            Value = "10.0.0.5",
            TTL = 300
        });

        var cloudResp = await env.QueryAsync("api.cloud.example.com", DnsRecordType.A);
        cloudResp.Header.IsAuthoritative.Should().BeFalse();
        cloudResp.Answers.Should().ContainSingle(r => r.Value == "203.0.113.88");

        var internalResp = await env.QueryAsync("internal.cloud.example.com", DnsRecordType.A);
        internalResp.Header.IsAuthoritative.Should().BeTrue();
        internalResp.Answers.Should().ContainSingle(r => r.Value == "10.0.0.5");

        var appResp = await env.QueryAsync("app.example.com", DnsRecordType.A);
        appResp.Header.IsAuthoritative.Should().BeTrue();
        appResp.Answers.Should().ContainSingle(r => r.Value == "192.168.1.100");
    }

    [Fact]
    public async Task DisablingOrRemovingForwardRule_ShouldClearCacheAndRestoreWildcardImmediately()
    {
        await using var mockUpstream = new MockUdpDnsServer(q =>
            (DnsResponseCode.NoError, [new DnsRecord { Domain = q.Name, Type = DnsRecordType.A, Value = "203.0.113.55", TTL = 300 }]));

        await using var env = await TestDnsEnv.StartAsync(_tempDir, mockUpstream.Port, enableUpstream: true);
        env.RecordStore.AddRecord(new DnsRecord
        {
            Domain = "*.example.com",
            Type = DnsRecordType.A,
            Value = "192.168.1.100",
            TTL = 300
        });
        var rule = await env.ForwardStore.AddAsync("sub.example.com", ["127.0.0.1"]);

        // 首次查询走转发并写入缓存
        var first = await env.QueryAsync("sub.example.com", DnsRecordType.A);
        first.Answers.Should().ContainSingle(r => r.Value == "203.0.113.55");
        env.Cache.Get("sub.example.com", DnsRecordType.A).Should().NotBeNull();

        // 停用规则后缓存应清空，且立即恢复本地泛域名
        await env.ForwardStore.SetEnabledAsync(rule.Id, false);
        env.Cache.Get("sub.example.com", DnsRecordType.A).Should().BeNull();

        var afterDisable = await env.QueryAsync("sub.example.com", DnsRecordType.A);
        afterDisable.Header.IsAuthoritative.Should().BeTrue();
        afterDisable.Answers.Should().ContainSingle(r => r.Value == "192.168.1.100");
    }

    private sealed class TestDnsEnv : IAsyncDisposable
    {
        public required CustomRecordStore RecordStore { get; init; }
        public required ForwardRuleStore ForwardStore { get; init; }
        public required DnsCache Cache { get; init; }
        public required UpstreamDnsResolver Resolver { get; init; }
        public required DnsServer Server { get; init; }
        public required int Port { get; init; }
        private readonly CancellationTokenSource _cts;
        private readonly Task _serverTask;

        private TestDnsEnv(CancellationTokenSource cts, Task serverTask)
        {
            _cts = cts;
            _serverTask = serverTask;
        }

        public static async Task<TestDnsEnv> StartAsync(
            string tempDir,
            int mockUpstreamPort,
            bool enableUpstream,
            int upstreamTimeoutMs = 1000)
        {
            var port = AllocateFreePort();
            var options = new DnsServerOptions
            {
                Port = port,
                ListenAddress = "127.0.0.1",
                EnableUpstreamDnsQuery = enableUpstream,
                UpstreamDnsServers = ["127.0.0.1"],
                Upstream = new UpstreamOptions { TimeoutMilliseconds = upstreamTimeoutMs },
                Persistence = new PersistenceOptions { FilePath = Path.Combine(tempDir, "records.json") }
            };

            var recordStore = new CustomRecordStore(new Mock<ILogger<CustomRecordStore>>().Object);
            var cache = new DnsCache(new Mock<ILogger<DnsCache>>().Object);
            var forwardStore = new ForwardRuleStore(new Mock<ILogger<ForwardRuleStore>>().Object, options, cache)
            {
                AllowLoopbackUpstreams = true
            };
            var resolver = new UpstreamDnsResolver(new Mock<ILogger<UpstreamDnsResolver>>().Object, cache, options)
            {
                UpstreamPort = mockUpstreamPort
            };
            var server = new DnsServer(
                new Mock<ILogger<DnsServer>>().Object,
                recordStore,
                resolver,
                options,
                new DnsQueryStatistics(),
                new DnsLatencyStatistics(),
                forwardStore);

            var cts = new CancellationTokenSource();
            var serverTask = Task.Run(() => server.StartAsync(cts.Token));

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!server.IsListening)
            {
                if (serverTask.IsFaulted)
                    await serverTask;
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("DNS server did not start listening in time");
                await Task.Delay(20);
            }

            return new TestDnsEnv(cts, serverTask)
            {
                RecordStore = recordStore,
                ForwardStore = forwardStore,
                Cache = cache,
                Resolver = resolver,
                Server = server,
                Port = port
            };
        }

        public async Task<ParsedDnsResponse> QueryAsync(string domain, DnsRecordType type)
        {
            using var client = new UdpClient();
            client.Connect(IPAddress.Loopback, Port);

            var request = UpstreamDnsResolver.BuildQuery(0x2345, domain, type, classValue: 1, includeEdns: true);
            await client.SendAsync(request);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var result = await client.ReceiveAsync(timeout.Token);
            return ParseResponse(result.Buffer);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            await Server.StopAsync();
            try { await _serverTask; } catch (OperationCanceledException) { }
            _cts.Dispose();
            Resolver.Dispose();
        }

        private static int AllocateFreePort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }
    }

    private sealed record ParsedDnsResponse(DnsHeader Header, List<DnsRecord> Answers);

    private static ParsedDnsResponse ParseResponse(byte[] data)
    {
        var header = DnsHeader.FromBytes(data);
        var reader = new DnsReader(data) { Position = DnsHeader.Size };

        for (var i = 0; i < header.QuestionCount; i++)
        {
            _ = reader.ReadDomainName();
            _ = reader.ReadUInt16();
            _ = reader.ReadUInt16();
        }

        var answers = new List<DnsRecord>();
        for (var i = 0; i < header.AnswerCount; i++)
        {
            var name = reader.ReadDomainName();
            var type = (DnsRecordType)reader.ReadUInt16();
            _ = reader.ReadUInt16();
            var ttl = (int)Math.Min(reader.ReadUInt32(), int.MaxValue);
            var rdLen = reader.ReadUInt16();
            var rdataEnd = reader.Position + rdLen;

            string? val = type switch
            {
                DnsRecordType.A when rdLen == 4 => string.Join('.', reader.ReadBytes(4).ToArray()),
                DnsRecordType.AAAA when rdLen == 16 => new IPAddress(reader.ReadBytes(16)).ToString(),
                DnsRecordType.TXT => ReadTxt(ref reader, rdLen),
                DnsRecordType.CNAME => reader.ReadDomainName(),
                _ => null
            };
            reader.Position = rdataEnd;
            if (val is not null)
                answers.Add(new DnsRecord { Domain = name, Type = type, Value = val, TTL = ttl });
        }

        return new ParsedDnsResponse(header, answers);
    }

    private static string ReadTxt(ref DnsReader reader, int rdLen)
    {
        var end = reader.Position + rdLen;
        var parts = new List<string>();
        while (reader.Position < end)
        {
            var len = reader.ReadByte();
            if (len == 0 || reader.Position + len > end)
                break;
            parts.Add(System.Text.Encoding.UTF8.GetString(reader.ReadBytes(len)));
        }
        return string.Concat(parts);
    }

    private sealed class MockUdpDnsServer : IAsyncDisposable
    {
        private readonly UdpClient _udp;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port { get; }

        public MockUdpDnsServer(Func<DnsQuestion, (DnsResponseCode Code, List<DnsRecord> Answers)> handler)
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        var received = await _udp.ReceiveAsync(_cts.Token);
                        var query = DnsMessageParser.Parse(received.Buffer);
                        var (code, answers) = handler(query.Questions[0]);
                        var reply = DnsMessageParser.BuildResponse(
                            query.Header,
                            query.Questions,
                            answers,
                            code,
                            isAuthoritative: false,
                            maxSize: 1232,
                            includeEdnsOpt: query.Edns is not null,
                            ednsPayloadSize: DnsLimits.MaxEdnsPayloadSize);
                        await _udp.SendAsync(reply, received.RemoteEndPoint, _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _udp.Dispose();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}
