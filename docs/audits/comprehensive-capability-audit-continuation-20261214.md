# 全面审计九大模型与路线图续接

审计日期为 2026-12-14（Asia/Shanghai）。本记录接续 [2026-12-13 全仓能力、事实与路线综合审计](comprehensive-capability-audit-20261213.md)，源码锚点为 `main@75d297297a375a32c04e74c72eba698e49734730`。

**首要风险是木垒的日备份已不满足现场约定。** 专线可达，认证管理接口读回 0 个任务，备份开关关闭，目标卷未挂载。线上 Demo 实际程序集与本地 HEAD 不同。以下本机结果仅覆盖指定的自动化场景。

## G0、G1、G2 对账

| 检查 | 结果 | 证据 |
| --- | --- | --- |
| 十四项能力索引结构 | PASS | `eng/validate-fourteen-capability-index.ps1` |
| G0 索引合同 | PASS | `eng/test-validate-fourteen-capability-index.ps1` |
| G1 账本合同 | PASS | 结构 50 项、三批实际 TRX 导入及拒绝测试 32 项 |
| 当前九模型账本 | PASS（自动化层） | Reopen 9、Core 19、Crash 9。早期的 9 项无计量账本保留原状 |
| G2 请求准入与远程过程 | PASS | 准入 22、远程过程 40，共 62 项 |
| 本地备份、恢复和模型探针 | PASS | 调度 11、恢复入口 5、模型探针 3，共 19 项 |
| M42 阈值模板合同 | PASS | `eng/test-validate-m42-hot-write-thresholds.ps1` |
| M42 性能资格 | NOT_READY | H01 报告仍是 624 请求复算，正式阈值未冻结 |

当前索引的 `sourceCommit` 与 `reviewedCommit` 都指向上述提交。初始 G0 快照只绑定 `git rev-parse HEAD`，随后已补充 dirty working tree 摘要和 `evidenceFreshness` 字段。当前摘要仍明确记录工作树为 dirty，证据新鲜度状态保持 `UNKNOWN`，没有配置自动过期策略。

## 2026-12-14 三组恢复账本

本轮 [G1 导入器](../../eng/new-recovery-evidence-ledger.ps1) 验证三组固定用例。下表中每行对应一个计量重开和一个进程终止回归。中间列列出 Core 异常组 19 项实际覆盖。各模型的故障时点并不相同。

| 模型 | 重开至读回（ms） | WAL 快照（字节） | Core 异常组 | 进程强杀后读回 |
| --- | ---: | ---: | --- | --- |
| 时序 | 114.6503 | 200 | 恢复取消、写入后取消、未知追加 | 首次同步写确认后继续写，检查已确认点 |
| 关系 | 248.3967 | 2098 | 行锁超时、事务回执丢失 | 触发器跨表提交中断，核对两表回滚 |
| KV | 3.5999 | 173 | 共享批次取消、条件批次取消、同步异常 | 批量增删确认后强杀，再写并二次重开 |
| 文档 | 34.4913 | 1070 | 写前取消、索引归属损坏 | CDC 文档捕获中断、重开续传及对账 |
| 全文 | 45.0186 | 0 | 查询取消、派生索引修复 | 独立持久索引删除确认后强杀，再写并二次重开 |
| 向量 | 87.0847 | 1757 | 取消重建后重试、损坏向量拒绝 | 三维文档向量重建、最近邻和二次写入 |
| 对象 | 32.9268 | 2110 | 取消清理、分片完成时元数据同步故障 | 默认目录元数据和正文，二次写入。计量重开另测外置路径 |
| SonnetMQ | 27.1402 | 0 | 等待取消 | 实例租约互斥和终止后重开 |
| Graph | 12.0188 | 64 | 维护取消续跑、未知提交重试 | 批次写入后同步前强杀，检查完整前态或后态 |

Reopen 耗时合计 605.3273 ms，单个目录 WAL 快照最大 2,110 字节，九个目录重开前均未计到 `.tmp` 字节，测试宿主峰值工作集最大 178,434,048 字节。计时含读回断言，可能并行，不能作为整批墙钟或生产 RTO。WAL 仅统计两个指定后缀。Core 与 Crash 没有同口径资源计量。[定义与复现命令](../design/recovery-evidence-ledger.md)

