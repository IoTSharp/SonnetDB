# 真实运行与现场证据对账

首次核对日期为 2026-12-13，2026-12-14 复核，2026-12-26 补充内网 194（Asia/Shanghai）。本页把用户指出的非现场执法项目、IoTSharp 线上 Demo 和内网 194 纳入 SonnetDB 的运行证据层。这里的 `PASS` 只表示指定版本、机器、时间窗和场景的真实运行回执通过。它不能升级为当前 HEAD、全部九模型、全部业务、全部恢复场景或完整生产资格。

## 2026-12-26 内网 194

[现场回执及原始摘要](iotsharp-194-20261226.md)补齐了该实例此前缺少的可达性、遥测确认和积压证据。ENV-05 现场日志分析 `PASS`。30 分钟应用窗口内遥测和属性曾同时追平，2,071,226 个遥测点确认与正常完成总量一致，属性有 29 次 EF 事务提交。另复核 12 月 23 日原地重开快照和 640 条逐点审计。当前应用的逐键业务值与全量历史完整性仍为 `UNKNOWN`。下文保留原日期的检查结果。

## 证据分层规则

每个环境同时记录源码或部署 SHA、镜像 digest、机器、端口、时间窗、负载、故障动作、业务对账和原始回执。健康检查只能说明健康检查覆盖的内容。它不能证明数据库、消息代理、上游、业务字段、全链路接管或恢复成功。

## 2026-12-14 当前只读核验

### 木垒日备份失败（P0）

按现场项目 `D:/Uixe/TOLNSD/AGENTS.md` 指定的 `mulei-direct-target` 直连，保留严格主机密钥校验。内网 194 和木垒是不同资产。此前 GateShell 失败仅是错误路由的尝试。北京时间 09:23～10:38 分次核对，未改变服务、备份任务、数据、存储或主机指纹。

| 证据 | 读回 | 判定 |
| --- | --- | --- |
| 运行身份 | ARM64，数据库、业务与图片检索容器 healthy。主库 restart count 0，ready HTTP 200 / Healthy。镜像 digest `sha256:d7c7c3f74e41fa670de7ec574595d9e3c574de77886a48d7ca6e7cc135906249`，revision label `be0d05cc27fa3ca8dbf8b800d63a276914baa946` | 健康检查 PASS，与本地 HEAD 不一致 |
| 认证管理查询 | 主机本地 `GET /v1/system/backup-tasks`，匿名 401，使用现场应用既有连接身份读取 HTTP 200，响应 `items` 长度为 0。接口字段见 [BackupContracts](../../src/SonnetDB/Contracts/BackupContracts.cs) | 读取 PASS，预期的每日任务 FAIL |
| 配置和持久化 | 运行环境 `Backup__Enabled=false`，目标 `/backups`。容器没有该目录或挂载，宿主映射和容器内均未发现 `/data/.system/backup-tasks.json` | 日备份前提 FAIL |
| 主库与对象卷 | 主库 `/data` 位于宿主机，对应 XFS 根文件系统。对象正文使用独立卷 | 现状已读回，存储布局与历史记录有差异 |
| 批次和恢复 | 历史存储目录所在设备仍为 8:17。其下 `backups`、`backups/sonnetdb-runtime/mulei-daily-non-bucket` 均不存在 | 约定路径无可核对批次，最近可恢复点 UNKNOWN，现场恢复 NOT_RUN |

11 月 21 日现场交接曾记录北京每天 02:00 的 `mulei-daily-non-bucket`，当时状态为 never。任务范围包含实例 MQ，排除对象桶正文及专用元数据。此次没有证据说明所有历史或异地副本都已丢失，也未查明配置变化的时间与原因。

处置顺序为核对预期存储盘和旧副本，确认备份空间、保留策略与对象卷范围。经现场变更授权后恢复独立挂载和调度，再核对首批完成标记、manifest、校验值及实际设备号，在隔离副本验证数据库、MQ 与对象正文。验收前保留现存副本，不得向未挂载的容器目录直接开启备份。

### 线上 Demo 版本复核

10:37 通过只读 SSH 核对 `sonnetdb-demo.service` 为 active，核对运行 PID 的工作目录与 current 链接。Server 和 Core 的程序集版本均含完整 revision `c42e7044b6661027a1570c91a23bc09ddf71344d`。Server SHA-256 为 `fd7e957a2af7f47a1684386290b3fe1997df344115de21d6c8eed0be6bd1f8bd`，Core 为 `a29cc144912c914d7fde7ff706c1e60d6f17423215b09740ecdf71f24fab1cd2`。实例 ready 为 Degraded，仍含 `chat.endpoint_invalid`。与本地 `75d29729` 的版本比对 FAIL，同 SHA 部署及业务验收 NOT_RUN。此前公网回执和目录只代表当时窗口。

