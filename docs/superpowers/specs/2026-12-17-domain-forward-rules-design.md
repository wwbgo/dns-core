# 域名转发规则（条件转发 / 泛域名放行）设计文档

日期：2026-12-17
方案：方案 A（独立的域名转发规则模块）

## 1. 意图与背景

现有部署使用泛域名自定义记录（如 `*.example.com` → 内网 IP）把整个域下的子域名统一解析到内网。随着业务演进，其中某个确定子域名（如 `sub.example.com`）的服务迁移至公有云服务器，但对外域名不可变更，且其 DNS 记录（A / AAAA / CNAME 等，可能随公有云或 CDN 动态变化）统一在公共 DNS 上维护，不适合在本地写死静态 IP。

目前 `DnsServer` 与 `CustomRecordStore` 的查询流程是「精确自定义记录 → 本地泛域名匹配 → 本地存在域名直接返回 NODATA → 全局上游转发」，没有在命中本地泛域名之前把特定域名放行到上游/公共 DNS 的能力，也无法按域名单独指定公共 DNS 服务器。

本设计引入独立的**域名转发规则（Domain Forward Rules）**，允许将特定子域名（或更具体的子泛域名）从本地泛域名拦截中放行，交由全局上游或规则专属的公共 DNS 解析。

## 2. 目标、非目标与反目标

### 目标
1. 支持配置域名级转发规则（精确域名如 `sub.example.com`，以及更具体的泛域名如 `*.cloud.example.com`）。
2. 每条规则的上游服务器列表可留空（复用全局上游 DNS），也可显式指定 1–16 个公共/指定 DNS 服务器 IP（如 `223.5.5.5`、`119.29.29.29`）。
3. 命中转发规则的域名，其**全部记录类型**（A、AAAA、CNAME、TXT、MX 等）均跳过本地宽泛泛域名与本地 NODATA，直接转发至目标上游。
4. 支持 `appsettings.json` 初始配置、运行时独立 JSON 持久化、REST API 管理与 Web 管理界面配置，变更立即生效且无需重启。
5. 复用现有上游连接池、随机 TXID、TCP 回退、顺序/竞速策略、超时控制及严格 IP 校验。

### 非目标
- 不支持非标准 53 端口、DoH、DoT 等新传输协议。
- 不修改 `DnsRecord` 数据模型、`DnsRecordType` 枚举及 JSON / SQLite / LiteDB 三套记录仓储 schema。
- 不支持按单个记录类型拆分的转发规则（例如同一域名仅转发 A 而本地拦截 AAAA）。
- 不实现基于客户端来源 IP 的视图分流（Split-View / GeoDNS）。

### 反目标（出现即视为实现失败）
- 命中转发规则的域名在查询 AAAA/CNAME 等非 A 记录时，仍被本地 `CustomRecordStore.ContainsDomain` 判定为本地域名并返回空 NODATA。
- 转发目标上游超时或全部失败时，错误回退到本地域名泛解析（泄漏内网 IP）；正确行为必须是返回 `SERVFAIL`。
- 增删改或启停转发规则后，缓存仍返回旧解析结果。
- 转发应答错误置位 AA（权威应答）标志。
- 接受回环/本机地址导致查询死循环，或接受 `inet_aton` 简写 IP（如 `223.5.5`）。

## 3. 实现方案对比与选择

在确定“默认复用全局上游 + 支持规则单独指定公共 DNS”后，对比了以下方案：

| 方案 | 做法 | 取舍 |
| --- | --- | --- |
| **方案 A：独立域名转发规则模块（已选定）** | 新增 `ForwardRuleStore`、`data/forward-rules.json`、`/api/forward-rules` CRUD 接口，以及 Web 界面「上游 DNS」页下方的独立规则面板；扩展 `UpstreamDnsResolver` 支持按次覆盖上游列表。 | 改动略多于方案 B，但单条规则可独立增删改、API 清晰、不与全局上游表单的“未保存状态”耦合，且与 `UpstreamSettingsStore`、`HostsSourceStore` 的现有分层一致。 |
| 方案 B：内嵌到 `UpstreamSettings` 整体保存 | 在 `UpstreamSettings` 与 `data/upstream-settings.json` 中增加 `DomainRules` 字段，沿用 `GET/PUT /api/upstream` 全量读写。 | 接口与文件最少，但改单条规则要整份提交全局上游配置，自动化与多规则维护体验较差。 |
| 排除方案：在 `DnsRecord` 中增加伪记录类型 | 在 `DnsRecordType` 增加非标准类型复用自定义记录表与三套仓储。 | 污染 RFC 协议枚举、强行塞入无意义的 TTL/Weight 字段并牵连 SQLite/LiteDB schema 迁移，已排除。 |