首轮九项强杀 8/9，时序用例在 MemTable 断言失败。旧子进程在第一次写入前写 ready，父进程等待 500 ms 无法保证至少完成一条写入。修正后先确认第一条同步写，再原子发布 ready，后续写入同时限制条数和时限。原断言保留，并校验时间戳 1000 的唯一值。单项 1/1、最终九项 9/9。该场景没有观测到进程终止恰好落在 fsync 系统调用内部，不能据此判断物理掉电安全。此前五项预检和单项试跑均不再计入最终 37 项。

本机工件根目录为 `artifacts/g1g2-20261214-01a2720b/`。三组使用 Release、.NET 10.0.16，Server 使用 net11.0/win-x64。用 `dotnet test`、`--no-restore -m:1 -nodeReuse:false -p:UseSharedCompilation=false --blame-hang-timeout 45s`、固定筛选和独立 TRX 目录运行，外层单批至多 215 秒。程序集记录基线 SHA 与各自二进制哈希，包含本地改动。原始回执和账本按批保存。

| 相对路径 | SHA-256 |
| --- | --- |
| `reopen/ledger.json` | `E6283185563B56A66FABF2F7A790221799C00103246114B930452AB3C2B2DD75` |
| `core/ledger.json` | `9A216BF953AA800F64E9AB1CFC3F622B980DDE1711CB7C7AAFF802C367A12A2C` |
| `crash-nine/crash-nine.trx`（首轮 FAIL） | `5BC75CF5C97C86F5E651440B78046A17B64C5321B33C6D7797AD401C77887CD7` |
| `crash-final/ledger.json` | `C50BA73ABDDEBA0531EA070BE69D043D6A49D0EB9FF4127938B211DB04E7A8AD` |
| `server-final/server-final.trx` | `A21AFE9C5699955B3C40569D2F8E49BCA6962A925420F6C4E862BA23032D0E37` |
| `backup-probe/backup-probe.trx` | `C48F0C653E2AC7CD979CEDAABF296B5F7DF7645C046ACF0FA96AE08EDB78849E` |
| `core-classes/core-classes.trx`（9 个涉及计量的测试类，189/189，含重叠用例） | `7FE7778C675B8641C3039155CA915D5A8B1D11CD24AC43CC41B84E2C96C11FC6` |
| `kill9-class/kill9-class.trx`（crash_kill9 分组，22/22，含重叠用例） | `A012D29601C24688398E492831BCD03CDFDEE5E95002A33C742D63F1B1228E1A` |
| `field-readback.json`（现场和线上只读摘要） | `F5D05B9E8C85E94818FBBC4CBB2AF25473AB1E16030E4BE08EABCF9AEE3B98D7` |

## 独立托管 Server 的九模型路径

使用 `dotnet publish src/SonnetDB/SonnetDB.csproj -c Release --no-restore --no-self-contained` 生成本地 .NET 11 托管程序，输出到上述工件目录的 `local-server/`。Server 与 Core 的 ProductVersion 均为 `0.0.0-dev+75d297297a375a32c04e74c72eba698e49734730`，对应 DLL 的 SHA-256 分别为 `EB3F56B79BF4203333BFCA3D6ABD6F4E9CE33BA957445ACD145A9C23C839C398`、`C7CFA5ABD91B76A5AD4C0208BAB5B9EF040DBD62C16570DC13E92C545A3D0452`。

以本机回环、临时合成数据库和 65,536 字节排队预算复用 `eng/test-mcp-models-aot.py`。发现 43 个工具，记录 36 个检查步骤，包含重复调用。核对关系和时序 SQL、KV 二进制与分页、对象范围读取、实例 MQ、文档与全文/向量索引查询、图顶点、超限拒绝与只读用户写入拒绝后原值保持。报告为 `mcp-managed.json`，SHA-256 为 `9AA1C56AE60D034603BE71B4A84BED035BB972C4F0167243D0300B2EE875C711`。进程退出、临时数据清理均已读回。脚本名中的 AOT 不能用于判断构建方式。本轮没有验证 NativeAOT、Linux 部署、真实用户负载或线上版本资格。

## G2 热点写与请求排队

H01 复算的是已有报告。quick 48 条单列，local 三轮共 576 条。每轮每场景 32 条，P99 为单轮最大值。相对极差按（最大值减最小值）除以中位数计算。摘要位于 `.publishing/tmp/m42-h01-calibration-20261214/baseline-summary.json`，SHA-256 为 `b9c9dcf0ba333ad31da5fe451743bb7b591312178d4ebdcf4cc5a2121ea925ec`。

