using DnsCore.Configuration;
using DnsCore.Models;
using DnsCore.Protocol;
using DnsCore.Repositories;
using DnsCore.Services;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

Console.OutputEncoding = Encoding.UTF8;

Console.WriteLine("========================================");
Console.WriteLine("         DNS Core Server");
Console.WriteLine("========================================");
Console.WriteLine();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpClient();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

// ==== 配置 ====
var dnsOptions = builder.Configuration.GetSection("DnsServer").Get<DnsServerOptions>() ?? new();
builder.Services.AddSingleton(dnsOptions);
builder.Services.AddSingleton(dnsOptions.Cache);

var apiSecurity = builder.Configuration.GetSection("ApiSecurity").Get<ApiSecurityOptions>() ?? new();

// 环境变量优先，避免把密钥写进配置文件并提交到仓库
apiSecurity.ApiKey = Environment.GetEnvironmentVariable("DNSCORE_API_KEY") ?? apiSecurity.ApiKey;

// 启用鉴权却没有 Key 属于危险的误配置：直接拒绝启动，而不是静默放行管理接口
if (apiSecurity.RequireApiKey && string.IsNullOrWhiteSpace(apiSecurity.ApiKey))
{
    throw new InvalidOperationException(
        "管理 API 已启用鉴权但未配置 API Key。请设置环境变量 DNSCORE_API_KEY，" +
        "或在配置中显式设置 ApiSecurity:RequireApiKey=false（仅限完全可信的隔离网络）。");
}

builder.Services.AddSingleton(apiSecurity);

// ==== 持久化 ====
builder.Services.AddSingleton<IDnsRecordRepository>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<Program>>();
    var persistence = dnsOptions.Persistence;

    logger.LogInformation("Persistence provider: {Provider}, file path: {FilePath}",
        persistence.Provider, persistence.FilePath);

    return persistence.Provider switch
    {
        PersistenceProvider.JsonFile => new JsonFileRepository(persistence.FilePath),
        PersistenceProvider.Sqlite => new SqliteRepository(persistence.FilePath),
        PersistenceProvider.LiteDb => new LiteDbRepository(persistence.FilePath),
        _ => throw new InvalidOperationException($"不支持的持久化提供者: {persistence.Provider}")
    };
});

// ==== DNS 服务 ====
builder.Services.AddSingleton<CustomRecordStore>();
builder.Services.AddSingleton(sp => new HostsSourceStore(
    sp.GetRequiredService<ILogger<HostsSourceStore>>(),
    "data/hosts-sources.json"));
builder.Services.AddSingleton(sp => new HostsSourceRecordStore(
    sp.GetRequiredService<ILogger<HostsSourceRecordStore>>(),
    "data/hosts-source-records.json"));
var allowLoopbackHostsImport = builder.Configuration.GetValue<bool?>("HostsImport:AllowLoopback") ?? false;
builder.Services.AddSingleton(sp => new HostsImportService(
    sp.GetRequiredService<ILogger<HostsImportService>>(),
    sp.GetRequiredService<CustomRecordStore>(),
    sp.GetRequiredService<IHttpClientFactory>(),
    allowLoopbackHostsImport,
    sp.GetRequiredService<HostsSourceRecordStore>(),
    sp.GetRequiredService<HostsSourceStore>()));
builder.Services.AddHostedService<HostsSyncService>();
builder.Services.AddSingleton<DnsCache>();
builder.Services.AddSingleton<UpstreamDnsResolver>();
builder.Services.AddSingleton<UpstreamSettingsStore>();
builder.Services.AddSingleton<ForwardRuleStore>();
builder.Services.AddSingleton<DnsQueryStatistics>();
builder.Services.AddSingleton<DnsLatencyStatistics>();
builder.Services.AddSingleton<DnsServer>();
builder.Services.AddHostedService<DnsServerHostedService>();
builder.Services.AddHostedService<DnsCacheCleanupService>();

var app = builder.Build();

// 先载持久化记录，再合入配置文件中的初始记录（配置作为种子，不覆盖已有数据）
var customRecordStore = app.Services.GetRequiredService<CustomRecordStore>();
await customRecordStore.LoadFromPersistenceAsync();

if (dnsOptions.CustomRecords.Count > 0)
{
    // 批量添加只落盘一次；DnsServer 启动时不再重复加载同一批记录
    await customRecordStore.AddRecordsAsync(dnsOptions.CustomRecords);
    app.Logger.LogInformation("Merged {Count} initial records from configuration", dnsOptions.CustomRecords.Count);
}

