# 按已审核清单恢复标签发布（#402）

适用于原始标签已推送、六个构建任务通过、NuGet 或 GitHub Release 发布中断的情况。保留原标签、提交和制品。Docker 发布及镜像对账独立处理。缺少原始上传记录、平台构建失败、制品过期或来源不明确时停止，不能用预检制品或历史未完成候选替代。

## 操作顺序

1. 在 `main` 上手动运行 [Review and recover tag publication](../../.github/workflows/resume-tag-publication.yml)。填写 `tag`、`source_sha`（40 位小写提交 SHA）、`publish_run`、`connectors_run`（原始标签推送的两个数字运行 ID）。首次留空 `approved_plan_sha256`。默认只生成审核证据，不推包、不写 Release。
2. 下载 `recovery-plan` 的 `plan.json` 和 `recovery-readiness` 的两份报告。逐项核对主体、当前主线、标签对象与提交、运行次数、六个制品、文件清单、远端已有内容及预期补发范围。特别核对原发布最后一次操作的结果。若该操作可能已提交但还无法确认，暂停批准。通过独立渠道核对计划原始字节的 SHA-256，保留批准记录。摘要本身不能代替发布授权。
3. 获得该范围的发布授权后，用相同四个输入发起一次**新运行**，将审核过的 64 位小写 SHA-256 填入 `approved_plan_sha256`。脚本重新生成计划，内容有任何变化即停止。只有写入作业使用 `contents: write`，NuGet 密钥只传给该作业的执行步骤。缺包时需要有效的 `NUGET_API_KEY`。不要重跑旧任务或删除失败记录。
4. 检查最后一个独立作业的 `recovery-public-readback`。`public.json` 记录匿名内容对账结果，`consumers/result.json` 记录全新缓存消费者。任何阶段中断都要先核对上一次请求、当前目标和远端结果，再决定是否重新发起审核。

### 工作站入口

使用 PowerShell 7.3 以上。只查标签时运行 `./eng/recover-tagged-release.ps1 -Tag $tag`。已下载并审核计划后，可使用以下本地检查。`$approvedHash` 应来自独立批准记录。

```powershell
./eng/recover-tagged-release.ps1 -Tag $tag -Offline -RecoveryEvidencePath ./plan.json -ApprovedPlanSha256 $approvedHash
```

本地 v2 检查只确认计划摘要、目标和策略身份。将 `-Offline` 换为 `-Resume` 会通过已认证的 `gh` 启动上述工作流。v1 证据仍可离线校验，在线 `-Resume` 需要两个来源，只能先做非发布预检并启动审核。`-ReuseSuccessfulPreflight` 复用成功预检。`-DiscoveryTimeoutMinutes` 控制本地发现和等待时限，等待超时不取消远端任务，也不授权再次提交。

## 制品来源和策略

- `publish.yml` 和 `connectors-release.yml` 在真实 tag push 上传后，将上传动作返回的 ID 与 ZIP 摘要写入同一任务的成功步骤名。恢复从指定运行的当前 attempt 查询 jobs，核对仓库、事件、工作流路径、标签、SHA、任务 ID 和必要步骤。缺少或重复的绑定直接拒绝。GitHub 制品列表、创建时间和下载包中的自述信息均不足以证明运行次数。
- `tag-publication-source.ps1` 只按绑定的 ID 下载 NuGet、Linux/Windows 发布包和三个连接器制品。先核对 ZIP SHA-256，再逐个读取文件。当前 `main` 与冻结标签各自执行 `verify-release-artifacts.ps1 -PassThru`，返回文件必须与清单完全一致。只上传这些路径。单个普通归档限 256 MiB，两个已绑定的平台归档分别限 3 GiB，单文件限 1 GiB。大型制品预留至少两份归档容量用于下载和展开。
- 审核作业在两个精确检出上分别执行 `verify-release-readiness.ps1`，均针对冻结的提交及版本。两份报告须满足 `tag-publication-v1`，5.0 至 5.1 要求 10 个包，5.2 起还要求 `SonnetDB.Quartz`。当前和冻结策略的提交可以不同。审核摘要覆盖双方身份、门禁运行 ID、每个源制品及文件、NuGet 有效载荷和已有 Release 状态。写入作业仅运行主线工具，重新下载并核对源制品与现场状态。

## 写入与中断

- `tag-publication-state.ps1` 读取 NuGet 包的唯一 nuspec、来源提交和全部文件摘要，包含实际 DLL，仅排除根 `.signature.p7s`。保留签名后整包 SHA-256，不作签名证书信任背书。包 404 还须由有效版本索引确认。按标签找不到 Release 时继续检查含草稿的认证列表。权限、限流、网络、服务错误或不完整分页均不能授权创建。
- `tag-publication-writer.ps1` 依次检查缺包、草稿创建、逐个资产上传和草稿公开。同名同内容跳过，Release 或资产 ID、大小、状态、摘要冲突时停止。恢复不更改 `latest` 指向。每次写入前核对待上传文件、两个源运行、当前主线、远端标签对象和实际提交。跨服务操作没有分布式原子保证。
- 每个动作先记录发送意图，再发出一次请求。即使响应丢失也只轮询 GET，最多 12 次，间隔 15 秒。每次运行的 `SonnetDB journal v1` 步骤保留 manifest 摘要、Release ID 和操作位图，顺序为清单中的 NuGet 包、创建、清单中的所有资产、公开。再次审核时读取同一标签的既往运行，凡已发出但仍缺失的动作均报 `UNKNOWN_WRITE_PENDING`。缺少必要回执、记录冲突、分页超过 1000 次运行或同标签历史超过 32 次时停止，须独立核实后处理。历史依赖 GitHub 的保留记录，禁止主动删除记录来解除保护。
- `Verify` 只用批准摘要及匿名读回，核对标签、公开 Release ID、全部资产 ID 和摘要、NuGet 索引与有效载荷。`verify-package-consumers.ps1 -FromNuGetOrg` 仅从 NuGet.org 还原，禁用 HTTP 缓存，校验安装包字节后运行 Core、Client、Testcontainers 和适用的 Quartz 消费者。

## 验证边界

离线回归入口为 `eng/test-release-readiness.ps1`、`eng/test-release-artifacts.ps1`、`eng/test-tag-publication-policy.ps1`、`eng/test-tag-publication-reconciliation.ps1` 和 `eng/test-tag-publication-recovery.ps1`。集成测试使用本地 ZIP 和模拟远端，覆盖响应丢失、重复执行、部分上传、来源漂移和审批失败。早期策略证据见[历史审计](../audits/issue-402-publication-recovery-policy-20261105.md)。

[#402](https://github.com/IoTSharp/SonnetDB/issues/402) 仍需独立授权的预发布标签发生实际部分中断，在 Actions 完成恢复后核对公开内容和全新缓存消费者。已有正式版本仅可作为只读样本，不得用于试验性重发或覆盖。
