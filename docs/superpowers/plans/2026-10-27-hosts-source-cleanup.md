# Hosts 来源记录清理实现计划

> **面向 AI 代理的工作者：** 必需子技能：使用 executing-plans 逐任务实现此计划。步骤使用复选框（`- [ ]`）语法跟踪进度。

**目标：** 为自动同步的 hosts URL 来源增加“清理记录”操作，删除该来源当前归属的记录，保留其他来源共享的记录，并且清理后不暂停来源同步。

**架构：** 在 `HostsImportService` 中复用来源归属索引和现有同步锁，提供来源级清理方法；Minimal API 暴露清理端点；Web 界面为每个来源增加清理按钮和确认提示。清理不删除来源配置、不修改 `Paused` 状态，下一次同步可重新导入记录。

**技术栈：** C# / .NET 10、ASP.NET Core Minimal API、xUnit、FluentAssertions、原生 JavaScript。

**规格：** 用户确认的需求：仅清理自动同步记录；清理后保留自动同步配置，不自动暂停。

## 全局约束

- 手动添加和一次性 hosts 导入记录不通过来源归属索引清理。
- 同一记录被多个自动来源拥有时，只移除当前来源归属，保留 DNS 记录。
- 清理操作与同一进程内的来源同步串行执行。
- 清理失败的记录保留归属信息，便于后续重试。
- 清理后来源 `Paused`、URL、同步周期、TTL 和同步状态不被修改。

## 审查重点（Review Focus）

- 共享记录：清理一个来源不能删除仍由其他来源拥有的记录。
- 清理后再次同步：来源仍可重新导入被清理的记录。
- 删除单条记录失败：不能先丢失归属信息，否则后续无法重试。
- API/UI 错误：清理失败应显示错误，不提示成功。

## 任务 1：来源清理服务与测试

**文件：**
- 修改：`src/DnsCore/Services/HostsImportService.cs`
- 测试：`tests/DnsCore.Tests/Services/HostsImportServiceTests.cs`

- [x] 编写 `ClearSourceAsync_ShouldRemoveOnlySourceOwnedRecords`：两个来源共享一条记录，各自拥有一条独有记录；清理一个来源后，独有记录被删除，共享记录保留，来源归属只剩另一个来源。
- [x] 运行该测试，确认因 `ClearSourceAsync` 尚不存在而失败。
- [x] 增加 `HostsCleanupResult` 和 `ClearSourceAsync(string sourceId)`；在现有 `_reconcileLock` 内读取来源记录，逐条检查共享归属，删除无其他来源的 DNS 记录，成功删除后移除当前来源归属，最后保存归属索引。
- [x] 增加 `ClearSourceAsync_ShouldAllowSourceToImportAgain`：清理后重新同步同一来源，记录能够重新出现并重新建立归属。
- [x] 运行 Hosts 服务测试，确认通过。

## 任务 2：Minimal API 清理端点

**文件：**
- 修改：`src/DnsCore/Program.cs`

- [x] 增加 `POST /api/hosts/sources/{id}/clear`：来源不存在返回 404；来源存在时调用清理服务，返回清理结果；异常返回 400，且不修改来源暂停状态。
- [x] 构建主项目，确认端点签名和结果类型编译通过。

## 任务 3：Web 管理界面

**文件：**
- 修改：`src/DnsCore/wwwroot/app.js`

- [x] 在每个自动来源操作区增加“清理记录”按钮。
- [x] 增加清理确认；调用清理端点后刷新记录列表和来源列表，成功显示删除/保留数量，失败显示错误。
- [x] 使用 `node --check src/DnsCore/wwwroot/app.js` 验证 JavaScript 语法。

## 任务 4：文档与完整验证

**文件：**
- 修改：`README.md`

- [x] 说明自动来源的清理行为：不删除来源配置、不暂停同步、共享记录保留、下次同步会重新导入。
- [x] 运行 `dotnet test DnsCore.sln --verbosity minimal`。
- [x] 运行 `dotnet build DnsCore.sln --no-restore`。
- [x] 检查 `git diff`，确认仅包含本功能相关变更。

## 验证结果

