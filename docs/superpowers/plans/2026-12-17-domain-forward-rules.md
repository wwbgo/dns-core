# 域名转发规则实现计划

> **面向 AI 代理的工作者：** 必需子技能：使用 subagent-driven-development（推荐）或 executing-plans 逐任务实现此计划。步骤使用复选框（`- [ ]`）语法来跟踪进度。

**目标：** 为 DNS Core Server 增加独立的域名转发规则（条件转发 / 泛域名放行），使泛域名下的特定子域名（或更具体子泛域名）跳过本地泛解析与本地 NODATA，通过全局上游或规则指定的公共 DNS 解析全部记录类型。

**架构：** 新增独立的 `ForwardRuleStore`（内存不可变快照匹配 + `data/forward-rules.json` 原子持久化 + `appsettings.json` 初始配置）与公共 `IpAddressValidator`；在 `DnsServer` 中按“最具体匹配优先”对比转发规则与 `CustomRecordStore`，命中规则时通过扩展后的 `UpstreamDnsResolver.QueryAsync(..., overrideServers)` 转发；暴露 `/api/forward-rules` Minimal API 并在 Web 界面「上游 DNS」页下方提供独立管理面板。

**技术栈：** C# 13 / .NET 10、ASP.NET Core Minimal API、xUnit、FluentAssertions、Moq、原生 HTML/CSS/JavaScript。

**规格：** `docs/superpowers/specs/2026-12-17-domain-forward-rules-design.md`

## 全局约束

- 转发规则不修改 `DnsRecord` 模型、`DnsRecordType` 枚举及 JSON / SQLite / LiteDB 三套记录仓储 schema。
- 上游 IP 校验严格拒绝空值、域名、`inet_aton` 简写（如 `223.5.5`）、重复项、回环/通配地址（`127.0.0.0/8`、`::1`、`0.0.0.0`、`::`），单条规则最多 16 个上游 IP。
- 域名归一化为去除首尾空白与尾部 `.` 并转小写；泛域名仅允许单个前导 `*.` 且剩余部分通过 `DnsWriter.ValidateDomainName(..., strictCharset: true)`。
- 命中转发规则后覆盖该域名的**全部记录类型**，转发应答 `isAuthoritative: false`；失败或全局关闭且规则未填上游时返回 `SERVFAIL`，绝不回落到本地泛域名。
- 任意转发规则变更成功后自动清空 `DnsCache`；`DnsServer` 主构造函数以可选参数 `ForwardRuleStore? forwardRuleStore = null` 保持既有测试兼容。
- 管理接口位于 `/api/forward-rules`，自动受 `ApiSecurityMiddleware` 保护。

## 审查重点（Review Focus）

1. **非 A 记录（AAAA / TXT / CNAME）被本地泛域名 `ContainsDomain` 误拦返回 NODATA**：转发判定必须在 `CustomRecordStore.Query` 与 `ContainsDomain` 之前执行，确保客户端并发查 A+AAAA 时非 A 记录同样转发上游。（钉入任务 3 `WildcardWithExactForwardRule_ShouldForwardNonARecordTypesWithoutLocalNodata`）
2. **上游失败或全局转发关闭时错误回落本地泛域名（内网 IP 泄漏）**：规则显式填了上游时应无视全局关闭开关正常转发；规则留空且全局关闭，或规则上游全部超时/失败时，必须返回 `SERVFAIL` 而非内网泛解析。（钉入任务 3 `ForwardRule_WhenUpstreamFails_ShouldReturnServFailWithoutFallingBackToWildcard` 与 `ForwardRule_WhenGlobalUpstreamDisabled_ShouldDistinguishExplicitAndGlobalRules`）
3. **持久化落盘失败导致内存与磁盘状态分裂**：写入 `forward-rules.json` 失败时必须回滚内存规则列表与快照，不得让内存中出现未落盘规则。（钉入任务 1 `Mutations_WhenPersistenceFails_ShouldRollbackMemoryAndThrow`）
4. **`forward-rules.json` 被删空为 `[]` 后重启被 `appsettings.json` 重新灌入**：只要持久化文件存在（哪怕为空数组），启动即以持久化文件为准，不再回灌配置初始值。（钉入任务 1 `LoadAsync_WhenPersistedFileIsEmptyArray_ShouldNotReseedFromOptions`）
5. **大小写/尾点重复、畸形通配符与 `inet_aton` 简写 IP**：`Sub.Example.COM.` 与 `sub.example.com` 必须判重；`*`、`*.`、`*.*.example.com`、`*example.com`、`223.5.5`、`127.0.0.1` 必须被拒绝。（钉入任务 1 `AddAsync_ShouldNormalizeDomainAndRejectDuplicatesAndInvalidInputs`）