## 此前的环境矩阵

| 环境 | 当前证据 | 当前判定 | 主要限制 |
| --- | --- | --- | --- |
| IoTSharp Online | `D:/GitHub/IoTSharp/Deployments/iotsharp_online/deployment-receipt.md`。当前 2026-12-13 远端程序集标注 source revision `c42e7044b6661027a1570c91a23bc09ddf71344d`，线上浏览器和历史回执覆盖登录、租户隔离、SonnetMQ 遥测、对象读写、定时密码恢复和重启保留。当前公网 GET 读取根站、SonnetDB 页面、ready、healthz 和 metrics 均 HTTP 200 | 当前服务可达 `PASS`，存储和关系预热检查 `PASS`。当前 HEAD 对齐 `NOT_RUN` | 当前运行 revision `c42e7044` 早于 SonnetDB HEAD `75d297297a375a32c04e74c72eba698e49734730`。ready 返回 `Degraded`，原因是 Copilot chat endpoint invalid。7 个数据库、65 张关系表预热、segment 和 WAL 可写。公开合成数据不能证明真实业务质量。 |
| IoTSharp Online 当前只读读回 | 2026-12-14 复核 `https://iotsharp.online/`、`/sonnetdb/`、`/sonnetdb/healthz/ready`、`/sonnetdb/healthz`、`/sonnetdb/metrics` 均 HTTP 200。Ready 仍为 `Degraded`，原因是 `chat.endpoint_invalid`。关系预热、segment 和 WAL 检查 Healthy | 当前公网运行 `PASS`，ready 整体 `Degraded` | 这是只读网络和指标证据。没有执行写入、故障注入、重启、备份恢复或当前 HEAD 部署。指标是进程累计值，不能直接解释为业务成功率。 |
| 内网 194 | `D:/GitHub/IoTSharp/HANDOFF.md` 2026-11-25 现场记录。记录了写入门禁、时序封存和压缩、队列冷读、服务健康和属性消费候选切换 | 历史现场窗口 `PASS`，限定场景 | 遥测实时确认、积压和确认后的业务字段仍为 `UNKNOWN`。本机 2026-12-13 对已知 HTTP 入口的有界 GET 12 秒超时，当前可达性 `UNKNOWN`。未执行 SSH、部署、重启或指纹更新。 |
| 延安路收费数据流水线 | `D:/XJETC/toll-data-pipeline/docs/yanan-road-deployment-20260910.md` 和 JSON。镜像 `toll-data-pipeline:806abf1`，digest `sha256:3c882d2f20c3d9db6364abbf932f867f8e6fb5c686946bbddeea626e5dc6f1b3`。现场试跑目录 `/opt/toll-data-pipeline/trials/0772ab44-6267-42d3-b982-0821da00f5e9`。容器 running/healthy、RestartCount 0、cycle 321、activeSamples 60、upstreamAccepted 3319、uploadAttempts 3452、uploadFailed 5 | 指定 overnight 现场运行 `PASS`，SonnetDB 直接覆盖 `NOT_PROVEN` | `verifiedSlices=[]`、部分 RabbitBatch degraded/cycle-failed、`fullTakeoverProven=false`。不能宣称全部业务、完整下游送达、全部队列或永久接管。README 中 614/654/675 项是隔离回归，不是本站逐条业务回执。 |
| Uixe 甘泉堡在线计费 | `D:/XJETC/uixe-tollsuite` 的现场回执。镜像 `registry.uixe.net/uixe/server:11.0.13`，source revision `173c320c97a95b76072c1baa36fddce538fefafe`，迁移后回读 764,603 条，最近 3 分钟 152 saved、0 failed、0 rejected，healthz Healthy | 指定版本和窗口 `PASS`，SonnetDB 直接覆盖 `NOT_PROVEN` | 真实计费、人工作业和 X14 队首长期积压仍需独立观察。不能把单窗口统计扩大为长期资格，也不能把该项目回执直接写入 SonnetDB 模型通过状态。 |
| 木垒 TOLNSD / SonnetDB | `D:/Uixe/TOLNSD/docs/mulei-sonnetdb-verification-20261008.md` 和 2026-11/12 现场交接。2026-12-13 通过 `mulei-direct-target` 只读核对 ARM64 目标。主库、业务和图片检索容器 healthy，主库镜像 digest `sha256:d7c7c3f74e41fa670de7ec574595d9e3c574de77886a48d7ca6e7cc135906249`，revision label `be0d05cc27fa3ca8dbf8b800d63a276914baa946`，ready 为 Healthy，`/data` 与独立对象卷挂载存在 | 指定现场健康和历史 SQL/对象样本 `PASS` | 历史五个拆分现场子项不代表九模型全部资格。当前容器没有 `/backups`，`/data/.system/backup-tasks.json` 不存在，Backup enabled 环境变量为 false。每日备份任务、最近批次、目标卷和恢复读回为 `UNKNOWN`，没有执行任何现场写入或重启。 |
| 非现场执法算法候选 | `D:/source/RoadSight`、`D:/source/VehRec` 和 `D:/source/Jobs` 讨论稿。RoadSight 文档明确包含 Mock、ONNX 脚手架和占位适配器，并明确算法结果不能自动作执法决定 | 算法和业务候选 `PARTIAL` | 不能作为非现场执法平台的完整真机业务证据。真实执法链路应以 `toll-data-pipeline` 和 `uixe-tollsuite` 的部署、设备、队列、数据库和人工复核回执为准。 |

