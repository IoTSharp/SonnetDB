---
layout: default
title: 发布与打包
description: 了解 NuGet、SDK Bundle、Server Bundle 和安装包的组成与默认启动方式。
permalink: /releases/
---

SonnetDB 当前的发布物主要分为五类：

| 类型 | 产物 | 说明 |
| --- | --- | --- |
| NuGet | `SonnetDB.*.nupkg` | 共享协议、轻量远程 Client、嵌入式核心库、ADO.NET、EF Core Provider、缓存扩展与 CLI 工具包 |
| SDK Bundle | `sndb-sdk-<version>-<rid>` | 面向开发者，包含 NuGet 包、本地 CLI 与配套文档 |
| Server Bundle | `sonnetdb-full-<version>-<rid>` | 面向部署者，包含 `SonnetDB`、前端、CLI 与默认启动配置 |
| Installer | `.msi` / `.deb` / `.rpm` | 面向最终安装的操作系统包 |
| Docker Image | `iotsharp/sonnetdb` / `ghcr.io/<owner>/sonnetdb` | 面向容器化部署的服务端镜像，包含后台、帮助中心与默认运行配置 |

## 默认启动信息

完整服务端发布物通常默认监听：

```text
http://127.0.0.1:5080
```

常见入口包括：

- `/admin/`
- `/help/`
- `/healthz`
- `/metrics`

## 当前发布说明

[SonnetDB 5.4.0]({{ site.docs_baseurl | default: '/help' }}/releases/5-4-0/) 说明跨平台生命周期锁修复、原生 RAG 摄取切片、SonnetMQ 收件箱、回执恢复和依赖升级边界。从 4.x 升级前请核对对应的 5.0 迁移合同。使用发布包时，以对应版本的 GitHub Release、NuGet 资产和镜像标签为准。

- [SonnetDB 5.3.0]({{ site.docs_baseurl | default: '/help' }}/releases/5-3-0/)
- [SonnetDB 5.2.0]({{ site.docs_baseurl | default: '/help' }}/releases/5-2-0/)
- [SonnetDB 5.1.1]({{ site.docs_baseurl | default: '/help' }}/releases/5-1-1/)
- [SonnetDB 5.1.0]({{ site.docs_baseurl | default: '/help' }}/releases/5-1-0/)
- [SonnetDB 5.0.0]({{ site.docs_baseurl | default: '/help' }}/releases/5-0-0/)
- [SonnetDB 4.0.0]({{ site.docs_baseurl | default: '/help' }}/releases/4-0-0/)
- [SonnetDB 3.1.0]({{ site.docs_baseurl | default: '/help' }}/releases/3-1-0/)
- [SonnetDB 3.0.0]({{ site.docs_baseurl | default: '/help' }}/releases/3-0-0/)
- [SonnetDB 2.5.0]({{ site.docs_baseurl | default: '/help' }}/releases/2-5-0/)

## 发布前 Actions 预检

在准备打标签的同一提交上运行 `Publish`、`Connectors Release` 和 `Docker Publish` 的 `workflow_dispatch`。前两个流程使用实际候选版本（例如 `4.0.0`）；三个手动流程均不推送 NuGet、镜像或 GitHub Release，即使手动选择 tag 也只执行验证。

`Publish` 检查对应版本的完整包库存、内部版本与 SHA-256，从 5.2.0 起包括 `SonnetDB.Quartz`，并生成 Windows/Linux NativeAOT bundle 和安装包。连接器手动运行完整构建、打包和原生入口检查。Docker 先构建并启动候选镜像，检查 readiness 和内嵌 Admin UI。正式推送使用已检查的镜像。

只有 `push` 标签事件可以正式发布。三个发布流程均通过 `eng/verify-release-readiness.ps1 -CommitSha <full-sha> -Version <version>` 验证同一提交、同一候选版本的十二类 Actions 工作流及当前候选 light/full Parity 的原始证据；这些必需结果缺少、未完成或失败时会阻断发布。Publish 的 NuGet、平台 bundle、包合同证据及连接器产物名称包含实际构建和校验的版本，其他版本或旧版无版本产物不能替代当前候选预检。主 Publish 流程先上传完整资产，再公开 Release；连接器等待该流程成功后附加资产。主线镜像仅更新 `edge` 和提交标签，稳定版本标签通过门禁后才更新 `latest`。

在候选提交上通过 Actions 手动运行 `CI`，执行 Linux/Windows 完整测试、Core LSM 回归、EF 迁移进程恢复、格式检查和三平台 NativeAOT。日常 PR 和 `main` 的自动 CI 执行 Linux 构建、默认引擎全量测试、发布脚本合同与格式检查。连接器候选由 `Connectors Release` 手动构建和校验，正式标签继续触发连接器发布。生态压测由 `Ecosystem Soak` 手动启动。

