using System.Text.Json;
using DnsCore.Models;

namespace DnsCore.Services;

/// <summary>
/// hosts URL 来源的 JSON 持久化存储。
/// </summary>
public sealed class HostsSourceStore(
    ILogger<HostsSourceStore> logger,
    string filePath)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private List<HostsSource> _sources = [];

    /// <summary>仅在成功读取有效的来源列表后允许清理历史孤立记录。</summary>
    public bool LoadedSuccessfully { get; private set; }

    public async Task LoadAsync()
    {
        await _lock.WaitAsync();
        try
        {
            LoadedSuccessfully = false;
            if (!File.Exists(filePath))
                return;

            var json = await File.ReadAllTextAsync(filePath);
            _sources = JsonSerializer.Deserialize<List<HostsSource>>(json, _jsonOptions)
                ?? throw new InvalidDataException("Hosts source configuration must contain a JSON list");
            NormalizeLoadedSources();
            LoadedSuccessfully = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load hosts URL sources");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<HostsSource>> GetAllAsync()
    {
        await _lock.WaitAsync();
        try
        {
            return [.. _sources];
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<HostsSource?> GetAsync(string id)
    {
        await _lock.WaitAsync();
        try
        {
            return _sources.FirstOrDefault(s => s.Id == id);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<HostsSource> AddAsync(
        string name,
        string url,
        int syncIntervalMinutes,
        int ttl,
        bool paused = false,
        string? remark = null)
    {
        Validate(name, url, syncIntervalMinutes, ttl);

        await _lock.WaitAsync();
        try
        {
            if (_sources.Any(s =>
                    string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("This URL already exists");
            }

            var source = new HostsSource
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name.Trim(),
                Url = url.Trim(),
                SyncIntervalMinutes = syncIntervalMinutes,
                Ttl = ttl,
                Paused = paused,
                Remark = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim()
            };

            _sources.Add(source);
            await SaveAsync();
            return source;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> RemoveAsync(string id)
    {
        await _lock.WaitAsync();
        try
        {
            var previous = _sources;
            var updated = _sources.Where(source => source.Id != id).ToList();
            if (updated.Count == previous.Count)
                return false;

            _sources = updated;
            try
            {
                await SaveAsync();
            }
            catch
            {
                _sources = previous;
                throw;
            }
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<HostsSource?> UpdateAsync(
        string id,
        string name,
        string url,
        int syncIntervalMinutes,
        int ttl,
        string? remark)
    {
        Validate(name, url, syncIntervalMinutes, ttl);

        await _lock.WaitAsync();
        try
        {
            var source = _sources.FirstOrDefault(s => s.Id == id);
            if (source is null)
                return null;

            if (_sources.Any(s =>
                    s.Id != id
                    && string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("This URL already exists");
            }

            source.Name = name.Trim();
            source.Url = url.Trim();
            source.SyncIntervalMinutes = syncIntervalMinutes;
            source.Ttl = ttl;
            source.Remark = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim();

            await SaveAsync();
            return source;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> SetPausedAsync(string id, bool paused)
    {
        await _lock.WaitAsync();
        try
        {
            var source = _sources.FirstOrDefault(s => s.Id == id);
            if (source is null)
                return false;

            source.Paused = paused;
            await SaveAsync();
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdateSyncStatusAsync(
        string id,
        DateTime syncedAtUtc,
        string? error)
    {
        await _lock.WaitAsync();
        try
        {
            var source = _sources.FirstOrDefault(s => s.Id == id);
            if (source is null)
                return;

            source.LastSyncedAtUtc = syncedAtUtc;
            source.LastSyncError = error;
            await SaveAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 同步失败时只记录错误，不更新最近成功同步时间。
    /// 这样下一轮 60 秒检查会继续重试，而不是误以为已经同步过并跳过整个周期。
    /// </summary>
    public async Task UpdateSyncErrorAsync(string id, string error)
    {
        await _lock.WaitAsync();
        try
        {
            var source = _sources.FirstOrDefault(s => s.Id == id);
            if (source is null)
                return;

            source.LastSyncError = error;
            await SaveAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    private void NormalizeLoadedSources()
    {
        foreach (var source in _sources)
        {
            if (string.IsNullOrWhiteSpace(source.Id))
                source.Id = Guid.NewGuid().ToString("N");

            source.Name = string.IsNullOrWhiteSpace(source.Name) ? "未命名来源" : source.Name.Trim();
            source.Url = source.Url?.Trim() ?? string.Empty;
            source.SyncIntervalMinutes = source.SyncIntervalMinutes is < 1 or > 10080
                ? 60
                : source.SyncIntervalMinutes;
            source.Ttl = source.Ttl is <= 0 or > int.MaxValue / 2
                ? 3600
                : source.Ttl;
            source.Remark = string.IsNullOrWhiteSpace(source.Remark) ? null : source.Remark.Trim();
        }
    }

    private async Task SaveAsync()
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temporaryPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(_sources, _jsonOptions);
            await File.WriteAllTextAsync(temporaryPath, json);
            File.Move(temporaryPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static void Validate(
        string name,
        string url,
        int syncIntervalMinutes,
        int ttl)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Name is required", nameof(name));

        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("URL must be a valid http/https address", nameof(url));
        }

        if (syncIntervalMinutes is < 1 or > 10080)
            throw new ArgumentException("Sync interval must be between 1 and 10080 minutes", nameof(syncIntervalMinutes));

        if (ttl is <= 0 or > int.MaxValue / 2)
            throw new ArgumentException("TTL must be greater than 0", nameof(ttl));
    }
}