## 文件结构

| 操作 | 文件 | 职责 |
| --- | --- | --- |
| 创建 | `src/DnsCore/Models/DomainForwardRule.cs` | 转发规则实体（`Id`、`Domain`、`UpstreamDnsServers`、`Enabled`、`Remark`）及匹配结果记录 `ForwardRuleMatch` |
| 创建 | `src/DnsCore/Services/IpAddressValidator.cs` | 严格 IP 校验与上游列表校验（供 `UpstreamSettingsStore`、`ForwardRuleStore`、`DnsServer` 共享） |
| 创建 | `src/DnsCore/Services/ForwardRuleStore.cs` | 规则 CRUD、校验、无锁不可变快照匹配、原子 JSON 持久化、启动加载与缓存清理 |
| 修改 | `src/DnsCore/Configuration/DnsServerOptions.cs` | 新增 `ForwardRules` 初始配置列表 |
| 修改 | `src/DnsCore/Services/UpstreamSettingsStore.cs` | 复用 `IpAddressValidator` 消除重复 IP 校验逻辑 |
| 修改 | `src/DnsCore/Services/CustomRecordStore.cs` | 新增 `GetMostSpecificMatchLevel(string domain)` 供优先级比较 |
| 修改 | `src/DnsCore/Services/UpstreamDnsResolver.cs` | `QueryAsync` 支持可选 `overrideServers`、按需清理连接池、`internal int UpstreamPort` 测试端口 |
| 修改 | `src/DnsCore/Services/DnsServer.cs` | 注入可选 `ForwardRuleStore?`，按最具体匹配优先路由转发规则 |
| 修改 | `src/DnsCore/Program.cs` | 注册/启动加载 `ForwardRuleStore`，映射 `/api/forward-rules` CRUD 端点 |
| 修改 | `src/DnsCore/appsettings.example.json` | 补充 `DnsServer:ForwardRules` 配置示例 |
| 修改 | `src/DnsCore/wwwroot/index.html` | 在「上游 DNS」视图下方新增「域名转发规则」独立面板 |
| 修改 | `src/DnsCore/wwwroot/app.js` | 转发规则加载、渲染、表单校验、增删改启停与缓存统计联动 |
| 修改 | `src/DnsCore/wwwroot/styles.css` | 规则状态标签、上游标签组与窄屏卡片适配样式 |
| 修改 | `README.md`、`CLAUDE.md` | 补充域名转发规则配置、API 与使用说明 |
| 创建 | `tests/DnsCore.Tests/Services/ForwardRuleStoreTests.cs` | `ForwardRuleStore` 校验、匹配、持久化、回滚与启动加载单测 |
| 创建 | `tests/DnsCore.Tests/Services/ForwardRuleResolverTests.cs` | `CustomRecordStore` 具体度与 `UpstreamDnsResolver` 覆盖上游单测 |
| 创建 | `tests/DnsCore.Tests/Services/DnsServerForwardRuleTests.cs` | `DnsServer` 端到端转发优先级、NODATA 绕过、失败不回落回归测试 |

---

### 任务 1：数据模型、`IpAddressValidator` 与 `ForwardRuleStore`

**文件：**
- 创建：`src/DnsCore/Models/DomainForwardRule.cs`
- 创建：`src/DnsCore/Services/IpAddressValidator.cs`
- 创建：`src/DnsCore/Services/ForwardRuleStore.cs`
- 修改：`src/DnsCore/Configuration/DnsServerOptions.cs`
- 修改：`src/DnsCore/Services/UpstreamSettingsStore.cs`
- 测试：`tests/DnsCore.Tests/Services/ForwardRuleStoreTests.cs`