## 对 SonnetDB 九模型的可证明范围

### 2026-12-14 VPN 恢复后的公网只读续接

VPN 恢复后通过 direct 路由重新读取固定公开入口 5 次，单请求超时 15 秒。`/`、`/sonnetdb/`、`/sonnetdb/healthz/ready`、`/sonnetdb/healthz` 和 `/sonnetdb/metrics` 均返回 HTTP 200，响应完整且远端终态已知。Ready 仍为 `Degraded`，原因为 `chat.endpoint_invalid`。关系预热为 7 个数据库和 65 张表，Segment 与 WAL 可写检查为 Healthy。metrics 读回 uptime `15020.994s`、工作集 `433106944` 字节、SQL 请求 `32847`、SQL 错误 `4`。公开入口没有 source revision，历史部署 revision `c42e7044b6661027a1570c91a23bc09ddf71344d` 与当前 HEAD `75d297297a375a32c04e74c72eba698e49734730` 不一致。该回执只提升公网只读可达性，当前 HEAD 对齐、同 SHA 生产资格、写入和恢复验收仍分别为 `NOT_RUN`、`UNKNOWN`、`NOT_RUN`。原始摘要见 `.publishing/tmp/iotsharp-online-readback-20261214/readback.json`，SHA-256 为 `0A007A94B5846A3D3A7D1767B662C5759B1AE46B7B3E11E4A527C64974BD0652`。

IoTSharp Online 回执展示过九模型合成对象，当前公网 metrics 和 readiness 证明了服务、关系预热、segment 可写、WAL 可写和只读观测。它可以支持以下限定结论。

- 关系表、时序、KV、对象和 MQ 至少有真实应用配置和历史运行路径。
- 文档、全文、向量和 Graph 在演示数据库中有合成对象或查询路径。
- 当前线上健康指标没有证明文档、全文、向量、对象、MQ 或 Graph 的全量 CRUD、容量、恢复、ANN 质量、Graph 语义或现场业务适用性。
- 内网 194 的 11 月历史候选仅覆盖特定时序封存、压缩、队列冷读和属性消费。遥测实时确认和积压见 [12 月 26 日现场核验](iotsharp-194-20261226.md)，两组证据分别绑定实际产物。
- 非现场执法流水线的真实运行可以作为关系、消息、对象、时序或缓存集成场景的外部业务证据。它不能自动证明 SonnetDB 的九模型通用合同。

## 升级为当前 HEAD 证据的条件

要把 IoTSharp Online 或内网 194 的历史运行提升为当前 HEAD 的 runtime/release/field 证据，必须在对应目标上完成同一 SHA 的构建或包/镜像对齐，然后保存：

1. source commit、包或镜像 digest、配置版本和机器身份。
2. 关系、时序、KV、文档、全文、向量、对象、MQ 和 Graph 的适用业务操作矩阵。
3. 正常、空、非法、取消、超时、强杀、重开和恢复场景。
4. 业务键、消息 offset、对象 checksum、查询结果和最终字段的逐项对账。
5. health、readiness、metrics、日志、资源指标和原始回执 SHA-256。
6. 未通过或未知的项保持 `FAIL` 或 `UNKNOWN`，不通过重复请求把未知结果改写成成功。

G1 账本格式见 [恢复证据账本](../design/recovery-evidence-ledger.md)。