最终选择**方案 A**。

## 4. 详细设计

### 4.1 数据模型与配置

新增模型 `src/DnsCore/Models/DomainForwardRule.cs`（字段与现有 `HostsSource` 风格对齐）：

- `Id` (`string`)：规则唯一 ID（`Guid.NewGuid().ToString("N")`）。
- `Domain` (`string`)：匹配域名，归一化为去除尾部 `.` 并转小写。支持精确域名（如 `sub.example.com`）或单级前导泛域名（如 `*.cloud.example.com`）。
- `UpstreamDnsServers` (`List<string>`)：该规则使用的上游 DNS 服务器 IP 列表。为空表示复用全局上游；非空时允许 1–16 个 IP。
- `Enabled` (`bool`，默认 `true`)：是否启用。停用后保留规则便于排障，但不参与查询匹配。
- `Remark` (`string?`)：可选备注。

在 `DnsServerOptions`（`src/DnsCore/Configuration/DnsServerOptions.cs`）中新增：
- `public List<DomainForwardRule> ForwardRules { get; set; } = [];`

`appsettings.json` 示例：
```json
"DnsServer": {
  "ForwardRules": [
    {
      "Domain": "sub.example.com",
      "UpstreamDnsServers": ["223.5.5.5", "119.29.29.29"],
      "Enabled": true,
      "Remark": "已迁移至公有云"
    }
  ]
}
```

### 4.2 校验规则

- **域名校验**（复用 `DnsWriter.ValidateDomainName(nameToCheck, strictCharset: true)`）：
  - 非空；去除首尾空白与尾部 `.` 后归一化小写。
  - 若以 `*.` 开头，仅允许一个前导通配符，剥离 `*.` 后的剩余部分必须至少包含一个有效域名标签且不得再含 `*`（拒绝 `*`、`*.`、`*.*.example.com`）。
  - 同一域名（忽略大小写与尾部 `.`）不可重复添加。
- **上游 IP 校验**（与 `UpstreamSettingsStore` 共用同一套严格校验逻辑）：
  - 允许为空列表（表示复用全局上游）。
  - 非空时最多 16 项；拒绝空项、拒绝域名、拒绝 `inet_aton` 简写（IPv4 必须四段十进制）、拒绝列表内重复项、拒绝回环与通配监听地址（`127.0.0.0/8`、`::1`、`0.0.0.0`、`::`）以防查询环路。

### 4.3 持久化与启动加载（我的决定）

- 持久化路径：与 `UpstreamSettingsStore` 保持同一数据目录规则——取 `Path.GetDirectoryName(options.Persistence.FilePath)`（为空则 `"data"`）下的 `forward-rules.json`。
- 写入方式：使用临时文件写入后 `File.Move(tmp, target, overwrite: true)` 原子替换（同 `HostsSourceStore`）。
- **启动加载策略**：
  - 若 `forward-rules.json` 已存在，以持久化文件为准（即使文件为空数组 `[]`，也不再回灌 `appsettings.json`，避免用户在界面删除初始规则后重启复现）；若文件损坏或反序列化失败，记 Error 日志并回落到配置项，不阻断服务启动。
  - 若 `forward-rules.json` 不存在，则加载 `DnsServer:ForwardRules` 作为初始内存规则（跳过校验失败项并记录 Warning）。
  - 加载时若规则缺少 `Id`（例如手写 `appsettings.json`），自动补齐 `Guid.NewGuid().ToString("N")`；对域名做去尾点与小写归一化。
- 加载时机：在 `Program.cs` 中与 `upstreamSettingsStore.LoadAsync()` 同阶段执行，确保在 `DnsServerHostedService` 启动接收查询前就绪。
- **向后兼容**：`DnsServer` 主构造函数以可选参数 `ForwardRuleStore? forwardRuleStore = null` 注入（与 `CustomRecordStore` 的可选仓储参数一致），避免破坏既有测试构造调用；`Program.cs` 注册为单例后运行时始终自动注入。
- **缓存与连接池清理**：任意规则新增、更新、启停、删除成功后，立即调用 `dnsCache.Clear()`（与修改全局上游一致）；同时在 `UpstreamDnsResolver` 维护按 IP 复用的 socket 池，规则移除后不再使用的上游池可被安全清理。