**对外接口：**
- `DomainForwardRule`: `string Id`, `string Domain`, `List<string> UpstreamDnsServers`, `bool Enabled = true`, `string? Remark`
- `ForwardRuleMatch(DomainForwardRule Rule, int Specificity, IPAddress[] ParsedServers)`
- `IpAddressValidator.TryParseStrict(string value, out IPAddress address)`、`ValidateUpstreamServers(IReadOnlyList<string>? servers, out IPAddress[] parsed)`
- `ForwardRuleStore`:
  - `Task LoadAsync()`
  - `IReadOnlyList<DomainForwardRule> GetAll()`
  - `DomainForwardRule? Get(string id)`
  - `ForwardRuleMatch? Match(string domain)`
  - `Task<DomainForwardRule> AddAsync(string domain, IReadOnlyList<string>? upstreamDnsServers, bool enabled = true, string? remark = null)`
  - `Task<DomainForwardRule?> UpdateAsync(string id, string domain, IReadOnlyList<string>? upstreamDnsServers, bool enabled, string? remark)`
  - `Task<bool> SetEnabledAsync(string id, bool enabled)`
  - `Task<bool> RemoveAsync(string id)`

- [ ] **步骤 1：编写 `ForwardRuleStoreTests.cs` 失败测试**

在 `tests/DnsCore.Tests/Services/ForwardRuleStoreTests.cs` 中编写以下测试：
```csharp
// 1. AddAsync_ShouldNormalizeDomainAndRejectDuplicatesAndInvalidInputs
//    - 添加 "Sub.Example.COM." 归一化为 "sub.example.com"；重复添加 "sub.example.com" 抛 InvalidOperationException
//    - 拒绝空域名、"*"、"*."、"*.*.example.com"、"*example.com"、"a.*.example.com"
//    - 拒绝简写 IP "223.5.5"、域名 "dns.alidns.com"、回环 "127.0.0.1"/"::1"/"0.0.0.0"/"::"、重复 IP、超过 16 个 IP
// 2. Match_ShouldPreferMostSpecificEnabledRuleAndIgnoreDisabled
//    - "*.example.com" (Specificity=2)、"*.cloud.example.com" (Specificity=3)、"sub.cloud.example.com" (Specificity=int.MaxValue)
//    - "example.com" 不匹配 "*.example.com"（返回 null）
//    - 停用 "sub.cloud.example.com" 后回落匹配 "*.cloud.example.com"
// 3. Mutations_ShouldClearDnsCacheAndPersistAtomically
//    - Add/Update/SetEnabled/Remove 后均清空 DnsCache 且重新实例化 LoadAsync 后数据一致
// 4. LoadAsync_WhenPersistedFileIsEmptyArray_ShouldNotReseedFromOptions
//    - 持久化文件写入 "[]"、DnsServerOptions.ForwardRules 非空时，LoadAsync 结果为空列表
// 5. LoadAsync_WhenPersistedFileMissing_ShouldSeedFromOptionsAndGenerateIds
//    - 无持久化文件时从 options.ForwardRules 加载，缺少 Id 自动补全，非法项跳过不崩
// 6. LoadAsync_WhenPersistedFileCorrupted_ShouldFallbackToOptionsWithoutThrowing
//    - 持久化文件为非法 JSON 时不抛异常，回落到 options.ForwardRules
// 7. Mutations_WhenPersistenceFails_ShouldRollbackMemoryAndThrow
//    - 将目标文件路径占为目录触发 IO 失败，验证 Add/Update/Remove 抛异常且内存规则与 Match 快照均回滚不变
```

- [ ] **步骤 2：运行测试确认编译失败**

运行：`dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj --filter "FullyQualifiedName~ForwardRuleStoreTests"`
预期：FAIL，提示 `DomainForwardRule` / `ForwardRuleStore` 尚未定义。

- [ ] **步骤 3：实现 `DomainForwardRule.cs`、`IpAddressValidator.cs`、`ForwardRuleStore.cs` 并更新 `DnsServerOptions.cs` 与 `UpstreamSettingsStore.cs`**