- TDD：新增测试先因缺少 `ClearSourceAsync` 编译失败，实现后 hosts 导入/清理测试 4/4 通过。
- 完整测试：`dotnet test DnsCore.sln --no-restore --verbosity minimal`，278/278 通过。
- 构建：`dotnet build DnsCore.sln --no-restore --verbosity minimal`，0 警告、0 错误。
- JavaScript：`node --check src/DnsCore/wwwroot/app.js` 通过。
- 本地独立实例 API 冒烟验证：来源不存在返回 404；独有记录删除；共享记录保留；清理前后来源配置和同步状态完全相同；重复清理无副作用；清理后可重新导入；原来已暂停的来源仍保持暂停。
- 浏览器验证：取消确认不删除记录，确认后显示删除和共享保留数量，来源仍处于同步中；手动再次导入成功；320px/390px/1440px 视口验证。320px 下新增按钮导致操作区溢出，增加窄屏换行后按钮均位于视口内。
- 自审：无可用子代理工具，已按代码审查模板检查 API、来源锁、共享归属、持久化和界面错误处理；非独立审查。
- 实现位于 `feat/hosts-source-cleanup` 分支，未提交或部署；本地测试数据独立于 `192.168.50.60`。

## Review 修复

- [x] 已有手动记录和一次性导入记录不再被自动来源接管；回归测试覆盖同值、不同 TTL 和重复同步。
- [x] 自动来源共用域名、类型、IP 身份，实际 DNS 记录合并为一条；TTL 使用各来源最小值。移除来源后重新计算剩余来源的 TTL，兼容旧数据中的 TTL/权重变体。
- [x] 自动来源使用严格持久化的匹配记录更新/删除路径，写入失败会返回错误，来源归属保留供重试；无匹配记录时也能补写前一次失败的落盘。
- [x] 归属文件采用同目录临时文件替换；清理归属持久化失败时恢复内存索引。
- [x] 未变化的单值/多值记录不会反复落盘；快捷路径仍等待在飞的持久化写入，避免并发写入失败后错误移除归属。
- [x] `HostsCleanupRegressionTests` 新增 11 个用例，先复现失败再修复。文件异常测试使用跨平台路径阻断，另有受控延迟仓储覆盖在飞保存失败。
- [x] 最终 `dotnet test DnsCore.sln --no-restore --verbosity minimal`：289/289 通过。
- [x] 最终 `dotnet build DnsCore.sln --no-restore --verbosity minimal`：0 警告、0 错误。
- [x] 原 review 的三个独立复现脚本均得到修正结果；本地 API 冒烟验证清理、共享保留、重导入和同步状态不变。

范围说明：记录存储保留原有的先改内存后落盘行为，不承诺记录与归属两个文件的跨文件事务；失败时明确报错并保留归属，以支持重试。无法从旧版本已经混淆的归属数据中反推出某条记录最初是否由用户手动创建。

## 删除来源修复

- [x] 删除 API 改为调用 `HostsImportService.DeleteSourceAsync`：在同一同步锁内先清理记录，清理成功后才移除来源配置；失败保留配置供重试。
- [x] 下载结束提交记录前复查来源是否仍存在，阻止在途下载重新创建已删除来源的记录。
- [x] 来源配置删除持久化失败时恢复内存列表；配置文件改用同目录临时文件替换。
- [x] 启动时清理历史已删除来源的孤立记录和归属，保护仍有效的共享来源以及手动/一次性导入记录。
- [x] 来源配置缺失、非法 JSON 或 `null` 时跳过历史清理，不把读取故障当作来源全部删除。
- [x] 界面删除增加确认和提交中状态，成功或部分失败后刷新记录及来源列表，删除当前编辑来源时退出编辑。
- [x] 新增来源生命周期及配置故障测试 8 项；完整测试 297/297 通过，构建 0 警告、0 错误，JavaScript 语法检查通过。
- [x] 独立本地 API 验证直接删除来源，无需预先清理；共享记录仅在最后来源删除后移除，手动记录保留。
- [x] 浏览器验证取消不删除、确认删除后来源和记录列表立即刷新。
- [x] 本地持久化数据注入旧版本孤立来源并重启，确认孤立记录及归属被清理，有效共享记录和手动记录保留。