### 4.4 DNS 查询匹配与优先级算法

在 `DnsServer.ProcessDnsQueryAsync` 中，保留步骤 0（服务器自身 PTR 应答）不变；之后引入**最具体匹配优先**判定：

定义域名匹配具体度（Specificity）：
- 精确匹配（`rule.Domain == normalizedQueryName`）：`int.MaxValue`
- 泛域名匹配（`*.suffix` 且 `normalizedQueryName` 以 `.suffix` 结尾、且前缀至少有一个标签）：`suffix` 中的标签数量（例如 `*.dev.example.com` 为 3，`*.example.com` 为 2，`*.com` 为 1；`*.example.com` 不匹配 `example.com` 本身）
- 未命中：`0`

查询流程（针对任意查询类型 `question.Type`）：
1. 在 `ForwardRuleStore` 中查找**已启用**规则的最具体匹配，得到 `(matchedRule, forwardSpecificity)`（未命中则 `forwardSpecificity = 0`）。
2. 若 `forwardSpecificity > 0`：
   - 查询 `CustomRecordStore.GetMostSpecificMatchLevel(question.Name)`，得到本地域名（任意记录类型，含精确与泛域名）的最高匹配具体度 `localSpecificity`。
   - **当 `forwardSpecificity >= localSpecificity` 时，转发规则胜出**（即：精确转发规则压过本地宽泛泛域名，且同级时转发规则压过本地记录；更具体的本地记录如 `internal.cloud.example.com` 仍可压过宽泛转发规则 `*.cloud.example.com`）：
     - 直接跳过 `CustomRecordStore.Query` 与 `CustomRecordStore.ContainsDomain`（不返回本地泛域名，也不返回本地 NODATA）。
     - 若规则配置了 `UpstreamDnsServers`（非空）：**忽略全局 `EnableUpstreamDnsQuery` 开关**，直接通过 `UpstreamDnsResolver.QueryAsync(..., overrideServers)` 转发至规则指定的上游列表。
     - 若规则未配置 `UpstreamDnsServers`（空列表）：复用全局上游；此时若 `options.EnableUpstreamDnsQuery == false`，直接返回 `SERVFAIL`（不回退到本地泛域名）。
     - 若上游查询失败（返回 `null`），返回 `SERVFAIL`（不回退到本地泛域名）。
     - 若上游返回有效应答，按上游 `ResponseCode` 与 `Answers` 构建响应，`isAuthoritative: false`。
3. 若未命中转发规则，或 `localSpecificity > forwardSpecificity`：
   - 走原有本地查询流程（`CustomRecordStore.Query` → `ContainsDomain` 返回本地 NODATA → 私网 PTR NODATA → 全局上游转发），行为完全向后兼容。

示例验证：
- 规则配置：本地 `*.example.com A 192.168.1.100`，转发规则 `sub.example.com -> [223.5.5.5]`。
  - 查 `sub.example.com A`：`forwardSpecificity = ∞ > localSpecificity = 2` → 走 `223.5.5.5`，返回公有云 IP，AA=0。
  - 查 `sub.example.com AAAA / CNAME / TXT`：同样走 `223.5.5.5`，不返回本地 NODATA。
  - 查 `app.example.com A`：`forwardSpecificity = 0` → 命中本地 `*.example.com`，返回 `192.168.1.100`，AA=1。
  - 停用 `sub.example.com` 转发规则并清缓存后，查 `sub.example.com A` → 恢复命中本地 `*.example.com`。

### 4.5 `UpstreamDnsResolver` 扩展

- 为 `QueryAsync` 增加可选参数 `IReadOnlyList<IPAddress>? overrideServers = null`（保持现有签名向后兼容）。
- 当 `overrideServers` 非空时：
  - 使用 `overrideServers` 作为本次查询目标，沿用现有 `RaceUpstreams`（顺序/竞速）、`TimeoutMilliseconds`、`_concurrencyLimit`、随机 TXID、EDNS0 与 TCP 截断回退、以及按 IP 索引的 `_socketPools`。
  - 缓存读写继续走 `DnsCache`（因为任何规则或全局上游变更都会清空缓存，且同一域名在同一时刻只会命中最优的一条路径，不会混用不同上游的结果）。