- `src/DnsCore/Models/DomainForwardRule.cs`：定义 `DomainForwardRule`（`Id` 默认 `""`，`Enabled` 默认 `true`，`UpstreamDnsServers` 默认 `[]`）与 `ForwardRuleMatch`。
- `src/DnsCore/Services/IpAddressValidator.cs`：提供 `TryParseStrict`（IPv4 必须 4 段 `0-255`、无简写；IPv6 用 `IPAddress.TryParse`）与 `ValidateUpstreamServers`（允许空列表；非空最多 16 项、去重检测、拒绝回环与 `0.0.0.0`/`::`）。
- `src/DnsCore/Services/UpstreamSettingsStore.cs`：将内部 `TryParseStrict` 与上游列表校验委托给 `IpAddressValidator`（保持原有错误提示语义与全部 `UpstreamSettingsTests` 通过）。
- `src/DnsCore/Configuration/DnsServerOptions.cs`：新增 `public List<DomainForwardRule> ForwardRules { get; set; } = [];`。
- `src/DnsCore/Services/ForwardRuleStore.cs`：
  - 读路径使用 `volatile Snapshot`（包含 `Dictionary<string, ForwardRuleMatch>`，键为归一化域名），`Match(string domain)` 先精确查，再逐级找 `*.suffix`，计算具体度（精确 `int.MaxValue`，泛域名为 `suffix` 的标签数），全程无锁。
  - 写路径使用 `SemaphoreSlim`，先校验并构造新列表与新快照，用同目录临时文件 + `File.Move(..., overwrite: true)` 写入 `forward-rules.json`；落盘成功后再提交内存列表、替换快照并调用 `dnsCache.Clear()`（落盘失败则内存保持原样并向上抛异常）。
  - 持久化路径同 `UpstreamSettingsStore`：`Path.Combine(string.IsNullOrEmpty(dir) ? "data" : dir, "forward-rules.json")`。
  - 提供 `internal bool AllowLoopbackUpstreams { get; set; }`（默认 `false`），仅用于本地集成测试将转发规则指向本机随机端口模拟上游。

- [ ] **步骤 4：运行测试验证通过**

运行：`dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj --filter "FullyQualifiedName~ForwardRuleStoreTests|FullyQualifiedName~UpstreamSettingsTests"`
预期：PASS，全部用例绿灯。

- [ ] **步骤 5：Commit**

```bash
git add src/DnsCore/Models/DomainForwardRule.cs src/DnsCore/Services/IpAddressValidator.cs src/DnsCore/Services/ForwardRuleStore.cs src/DnsCore/Configuration/DnsServerOptions.cs src/DnsCore/Services/UpstreamSettingsStore.cs tests/DnsCore.Tests/Services/ForwardRuleStoreTests.cs
git commit -m "feat: add DomainForwardRule model, IpAddressValidator, and ForwardRuleStore"
```

---

### 任务 2：`CustomRecordStore` 具体度查询与 `UpstreamDnsResolver` 按次覆盖上游

**文件：**
- 修改：`src/DnsCore/Services/CustomRecordStore.cs`
- 修改：`src/DnsCore/Services/UpstreamDnsResolver.cs`
- 测试：`tests/DnsCore.Tests/Services/ForwardRuleResolverTests.cs`

**对外接口：**
- `CustomRecordStore.GetMostSpecificMatchLevel(string domain)` → `int`（精确命中 `_domainIndex` 返回 `int.MaxValue`；泛域名命中返回最具体 `*.suffix` 中 `suffix` 的标签数；未命中返回 `0`）
- `UpstreamDnsResolver.QueryAsync(string domain, DnsRecordType type, ushort classValue = 1, CancellationToken cancellationToken = default, IReadOnlyList<IPAddress>? overrideServers = null)`
- `UpstreamDnsResolver.UpstreamPort`（`internal int`，默认 `53`，供测试指向本地 UDP 模拟上游）

- [ ] **步骤 1：编写 `ForwardRuleResolverTests.cs` 失败测试**