**自 2026-09-27 起，连续七天 scheduled Parity 为非阻断观察项。** 发布核验继续记录窗口、原始报告和合格次数；窗口不足、历史运行失败或观察证据获取失败均如实报告，不阻断正式发布。手动候选成功不计作七天观察完成，旧的 `0/7`、`NOT_READY` 及其提交身份仍作为当时的核验记录保留。M20 的连续七天观察目标继续跟踪，当前候选的必需工作流和原始 Parity 校验仍须通过。

这些检查证明构建与候选产物合同；MSI 实机安装、固定硬件规模和长期运行证据仍按各自门禁单独验收。脚本 `eng/test-release-artifacts.ps1` 的合成文件仅用于验证缺包、篡改、错版本和缺失原生文件会被拒绝，不能算作真实安装包运行证据。

### 已有 tag 的恢复

原始标签的 Publish 与 Connectors Release 均通过平台构建合同，但发布中断时，保留标签和原运行。在 `main` 手动启动 `resume-tag-publication.yml`，提供标签、完整提交 SHA 和两次原始 tag-push 运行 ID，首次留空 `approved_plan_sha256`。核对 `recovery-plan` 中的 `plan.json` 和两份 readiness 报告。确认有发布授权后，使用相同输入和独立审核的文件 SHA-256 再次发起新运行。恢复只补齐核实缺失的 NuGet 包和 Release 资产，Docker 需单独处理。

[恢复策略与操作步骤](publication-recovery-policy.md)列出来源记录、旧版证据、未知结果和重新验收的处理方法。缺少可信上传记录的旧标签不能直接恢复。`recover-tagged-release.ps1 -Offline` 仅做本地检查，`-Resume` 不再批量重跑原发布任务。受控失败预发布的实际验收由 [#402](https://github.com/IoTSharp/SonnetDB/issues/402) 单独跟踪。

## 本地 Windows 打包

在 Windows 开发机上可使用一键脚本同时生成 NuGet 包与 `win-x64` ZIP Bundle：

```powershell
.\eng\build-windows.ps1 -Version <version>
```

默认最终产物会汇总到 `artifacts/windows/final/`，并同时生成 Windows MSI（需本机已安装 WiX CLI）。`publish/`、`staging/`、`nuget/`、`bundles/`、`installers/` 等中间目录会在汇总后自动清理。如只验证 .NET 发布链路、不重建管理后台前端，可追加 `-SkipAdminUi`；如暂不生成 MSI，可追加 `-SkipInstaller`。

`final/` 目录中只保留可发布文件，例如：

- `SonnetDB.Protocol.<version>.nupkg`
- `SonnetDB.Client.<version>.nupkg`
- `SonnetDB.Core.<version>.nupkg`
- `SonnetDB.<version>.nupkg`
- `SonnetDB.EntityFrameworkCore.<version>.nupkg`
- `SonnetDB.Caching.EasyCaching.<version>.nupkg`
- `SonnetDB.Caching.Distributed.<version>.nupkg`
- `SonnetDB.CAP.<version>.nupkg`
- `SonnetDB.Cli.<version>.nupkg`
- `SonnetDB.Testcontainers.<version>.nupkg`（5.0 起；程序集及 C# 命名空间仍为 `Testcontainers.SonnetDB`）
- `SonnetDB.Quartz.<version>.nupkg`（5.2.0 起）
- `sndb-sdk-<version>-win-x64.zip`
- `sonnetdb-full-<version>-win-x64.zip`
- `sonnetdb-studio-<version>-win-x64.zip`
- `sonnetdb-<version>-win-x64.msi`
- `sonnetdb-studio-<version>-win-x64.msi`
- 对应 `.sha256`

MSI 默认安装并启动 `SonnetDB` Windows 服务，数据目录默认为 `C:\ProgramData\SonnetDB\data`，并把安装目录加入系统 `PATH`，让 `sndb` 可在任意目录使用。安装时可覆盖：

```powershell
msiexec /i sonnetdb-<version>-win-x64.msi DATAROOT="D:\sonnetdb-data"
```

Windows 发布同时包含独立 Studio bundle/MSI。Studio 安装在 `%ProgramFiles%\SonnetDB Studio`，托管 Server 随 bundle 放在 `server\` 子目录；Studio bundle 自带 .NET runtime，默认数据目录为 `%LocalAppData%\SonnetDB\Studio\data`，位于安装目录之外，因此升级和卸载不会删除用户数据库。Studio MSI 当前只承诺文件安装与升级覆盖，WebView2 和干净机器首次启动/卸载保留策略需要 Windows 真机验收。

## 推荐阅读顺序

1. [SDK Bundle]({{ site.docs_baseurl | default: '/help' }}/releases/sdk-bundle/)
2. [Server Bundle]({{ site.docs_baseurl | default: '/help' }}/releases/server-bundle/)
3. [安装包]({{ site.docs_baseurl | default: '/help' }}/releases/installers/)
4. [Docker 镜像]({{ site.docs_baseurl | default: '/help' }}/releases/docker-image/)
