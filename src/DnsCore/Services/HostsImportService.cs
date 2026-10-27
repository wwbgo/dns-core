using System.Net;
using System.Net.Sockets;
using DnsCore.Models;

namespace DnsCore.Services;

/// <summary>
/// hosts 导入结果。
/// </summary>
public sealed record HostsImportResult(
    int Imported,
    int SkippedDuplicates,
    IReadOnlyList<string> Errors);

/// <summary>
/// 来源记录清理结果；仍由其他来源拥有的记录会保留。
/// </summary>
public sealed record HostsCleanupResult(
    int Removed,
    int Retained,
    IReadOnlyList<string> Errors);

/// <summary>
/// 将 hosts 文本或 URL 内容导入到自定义 DNS 记录。
/// </summary>
public sealed class HostsImportService(
    ILogger<HostsImportService> logger,
    CustomRecordStore recordStore,
    IHttpClientFactory? httpClientFactory = null,
    bool allowLoopback = false,
    HostsSourceRecordStore? recordOwnershipStore = null,
    HostsSourceStore? sourceStore = null)
{
    public const string HostsFileImportSourceId = "__hosts_file_import__";
    public const string HostsUrlImportSourceId = "__hosts_url_import__";

    private static readonly TimeSpan UrlTimeout = TimeSpan.FromSeconds(10);
    private const int MaxUrlBytes = 1024 * 1024;

    private readonly SemaphoreSlim _reconcileLock = new(1, 1);

    public async Task<HostsImportResult> ImportTextAsync(
        string text,
        int ttl,
        string? ownershipSourceId = HostsFileImportSourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ttl = NormalizeTtl(ttl);

        var parsed = HostsFileParser.Parse(text);
        var (imported, added) = await AddUniqueRecordsAsync(parsed.Records, ttl);

        if (recordOwnershipStore is not null && ownershipSourceId is not null)
        {
            foreach (var record in added)
                await recordOwnershipStore.AddOwnershipAsync(ownershipSourceId, ToOwned(record));

            await recordOwnershipStore.SaveAsync();
        }

        logger.LogInformation(
            "hosts text import completed: parsed {Parsed}, imported {Imported}, skipped duplicates {Skipped}",
            parsed.Records.Count,
            imported.Imported,
            imported.SkippedDuplicates);

        return new HostsImportResult(
            imported.Imported,
            imported.SkippedDuplicates,
            [.. parsed.Errors, .. imported.Errors]);
    }

    public Task<HostsImportResult> ImportUrlAsync(string url, int ttl)
        => ImportUrlCoreAsync(sourceId: null, url, ttl);

    /// <summary>
    /// URL 来源自动同步入口：拉取远程 hosts 后与来源历史归属做差异合并。
    /// </summary>
    public Task<HostsImportResult> ImportUrlForSourceAsync(string sourceId, string url, int ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        return ImportUrlCoreAsync(sourceId, url, ttl);
    }

    /// <summary>
    /// 来源文本差异同步入口，主要用于测试和本地上游文本场景。
    /// </summary>
    public async Task<HostsImportResult> ImportSourceTextAsync(string sourceId, string text, int ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var parsed = HostsFileParser.Parse(text);
        var result = await ReconcileSourceAsync(sourceId, parsed.Records, ttl);
        return new HostsImportResult(result.Imported, result.SkippedDuplicates, [.. parsed.Errors, .. result.Errors]);
    }

    /// <summary>
    /// 清理指定自动同步来源的记录，保留其他来源共享的记录。
    /// 不修改来源配置或同步状态，下一次同步仍可重新导入。
    /// </summary>
    public async Task<HostsCleanupResult> ClearSourceAsync(string sourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        if (sourceId is HostsFileImportSourceId or HostsUrlImportSourceId)
            throw new ArgumentException("Only automatic hosts sources can be cleared", nameof(sourceId));

        if (recordOwnershipStore is null)
            throw new InvalidOperationException("HostsSourceRecordStore is not configured; source cleanup is unavailable");

        // 与差异同步共用锁，防止清理时后台同步重建或移除归属。
        await _reconcileLock.WaitAsync();
        try
        {
            return await ClearSourceCoreAsync(sourceId);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    private async Task<HostsCleanupResult> ClearSourceCoreAsync(string sourceId)
    {
        var records = await recordOwnershipStore!.GetSourceRecordsAsync(sourceId);
        var removed = 0;
        var retained = 0;
        List<string> errors = [];
        List<string> clearedKeys = [];

        foreach (var record in records)
        {
            try
            {
                var result = await RemoveOwnedRecordAsync(sourceId, record);
                removed += result.Removed;
                if (result.Retained)
                    retained++;
                clearedKeys.Add(GetOwnedKey(record));
            }
            catch (Exception ex)
            {
                errors.Add($"{record.Domain} {record.Type} {record.Value}: {ex.Message}");
                logger.LogError(ex, "Failed to clear hosts source record: {SourceId} {Domain} {Type} {Value}",
                    sourceId, record.Domain, record.Type, record.Value);
            }
        }

        await recordOwnershipStore.RemoveSourceRecordsAndSaveAsync(sourceId, clearedKeys);
        logger.LogInformation(
            "hosts source cleanup completed: {SourceId}, removed {Removed}, retained shared {Retained}, errors {Errors}",
            sourceId, removed, retained, errors.Count);
        return new HostsCleanupResult(removed, retained, errors);
    }

    public async Task<bool> DeleteSourceAsync(string sourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        if (sourceStore is null || recordOwnershipStore is null)
            throw new InvalidOperationException("Hosts source stores are not configured");

        await _reconcileLock.WaitAsync();
        try
        {
            if (await sourceStore.GetAsync(sourceId) is null)
                return false;

            var result = await ClearSourceCoreAsync(sourceId);
            if (result.Errors.Count > 0)
                throw new InvalidOperationException($"Source was not deleted because record cleanup failed: {string.Join("; ", result.Errors.Take(3))}");

            return await sourceStore.RemoveAsync(sourceId);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    public async Task<HostsCleanupResult> ClearOrphanedSourcesAsync()
    {
        if (sourceStore is null || recordOwnershipStore is null)
            throw new InvalidOperationException("Hosts source stores are not configured");

        await _reconcileLock.WaitAsync();
        try
        {
            var removed = 0;
            var retained = 0;
            List<string> errors = [];
            foreach (var id in await recordOwnershipStore.GetSourceIdsAsync())
            {
                if (id is HostsFileImportSourceId or HostsUrlImportSourceId
                    || await sourceStore.GetAsync(id) is not null)
                    continue;

                var result = await ClearSourceCoreAsync(id);
                removed += result.Removed;
                retained += result.Retained;
                errors.AddRange(result.Errors);
            }
            return new HostsCleanupResult(removed, retained, errors);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    private async Task<HostsImportResult> ImportUrlCoreAsync(string? sourceId, string url, int ttl)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new ArgumentException("Please enter a valid URL", nameof(url));

        if (uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Only http/https hosts URLs are supported", nameof(url));

        ValidateRemoteUrl(uri, allowLoopback);

        if (httpClientFactory is null)
            throw new InvalidOperationException("HttpClientFactory is not configured; URL import is unavailable");

        using var timeoutCts = new CancellationTokenSource(UrlTimeout);
        var text = await FetchUrlTextAsync(httpClientFactory.CreateClient(), uri, timeoutCts.Token);
        var parsed = HostsFileParser.Parse(text);

        if (sourceId is not null)
            return await ImportSourceTextAsync(sourceId, text, ttl);

        return await ImportTextAsync(text, ttl, HostsUrlImportSourceId);
    }

    private async Task<HostsImportResult> ReconcileSourceAsync(
        string sourceId,
        IReadOnlyList<DnsRecord> parsedRecords,
        int ttl)
    {
        if (recordOwnershipStore is null)
            throw new InvalidOperationException("HostsSourceRecordStore is not configured; source diff sync is unavailable");

        await _reconcileLock.WaitAsync();
        try
        {
            // 下载在锁外进行；来源可能已被删除，提交记录前必须在同一锁内复查。
            if (sourceStore is not null && await sourceStore.GetAsync(sourceId) is null)
                throw new InvalidOperationException("Hosts source no longer exists");

            var desired = parsedRecords
                .GroupBy(GetDnsKey, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First() with { TTL = NormalizeTtl(ttl), Weight = 1 })
                .ToArray();
            var desiredByKey = desired.ToDictionary(GetDnsKey, StringComparer.OrdinalIgnoreCase);
            var previous = await recordOwnershipStore.GetSourceRecordsAsync(sourceId);
            var previousByKey = previous.ToDictionary(GetOwnedKey, StringComparer.OrdinalIgnoreCase);

            var imported = 0;
            var updated = 0;
            var removed = 0;
            var skipped = 0;
            var errors = new List<string>();

            List<string> removedKeys = [];
            foreach (var old in previous)
            {
                var key = GetOwnedKey(old);
                if (desiredByKey.ContainsKey(key))
                    continue;

                try
                {
                    var result = await RemoveOwnedRecordAsync(sourceId, old);
                    removed += result.Removed;
                    removedKeys.Add(key);
                }
                catch (Exception ex)
                {
                    errors.Add($"{old.Domain} {old.Type} {old.Value}: {ex.Message}");
                }
            }

            if (removedKeys.Count > 0)
                await recordOwnershipStore.RemoveSourceRecordsAndSaveAsync(sourceId, removedKeys);

            var existingKeys = recordStore.GetAllRecords()
                .Select(GetDnsKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var record in desired)
            {
                try
                {
                    var key = GetDnsKey(record);
                    var owners = await recordOwnershipStore.GetSourceIdsForRecordAsync(
                        record.Domain, record.Type, record.Value);
                    var exists = existingKeys.Contains(key);

                    // 未被自动来源管理的现有记录属于手动/一次性导入，不接管也不修改。
                    if (exists && (owners.Count == 0 || owners.Any(owner =>
                        owner is HostsFileImportSourceId or HostsUrlImportSourceId)))
                    {
                        skipped++;
                        continue;
                    }

                    // 先记录期望归属；记录保存失败时保留此归属，下一轮仍可修复和重试。
                    await recordOwnershipStore.AddOwnershipAsync(sourceId, ToOwned(record));
                    var owned = await recordOwnershipStore.GetOwnedRecordsAsync(
                        record.Domain, record.Type, record.Value);
                    var effective = owned.MinBy(item => item.TTL)!;
                    await recordStore.ReplaceMatchingRecordsAsync(record with
                    {
                        TTL = effective.TTL,
                        Weight = effective.Weight
                    });

                    if (!exists)
                        imported++;
                    else if (previousByKey.TryGetValue(key, out var old)
                        && (old.TTL != record.TTL || old.Weight != record.Weight))
                        updated++;
                    else
                        skipped++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{record.Domain} {record.Type} {record.Value}: {ex.Message}");
                }
            }

            await recordOwnershipStore.SaveAsync();

            logger.LogInformation(
                "hosts source sync completed: {SourceId}, added {Imported}, updated {Updated}, removed {Removed}, skipped {Skipped}",
                sourceId,
                imported,
                updated,
                removed,
                skipped);

            return new HostsImportResult(imported, skipped, errors);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    private async Task<(int Removed, bool Retained)> RemoveOwnedRecordAsync(string sourceId, HostsOwnedRecord record)
    {
        var remaining = await recordOwnershipStore!.GetOwnedRecordsAsync(
            record.Domain, record.Type, record.Value, excludedSourceId: sourceId);
        if (remaining.Count == 0)
        {
            var removed = await recordStore.RemoveMatchingRecordsAsync(record.Domain, record.Type, record.Value);
            return (removed, false);
        }

        var effective = remaining.MinBy(item => item.TTL)!;
        await recordStore.ReplaceMatchingRecordsAsync(new DnsRecord
        {
            Domain = record.Domain,
            Type = record.Type,
            Value = record.Value,
            TTL = effective.TTL,
            Weight = effective.Weight
        });
        return (0, true);
    }

    private async Task<(HostsImportResult Result, List<DnsRecord> AddedRecords)> AddUniqueRecordsAsync(
        IReadOnlyList<DnsRecord> parsedRecords,
        int ttl)
    {
        var existing = recordStore.GetAllRecords().ToList();
        HashSet<string> existingKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (var record in existing)
            existingKeys.Add(GetDnsKey(record));

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<DnsRecord> toAdd = [];
        List<string> errors = [];
        var skipped = 0;

        foreach (var source in parsedRecords)
        {
            var key = GetDnsKey(source);
            if (!seen.Add(key))
            {
                skipped++;
                continue;
            }

            if (existingKeys.Contains(key))
            {
                skipped++;
                continue;
            }

            try
            {
                var record = source with { TTL = ttl, Weight = 1 };
                toAdd.Add(record);
            }
            catch (Exception ex)
            {
                errors.Add($"{source.Domain} {source.Type} {source.Value}: {ex.Message}");
            }
        }

        if (toAdd.Count > 0)
            await recordStore.AddRecordsAsync(toAdd);

        return (new HostsImportResult(toAdd.Count, skipped, errors), toAdd);
    }

    private static async Task<string> FetchUrlTextAsync(
        HttpClient client,
        Uri uri,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(
            uri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is > MaxUrlBytes)
            throw new InvalidOperationException("hosts URL content exceeds the 1MB limit");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var buffer = new char[MaxUrlBytes];
        var total = 0;

        while (total < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (read == 0)
                break;

            total += read;
        }

        if (total >= buffer.Length)
        {
            var extra = new char[1];
            if (await reader.ReadAsync(extra.AsMemory(), cancellationToken) > 0)
                throw new InvalidOperationException("hosts URL content exceeds the 1MB limit");
        }

        return new string(buffer, 0, total);
    }

    private static void ValidateRemoteUrl(Uri uri, bool allowLoopback)
    {
        if (allowLoopback)
            return;

        var host = uri.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("hosts URLs pointing to localhost are not allowed", nameof(uri));

        if (!IPAddress.TryParse(host, out var ip))
            return;

        if (IPAddress.IsLoopback(ip)
            || ip.Equals(IPAddress.Any)
            || ip.Equals(IPAddress.IPv6Any)
            || ip.IsIPv6LinkLocal)
        {
            throw new ArgumentException("hosts URLs pointing to loopback or link-local addresses are not allowed", nameof(uri));
        }

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork
            && bytes.Length == 4
            && bytes[0] == 169
            && bytes[1] == 254)
        {
            throw new ArgumentException("hosts URLs pointing to link-local addresses are not allowed", nameof(uri));
        }
    }

    private static int NormalizeTtl(int ttl)
        => ttl is > 0 and <= int.MaxValue / 2 ? ttl : 3600;

    private static string GetDnsKey(DnsRecord record)
        => $"{record.Domain.TrimEnd('.').ToLowerInvariant()}|{(ushort)record.Type}|{record.Value}";

    private static string GetOwnedKey(HostsOwnedRecord record)
        => $"{record.Domain.TrimEnd('.').ToLowerInvariant()}|{(ushort)record.Type}|{record.Value}";

    private static HostsOwnedRecord ToOwned(DnsRecord record)
        => new(record.Domain, record.Type, record.Value, record.TTL, record.Weight);
}