在 `tests/DnsCore.Tests/Services/ForwardRuleResolverTests.cs` 中编写以下测试：
```csharp
// 1. GetMostSpecificMatchLevel_ShouldDistinguishExactMultiWildcardAndBaseDomain
//    - 仅存 "*.example.com" 时："app.example.com" -> 2，"a.b.example.com" -> 2，"example.com" -> 0
//    - 再存 "*.dev.example.com" 时："api.dev.example.com" -> 3
//    - 再存 "exact.dev.example.com" 时："EXACT.dev.example.com." -> int.MaxValue
// 2. QueryAsync_WithOverrideServers_ShouldQueryOverrideInsteadOfGlobalUpstream
//    - 本地启动两个不同回环端口/或模拟 UDP 响应（通过 UpstreamPort + overrideServers 指向 127.0.0.1，全局指向不可达/不同响应）
//    - 验证 overrideServers 返回预期外部 IP 记录并写入缓存；不传 overrideServers 时走全局上游
// 3. QueryAsync_WithEmptyOverrideServers_ShouldUseGlobalUpstream
//    - overrideServers 为空集合 [] 时等同于不覆盖，走全局上游
```

- [ ] **步骤 2：运行测试确认失败**

运行：`dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj --filter "FullyQualifiedName~ForwardRuleResolverTests"`
预期：FAIL，提示 `GetMostSpecificMatchLevel` / `overrideServers` 参数尚不存在。

- [ ] **步骤 3：实现 `CustomRecordStore.GetMostSpecificMatchLevel` 与 `UpstreamDnsResolver` 扩展**

- `src/DnsCore/Services/CustomRecordStore.cs`：新增 `public int GetMostSpecificMatchLevel(string domain)`，复盘 `_domainIndex` 精确查询与逐级 `*.suffix` 查找，计算 `suffix` 的标签数（`dot` 计数 + 1）。
- `src/DnsCore/Services/UpstreamDnsResolver.cs`：
  - 将 `private const int DnsPort = 53;` 保留为默认值，新增 `internal int UpstreamPort { get; set; } = DnsPort;`，并在 `UpstreamSocketPool` 与 `QueryServerOverTcpAsync` 中使用该端口（默认仍为 53，不影响生产）。
  - 为 `QueryAsync` 增加末尾可选参数 `IReadOnlyList<IPAddress>? overrideServers = null`；当 `overrideServers is { Count: > 0 }` 时使用 `[.. overrideServers]` 替代 `_upstreamServers` 进入 `RaceAsync` / `SequentialAsync`，其余缓存、并发限流、TXID 与 TCP 回退逻辑完全复用。
  - 新增 `internal void PruneSocketPools(IReadOnlySet<IPAddress> activeExtraServers)`，用于清理不再被全局上游或转发规则引用的空闲 socket 池（已在飞租约不受影响）。

- [ ] **步骤 4：运行测试验证通过**

运行：`dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj --filter "FullyQualifiedName~ForwardRuleResolverTests|FullyQualifiedName~CustomRecordStore"`
预期：PASS，全部用例绿灯。

- [ ] **步骤 5：Commit**

```bash
git add src/DnsCore/Services/CustomRecordStore.cs src/DnsCore/Services/UpstreamDnsResolver.cs tests/DnsCore.Tests/Services/ForwardRuleResolverTests.cs
git commit -m "feat: support specificity lookup in CustomRecordStore and per-query upstream override"
```

---

### 任务 3：`DnsServer` 转发规则优先级集成与端到端回归测试

**文件：**
- 修改：`src/DnsCore/Services/DnsServer.cs`
- 测试：`tests/DnsCore.Tests/Services/DnsServerForwardRuleTests.cs`

**对外接口：**
- `DnsServer` 主构造函数末尾新增可选参数 `ForwardRuleStore? forwardRuleStore = null`。
- `ProcessDnsQueryAsync` 在步骤 0（自身 PTR）之后执行转发规则具体度对比与转发路由。

- [ ] **步骤 1：编写 `DnsServerForwardRuleTests.cs` 失败测试**

