using DnsCore.Configuration;
using DnsCore.Models;
using DnsCore.Protocol;
using System.Net;
using System.Text.Json;

namespace DnsCore.Services;

/// <summary>
/// 域名转发规则的运行时存储、匹配与原子 JSON 持久化。
/// 读路径基于不可变快照无锁查询；写路径先落盘再切换内存快照并清空 DNS 缓存。
/// </summary>
public sealed class ForwardRuleStore(
    ILogger<ForwardRuleStore> logger,
    DnsServerOptions options,
    DnsCache cache,
    UpstreamDnsResolver? resolver = null)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private List<DomainForwardRule> _rules = [];
    private volatile Snapshot _snapshot = Snapshot.Empty;

    /// <summary>
    /// 仅用于本地集成测试将转发规则指向本机随机端口的模拟上游；生产环境始终为 false。
    /// </summary>
    internal bool AllowLoopbackUpstreams { get; set; }

    private string RulesPath
    {
        get
        {
            var dir = Path.GetDirectoryName(options.Persistence.FilePath);
            return Path.Combine(string.IsNullOrEmpty(dir) ? "data" : dir, "forward-rules.json");
        }
    }

    /// <summary>启动时加载规则：若持久化文件存在则以文件为准，否则从配置种子加载。</summary>
    public async Task LoadAsync()
    {
        await _writeLock.WaitAsync();
        try
        {
            if (File.Exists(RulesPath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(RulesPath);
                    var persisted = JsonSerializer.Deserialize<List<DomainForwardRule>>(json, _jsonOptions)
                        ?? throw new InvalidDataException("Forward rules file must contain a JSON array");

                    var loaded = SanitizeLoadedRules(persisted, "persisted file");
                    _rules = loaded;
                    _snapshot = BuildSnapshot(loaded);
                    logger.LogInformation("Loaded {Count} domain forward rules from {Path}", loaded.Count, RulesPath);
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to load domain forward rules from {Path}; falling back to configured values", RulesPath);
                }
            }

            var seeded = SanitizeLoadedRules(options.ForwardRules, "configuration");
            _rules = seeded;
            _snapshot = BuildSnapshot(seeded);

            if (seeded.Count > 0)
                logger.LogInformation("Loaded {Count} initial domain forward rules from configuration", seeded.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public IReadOnlyList<DomainForwardRule> GetAll()
        => [.. _snapshot.AllRules.Select(r => r.Clone())];

    public DomainForwardRule? Get(string id)
        => _snapshot.AllRules.FirstOrDefault(r => r.Id == id)?.Clone();

    /// <summary>
    /// 无锁查找最具体的已启用转发规则。
    /// 精确匹配具体度为 int.MaxValue；泛域名匹配具体度为后缀标签数。
    /// </summary>
    public ForwardRuleMatch? Match(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return null;

        var byDomain = _snapshot.EnabledByDomain;
        if (byDomain.Count == 0)
            return null;

        var normalized = NormalizeDomain(domain);

        if (byDomain.TryGetValue(normalized, out var exact))
            return exact;

        for (var dot = normalized.IndexOf('.'); dot >= 0; dot = normalized.IndexOf('.', dot + 1))
        {
            var wildcard = string.Concat("*".AsSpan(), normalized.AsSpan(dot));
            if (byDomain.TryGetValue(wildcard, out var wildcardMatch))
                return wildcardMatch;
        }

        return null;
    }

    public async Task<DomainForwardRule> AddAsync(
        string domain,
        IReadOnlyList<string>? upstreamDnsServers,
        bool enabled = true,
        string? remark = null)
    {
        var normalizedDomain = ValidateAndNormalizeDomain(domain);
        var normalizedServers = ValidateUpstreamServers(upstreamDnsServers);
        var normalizedRemark = NormalizeRemark(remark);

        await _writeLock.WaitAsync();
        try
        {
            if (_rules.Any(r => r.Domain.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Forward rule for domain '{normalizedDomain}' already exists");

            var rule = new DomainForwardRule
            {
                Id = Guid.NewGuid().ToString("N"),
                Domain = normalizedDomain,
                UpstreamDnsServers = normalizedServers,
                Enabled = enabled,
                Remark = normalizedRemark
            };

            var nextRules = new List<DomainForwardRule>(_rules.Count + 1);
            nextRules.AddRange(_rules.Select(r => r.Clone()));
            nextRules.Add(rule);

            await CommitAsync(nextRules);
            logger.LogInformation("Added domain forward rule: {Domain} -> [{Upstreams}] (enabled={Enabled})",
                rule.Domain, string.Join(", ", rule.UpstreamDnsServers), rule.Enabled);

            return rule.Clone();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<DomainForwardRule?> UpdateAsync(
        string id,
        string domain,
        IReadOnlyList<string>? upstreamDnsServers,
        bool enabled,
        string? remark)
    {
        var normalizedDomain = ValidateAndNormalizeDomain(domain);
        var normalizedServers = ValidateUpstreamServers(upstreamDnsServers);
        var normalizedRemark = NormalizeRemark(remark);

        await _writeLock.WaitAsync();
        try
        {
            var index = _rules.FindIndex(r => r.Id == id);
            if (index < 0)
                return null;

            if (_rules.Any(r => r.Id != id && r.Domain.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Forward rule for domain '{normalizedDomain}' already exists");

            var updated = new DomainForwardRule
            {
                Id = id,
                Domain = normalizedDomain,
                UpstreamDnsServers = normalizedServers,
                Enabled = enabled,
                Remark = normalizedRemark
            };

            var nextRules = _rules.Select(r => r.Clone()).ToList();
            nextRules[index] = updated;

            await CommitAsync(nextRules);
            logger.LogInformation("Updated domain forward rule {Id}: {Domain} -> [{Upstreams}] (enabled={Enabled})",
                id, updated.Domain, string.Join(", ", updated.UpstreamDnsServers), updated.Enabled);

            return updated.Clone();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> SetEnabledAsync(string id, bool enabled)
    {
        await _writeLock.WaitAsync();
        try
        {
            var index = _rules.FindIndex(r => r.Id == id);
            if (index < 0)
                return false;

            var nextRules = _rules.Select(r => r.Clone()).ToList();
            nextRules[index].Enabled = enabled;

            await CommitAsync(nextRules);
            logger.LogInformation("Set domain forward rule {Id} ({Domain}) enabled={Enabled}",
                id, nextRules[index].Domain, enabled);

            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> RemoveAsync(string id)
    {
        await _writeLock.WaitAsync();
        try
        {
            var index = _rules.FindIndex(r => r.Id == id);
            if (index < 0)
                return false;

            var removedDomain = _rules[index].Domain;
            var nextRules = _rules.Where(r => r.Id != id).Select(r => r.Clone()).ToList();

            await CommitAsync(nextRules);
            logger.LogInformation("Deleted domain forward rule {Id} ({Domain})", id, removedDomain);

            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// 返回当前所有已启用规则正在引用的上游 IP 集合，供连接池清理参考。
    /// </summary>
    public IReadOnlySet<IPAddress> GetActiveRuleUpstreamAddresses()
    {
        var set = new HashSet<IPAddress>();
        foreach (var match in _snapshot.EnabledByDomain.Values)
        {
            foreach (var ip in match.ParsedServers)
                set.Add(ip);
        }
        return set;
    }

    private async Task CommitAsync(List<DomainForwardRule> nextRules)
    {
        var nextSnapshot = BuildSnapshot(nextRules);
        await SaveAtomicAsync(nextRules);
        _rules = nextRules;
        _snapshot = nextSnapshot;
        cache.Clear();
        resolver?.PruneSocketPools(GetActiveRuleUpstreamAddresses());
    }

    private async Task SaveAtomicAsync(List<DomainForwardRule> rules)
    {
        var directory = Path.GetDirectoryName(RulesPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{RulesPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(rules, _jsonOptions);
            await File.WriteAllTextAsync(tempPath, json);
            File.Move(tempPath, RulesPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* 忽略清理临时文件错误 */ }
            }
        }
    }

    private List<DomainForwardRule> SanitizeLoadedRules(IEnumerable<DomainForwardRule>? source, string origin)
    {
        var result = new List<DomainForwardRule>();
        var seenDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in source ?? [])
        {
            if (item is null)
                continue;

            string normalizedDomain;
            List<string> normalizedServers;
            try
            {
                normalizedDomain = ValidateAndNormalizeDomain(item.Domain);
                normalizedServers = ValidateUpstreamServers(item.UpstreamDnsServers);
            }
            catch (ArgumentException ex)
            {
                logger.LogWarning("Skipping invalid forward rule '{Domain}' from {Origin}: {Error}",
                    item.Domain, origin, ex.Message);
                continue;
            }

            if (!seenDomains.Add(normalizedDomain))
            {
                logger.LogWarning("Skipping duplicate forward rule '{Domain}' from {Origin}", normalizedDomain, origin);
                continue;
            }

            var id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id.Trim();
            if (!seenIds.Add(id))
                id = Guid.NewGuid().ToString("N");

            result.Add(new DomainForwardRule
            {
                Id = id,
                Domain = normalizedDomain,
                UpstreamDnsServers = normalizedServers,
                Enabled = item.Enabled,
                Remark = NormalizeRemark(item.Remark)
            });
        }

        return result;
    }

    private Snapshot BuildSnapshot(List<DomainForwardRule> rules)
    {
        var byDomain = new Dictionary<string, ForwardRuleMatch>(StringComparer.Ordinal);
        var clonedAll = new List<DomainForwardRule>(rules.Count);

        foreach (var rule in rules)
        {
            var copy = rule.Clone();
            clonedAll.Add(copy);

            if (!copy.Enabled)
                continue;

            var parsedServers = new IPAddress[copy.UpstreamDnsServers.Count];
            for (var i = 0; i < copy.UpstreamDnsServers.Count; i++)
                parsedServers[i] = IPAddress.Parse(copy.UpstreamDnsServers[i]);

            var specificity = ComputeSpecificity(copy.Domain);
            byDomain[copy.Domain] = new ForwardRuleMatch(copy, specificity, parsedServers);
        }

        return new Snapshot(clonedAll, byDomain);
    }

    private static int ComputeSpecificity(string normalizedDomain)
    {
        if (!normalizedDomain.StartsWith("*.", StringComparison.Ordinal))
            return int.MaxValue;

        var suffix = normalizedDomain.AsSpan(2);
        var labels = 1;
        foreach (var ch in suffix)
        {
            if (ch == '.')
                labels++;
        }

        return labels;
    }

    private string ValidateAndNormalizeDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            throw new ArgumentException("域名不能为空", nameof(domain));

        var normalized = NormalizeDomain(domain);
        if (string.IsNullOrEmpty(normalized))
            throw new ArgumentException("域名不能为空", nameof(domain));

        var isWildcard = normalized.StartsWith("*.", StringComparison.Ordinal);
        var nameToCheck = isWildcard ? normalized[2..] : normalized;

        if (string.IsNullOrEmpty(nameToCheck))
            throw new ArgumentException("泛域名缺少后缀部分（例如 *.example.com）", nameof(domain));

        // DnsWriter.ValidateDomainName(strictCharset: true) 会拒绝任意剩余的 '*'，
        // 从而一并挡掉 "*"、"*.*.example.com"、"*example.com"、"a.*.example.com"。
        DnsWriter.ValidateDomainName(nameToCheck, strictCharset: true);
        return normalized;
    }

    private List<string> ValidateUpstreamServers(IReadOnlyList<string>? servers)
    {
        var validation = IpAddressValidator.ValidateUpstreamServers(
            servers,
            out _,
            out var normalized,
            allowLoopback: AllowLoopbackUpstreams);

        if (!validation.IsValid)
            throw new ArgumentException(validation.Error, nameof(servers));

        return normalized;
    }

    private static string NormalizeDomain(string domain)
        => domain.Trim().TrimEnd('.').ToLowerInvariant();

    private static string? NormalizeRemark(string? remark)
        => string.IsNullOrWhiteSpace(remark) ? null : remark.Trim();

    private sealed record Snapshot(
        IReadOnlyList<DomainForwardRule> AllRules,
        Dictionary<string, ForwardRuleMatch> EnabledByDomain)
    {
        public static readonly Snapshot Empty = new([], new Dictionary<string, ForwardRuleMatch>(StringComparer.Ordinal));
    }
}