- 提供释放指定/闲置上游连接池的能力，避免全局上游切换时误伤或遗留已删规则的连接池（已有 `_socketPools.GetOrAdd` 可在需要时重建，同时可在规则变更后回收不再被全局上游或任何启用规则引用的 IP 池）。

### 4.6 REST API 设计（我的决定）

在 `Program.cs` 中新增分组 `app.MapGroup("/api/forward-rules").WithTags("Forward Rules")`（自动受 `ApiSecurityMiddleware` 保护）：

- `GET /api/forward-rules`：返回所有转发规则列表（按添加顺序或域名排序）。
- `POST /api/forward-rules`：新增规则；校验失败或域名重复返回 `400 Bad Request` `{ error }`，成功返回 `201 Created`。
- `PUT /api/forward-rules/{id}`：修改规则（`domain`、`upstreamDnsServers`、`enabled`、`remark`）；不存在返回 `404`，校验失败返回 `400`，成功返回 `200 OK`。
- `PATCH /api/forward-rules/{id}`：启停切换（`{ enabled: bool }`）；不存在返回 `404`，成功返回 `204 No Content`。
- `DELETE /api/forward-rules/{id}`：删除规则；不存在返回 `404`，成功返回 `204 No Content`。

### 4.7 Web 管理界面（我的决定）

放置在现有 `src/DnsCore/wwwroot/index.html` 的 **「上游 DNS」** 视图（`#view-upstream`）下方，新增独立面板 **「域名转发规则」**，与上方全局上游配置面板解耦：

- 顶部提示条：简明说明“命中规则的域名会跳过本地泛域名记录，由指定上游或全局上游解析（覆盖全部记录类型）”。
- 添加 / 编辑表单：
  - 域名输入（placeholder：`sub.example.com 或 *.cloud.example.com`）
  - 指定上游 IP（复用现有 chip 输入 + 常用公共 DNS 快捷添加按钮，提示“留空则复用全局上游 DNS”）
  - 备注（可选）
  - 提交按钮（新增 / 保存修改）与取消编辑按钮
- 规则列表表格（复用现有表格样式及窄屏卡片响应式布局）：
  - 列：域名（泛域名 `*.` 前缀高亮）、目标上游（留空展示“复用全局上游”徽标，否则展示 IP 标签）、状态（启用 / 已停用）、备注、操作（启用/停用、编辑、删除）。
- 所有增删改启停即时调用 `/api/forward-rules` 生效并刷新列表，不影响上方全局上游表单的未保存草稿。

### 4.8 留给建造者决定的部分

- `ForwardRuleStore` 内部的内存索引与并发同步方式（推荐采用读路径无锁不可变快照 + 写路径 `SemaphoreSlim`，保证 DNS 热路径零锁竞争）。
- 严格 IP 校验的公共辅助方法放置位置（例如抽到 `Services/IpAddressValidator.cs` 供 `UpstreamSettingsStore`、`ForwardRuleStore` 与 `DnsServer` 共用）。
- 前端 CSS 类名、空状态与 Toast 文案细节。
- 单元测试文件的拆分组织与具体测试夹具实现。

## 5. 验证计划概要

- `ForwardRuleStore` 单元测试：域名与 IP 严格校验（含 `inet_aton` 简写与回环防护）、精确/泛域名匹配具体度、重复域名拒绝、原子持久化与重载、损坏文件容错、配置种子与持久化优先级。
- `CustomRecordStore` 单元测试：`GetMostSpecificMatchLevel` 精确/多级泛域名/大小写/不匹配基础域名的边界行为。
- `DnsServer` + `UpstreamDnsResolver` 集成回归测试（使用本地模拟 UDP 上游）：
  - 泛域名指内网 + 精确子域名转发规则走指定公共 DNS（覆盖 A、AAAA、CNAME/TXT，不返回本地 NODATA）。
  - 规则上游留空时复用全局上游；全局转发关闭时，显式上游规则仍可转发、留空规则返回 `SERVFAIL` 且不回落内网 IP。
  - 上游超时/失败时返回 `SERVFAIL`，不回落本地泛域名。
  - 更具体本地精确记录覆盖宽泛转发规则；停用/删除规则后立即恢复本地泛域名解析且旧缓存已清空。
- 全量执行 `dotnet test` 确保既有 226+ 测试与新增测试全部通过。