在 `tests/DnsCore.Tests/Services/DnsServerForwardRuleTests.cs` 中搭建本地模拟 UDP 上游服务器（监听随机端口并按查询名/类型返回预置公网 A / AAAA / TXT / CNAME 记录）与本地 `DnsServer`（监听随机端口），覆盖以下端到端用例：
```csharp
// 1. WildcardWithExactForwardRule_ShouldForwardExactSubdomainAndKeepWildcardForOthers
//    - 自定义记录 "*.example.com A 192.168.1.100"；转发规则 "sub.example.com" -> [mockUpstream]
//    - 查 "sub.example.com A" 返回公网 IP（如 203.0.113.10），AA=false
//    - 查 "other.example.com A" 返回 192.168.1.100，AA=true
// 2. WildcardWithExactForwardRule_ShouldForwardNonARecordTypesWithoutLocalNodata
//    - 同上配置下，查 "sub.example.com AAAA" 与 "sub.example.com TXT" 均返回 mockUpstream 结果，不返回本地空 NODATA
// 3. ForwardRule_WhenGlobalUpstreamDisabled_ShouldDistinguishExplicitAndGlobalRules
//    - options.EnableUpstreamDnsQuery = false
//    - 显式指定上游的规则 "pub.example.com" 仍成功转发返回公网 IP
//    - 上游留空的规则 "global.example.com" 返回 SERVFAIL，绝不回落返回 192.168.1.100
// 4. ForwardRule_WhenUpstreamFails_ShouldReturnServFailWithoutFallingBackToWildcard
//    - 规则指向无响应的模拟上游（超时短设为 200ms），查 "sub.example.com A" 返回 SERVFAIL，不返回 192.168.1.100
// 5. NestedWildcardsAndExactLocalOverride_ShouldFollowMostSpecificWins
//    - 本地 "*.example.com A 192.168.1.100"（具体度 2）
//    - 转发 "*.cloud.example.com" -> [mockUpstream]（具体度 3）
//    - 本地 "internal.cloud.example.com A 10.0.0.5"（具体度 ∞）
//    - "api.cloud.example.com" 走转发；"internal.cloud.example.com" 走本地 10.0.0.5；"app.example.com" 走本地 192.168.1.100
// 6. DisablingOrRemovingForwardRule_ShouldClearCacheAndRestoreWildcardImmediately
//    - 先查 "sub.example.com A" 命中转发并缓存公网 IP；随后 SetEnabledAsync(id, false) 再查，立即返回 192.168.1.100
```

- [ ] **步骤 2：运行测试确认失败**

运行：`dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj --filter "FullyQualifiedName~DnsServerForwardRuleTests"`
预期：FAIL，提示 `DnsServer` 构造函数无第 7 参数或 `sub.example.com` 仍被本地 `*.example.com` 拦截。

- [ ] **步骤 3：修改 `src/DnsCore/Services/DnsServer.cs` 集成转发规则路由**

在 `DnsServer` 主构造函数末尾增加 `ForwardRuleStore? forwardRuleStore = null`。在 `ProcessDnsQueryAsync` 步骤 0 之后、`customRecordStore.Query` 之前增加判定：
1. 调用 `var forwardMatch = forwardRuleStore?.Match(question.Name);`。
2. 若 `forwardMatch is not null`，计算 `var localSpecificity = customRecordStore.GetMostSpecificMatchLevel(question.Name);`。
3. 当 `forwardMatch.Specificity >= localSpecificity` 时：
   - 若 `forwardMatch.ParsedServers.Length == 0` 且 `!options.EnableUpstreamDnsQuery`，直接返回 `BuildErrorResponse(query, DnsResponseCode.ServFail, maxResponseSize)`。
   - 调用 `upstreamResolver.QueryAsync(question.Name, question.Type, question.Class, cancellationToken, forwardMatch.ParsedServers.Length > 0 ? forwardMatch.ParsedServers : null)`。
   - 结果为 `null` 返回 `SERVFAIL`；否则返回 `BuildResponse(query, upstream.Answers, upstream.ResponseCode, isAuthoritative: false, maxResponseSize)`。
4. 其余情况继续执行原有本地记录 → `ContainsDomain` → 私网 PTR → 全局上游流程。

- [ ] **步骤 4：运行测试验证通过**

运行：`dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj --filter "FullyQualifiedName~DnsServerForwardRuleTests|FullyQualifiedName~DnsServerTcpTests|FullyQualifiedName~DnsServerRoundRobinTests"`
预期：PASS，新增与既有 `DnsServer` 测试全部绿灯。

- [ ] **步骤 5：Commit**