// 加载前端保存过的上游设置，覆盖 appsettings.json 中的初始值。
// 必须在 DnsServer 启动（HostedService）之前完成，否则首批查询会用到旧配置。
var upstreamSettingsStore = app.Services.GetRequiredService<UpstreamSettingsStore>();
await upstreamSettingsStore.LoadAsync();

var forwardRuleStore = app.Services.GetRequiredService<ForwardRuleStore>();
await forwardRuleStore.LoadAsync();

var hostsSourceStore = app.Services.GetRequiredService<HostsSourceStore>();
await hostsSourceStore.LoadAsync();

var hostsSourceRecordStore = app.Services.GetRequiredService<HostsSourceRecordStore>();
await hostsSourceRecordStore.LoadAsync();

// 仅在来源配置可靠加载后清理旧版本遗留的孤立归属，配置损坏时不得猜测来源已删除。
if (hostsSourceStore.LoadedSuccessfully)
{
    try
    {
        var cleanup = await app.Services.GetRequiredService<HostsImportService>().ClearOrphanedSourcesAsync();
        if (cleanup.Errors.Count > 0)
            app.Logger.LogWarning("Some orphaned hosts records could not be cleaned: {Errors}", string.Join("; ", cleanup.Errors.Take(3)));
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Failed to clean orphaned hosts source records; ownership is retained for retry");
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles();
app.UseStaticFiles();

// 管理 API 鉴权必须在路由处理之前
app.UseMiddleware<ApiSecurityMiddleware>();

// ==== 健康检查 ====
// 真实反映 DNS 监听状态：原实现恒返回 Healthy，DNS 端口挂了也看不出来
app.MapGet("/health", (DnsServer server, CustomRecordStore store) =>
{
    var healthy = server.IsListening;

    var payload = new
    {
        status = healthy ? "Healthy" : "Unhealthy",
        service = "DNS Core Server",
        dnsListening = server.IsListening,
        recordCount = store.Count,
        timestamp = DateTime.UtcNow
    };

    return healthy ? Results.Ok(payload) : Results.Json(payload, statusCode: 503);
})
.WithName("HealthCheck");

var dnsApi = app.MapGroup("/api/dns").WithTags("DNS Management");

// 获取全部自定义记录，并附带 hosts URL 来源信息
dnsApi.MapGet("/records", async (
    CustomRecordStore store,
    HostsSourceRecordStore ownershipStore,
    HostsSourceStore sourceStore) =>
{
    var sources = await sourceStore.GetAllAsync();
    var sourceNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    foreach (var source in sources)
        sourceNames[source.Id] = source.Name;

    var dnsRecords = store.GetAllRecords().ToList();
    var ownersByRecord = await ownershipStore.GetSourceIdsByRecordAsync(dnsRecords);
    var records = new List<object>();

    foreach (var record in dnsRecords)
    {
        var key = HostsSourceRecordStore.GetRecordKey(record.Domain, record.Type, record.Value);
        var sourceIds = ownersByRecord.TryGetValue(key, out var owners) ? owners : [];
        var labels = sourceIds
            .Select(id => ResolveHostsSourceLabel(id, sourceNames))
            .ToArray();

        records.Add(new
        {
            record.Domain,
            record.Type,
            record.Value,
            record.TTL,
            record.Weight,
            Source = labels.Length > 0 ? string.Join(", ", labels) : "手动添加"
        });
    }

    return Results.Ok(records);
})
    .WithName("GetAllRecords");

// 添加自定义记录
dnsApi.MapPost("/records", async (DnsRecord record, CustomRecordStore store) =>
{
    if (!TryValidateRecord(record, out var error))
        return Results.BadRequest(new { error });

    await store.AddRecordAsync(record);
    return Results.Created($"/api/dns/records/{Uri.EscapeDataString(record.Domain)}/{record.Type}", record);
})
.WithName("AddRecord");

// 更新记录。带 value 时只替换匹配该值的单条记录；
// 不带 value 时保持旧行为：整组替换该域名+类型下的记录。
dnsApi.MapPut("/records/{domain}/{type}", async (
    string domain,
    string type,
    string? value,
    DnsRecord record,
    CustomRecordStore store) =>
{
    if (!Enum.TryParse<DnsRecordType>(type, ignoreCase: true, out var recordType))
        return Results.BadRequest(new { error = "无效的记录类型" });

    if (!TryValidateRecord(record, out var error))
        return Results.BadRequest(new { error });

    if (string.IsNullOrWhiteSpace(value))
        await store.RemoveRecordAsync(domain, recordType);
    else
        await store.RemoveRecordAsync(domain, recordType, value);

    await store.AddRecordAsync(record);
    return Results.Ok(record);
})
.WithName("UpdateRecord");

// 查询记录
dnsApi.MapGet("/records/{domain}/{type}", (string domain, string type, CustomRecordStore store) =>
{
    if (!Enum.TryParse<DnsRecordType>(type, ignoreCase: true, out var recordType))
        return Results.BadRequest(new { error = "无效的记录类型" });

    var records = store.Query(domain, recordType);
    return records is not null ? Results.Ok(records) : Results.NotFound();
})
.WithName("QueryRecord");

// 删除记录。不带 value 时删除该域名+类型下的整组记录；
// 带 value 时只删除同域名同类型下匹配该值的单条记录。
dnsApi.MapDelete("/records/{domain}/{type}", async (
    string domain,
    string type,
    string? value,
    CustomRecordStore store) =>
{
    if (!Enum.TryParse<DnsRecordType>(type, ignoreCase: true, out var recordType))
        return Results.BadRequest(new { error = "无效的记录类型" });

    var removed = string.IsNullOrWhiteSpace(value)
        ? await store.RemoveRecordAsync(domain, recordType)
        : await store.RemoveRecordAsync(domain, recordType, value);

    return removed ? Results.NoContent() : Results.NotFound();
})
.WithName("DeleteRecord");

// 清空全部记录
dnsApi.MapDelete("/records", async (CustomRecordStore store) =>
{
    await store.ClearAsync();
    return Results.NoContent();
})
.WithName("ClearAllRecords");

// ==== hosts 导入 ====
var hostsApi = app.MapGroup("/api/hosts").WithTags("Hosts Import");

hostsApi.MapGet("/sources", async (HostsSourceStore store) =>
    Results.Ok(await store.GetAllAsync()))
    .WithName("GetHostsSources");

hostsApi.MapPost("/sources", async (HostsSourceRequest request, HostsSourceStore store) =>
{
    try
    {
        var source = await store.AddAsync(
            request.Name,
            request.Url,
            request.SyncIntervalMinutes,
            request.Ttl,
            request.Paused,
            request.Remark);
        return Results.Created($"/api/hosts/sources/{source.Id}", source);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
.WithName("AddHostsSource");

hostsApi.MapPut("/sources/{id}", async (
    string id,
    HostsSourceRequest request,
    HostsSourceStore store) =>
{
    try
    {
        var source = await store.UpdateAsync(
            id,
            request.Name,
            request.Url,
            request.SyncIntervalMinutes,
            request.Ttl,
            request.Remark);

        return source is null ? Results.NotFound() : Results.Ok(source);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
.WithName("UpdateHostsSource");

hostsApi.MapPatch("/sources/{id}", async (
    string id,
    HostsSourcePauseRequest request,
    HostsSourceStore store) =>
{
    var updated = await store.SetPausedAsync(id, request.Paused);
    return updated ? Results.NoContent() : Results.NotFound();
})
.WithName("PauseHostsSource");

hostsApi.MapPost("/sources/{id}/import", async (
    string id,
    HostsSourceStore sourceStore,
    HostsImportService importer) =>
{
    var source = await sourceStore.GetAsync(id);
    if (source is null)
        return Results.NotFound();

    try
    {
        var result = await importer.ImportUrlForSourceAsync(source.Id, source.Url, source.Ttl);
        await sourceStore.UpdateSyncStatusAsync(source.Id, DateTime.UtcNow, null);
        return Results.Ok(result);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException or TaskCanceledException)
    {
        return Results.BadRequest(new { error = ex is TaskCanceledException ? "hosts URL 请求超时" : ex.Message });
    }
})
.WithName("ImportHostsSource");

hostsApi.MapPost("/sources/{id}/clear", async (
    string id,
    HostsSourceStore sourceStore,
    HostsImportService importer) =>
{
    if (await sourceStore.GetAsync(id) is null)
        return Results.NotFound();

    try
    {
        return Results.Ok(await importer.ClearSourceAsync(id));
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
.WithName("ClearHostsSourceRecords");

hostsApi.MapDelete("/sources/{id}", async (string id, HostsImportService importer) =>
{
    try
    {
        var removed = await importer.DeleteSourceAsync(id);
        return removed ? Results.NoContent() : Results.NotFound();
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
})
.WithName("DeleteHostsSource");

hostsApi.MapPost("/import", async (HostsImportRequest request, HostsImportService importer) =>
{
    try
    {
        var result = string.IsNullOrWhiteSpace(request.Url)
            ? await importer.ImportTextAsync(request.Text ?? "", request.Ttl)
            : await importer.ImportUrlAsync(request.Url, request.Ttl);

        return Results.Ok(result);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException or TaskCanceledException)
    {
        return Results.BadRequest(new { error = ex is TaskCanceledException ? "hosts URL 请求超时" : ex.Message });
    }
})
.WithName("ImportHosts");

// ==== 上游 DNS 配置 ====
// 注意：改写上游等于改写全部客户端的解析结果，属于高危操作。
// 该分组位于 /api 下，已被 ApiSecurityMiddleware 的鉴权与来源限制覆盖。
var upstreamApi = app.MapGroup("/api/upstream").WithTags("Upstream DNS");

upstreamApi.MapGet("/", (UpstreamSettingsStore store) => Results.Ok(store.GetStatus()))
    .WithName("GetUpstreamSettings");

upstreamApi.MapPut("/", async (UpstreamSettings settings, UpstreamSettingsStore store) =>
{
    var result = await store.SaveAsync(settings);

    return result.IsValid
        ? Results.Ok(store.GetStatus())
        : Results.BadRequest(new { error = result.Error });
})
.WithName("UpdateUpstreamSettings");

// ==== 域名转发规则（条件转发 / 泛域名放行） ====
var forwardRulesApi = app.MapGroup("/api/forward-rules").WithTags("Forward Rules");

forwardRulesApi.MapGet("/", (ForwardRuleStore store) => Results.Ok(store.GetAll()))
    .WithName("GetForwardRules");

forwardRulesApi.MapPost("/", async (ForwardRuleRequest request, ForwardRuleStore store) =>
{
    if (request is null)
        return Results.BadRequest(new { error = "请求体不能为空" });

    try
    {
        var rule = await store.AddAsync(
            request.Domain,
            request.UpstreamDnsServers,
            request.Enabled,
            request.Remark);
        return Results.Created($"/api/forward-rules/{rule.Id}", rule);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Json(new { error = $"保存失败: {ex.Message}" }, statusCode: 500);
    }
})
.WithName("AddForwardRule");

forwardRulesApi.MapPut("/{id}", async (string id, ForwardRuleRequest request, ForwardRuleStore store) =>
{
    if (request is null)
        return Results.BadRequest(new { error = "请求体不能为空" });

    try
    {
        var updated = await store.UpdateAsync(
            id,
            request.Domain,
            request.UpstreamDnsServers,
            request.Enabled,
            request.Remark);
        return updated is null ? Results.NotFound() : Results.Ok(updated);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Json(new { error = $"保存失败: {ex.Message}" }, statusCode: 500);
    }
})
.WithName("UpdateForwardRule");

forwardRulesApi.MapPatch("/{id}", async (string id, ForwardRuleToggleRequest request, ForwardRuleStore store) =>
{
    if (request is null)
        return Results.BadRequest(new { error = "请求体不能为空" });

    try
    {
        var updated = await store.SetEnabledAsync(id, request.Enabled);
        return updated ? Results.NoContent() : Results.NotFound();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Json(new { error = $"保存失败: {ex.Message}" }, statusCode: 500);
    }
})
.WithName("ToggleForwardRule");

forwardRulesApi.MapDelete("/{id}", async (string id, ForwardRuleStore store) =>
{
    try
    {
        var removed = await store.RemoveAsync(id);
        return removed ? Results.NoContent() : Results.NotFound();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Json(new { error = $"保存失败: {ex.Message}" }, statusCode: 500);
    }
})
.WithName("DeleteForwardRule");

// ==== 缓存管理 ====
var cacheApi = app.MapGroup("/api/cache").WithTags("Cache Management");

cacheApi.MapGet("/stats", (DnsCache cache) => Results.Ok(cache.GetStats()))
    .WithName("GetCacheStats");

cacheApi.MapDelete("/", (DnsCache cache) =>
{
    cache.Clear();
    return Results.NoContent();
})
.WithName("ClearCache");

// ==== QPS 统计 ====
var qpsApi = app.MapGroup("/api/qps").WithTags("QPS Statistics");

qpsApi.MapGet("/", (DnsQueryStatistics statistics) => Results.Ok(statistics.GetStats()))
    .WithName("GetQpsStatistics");

qpsApi.MapGet("/latency", (DnsLatencyStatistics latencyStats) => Results.Ok(latencyStats.GetStats()))
    .WithName("GetLatencyStatistics");

app.Logger.LogInformation("DNS Core Server is starting...");
app.Logger.LogInformation("DNS listening: {Address}:{Port} (UDP/TCP)", dnsOptions.ListenAddress, dnsOptions.Port);
app.Logger.LogInformation("Management API authentication: {State}", apiSecurity.RequireApiKey ? "enabled" : "disabled");

if (!apiSecurity.RequireApiKey)
    app.Logger.LogWarning("Management API authentication is disabled; anyone who can reach this port can modify DNS records");

if (apiSecurity.EnableIpRestriction)
    app.Logger.LogInformation("Management API source restriction: {Networks}", string.Join(", ", apiSecurity.AllowedNetworks));
else
    app.Logger.LogWarning("Management API source restriction is disabled");

// 两道防线同时关闭时，管理接口对所有能访问该端口的人完全开放，
// 单独看任一条告警都不足以体现严重性，这里显式合并提示
if (!apiSecurity.RequireApiKey && !apiSecurity.EnableIpRestriction)
{
    app.Logger.LogWarning(
        "[Security risk] API key and source restrictions are both disabled. " +
        "All /api/* endpoints are unprotected and anyone can modify DNS records " +
        "and upstream configuration. Set DNSCORE_API_KEY and enable " +
        "ApiSecurity:RequireApiKey in production.");
}

if (!dnsOptions.Security.EnableClientRestriction)
{
    app.Logger.LogWarning(
        "DNS client network restriction is disabled. This server will answer " +
        "queries from any source and may become an open resolver if exposed publicly.");
}

await app.RunAsync();

// ==== 校验 ====

/// <summary>
/// 入口即校验记录合法性：域名长度/label、TTL、以及该类型的值能否真正编码成 RDATA。
/// 原实现只查非空，非法值会一路带到应答编码阶段才抛异常，毁掉整个查询响应。
/// </summary>
static bool TryValidateRecord(DnsRecord? record, out string error)
{
    error = string.Empty;

    if (record is null)
    {
        error = "请求体不能为空";
        return false;
    }

    if (string.IsNullOrWhiteSpace(record.Domain))
    {
        error = "Domain 不能为空";
        return false;
    }

    if (string.IsNullOrWhiteSpace(record.Value))
    {
        error = "Value 不能为空";
        return false;
    }

    // TTL 上限取 RFC 2181 建议的 2^31-1 秒
    if (record.TTL <= 0 || record.TTL > int.MaxValue / 2)
    {
        error = "TTL 必须大于 0 且不超过 1073741823";
        return false;
    }

    if (record.Weight is < 1 or > 1000)
    {
        error = "Weight 必须在 1 到 1000 之间";
        return false;
    }

    // 泛域名的 "*" 不参与域名语法校验
    var nameToCheck = record.Domain.StartsWith("*.", StringComparison.Ordinal)
        ? record.Domain[2..]
        : record.Domain;

    try
    {
        // 写入路径启用严格字符集：拒绝引号/尖括号等，
        // 避免非法域名存入后回显到管理界面成为注入载荷
        DnsWriter.ValidateDomainName(nameToCheck, strictCharset: true);
    }
    catch (ArgumentException ex)
    {
        error = ex.Message;
        return false;
    }

    if (record.Type == DnsRecordType.ANY)
    {
        error = "ANY 不能作为记录类型写入";
        return false;
    }

    if (!DnsRdataWriter.TryValidate(record.Type, record.Value, out var rdataError))
    {
        error = rdataError ?? $"记录类型 {record.Type} 的值非法";
        return false;
    }

    return true;
}

static string ResolveHostsSourceLabel(string sourceId, Dictionary<string, string> sourceNames)
{
    if (sourceId == HostsImportService.HostsFileImportSourceId)
        return "hosts 文件导入";

    if (sourceId == HostsImportService.HostsUrlImportSourceId)
        return "hosts URL 导入";

    return sourceNames.TryGetValue(sourceId, out var name) ? name : sourceId;
}

internal sealed record HostsSourceRequest
{
    public required string Name { get; init; }
    public required string Url { get; init; }
    public int SyncIntervalMinutes { get; init; } = 60;
    public int Ttl { get; init; } = 3600;
    public bool Paused { get; init; }
    public string? Remark { get; init; }
}

internal sealed record HostsSourcePauseRequest
{
    public bool Paused { get; init; }
}

internal sealed record HostsImportRequest
{
    public string? Text { get; init; }
    public string? Url { get; init; }
    public int Ttl { get; init; } = 3600;
}

internal sealed record ForwardRuleRequest
{
    public string Domain { get; init; } = string.Empty;
    public List<string>? UpstreamDnsServers { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Remark { get; init; }
}

internal sealed record ForwardRuleToggleRequest
{
    public bool Enabled { get; init; }
}
