# ViberAttendance v1.1.24 安全维护报告

## 范围和结论

审核版本为 v1.1.24。对应提交号及 Windows x64 发布包 SHA-256 见[同版发布页](https://github.com/melon759357-debug/viber-attendance/releases/tag/v1.1.24)的 PDF。项目使用 C# 12、.NET 10、Windows WPF、UI Automation、SQLite 和 Google Sheets，分为 6 个应用或类库项目及 1 个测试项目。包管理器为 NuGet，SDK 10.0.404，桌面运行时 10.0.15。未发现受版本控制的 GitHub Actions 工作流或其他包管理器清单。

完成依赖公告和弃用核对、凭据标记筛查、版本控制规则加固、测试框架迁移和回归验证。未做逐文件业务代码漏洞挖掘、利用条件验证、运行时权限检查、Git 历史或真实账户检查。SQL、文件和解压、Web、IPC、TLS、鉴权、日志及更新安全等未逐项验证，均为待确认。不能据此认定应用无漏洞。

## 问题与处理

级别为维护优先级，未将弃用、缺少配置或误报计为已证实的漏洞。

|编号|类别|级别|位置|状态|
|---|---|---|---|---|
|01|密钥|Low|.gitignore 第 24–32 行|已修复。补充本地签名文件、密钥库、secrets.json 和 SQLite 回滚日志忽略规则，减少误提交。|
|02|依赖|Low|Directory.Build.props 第 7–10 行|已加固。显式启用 NuGetAudit、all 和 low，保留低级别及以上公告。|
|03|依赖|Low|tests/ViberAttendance.Tests/ViberAttendance.Tests.csproj 第 7、13–14 行|已修复。经确认将 xunit 2.8.1 和适配器 2.8.1 迁移到 v3，测试项目改为可执行输出。|
|04|依赖|Low|同一测试项目第 13 行的间接依赖|已修复。按确认迁至 MTP 2.x。默认 2.0.2 仍标为 Legacy，已将三个测试依赖显式指定为 2.5.3，带动平台一同升级。最终 NuGet 未报弃用项。|
|05|代码|Low|scripts/verify.ps1 第 10–12 行、构建日志|已修复。40 条警告已消除，未关闭分析规则。|

.NET 10 默认已检查间接包，本次显式配置是为避免环境差异，未改变业务行为。参见 [NuGet 审核说明](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages)。xUnit v2 处于维护模式，仍有关键修复。参见 [官方说明](https://xunit.net/docs/getting-started/v2/getting-started) 和 [迁移指南](https://xunit.net/docs/getting-started/v3/migration)。

测试迁移另在 tests/ViberAttendance.Tests 下的 MonitoringConnectionStateTests.cs 第 17 行起、PersistenceTests.cs 第 19 行起、SecurityHardeningTests.cs 第 65 行起、SettingsStoreTests.cs 第 16 行起、UiAutomationTreeExporterTests.cs 第 18 行起传递 TestContext.Current.CancellationToken，让异步操作响应测试取消。未禁用分析器或删除测试。

## 依赖证据

直接依赖位置为 src/ViberAttendance.App/ViberAttendance.App.csproj 第 21–22 行、src/ViberAttendance.Persistence/ViberAttendance.Persistence.csproj 第 6–7 行、测试项目第 12–22 行。没有 packages.lock.json。以下为构建还原的 project.assets.json 快照，版本可能随还原变化。单文件发布时另观察到 Microsoft.NET.ILLink.Tasks 10.0.15，未计入普通构建依赖。

对包名分别做了 Web 检索，并使用 dotnet package list 的 --vulnerable 和 --deprecated 两种模式，均带 --include-transitive。迁移前后全部 7 个项目未收到 NuGet 已知受影响包提示。未确认需处置的 Critical 或 High 项，没有依据升级业务依赖。搜索结果有限，部分只有包页面，没有独立公告。未核实所有发布者身份、更新频率或原生组件的全部公告，仿冒与长期停更判断待确认。

- SQLitePCLRaw.lib.e_sqlite3 2.1.14 不在该公告列出的 ≤ 2.1.11 范围内。[GitHub 公告](https://github.com/advisories/GHSA-2m69-gcr7-jv3q)
- Newtonsoft.Json 13.0.4 高于该公告修复版本 13.0.1。[GitHub 公告](https://github.com/advisories/GHSA-5crp-9r3c-p9vr)

## 凭据和发布包

历史检查（迁移前）扫描 760 个文本文件、331 个以 Viber 开头的二进制或符号文件及 2 个 ZIP 条目，包括配置、测试、脚本、文档和构建输出。按常见密钥前缀和字段模式筛查，没有验证令牌有效性。v1.1.22 中两组疑似令牌片段也存在于本机 System.Private.CoreLib.dll 和 PresentationCore.dll 的长字符串内部。私钥头标记没有匹配到紧随其后的完整载荷。未确认真实凭据泄露。自定义格式、图片、第三方二进制、历史提交及压缩嵌套内容未完整覆盖。

Git 索引未发现受跟踪的 .env 文件。git check-ignore 验证 .env 和 .env.local 被忽略，.env.example 仍可提交。未引入新环境变量，因此未创建空模板。若后续确认真实凭据曾提交或公开，必须在对应平台作废、重新生成并更新使用方，仅删除代码不足以消除风险。

## 验证和后续

Release 全量重建启用 -warnaserror，0 个错误、0 个警告。原有 138 项测试及新增 2 项测试全部通过，0 失败、0 跳过。

必填表格列解析失败时停止本次写入，避免回退至 A 列。退出时释放表格客户端，停止定时同步并等待排队任务完成。合并诊断页冗余初始化，优化集合访问，复用测试序列化配置和固定数组，规范测试命名。新增测试覆盖无效列名、同步重启、重复释放和退出后拒绝新任务。

global.json 第 2 行启用 Microsoft.Testing.Platform，scripts/verify.ps1 第 4、12 行和 README.md 第 48 行同步调整 SDK 提示与测试命令，解决 .NET 10 下 MTP 2.x 拒绝旧 VSTest 目标的问题。最终执行 dotnet test --solution ViberAttendance.sln --configuration Release --no-build。未更换测试 SDK 大版本。建议规划依赖锁定。发布包与报告均按 Git 标签版本命名。

## 最终还原清单

11 个直接包、25 个间接包。包名链接指向对应版本的 NuGet 页面。

|类别|包|实际版本|
|---|---|---|
|直接|[Google.Apis.Sheets.v4](https://www.nuget.org/packages/Google.Apis.Sheets.v4/1.78.0.4330)|1.78.0.4330|
|直接|[Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.15)|10.0.15|
|直接|[Microsoft.Extensions.DependencyInjection](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection/10.0.15)|10.0.15|
|直接|[Microsoft.NET.Test.Sdk](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/17.10.0)|17.10.0|
|直接|[Microsoft.Testing.Extensions.Telemetry](https://www.nuget.org/packages/Microsoft.Testing.Extensions.Telemetry/2.5.3)|2.5.3|
|直接|[Microsoft.Testing.Extensions.TrxReport.Abstractions](https://www.nuget.org/packages/Microsoft.Testing.Extensions.TrxReport.Abstractions/2.5.3)|2.5.3|
|直接|[Microsoft.Testing.Platform.MSBuild](https://www.nuget.org/packages/Microsoft.Testing.Platform.MSBuild/2.5.3)|2.5.3|
|直接|[SQLitePCLRaw.bundle_e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.14)|2.1.14|
|直接|[coverlet.collector](https://www.nuget.org/packages/coverlet.collector/6.0.2)|6.0.2|
|直接|[xunit.runner.visualstudio](https://www.nuget.org/packages/xunit.runner.visualstudio/3.1.5)|3.1.5|
|直接|[xunit.v3.mtp-v2](https://www.nuget.org/packages/xunit.v3.mtp-v2/3.2.2)|3.2.2|
|间接|[Google.Apis.Auth](https://www.nuget.org/packages/Google.Apis.Auth/1.78.0)|1.78.0|
|间接|[Google.Apis.Core](https://www.nuget.org/packages/Google.Apis.Core/1.78.0)|1.78.0|
|间接|[Google.Apis](https://www.nuget.org/packages/Google.Apis/1.78.0)|1.78.0|
|间接|[Microsoft.ApplicationInsights](https://www.nuget.org/packages/Microsoft.ApplicationInsights/2.23.0)|2.23.0|
|间接|[Microsoft.Bcl.AsyncInterfaces](https://www.nuget.org/packages/Microsoft.Bcl.AsyncInterfaces/6.0.0)|6.0.0|
|间接|[Microsoft.CodeCoverage](https://www.nuget.org/packages/Microsoft.CodeCoverage/17.10.0)|17.10.0|
|间接|[Microsoft.Data.Sqlite.Core](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.15)|10.0.15|
|间接|[Microsoft.Extensions.DependencyInjection.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/10.0.15)|10.0.15|
|间接|[Microsoft.TestPlatform.ObjectModel](https://www.nuget.org/packages/Microsoft.TestPlatform.ObjectModel/17.10.0)|17.10.0|
|间接|[Microsoft.TestPlatform.TestHost](https://www.nuget.org/packages/Microsoft.TestPlatform.TestHost/17.10.0)|17.10.0|
|间接|[Microsoft.Testing.Platform](https://www.nuget.org/packages/Microsoft.Testing.Platform/2.5.3)|2.5.3|
|间接|[Microsoft.Win32.Registry](https://www.nuget.org/packages/Microsoft.Win32.Registry/5.0.0)|5.0.0|
|间接|[Newtonsoft.Json](https://www.nuget.org/packages/Newtonsoft.Json/13.0.4)|13.0.4|
|间接|[SQLitePCLRaw.core](https://www.nuget.org/packages/SQLitePCLRaw.core/2.1.14)|2.1.14|
|间接|[SQLitePCLRaw.lib.e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.lib.e_sqlite3/2.1.14)|2.1.14|
|间接|[SQLitePCLRaw.provider.e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.provider.e_sqlite3/2.1.14)|2.1.14|
|间接|[System.CodeDom](https://www.nuget.org/packages/System.CodeDom/7.0.0)|7.0.0|
|间接|[System.Management](https://www.nuget.org/packages/System.Management/7.0.2)|7.0.2|
|间接|[xunit.analyzers](https://www.nuget.org/packages/xunit.analyzers/1.27.0)|1.27.0|
|间接|[xunit.v3.assert](https://www.nuget.org/packages/xunit.v3.assert/3.2.2)|3.2.2|
|间接|[xunit.v3.common](https://www.nuget.org/packages/xunit.v3.common/3.2.2)|3.2.2|
|间接|[xunit.v3.core.mtp-v2](https://www.nuget.org/packages/xunit.v3.core.mtp-v2/3.2.2)|3.2.2|
|间接|[xunit.v3.extensibility.core](https://www.nuget.org/packages/xunit.v3.extensibility.core/3.2.2)|3.2.2|
|间接|[xunit.v3.runner.common](https://www.nuget.org/packages/xunit.v3.runner.common/3.2.2)|3.2.2|
|间接|[xunit.v3.runner.inproc.console](https://www.nuget.org/packages/xunit.v3.runner.inproc.console/3.2.2)|3.2.2|