```bash
git add src/DnsCore/Services/DnsServer.cs tests/DnsCore.Tests/Services/DnsServerForwardRuleTests.cs
git commit -m "feat: route matched domain forward rules ahead of local wildcards in DnsServer"
```

---

### 任务 4：DI 注册、启动加载与 `/api/forward-rules` REST API

**文件：**
- 修改：`src/DnsCore/Program.cs`
- 修改：`src/DnsCore/appsettings.example.json`
- 测试：`tests/DnsCore.Tests/Services/ForwardRuleStoreTests.cs`

**对外接口：**
- `GET /api/forward-rules` → `200 OK` 规则数组
- `POST /api/forward-rules` → `201 Created` / `400 Bad Request { error }`
- `PUT /api/forward-rules/{id}` → `200 OK` / `400 Bad Request { error }` / `404 Not Found`
- `PATCH /api/forward-rules/{id}` → `204 No Content` / `404 Not Found`
- `DELETE /api/forward-rules/{id}` → `204 No Content` / `404 Not Found`

- [ ] **步骤 1：编写 API / 端点契约测试或请求校验测试**

确认 `tests/DnsCore.Tests/DnsCore.Tests.csproj` 是否引用 `Microsoft.AspNetCore.Mvc.Testing`；若未引用，直接把端点逻辑保持极薄（全部业务校验与异常处理集中在 `ForwardRuleStore`，`Program.cs` 只做路由映射与 `ArgumentException`/`InvalidOperationException` → `400`、`null`/`false` → `404`），并在 `tests/DnsCore.Tests/Services/ForwardRuleStoreTests.cs` 补充 `UpdateAsync` 返回 `null`、`SetEnabledAsync`/`RemoveAsync` 不存在 ID 返回 `false` 与更新域名冲突抛 `InvalidOperationException` 的测试（避免引入新 NuGet 依赖）。

- [ ] **步骤 2：运行补充测试确认覆盖或先红后绿**

运行：`dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj --filter "FullyQualifiedName~ForwardRuleStoreTests"`
预期：确认测试断言准确覆盖 `UpdateAsync` / `SetEnabledAsync` / `RemoveAsync` 边界。

- [ ] **步骤 3：修改 `src/DnsCore/Program.cs` 与 `src/DnsCore/appsettings.example.json`**

- `Program.cs`：
  - 注册 `builder.Services.AddSingleton<ForwardRuleStore>();`（位于 `UpstreamSettingsStore` 附近、`DnsServer` 之前）。
  - 在 `await upstreamSettingsStore.LoadAsync();` 之后调用 `var forwardRuleStore = app.Services.GetRequiredService<ForwardRuleStore>(); await forwardRuleStore.LoadAsync();`。
  - 新增 `var forwardRulesApi = app.MapGroup("/api/forward-rules").WithTags("Forward Rules");`，映射 `GET /`、`POST /`、`PUT /{id}`、`PATCH /{id}`、`DELETE /{id}`。
  - 新增请求 DTO `ForwardRuleRequest`（`Domain`、`UpstreamDnsServers`、`Enabled = true`、`Remark`）和 `ForwardRuleToggleRequest`（`Enabled`）。
- `appsettings.example.json`：在 `DnsServer` 下增加 `ForwardRules` 空数组或示例注释说明。

- [ ] **步骤 4：构建与测试验证**

运行：`dotnet build DnsCore.sln --no-restore && dotnet test tests/DnsCore.Tests/DnsCore.Tests.csproj`
预期：0 错误 0 警告，全部测试 PASS。

- [ ] **步骤 5：Commit**

```bash
git add src/DnsCore/Program.cs src/DnsCore/appsettings.example.json tests/DnsCore.Tests/Services/ForwardRuleStoreTests.cs
git commit -m "feat: register ForwardRuleStore and expose /api/forward-rules endpoints"
```

---

### 任务 5：Web 管理界面「域名转发规则」面板

**文件：**
- 修改：`src/DnsCore/wwwroot/index.html`
- 修改：`src/DnsCore/wwwroot/app.js`
- 修改：`src/DnsCore/wwwroot/styles.css`

- [ ] **步骤 1：在 `src/DnsCore/wwwroot/index.html` 的 `#view-upstream` 下方添加「域名转发规则」独立面板**

