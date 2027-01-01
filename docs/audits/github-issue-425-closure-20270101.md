# Issue #425 当前主线收口与关闭判定

2027-01-01（Asia/Shanghai）。本记录以 SonnetDB 当前 `main` 的数据库职责为判定范围，补充并更新 2026-11-28 的历史验收记录 `github-issue-425-configuration-operation-lease.md`。

## 判定

**SonnetDB 侧已完成，Issue #425 可以关闭。**

本 issue 的数据库合同由 SonnetDB 提供以下能力：

- ADO.NET 与 EF Core 在真实远程事务 session 中执行关系表事务。
- `Serializable` 必须由服务端明确回执，客户端拒绝未确认的隔离级别降级。
- 条件 `UPDATE` 返回真实影响行数，租约取得、按 `leaseId` 释放和批量释放均可由调用方精确断言。
- 关系表支持 `FOR UPDATE NOWAIT`，竞争失败返回 `sql_lock_not_available`，锁和业务写入在回滚时一起撤销。
- `Serializable` 使用关系表首次读的表级乐观提交校验，冲突返回 `table_serialization_conflict` 并终止整笔事务。调用方必须从新事务重新读取并重试。
- 配置版本、assignment、任务、receipt 和 audit 只要落在关系表事务内，就沿同一提交或回滚边界处理。
- 远程提交响应丢失、读取取消或终态不可读时，客户端先读取事务终态。只有确认会话仍为 `active` 时才允许一次有界提交重试。提交结果未知时不会盲目重放写集，返回 `routine_commit_unknown` 和 `unknown` 终态，调用方应按业务幂等键对账。
- REST 与 HTTP/2 Frame 事务入口、取消、断连、服务重启后的业务读回和会话回收均有当前主线回归覆盖。

SonnetDB 作为单节点数据库不承诺 IoTSharp 的配置发布、回滚、receipt、audit 业务编排已经在所有真实进程和现场环境通过，也不承诺替消费者维护 provider 白名单。IoTSharp 是否把 SonnetDB 加入生产白名单、如何注入业务阶段故障以及如何完成现场验收，属于 IoTSharp 消费者侧发布与验收职责。这个边界不影响 SonnetDB 已交付的数据库事务合同。

## 当前主线证据

| 检查 | 结果 |
| --- | --- |
| 本地分支和远端 `origin/main` | **PASS**。本地与远端均为 `5cfce91cc5106039a69840de10fc1ac9e4bdfd4f`。本次提交从并行工作快进后的 `6cef52a0` 基线继续，工作树原有 `HANDOFF.md` 并行改动已保留。 |
| #425 核心提交 | **PASS**。`29cac2c20b2358d83c2dceef4cd663051ae21974` 已在当前主线，并且是 v5.4.0 标签的祖先。 |
| v5.4.0 发布标签 | **PASS**。标签指向发布提交 `df15aba5aecd2a0da54c4764ac9022c83d347b6a`，包含 #425 核心实现。 |
| 当前主线 Server 定向回归 | **PASS**。`dotnet test tests/SonnetDB.Tests/SonnetDB.Tests.csproj --no-restore --configuration Release -m:1 -nr:false`，按 #425 过滤后 29/29 通过，0 失败，0 跳过。 |
| 当前主线 EF Core 定向回归 | **PASS**。`dotnet test tests/SonnetDB.EntityFrameworkCore.Tests/SonnetDB.EntityFrameworkCore.Tests.csproj --no-restore --configuration Release -m:1 -nr:false`，按 #425 过滤后 12/12 通过，0 失败，0 跳过。 |
| 提交前 restore、format 和差异检查 | **PASS**。`dotnet restore SonnetDB.slnx`、规定的 `dotnet format SonnetDB.slnx --verify-no-changes --no-restore --severity warn --exclude extensions/` 和 `git diff --check` 均退出 0。format 仅保留既有 workspace loading warning。 |
| v5.4.0 GitHub Release 资产 | **PASS**。公开 release 已包含 `SonnetDB.Client.5.4.0.nupkg`、`SonnetDB.Core.5.4.0.nupkg`、`SonnetDB.EntityFrameworkCore.5.4.0.nupkg` 和 `SonnetDB.Protocol.5.4.0.nupkg` 等资产。 |
| Docker Hub `iotsharp/sonnetdb:5.4.0` 标签 | **PASS**。公开标签存在，Linux/amd64 digest 为 `sha256:15166fe9381942e0a5ca2d4da227dc133bab2f120bef85aaadcf33b5b75b4ce6`。 |
| 本机用 v5.4.0 官方镜像启动并复跑 | **BLOCKED**。Docker daemon 访问 `registry-1.docker.io` 在 30 秒连接窗口内超时。本地没有该镜像缓存。该阻碍不改变源码回归和已发布标签证据，也不把镜像运行写成 PASS。 |
| EF 测试工程构建警告 | **UNKNOWN/既有问题**。定向测试退出码为 0，测试断言全部通过，但构建输出包含 `MSB3277`，涉及 `Microsoft.Extensions.AI.Abstractions` 11.0.0 与 11.1.0 的版本冲突。该警告不属于 #425 事务行为回归，本轮不扩大范围修复。 |

## 关闭边界

旧的 5.2.0 消费者探针曾复现提交前取消缺陷，因此历史记录把正式包和完整 IoTSharp 业务进程列为未关闭条件。当前 #425 实现已进入后续主线和 v5.4.0 发布标签。基于 SonnetDB 的实际数据模型和事务能力，本轮采用数据库合同作为关闭标准，不把 IoTSharp 业务层的 provider 白名单、完整进程故障注入、生产部署和现场验收伪装成 SonnetDB 代码缺陷。

本记录不宣称 NativeAOT、完整 solution test、生产部署或现场验收已经完成。
