using DnsCore.Configuration;
using System.Net;
using System.Text.Json;

namespace DnsCore.Services;

/// <summary>校验结果</summary>
public sealed record SettingsValidation(bool IsValid, string? Error = null)
{
    public static readonly SettingsValidation Ok = new(true);
    public static SettingsValidation Fail(string error) => new(false, error);
}

/// <summary>
/// 上游设置的运行时读写与持久化。
///
/// 生效方式：直接改写单例 DnsServerOptions 的属性。
/// DnsServer 与 UpstreamDnsResolver 都是在每次查询时读取这些属性
/// （而非构造时快照），因此改动立即对后续查询生效，无需重启。
/// </summary>
public sealed class UpstreamSettingsStore(
    ILogger<UpstreamSettingsStore> logger,
    DnsServerOptions options,
    UpstreamDnsResolver resolver,
    DnsCache cache)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>设置文件路径：与记录数据同目录，但独立文件</summary>
    private string SettingsPath
    {
        get
        {
            var dir = Path.GetDirectoryName(options.Persistence.FilePath);
            return Path.Combine(string.IsNullOrEmpty(dir) ? "data" : dir, "upstream-settings.json");
        }
    }

    /// <summary>启动时加载持久化的设置并覆盖配置文件中的初始值</summary>
    public async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                logger.LogDebug("Upstream settings file not found; using configured defaults");
                return;
            }

            var json = await File.ReadAllTextAsync(SettingsPath);
            if (string.IsNullOrWhiteSpace(json))
                return;

            var settings = JsonSerializer.Deserialize<UpstreamSettings>(json, _jsonOptions);
            if (settings is null)
                return;

            // 持久化的值可能是历史遗留的非法数据，仍需校验
            var validation = Validate(settings);
            if (!validation.IsValid)
            {
                logger.LogWarning("Persisted upstream settings are invalid ({Error}); ignoring and using configured values", validation.Error);
                return;
            }

            Apply(settings, persistedAlready: true);
            logger.LogInformation("Loaded upstream settings from {Path}", SettingsPath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load upstream settings; using configured values");
        }
    }

    /// <summary>读取当前状态，含实际生效的上游列表</summary>
    public UpstreamStatus GetStatus()
    {
        var configured = options.UpstreamDnsServers;
        var effective = resolver.GetEffectiveServers();

        return new UpstreamStatus
        {
            EnableUpstreamDnsQuery = options.EnableUpstreamDnsQuery,
            UpstreamDnsServers = [.. configured],
            TimeoutMilliseconds = options.Upstream.TimeoutMilliseconds,
            RaceUpstreams = options.Upstream.RaceUpstreams,
            EffectiveServers = [.. effective.Select(ip => ip.ToString())],
            // 未显式配置时，生效列表来自系统探测
            UsingSystemDns = configured.Count == 0
        };
    }

    /// <summary>校验待保存的设置</summary>
    public SettingsValidation Validate(UpstreamSettings settings)
    {
        if (settings is null)
            return SettingsValidation.Fail("Request body is required");

        if (settings.TimeoutMilliseconds is < 200 or > 30000)
            return SettingsValidation.Fail("Timeout must be between 200 and 30000 milliseconds");

        var servers = settings.UpstreamDnsServers ?? [];
        var serversValidation = IpAddressValidator.ValidateUpstreamServers(servers, out _, out _);
        if (!serversValidation.IsValid)
            return serversValidation;

        // 关闭上游转发时不要求配置服务器；开启时空列表意味着回落系统 DNS，也是合法的
        return SettingsValidation.Ok;
    }

    /// <summary>保存并立即生效</summary>
    public async Task<SettingsValidation> SaveAsync(UpstreamSettings settings)
    {
        var validation = Validate(settings);
        if (!validation.IsValid)
            return validation;

        await _writeLock.WaitAsync();
        try
        {
            Apply(settings, persistedAlready: false);

            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var json = JsonSerializer.Serialize(settings, _jsonOptions);
            await File.WriteAllTextAsync(SettingsPath, json);

            logger.LogInformation(
                "Upstream settings updated: forwarding={Enabled}, mode={Mode}, timeout={Timeout}ms, servers=[{Servers}]",
                settings.EnableUpstreamDnsQuery,
                settings.RaceUpstreams ? "race" : "sequential",
                settings.TimeoutMilliseconds,
                string.Join(", ", settings.UpstreamDnsServers ?? []));

            return SettingsValidation.Ok;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save upstream settings");
            return SettingsValidation.Fail($"Save failed: {ex.Message}");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>把设置应用到运行中的单例选项</summary>
    private void Apply(UpstreamSettings settings, bool persistedAlready)
    {
        options.EnableUpstreamDnsQuery = settings.EnableUpstreamDnsQuery;
        options.Upstream.TimeoutMilliseconds = settings.TimeoutMilliseconds;
        options.Upstream.RaceUpstreams = settings.RaceUpstreams;

        // 整体替换列表引用，避免其他线程读到半更新状态
        options.UpstreamDnsServers = [.. settings.UpstreamDnsServers ?? []];

        // 重建 resolver 内部已解析的地址数组
        resolver.SetUpstreamServers(options.UpstreamDnsServers);

        // 换了上游就必须清缓存：旧上游的结果可能与新上游不一致
        // （典型场景是从公网 DNS 切到内网 DNS，同一域名解析结果完全不同）
        if (!persistedAlready)
        {
            cache.Clear();
            logger.LogInformation("Upstream changed; DNS cache cleared");
        }
    }
}