| 场景 | 吞吐中位数（请求/秒） | 吞吐相对极差 | P99 中位数（ms） | P99 相对极差 |
| --- | ---: | ---: | ---: | ---: |
| 同键准入 | 558.82 | 7.95% | 51.99 | 10.07% |
| 同键 | 1443.81 | 5.79% | 21.62 | 6.20% |
| 同表异键 | 1695.39 | 16.17% | 17.88 | 14.50% |
| 同库跨表 | 1683.12 | 14.38% | 18.09 | 15.92% |
| 跨库 | 3154.01 | 12.37% | 9.18 | 47.67% |
| 混合读写 | 2361.00 | 10.87% | 12.60 | 10.30% |

H02 增加可选的每库等待字节预算，默认关闭。[配置说明](../troubleshooting.md#sql-请求过载保护)涵盖 REST、Frame、过程以及长度未知的请求。已验证排队上限、拒绝、FIFO、跨库隔离、取消、超时及关闭后的释放。上述 H01 报告早于本轮代码变更，无法证明该开关对性能的影响。

## 早期 G1 CrashTests 有界分片

执行使用 PowerShell 7.6.9、Release、`--no-restore`、`-m:1`、`-nodeReuse:false`。每批设置 120 秒外层限制和 `--blame-hang-timeout 30s`，记录 PID、启动时间、完整命令行和结果目录。任务进程已退出，没有留下本轮创建的常驻进程。

本次重新核验 15 份分片 TRX 的 SHA-256 和 XML。148 条通过记录按 `testName` 去重为 **139 个用例**。单独重跑的 8 条已被 Rollback 组覆盖，另有 1 条跨组重合。以下列出执行次数。

| 分组 | 结果 |
| --- | ---: |
| `crash_kill9` | 18/18 |
| `AtomicPoint` | 6/6 |
| `CrossProcess/CdcSpool` | 7/7 |
| `resource` | 4/4 |
| CDC、AI、MQ | 10/10 |
| 关系迁移 | 37/37 |
| KV migration | 13/13 |
| `CreateTableAs` | 7/7 |
| `DateTimeOffsetMigration` | 7/7 |
| `DurationMigration` | 7/7 |
| `EfMigration` | 10/10 |
| KV-LSM EmptyMigration | 2/2 |
| KV-LSM AtomicTransaction | 4/4 |
| KV-LSM Rollback | 8/8 |
| `standalone-rollback-planned` 单独重跑 | 8/8 |

原始合跑边界保持原样。`CrashReliabilityTests|KvLsmFollowup` 合跑在 120 秒内没有完整 TRX，状态为 UNKNOWN。KV-LSM 原合跑曾出现 13/14，`standalone-rollback-planned` 因 ready 文件锁失败。拆分和单独重跑均通过，不能把拆分结果反向写成原始合跑整体 PASS。

原始 TRX、stdout、stderr、进程元数据和 SHA-256 清单位于 `.publishing/tmp/g1-crash-split-20261214/`。原始 `manifest.json` 中的 `containsPassed` 因 TRX XML 命名空间正则错误全部为 false，已另生成 `manifest-corrected.json`，列出带命名空间 XML 解析得到的每个 TRX 结果数、通过数和失败数。正式计数以修正版清单和每批 stdout 摘要为准。

## 木垒现场复核

早期复核误用内网 IoTSharp 194 的 GateShell 路由。该尝试的连接失败保留，但不适用于木垒。现场项目指定的 `mulei-direct-target` 专线已通过严格主机密钥检查。09:23 至 10:38（北京时间）只读核验显示 ARM64 容器健康、ready Healthy。认证 GET 返回 HTTP 200，`items` 为空，备份开关关闭，容器缺少目标目录与挂载，历史日备份批次目录也不存在。现行日备份判定为 **FAIL**。最新可恢复时间点 UNKNOWN，现场恢复 NOT_RUN。[现场与线上核验详情](runtime-field-evidence-20261213.md)

历史现场回执仍显示 ARM64 主库、业务和图片检索容器健康，SonnetDB 镜像 digest 为 `sha256:d7c7c3f74e41fa670de7ec574595d9e3c574de77886a48d7ca6e7cc135906249`，revision label 为 `be0d05cc27fa3ca8dbf8b800d63a276914baa946`。历史回执还显示没有 `/backups` 挂载，`/data/.system/backup-tasks.json` 不存在且备份开关关闭。这些事实没有被本轮升级为当前 HEAD 的现场资格。

## 未闭合项

1. 每个模型仍需按适用性验证提交前后不同故障点、超时、未知结果、重试和资源曲线。不能把每模型一个强杀用例扩大成全故障矩阵。
2. 当前能力索引已能指纹化 dirty working tree 并校验 `evidenceFreshness` 结构，但 freshness 仍是 `UNKNOWN`，没有自动过期策略，也没有因此升级任何运行或发布层证据。
3. H01 需在业务目标和机器预算确定后独立验证。H02 同库热键份额、普通流量尾延迟、跨库总内存和限时排空仍待验证。
4. 木垒需经授权恢复备份目标挂载与调度，核对首份有效批次，再用隔离副本验证恢复。对象正文单独验收。
5. 同 SHA 线上候选、公开包、固定硬件、物理掉电、安装和长稳证据仍未运行。

本轮没有提交、推送、发布、部署、重启或生产写入。

## VPN 恢复后的续接

VPN 恢复后曾单独核对公网 IoTSharp Online 入口。以下保留该时点结果。木垒专线另行核对，见上文。

### G1 取消、超时和未知结果切片

当前 HEAD `75d297297a375a32c04e74c72eba698e49734730` 的新增有限批次均通过，唯一覆盖为 26 条。

| 批次 | 结果 | 覆盖 |
| --- | ---: | --- |
| `CdcEventSpool` 完整测试类 | 19/19 | 取消、取消恢复、metadata/frame recovery cancel、unknown、lease、reopen |
| `WalAtomicPoint` | 4/4 | 非法或取消 Point、恢复预算取消、未知追加、写入开始后的取消 |
| `CdcStreamingBridge` | 3/3 | 未知目标回执、目标证明前后取消、操作超时 |

另有 1/1 和 4/4 两个预检批次。它们被完整批次覆盖，属于重复证据，不计入 26 条唯一覆盖。所有任务进程均已清理。Cordonix 没有返回启动时间和父进程链，这两项保持 UNKNOWN。资源指标没有从这些 TRX 获得，继续保持 `NOT_RUN/UNKNOWN`。原始回执、SHA-256 和去重说明位于 `.publishing/tmp/g1-recovery-matrix-20261214/`。

### IoTSharp Online 同 SHA 对账

固定公开入口为 `https://iotsharp.online`。5 次 GET 均使用 direct 路由，单请求超时 15 秒，响应完整且远端终态已知。

| 入口 | 状态 | 观察 |
| --- | ---: | --- |
| `/` | HTTP 200 | IoTSharp 主页 |
| `/sonnetdb/` | HTTP 200 | SonnetDB Admin 页面 |
| `/sonnetdb/healthz/ready` | HTTP 200 | `Degraded`，原因是 `chat.endpoint_invalid` |
| `/sonnetdb/healthz` | HTTP 200 | 基础健康正常，7 个数据库 |
| `/sonnetdb/metrics` | HTTP 200 | 7 个数据库，工作集 433106944 字节，SQL 请求 32847，SQL 错误 4 |

Ready 中关系表预热为 7 个数据库、65 张表，Segment 和 WAL 可写检查为 Healthy。公开入口没有暴露当前 source revision。10:37 经运行进程目录确认实际 Server 与 Core 均为 `c42e7044b6661027a1570c91a23bc09ddf71344d`，与当前 HEAD 不一致。

公网只读可达 PASS，ready 整体 Degraded，版本比对 FAIL，同 SHA 生产资格 UNKNOWN，线上写入和恢复验收 NOT_RUN。[IoTSharp Online 对账](runtime-field-evidence-20261213.md)列出两个时点及二进制摘要。

### G0 索引边界

G0 索引记录 `workingTree.state`、排除索引自身后的状态摘要 SHA-256、tracked/untracked 数量，以及 `evidenceFreshness`。早期快照为 21 个已跟踪修改、12 个未跟踪文件。当前工作树仍为 `dirty`，以[最新索引](fourteen-capability-evidence-index.json)为准。未配置自动过期策略，证据新鲜度为 `UNKNOWN`。