结构要点：
- 标题「域名转发规则」+ 规则总数徽标 `#forwardRuleCount`。
- 提示条（`.callout`）：说明命中规则的域名会跳过本地泛域名，由指定上游或全局上游解析（覆盖全部记录类型），修改立即生效且自动清空缓存。
- 表单 `#forwardRuleForm`：
  - 域名输入 `#forwardDomain`（placeholder：`sub.example.com 或 *.cloud.example.com`）
  - 指定上游 IP chip 输入区 `#forwardServerChips` + `#forwardServerInput` + `#addForwardServerBtn` + 常用公共 DNS 快捷添加按钮（`223.5.5.5`、`119.29.29.29`、`1.1.1.1`、`8.8.8.8`），提示“留空则复用全局上游 DNS”
  - 备注输入 `#forwardRemark`（可选）
  - 提交按钮 `#forwardSubmitBtn`（添加规则 / 保存修改）与取消编辑按钮 `#cancelForwardEditBtn`
- 规则列表表格 `#forwardRulesTable`（列：域名、目标上游、状态、备注、操作；带 `data-label` 支持窄屏卡片化）。

- [ ] **步骤 2：在 `src/DnsCore/wwwroot/app.js` 中实现转发规则管理逻辑**

- 状态：`forwardRules = []`、`editingForwardRuleId = null`、`forwardRuleServers = []`。
- 启动初始化与点击刷新按钮时加载 `loadForwardRules(silent)`（调用 `GET /api/forward-rules`）。
- 表单校验：域名非空；指定上游复用 `isValidIp` 与 `isLoopback`、限制最多 16 个、去重。
- 写操作：`POST /api/forward-rules`、`PUT /api/forward-rules/{id}`、`PATCH /api/forward-rules/{id}`（启用/停用）、`DELETE /api/forward-rules/{id}`（删除前确认；若删除正在编辑项则退出编辑）。
- 所有写操作成功后刷新规则列表并调用 `loadCacheStats()`；不触碰上方全局上游表单的 `savedUpstream` / 脏状态。
- 列表渲染对域名、备注、IP 全部使用 `escapeHtml` 防止 XSS，泛域名 `*.` 前缀复用 `<span class="wild">*.</span>` 高亮。

- [ ] **步骤 3：在 `src/DnsCore/wwwroot/styles.css` 中补充必要样式**

- 补充「复用全局上游」标签、规则启用/停用状态徽标、规则上游 IP 小标签换行与窄屏卡片适配（确保 320px/390px 视口不溢出）。

- [ ] **步骤 4：语法与构建验证**

运行：`node --check src/DnsCore/wwwroot/app.js && dotnet build DnsCore.sln --no-restore`
预期：JS 语法检查 0 报错，.NET 构建 0 警告 0 错误。

- [ ] **步骤 5：Commit**

```bash
git add src/DnsCore/wwwroot/index.html src/DnsCore/wwwroot/app.js src/DnsCore/wwwroot/styles.css
git commit -m "feat(ui): add domain forward rules management panel under Upstream view"
```

---

### 任务 6：文档更新与全量验证

**文件：**
- 修改：`README.md`
- 修改：`CLAUDE.md`

- [ ] **步骤 1：更新 `README.md` 与 `CLAUDE.md`**

- 简要补充「域名转发规则（泛域名放行 / 条件转发）」的功能说明、`appsettings.json` 中的 `DnsServer:ForwardRules` 示例、持久化文件 `data/forward-rules.json` 以及 `/api/forward-rules` 端点列表。

- [ ] **步骤 2：运行全量构建与测试验证**

运行：
```bash
dotnet build DnsCore.sln --no-restore --verbosity minimal
dotnet test DnsCore.sln --no-restore --verbosity normal
node --check src/DnsCore/wwwroot/app.js
```
预期：全部既有测试与新增测试 100% 通过，0 错误 0 警告，JS 语法检查通过。

- [ ] **步骤 3：检查变更范围并 Commit**

运行：`git status --short && git diff --stat`
预期：工作区仅包含预期文档变更，无临时文件或无关改动。
```bash
git add README.md CLAUDE.md
git commit -m "docs: document domain forward rules configuration and API"
```
