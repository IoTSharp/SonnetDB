# ROADMAP — SonnetDB 产品路线图

2026-12-30（Asia/Shanghai）以 [632d65ad](https://github.com/IoTSharp/SonnetDB/commit/632d65ad62c1c3fc4e507a7002d4d8739c40c1c8) 为 5.4.0 发布前基线。[5.4.0 升级说明](docs/releases/5.4.0.md) 记录 5.3.0 以来的兼容性修复、原生 RAG 摄取切片、消息与恢复增量。正式发布状态仍以 [GitHub Releases](https://github.com/IoTSharp/SonnetDB/releases)、NuGet 资产和候选 CI 读回为准。九种原生模型都有实现，整体成熟度仍为 `partial`，Graph 保持 `beta`。[综合审计](docs/audits/comprehensive-capability-audit-20261213.md) · [恢复与运行证据](docs/audits/comprehensive-capability-audit-continuation-20261214.md)

## 5.4.0 发布收口

5.4.0 的代码收口聚焦 VelaShell #954 影响的跨平台生命周期锁，以及 5.3.0 之后已经进入主线的 RAG 摄取、SonnetMQ 收件箱、回执恢复、关系 SQL 和依赖更新。`FileShare.None` 租约修复已覆盖 Core、SonnetMQ 和 ReceiptRecovery，并由 Windows 定向回归验证。

| 范围 | 当前状态 | 5.4.0 口径 |
| --- | --- | --- |
| 生命周期锁和 NFSv3 自锁 | ✅ | 已移除同句柄 `FileStream.Lock` 叠加。跨进程保证仍以目标文件系统实现运行时文件锁为前提。 |
| RAG 文档摄取与 layout | 🟡 | 已有多格式读取、layout、父章节上下文、持久派生缓存和移动正文复用。真实语料质量、真实模型、成本和人工写回仍按 M44 独立门禁。 |
| SonnetMQ 收件箱和格式 3 | 🟡 | 默认行为保持兼容。格式 3 需要空窗口、绑定组和新服务端，旧端拒读与回退步骤写入升级说明。 |
| 回执与离线恢复 | ✅ | 多表回执、未知状态核验和单批离线工具已进入主线。现场账本、物理掉电和固定硬件仍属于环境路线。 |
| 九模型与 Graph | 🟡 | 5.4.0 不把局部入口升级为生产就绪，Graph 继续保持 Beta。 |
| 正式发布门禁 | ⏳ | 本地 restore、格式、定向构建和锁回归完成后，还需同提交候选 CI、包消费者、标签、NuGet 和 GitHub Release 独立读回。 |

**当前优先交付代码。** [当前推进顺序](#当前推进顺序) 维护全仓编码队列。先做 P0-4 SQL 资源控制、P0-6 KV-LSM 和 P0-7 时序。构建、定向回归和提交前检查随代码完成。完整恢复矩阵、性能门槛、木垒备份和线上同版验收转入[独立验证里程碑](docs/roadmap-environment-validation.md#validation-backlog)。木垒日备份 FAIL 和线上版本不符继续保留。

2026-11-13 阶段结项覆盖 T1 默认整点恢复、KV G12 故障与真实旧端拒绝、全文消费者及统一预算，原始验证和未执行事项见 [代码阶段审计](docs/audits/capability-code-stage-20261112.md)。2026-11-11 全量核查和 GitHub 当日快照见 [路线审计](docs/audits/roadmap-audit-20261111/README.md)。

## 状态与证据口径

| 标记 | 实现/交付状态 |
| --- | --- |
| ✅ | 指定范围已实现且有匹配的适用证据；须注明范围，不能由局部扩大为整个产品。 |
| 🟡 | 部分实现；列出已实现切片和剩余代码合同。 |
| 🚧 | 正在实施/验收，有明确下一交付。 |
| 📋 | 对应增量尚未实施；已有底座另列，不把底座重新派单。 |
| ⏳ | 对应验证仍待执行，按该验证的独立状态记录。 |
| ❌ | 该次执行失败，保留版本、输入和原因。 |
| ⏸️ / ❓ | 明确暂停 / 证据不足，不能推断完成。 |

实现状态与验证结果分开：验证使用 PASS / FAIL / UNKNOWN / NOT_RUN / BLOCKED，均绑定来源、时间、源码或实际产物。旧报告是历史证据，不通过更新日期变成本轮 PASS。普通代码 issue 以完整实现和必要代码验证关闭；发布、上游合入、安装、固定硬件及现场问题按各自合同验收。**不给出把不同证据层相加的整体完成百分比。**

固定硬件、线上 Demo、现场生产、物理掉电、介质耐久和 168 小时/7 天长稳统一归入[环境与现场资格路线](docs/roadmap-environment-validation.md)。这些环境资格只阻断对应的 Demo/Preview/Beta/Production 或环境 issue，不阻断普通代码切片、协议合同、确定性进程强杀、损坏/满盘、旧格式拒绝和本地恢复回归。没有目标机、运行窗口或原始日志时保持 `NOT_RUN`/`UNKNOWN`；Demo 或生产日志只能证明其中实际记录的版本、时间窗、负载、故障和恢复结果。

## 九模型审计工作包

G0～G14 用来对照模型和能力归属。M42～M51 与专题编号保持原义。下表列出实现与验收范围，具体派工顺序见[当前推进顺序](#当前推进顺序)。KV-LSM 内部的 G 编号只在该专题内有效。

| 阶段 | 优先级 | 已有实现与工作范围 | 剩余合同与验收归属 |
| --- | --- | --- | --- |
| G0 | P0 | ✅ [十四项能力索引](docs/audits/fourteen-capability-evidence-index.json)已记录源码、时间、工作树摘要与五层状态，更新器和校验器已实现 | 快照按生成时的版本解读。未配置自动过期规则，新鲜度为 UNKNOWN |
| G1 | P0 | ✅ [恢复账本](docs/design/recovery-evidence-ledger.md)已支持重开、Core 异常、强杀和 TRX 导入。原审计三批分别通过 9、19、9 项 | ⏳ P0-2 完整故障矩阵与资源曲线、P0-1 木垒、P0-5 线上同版均转入独立验证。数据库、实例 MQ、身份配置、外部对象及派生状态分域验收 |
| G2 | P0 | 🟡 H02 队列及等锁保护。H03 覆盖主键 UPDATE、DELETE 预读及受限 INSERT 准备，符合条件的共享 LSM 主行在锁外编码 | 最终发布和共享恢复日志仍串行协调。正式性能门槛为 NOT_READY |
| G3 | P0 | 🟡 冷读、单作业与共享合并输出预算、目标文件系统余量检查及拒绝计数已实现 | L0 持续积压、历史文件回收和磁盘空间竞争继续推进。物理写放大与容量归独立验证 |
| G4 | P0 | 🟡 TTL、补录保护、窗口预览、段内时间切块和刷盘恢复整批预检已接入 | 跨段原子发布、历史分区迁移、分级保留与重复点顺序仍待实现。默认 ms、KeepAll 不变 |
| G5 | P1 | 文档 cursor、索引一致性、全文质量评测和大文档预算 | 语料哈希、Recall/MRR/NDCG、分页一致性和取消可复现 |
| G6 | P1 | 向量 filtered ANN、exact fallback、删除重建、Frame E2E 和 Recall@K | embedding profile、数据集、硬件、P95/P99 和质量阈值绑定 |
| G7 | P1 | 对象 multipart 强杀、checksum、version GC、外置卷和备份对账 | 大文件、空间不足、断点、恢复和权限记录完整 |
| G8 | P1 | MQ 实例快照、ACK/replay/DLQ、fsync 策略和跨模型 outbox/receipt | 明确 at-least-once，未知发布进入对账，不写 exactly-once |
| G9 | P1 | Graph Beta 索引维护、分页、权限、容量和外部语义对拍 | 继续标记 Beta，拒绝完整 GQL/Cypher/Neo4j 承诺 |
| G10 | P1 | CDC、流窗口、checkpoint、retract/upsert 和业务副作用边界 | 跨分区、远程、冲突和恢复状态分层记录 |
| G11 | P2 | .NET/C/Go/Java/Python/Rust/ODBC/VB6/PureBasic/WorkBuddy 按模型和操作分批取证 | 公开包、匹配 Server、版本、协议、取消、未知和重开逐项记录 |
| G12 | P2 | EF Core 最小真实 NativeAOT 应用及连接器 Frame/TLS/ALPN | 应用 AOT 与 Server AOT 分开，真实消费者和零警告分别验收 |
| G13 | P2 | M47 Web Admin、Studio、VS Code 共享合同和九模型工作台 | 逐页状态、权限、预算、恢复、安装和宿主旅程通过 |
| G14 | P2 | AI/RAG 三条业务旅程，质量、成本、删除、权限、恢复和人工写回 | 真实模型与真实数据通过，fixture 或 hash fallback 不计质量证据 |

<a id="当前推进顺序"></a>

## 当前推进顺序

每行按实际产品入口和对应代码回归结项。✅ 仅标记已交付的具体范围，右列仍需实现。资格测试延期期间不启用未校准的默认限额，也不改变持久化和恢复保证。

| 顺序 | 归属 | 已完成的代码 | 下一项编码工作 |
| --- | --- | --- | --- |
| 1 | P0-4 · G2 · [M42-H03](docs/design/m42-relational-hot-write-concurrency.md) | ✅ 完整主键 UPDATE、DELETE 预读。受限 INSERT 可锁外准备，共享 LSM 主行及非唯一索引可预编码，提交前复核在线索引和数据状态 | 🟡 独立表发布协调仍需覆盖共享事务日志、故障传播及 DDL 锁顺序 |
| 2 | P0-6 · G3 · [KV-LSM](docs/design/kv-lsm-storage-engine.md) | ✅ 冷读与合并预算、缓存隔离、[磁盘余量保护](docs/troubleshooting.md#后台合并保留磁盘余量)。L0 停写后有等待者时限频重试，并回收已解除引用的旧文件 | 🟡 持续空间竞争下的积压控制与历史文件回收，保留 journal 恢复边界 |
| 3 | P0-7 · G4 · [时序 T2/T3](docs/design/time-series-write-partition-duplicates-decisions.md) | ✅ 可选时间切块，启动先检查整批刷盘标记及候选段，再处理未完成发布 | 🟡 明确多段提交决定及旧端拒绝，继续旧段迁移、迟到写和分级保留 |
| 4 | G5～G10 · M43/M45 | ✅ 已有文档与索引查询、向量候选、分片对象、MQ 确认、图维护、CDC 与本地窗口 | 按模型补游标一致性、过滤回退、对象版本回收、消息回执、图分页和增量撤回。明确重试与业务副作用边界 |
| 5 | G11～G12 · V45-X01/X02 · M49 | ✅ #440 的指定排序已支持完整结果，#425 已有提交未知与对账基础 | 扩展端到端 pull 与背压、Frame/TLS、EF 最小消费程序、CAP 同组租约和 ACK。公开包和真实宿主单独验收 |
| 6 | G13～G14 · M44/M47/M48/M51 | ✅ 限定 Windows R1 Web、VS Code 0.4.2 与 MCP 43 个工具 | 接通九模型操作、授权与预算反馈，推进 Studio、VS Code、日志及 AI/RAG 的已规划旅程 |

[P0 验证排期与原始状态](docs/roadmap-environment-validation.md#validation-backlog) · [运行与现场证据](docs/audits/runtime-field-evidence-20261213.md) · [GH-Issue #398](https://github.com/IoTSharp/SonnetDB/issues/398) · [GH-Issue #399](https://github.com/IoTSharp/SonnetDB/issues/399) · [GH-Issue #402](https://github.com/IoTSharp/SonnetDB/issues/402)

关系 SQL 的 `DATE_TRUNC` 用于日期投影和分组。关系表提供分位数、样本方差和标准差、极差、众数、精确去重计数、直方图和 TDigest 摘要。Measurement 按 TAG、`GROUP BY time(...)` 或两者组合分组。各模型的输入类型、NULL、精度和预算规则见 SQL 参考。[SQL 聚合参考](docs/sql-reference.md#关系表聚合) · [GH-Issue #437](https://github.com/IoTSharp/SonnetDB/issues/437)

空 TAG、JSON 跳过坏点和 Workbench Preview 预算已有定向回归。#440 已交付受支持的普通 SQL 完整结果排序。现场重启与 OOM 因果由 ENV-05 按实际日志核实。[GH-Issue #438](https://github.com/IoTSharp/SonnetDB/issues/438) · [GH-Issue #440](https://github.com/IoTSharp/SonnetDB/issues/440)

## IoTSharp 数据库协作

✅ [查询合并版本](https://github.com/IoTSharp/SonnetDB/commit/2b2570fed1b2582324742ff7b08aa8febd8e5adf) 已接入稀疏时序的 time / TAG 时间轴和复合主键等值前缀加末列 IN 点查。[远程回归](tests/SonnetDB.EntityFrameworkCore.Tests/SonnetDbIoTSharpQueryTests.cs) 覆盖 EF 生成的查询计划、租户和设备隔离、单毫秒稀疏投影。

后续数据库工作统一在 SonnetDB 分配，IoTSharp 维护应用侧调用。以下条目沿用既有工作包，按增量实施。

| 归属 | 2026-12-15 编码进展与剩余工作 |
| --- | --- |
| G2 / G4 | ✅ [逐项回执、只读核对、确认、容量观测和有界清理](docs/iotsharp-receipts-and-latest.md) 支持重开及整库恢复。未知结果由业务凭证判定，应用侧接入由 IoTSharp 维护 |
| G8 | ✅ [MQ 发布对账、登记消费组、取消重读、按组死信去重及裁剪后位点恢复](docs/mq-high-level-client.md)。去重窗口有限，业务副作用仍需幂等 |
| G2 / G10 | ✅ 回执按库分实时和补算限制请求数及在途字节，补算可选限制每秒新点数。WAL、磁盘和后台资源仍共享，实际隔离效果见[后期验证排期](docs/roadmap-environment-validation.md#validation-backlog) |
| G4 | ✅ [GetLatestPoints](src/SonnetDB.Core/Engine/Tsdb.LatestPoints.cs) 和 [远程 latest](docs/iotsharp-receipts-and-latest.md#多字段最新值) 共享读视图，按字段返回独立时间戳和值 |
| G2 / G4 | 🟡 无 FIELD 依赖的宽表时间轴分批归并，集中重复点逐点响应取消。显式多 FIELD、聚合读取预算与单字段 KeepAll 计数边界保留 |

## 已完成切片与必须保留的缺口

| 范围 | 已核实且不重做 | 尚未完成 |
| --- | --- | --- |
| KV-LSM K1～K8 | 原 K7 功能及本阶段真实旧二进制拒绝、43 项迁移 I/O 故障、迁移/回滚持久阶段恢复、严格 pin 回收代码验证完成；新增 MANIFEST v2 写者屏障 | 代码侧继续补负载工具。原规模、随机 200 轮、固定硬件、物理掉电和 168 小时转入[环境路线](docs/roadmap-environment-validation.md)。混合布局继续 journal，全量 Count 和 TTL 统计仍需扫描。 |
| 时序 T1 / T2 / T3 | 默认整点恢复覆盖公共 Tsdb、catalog、WAL、checkpoint、Flush、备份、升级及降级拒绝。全局 TTL 已处理跨段补录、墓碑预算和长时间换算。可选重复点策略覆盖当前 MemTable 和 WAL 回放 | T2 分区和分级 TTL、跨段和历史重复点策略、按库精度和环境资格分别验收。旧 v1 部分提交保留原有重放语义。 |
| 全文消费者、预算与块读取 | 10,003 条同语料跨端对拍、独立本机消费者、单请求完整预算、按块读取及有界缓存已有实现和对应测试 | 公开新版 NuGet 消费、真实外部远端、百万级语料和跨请求并发成本待验。跨页仍按既有查询合同工作。 |
| 大结果排序与分批迁移 | #440 已实现直接 measurement 多序列时间归并和直接关系表外排。适用嵌入式及远程入口支持完整结果流式消费。#439 已实现 Legacy/LSM 主键游标分批迁移与确定性强杀恢复。 | 非适用查询形态的端到端有界读取、共享资源归属仍在 V45-X01/X02 与 M49。目标机上的实际大表迁移、物理满盘、长稳和现场重开进入验证里程碑。[排序合同](docs/design/sql-bounded-order-by.md) · [迁移合同](docs/sql-primary-key-migration.md) |
| KV 有序快照与关系在线索引 | #464 合入 Core 有序快照 API，从严格升序唯一键创建新 LSM keyspace，保留 TTL。关系在线索引已修正持久 catalog 发布并增加重开回归。 | #464 合并提交自动 CI 已通过，专用消费者和原规模证据待取。在线索引回归本轮未重跑。[PR #464](https://github.com/IoTSharp/SonnetDB/pull/464) · [CI](https://github.com/IoTSharp/SonnetDB/actions/runs/47400157484) · [在线索引修复](https://github.com/IoTSharp/SonnetDB/commit/8ec3ad75) |
| 图片向量检索 | 直接摄取可配置仅保存索引和元数据。SigLIP2 增加 CPU 线程与空闲自旋配置。此前隔离原型有四条各类样本及生命周期和强杀续跑回执。 | 原型证据绑定早期源码。木垒 ARM64、实际 TOLNSD 联调、规模与质量仍待对应证据。[实现](https://github.com/IoTSharp/SonnetDB/commit/be0d05cc) · [隔离验证](docs/audits/mulei-image-vector-feasibility-20261201.md) |
| 时序 Flush、Compaction 与 SonnetMQ 恢复 | 源码限制密封 MemTable 数量，逐桶编码合并段，并在 SonnetMQ 目录段回放时跳过正文，冷读时按索引载入 | 按同语料测量重启峰值和尾延迟，分别覆盖故障恢复、混合负载和固定硬件。证据入口见 [CHANGELOG](CHANGELOG.md#unreleased)。 |
| 性能现状 | 历史10万条/1KiB匹配测量中写后快照 P99 从4627.6降至2.5 µs | 同测量缓冲随机写吞吐63917→46825 ops/s，分配1241→3537 B；不能声称全面变快。这些数字绑定原测量源码，非本轮 HEAD 新测。 |
| Provider / MCP | Provider 已有迁移、JSON、OwnsMany、编译模型与受支持的远程 DML 批处理。主线补齐 #461 默认事务迁移脚本、#462 自引用外键删表和 #463 嵌套 JSON 对象投影，并包含 #425 的远程事务取消、提交未知与对账基础。主线 MCP 提供 43 个工具。 | EF 最小真实 NativeAOT 应用保持待验。#425 继续验证两个完整 IoTSharp 进程竞争、回滚与业务对账，公开包及匹配镜像单列。WorkBuddy 宿主按 M51 验证。[GH-Issue #396](https://github.com/IoTSharp/SonnetDB/issues/396) · [GH-Issue #425](https://github.com/IoTSharp/SonnetDB/issues/425) |
| M47 Preview 1 与 VS Code | candidate12 / 4.5.0-preview.1.12 的限定 Windows R1 Web 放行、发布与独立回读已归档。VS Code 0.4.2 已有独立版本，Webview 内嵌 Web Admin 并提供 Copilot 只读 SQL 工具。 | Studio 当前候选、VS Code 剩余宿主旅程、三面正式候选与九模型专用动作分别验收。 |
| M44 / M45 / M46 | RAG/任务底座、TAG/time分组及后续HAVING、sketch守卫、Int64 RLE/raw与v7拒绝已有切片 | 真实AI质量、通用增量SQL/撤回、完整自适应编码与原规模成本仍未完成。 |
| M48 / M50 | 规划、复用入口与验收合同存在 | 日志R1与时序每库ms/us/ns尚未交付；关系日期100ns不是时序ns。M48-L20B、M50-T30B的固定硬件/现场/168小时转入[环境路线](docs/roadmap-environment-validation.md)。 |
| 九模型与五项平台能力 | 每域有源码入口和部分自动化证据，详见[能力索引](docs/audits/fourteen-capability-evidence-index.json) | 整体仍 `partial`，Graph 保持 `beta`。源码入口和局部测试不等于真实服务、公开包、固定硬件或生产就绪，没有新增证据支持“默认物理掉电绝不丢数据”。 |

历史候选/执行队列已移到[整理前快照](docs/audits/roadmap-audit-20261111/previous-active-queues.md)。M0～M51、子路线及工作包完整覆盖见[里程碑总索引](docs/roadmap-total-milestone.md)和[机器清单](docs/audits/roadmap-audit-20261111/inventory.json)；历史失败、原始收据和已批准范围保留。

## 完成判定

1. 代码必须存在且由真实产品入口调用；原型、未调用类型和文档计划不算功能交付。
2. 实现合同、本地回归、真实服务、真实模型和远程发布分别记录；固定硬件、Demo/现场、物理掉电、长期运行和安装资格统一按[环境路线](docs/roadmap-environment-validation.md)记录，一个层级的 PASS 不升级其它层级。
3. 新增工作统一为 `📋 planned`。`M44-Axx`、`M45-Cxx`、`M46-Sxx`、`M47-Pxx`、`M48-Lxx`、`M49-Cxx/Rxx/D01/F01`、`M50-Txx`、`M51-Wxx`、`V45-Xxx` 是规划 ID，不是已创建的 GitHub issue 或 PR。既有内部 `#N` 与外部 `GH-Issue #N` 保持区别。
4. P0 为基础合同与优先交付，P1 为本版深化与验收，P2 为条件候选；只有明确必选范围参与 4.5 完成判定，条件项未经独立评审不成为版本承诺。
5. 正式质量、性能与资源阈值在独立验证里程碑绑定语料、版本、机器和基线，在独立候选测量前冻结。未校准保持 `NOT_READY`，缺环境证据保持 `NOT_RUN/UNKNOWN`。默认启用与性能承诺仍受原验收合同约束。
6. Core 保持 Safe-only、零第三方运行时依赖、source-generated JSON、Native AOT/trim 零相关警告及 public API 中文 XML 文档。API/帧保持兼容；新落盘格式必须版本化、拒绝不兼容旧 writer，提供迁移或明确拒绝及恢复方案。SQL 名称遵守 GH-Issue #211。

历史完成范围见 CHANGELOG。实现范围已关闭、外部资格待执行的事项可直接查阅独立验证里程碑。

## 4.5 目标与范围

**把九模型从可组合的数据能力推进到有真实效果、有资源边界、可恢复的 AI 与分析应用底座。** 应用覆盖工业诊断、业务经营分析、文档知识与资产检索；工业是重点场景，产品保持通用多模型引擎定位。

本版必选范围包括 M44-A01～A07、M45-C01～C09、M46-S01～S09、M47-U01～U09、V45-X01～X06、X08，以及 V45-X09 的 M42-H01～H07A。H07B 独立登记环境资格。M44-A08/A09、M45-C10、M47-U10、V45-X07 是条件项。M44-A10 是后续候选。每包围绕单一交付实施。

M48 已纳入后续增量路线，R1 代码候选为 L01～L20A，环境资格为 L20B，L21～L24 为条件项；它复用本版底层合同，但不改变上述 4.5 必选集合。M48 的版本/平台/负载由 L01 冻结，现场/固定硬件/长稳与发布时间按[环境路线](docs/roadmap-environment-validation.md)独立记录，不以“单机”降低可靠性、权限、预算或恢复要求。

本版不纳入 TsFile 适配、导入导出或替换持久格式。参考其它产品机制后按 SonnetDB 当前存储、类型、事务和嵌入式边界独立改进，不以复制语法、算法数量或商业功能清单作为完成条件。完整分片集群、九模型分布式事务、任意外部副作用 exactly-once、完整 SQL/GQL/S3 兼容均不由本路线自动承诺。

M49 按用户确认拆为原生 Frame 远程与托管/AOT 嵌入式两条线；首批只做九模型数据访问，其它平台能力后续，允许分批正式发行。C01 冻结每批语言/64位平台/操作和适用门槛，不等待整个目标矩阵；复用 V45-X01/X02、M46 的预算与有界合同，不降低既有4.5引擎门槛或重开已发布预览。VB6/PureBasic 仅远程，Java8兼容，不保留旧 SDK/API/ABI 兼容层；外部对象存储后端仍暂缓。

### 代表产品研究与采纳原则

按产品家族覆盖主流关系、分析、时序、文档、缓存、搜索、向量、图和持续计算产品。官方来源、版本/商业边界及未核实项写在专题中；不声称穷尽所有产品或已完成同条件性能对照。

| 产品家族与代表 | 学习机制 | SonnetDB 采纳方向 |
|---|---|---|
| PostgreSQL / MySQL / SQLite | 聚合类型/NULL、事务/WAL、快照、统计及代价可见性 | 精确语义、资源指标与恢复；不复制全部方言，未取得正文的项保持待核。 |
| DuckDB / ClickHouse | 批执行、聚合 state、并行合并、统计跳读与列式成本 | 在 M33/M41 深化，兼顾嵌入式及多模型并发。 |
| TDengine / IoTDB / TimescaleDB | 设备/维度分析、时间函数、rollup、迟到修正与持续聚合 | TAG 分组扩展为通用聚合/增量计算，区分静态属性与观测。 |
| InfluxDB / QuestDB / VictoriaMetrics / DolphinDB | 窗口、ASOF、采样/填补与流聚合资源取舍 | 逐项核对已有函数；内存态流聚合不等同持久 event-time 计算。 |
| ArcticDB | 面向分析用户的数据批读写、类型/版本可见性、时间/列裁剪及原生处理 | M49 将体验推广到全部已实现连接器，复用 M41/M42/M46；现有 schema/稀疏/编码不重做，外部对象存储暂缓。 |
| Flink / Materialize / RisingWave | merge/retract、event time、检查点与增量物化 | 复用 M43 任务/投递，首批限定可证明等价的 SQL 子集。 |
| MongoDB / Redis | 管道聚合、索引、持久性取舍与状态 | 文档/KV/MQ 参与应用，不伪称跨模型原子事务。 |
| Elasticsearch / Qdrant / Weaviate / pgvector | 混合召回、过滤、重排、相关性与向量工作集 | 延续 M35/M36 的索引与 RRF，强化真实语料、ACL、删除同步。 |
| Elasticsearch / Logstash / Kibana / OpenTelemetry Collector | 可靠采集与处理、倒排/统计列分工、数据流滚动、固定视图分页、日志探索与规则状态 | M48 复用九模型和 M43/M45/M47 形成单机日志旅程；先验证通用 HTTP 接入，不承诺完整 Elasticsearch/Kibana/OTLP 兼容。 |
| Neo4j GraphRAG / TDgpt / IoTDB AINode / pgai | 图证据、时序推理、模型调用与版本 | 已有预测/RAG/GraphRAG/provider 推进到受治理应用。 |
| Snowflake Cortex / Databricks 等 AI 平台 | 质量/成本、批量推理、评测与应用闭环 | 学习治理与旅程；托管商业功能不算开源引擎现状。 |
| dbx / Tabularis / DBeaver / DataGrip / pgAdmin / Compass / RedisInsight / Kafka UI / MinIO Console / Neo4j Browser | 统一 Explorer、SQL/Notebook、结果平面、模型专用工作台、MCP/插件和发布分发 | 由 M47 统一三面工作台；复用交互语义与安全边界，不复制通用多库协议或商业功能清单。 |

来源与选择理由见 [AI 专题](docs/design/sonnetdb-45-ai-applications.md)、[聚合专题](docs/design/sonnetdb-45-aggregation-continuous-compute.md)、[存储专题](docs/design/sonnetdb-45-storage-performance.md)、[M47 统一管理工作台专题](docs/design/m47-unified-management-workbench.md)、[ELK 分析](docs/design/elk-single-node-capability-analysis-20261016.md)、[M48 详细设计](docs/design/m48-single-node-log-event-analytics.md)和 [M49 连接器专题](docs/design/m49-connector-analytics-bounded-batches.md)。采纳代码前逐组件核查许可：TDengine AGPL 核心不可直接搬入继续只标 MIT，其他许可也保留相应声明，不从 SDK 许可推断全产品许可。

## 里程碑总览

| Milestone | 主题 | 状态 | 剩余工作 / 版本归属 |
|---|---|---|---|
| 14 / 27 | Copilot、AI/Agent 数据访问与治理 | 🚧 | 真实 provider 质量/成本、双网与 Studio 实机；Agent Framework 迁移单独评估，自研 CopilotAgent 不改称已基于该框架。 |
| 19 / 25 | 时序与文档容量 | ✅ 容量工具 | 已有容量 runner/verifier 和文档。四档时序、百万/千万文档和目标环境恢复由 ENV-01/02 独立验收，MongoDB 参考对拍按 M20 场景合同核对。[验证里程碑](docs/roadmap-environment-validation.md) |
| 20 | 多模型 Parity | 🟡 / 候选资格单列 | harness、适配器及 CI 已有。2026-11-24～30 UTC 历史 scheduled 窗口 READY 7/7，同候选 light/full 仍按发行合同验收。[验证里程碑](docs/roadmap-environment-validation.md#当前状态) |
| 29 | Studio 安装与宿主 | 🟡 | 安装/生命周期代码与候选脚本按能力路线；干净 Windows、Demo/现场安装与运行资格转入[环境路线](docs/roadmap-environment-validation.md)。 |
| 35 | 语义内容与多模态检索 | 🚧 | 真实质量、模型换代/回滚、删除同步、容量与硬件；持久摄取/provider 基础不重做。 |
| 36 | 九模型易用性 | 🚧 | 完整真实旅程、远程 parity、取消/恢复、对象分页与 MQ 实例恢复。 |
| 39 | SQL 触发器生产观察 | ⏳ 环境资格 | 已有触发器 v2 和本地恢复切片。混合 DML、deferred/outbox 尾延迟及长期 SLO 归 ENV-04/05。 |
| 40 | 原生属性图 | 🟡 / Graph Beta | Graph API/evaluator/本地恢复按能力路线；外部对拍、容量、AOT、Couplet、掉电和长期 gate 统一见[环境路线](docs/roadmap-environment-validation.md)。 |
| 41 / 42 | 规划器与九模型性能 | 🚧 | 全链路有界读取、总资源预算、页/I/O 成本和本地冷启动按能力路线；固定架构、Demo/现场和168小时转环境路线。 |
| 43 | 十四能力与生态发布收口 | 🚧 | 远程 CDC/schema/冲突、恢复、业务副作用边界、完整旅程及原始报告。 |
| **44** | **AI 应用与可治理推理** | **🟡 / 🚧** | 预测/异常、证据 RAG、模型治理、可恢复推理任务与真实效果门禁。 |
| **45** | **聚合与持续计算深化** | **🚧** | 扩展分组支持矩阵，补通用state、更新删除修正、增量物化/rollup与批流等价。 |
| **46** | **存储编码与执行成本优化** | **🟡** | 编码策略、整数/高熵回退、范围解码、统计精度及存储成本。 |
| **47** | **统一数据库管理工作台与三面发布** | **🟡 / Web Preview 1、VS Code 0.4.2 已交付各自范围** | 继续完成 Studio 当前候选、VS Code 剩余宿主旅程，以及正式版共享合同、九模型权限/预算/恢复、AI/MCP 和逐页矩阵。 |
| **48** | **单机日志与事件分析** | **📋 planned** | 独立增量 R1：L01～L20A 覆盖接入、检索/统计、容量、生命周期、Web 排障与告警候选；L20B固定硬件/现场/168小时转环境路线；L21～L24为条件项。 |
| **49** | **连接器/嵌入式拆分、九模型访问与有界批处理** | **🟡 / 🚧** | C01 范围冻结完成；SQL Execute、raw多帧和typed KV四操作已有真实h2c/候选消费切片。其余14包有部分或未实施范围，九模型typed、TLS/ALPN、新语言传输及新包矩阵继续验收。 |
| **50** | **时序时间戳精度与无损时间链路** | **📋** | T01～T27/T30A为能力候选；T28/T29/T30B/T32的固定硬件、长稳、现场授时和环境资格见[环境路线](docs/roadmap-environment-validation.md)，现有measurement仍ms。 |
| **51** | **WorkBuddy 生态集成与 SonnetDB 全生命周期闭环** | **🚧 基线已有 / 后续 📋 planned** | 已有0.2.0连接器/Skill、主线43工具与历史资料/Docker分层证据；0.2.0平台解析、真实宿主、运维执行、独立Skill/专家/Buddy应用及按批审核发布待做，详见 [M51](#milestone-51)。 |

M22 保持上层应用候选；样例验证通用合同，行业规则不直接内置引擎。M0~M13、M15~M18、M21、M23/M24/M26/M28/M30~M34/M37/M38 及其它完成代码范围只在 CHANGELOG 追溯。

## Milestone 44 — AI 应用与可治理推理

复用已有 `forecast(linear/holt_winters)`、`anomaly(zscore/mad/iqr)`、`changepoint(cusum)`、在线 chat/embedding provider、显式 ONNX profile、持久摄取、Hybrid/RRF/重排、typed MCP，以及知识图谱/GraphRAG 上层合同与 typed SDK 投影。增量是应用效果与可治理推理，不把已有实现重新包装为新功能。

### 九模型如何支撑 AI

| 模型 | 应用角色 | 必须验证的边界 |
|---|---|---|
| 时序 | 趋势、预测、异常、变点与时间特征 | 时间切分防泄漏、缺失/乱序、基线、误报及区间校准。 |
| 关系 | 业务实体/指标、标签反馈与特征元数据 | 类型/SQL、权限、血缘；模型结果不隐式执行业务写操作。 |
| KV | 热状态、幂等键、缓存与 feature lookup | TTL/模型/ACL 进入缓存键，原子性范围和恢复明确。 |
| 文档 | 知识、标注、结构化输入与结果 | 更新/删除/TTL 同步、出处和 schema 可追踪。 |
| 全文 | 关键词与精确证据召回 | analyzer、语言、ACL 与相关性，不仅测返回命中。 |
| 向量 | 语义召回与相似样本 | profile/维度/版本、过滤 Recall、重建与回滚。 |
| 对象 | 原文、多模态内容及模型资产 | checksum、大文件/Range、出域与删除引用。 |
| MQ | 推理/重建触发、结果与告警 | 至少一次、稳定身份、背压、offset 与实例恢复。 |
| 图 | 关系、路径证据与影响传播 | 有界遍历、出处/权限/时间、无证据拒答，Graph Beta 继续公开。 |

### 工作包

| ID | 状态 | 优先级 / 范围 | 增量交付 | 依赖与退出条件 |
|---|---|---|---|---|
| M44-A01 | 🟡 | P0 必选 | 模型/profile、版本和输入输出增量合同 | 延续 M27/M35；维度/版本/能力不匹配拒绝，切换可回读/回滚。 |
| M44-A02 | 🟡 | P0 必选 | 权限、出域、时限、成本/并发预算及追踪 | 接 V45-X02；未授权数据不入检索/prompt，缓存不跨 ACL/模型。 |
| M44-A03 | 🟡 | P0 必选 | 时序预测、异常及诊断应用 | 复用算法，接 M45 分组；独立测试集对照 naive/seasonal 基线，验证误报/不规则采样。 |
| M44-A04 | 🟡 | P0 必选 | 有出处的混合检索与证据回答 | 复用 RRF/重排；真实召回、引用支持率、无证据回答及删除同步。 |
| M44-A05 | 🟡 | P0 必选 | 可恢复的有界批量推理任务 | 复用摄取/M43；checkpoint、结果幂等、取消/恢复、积压及外部未知结果。 |
| M44-A06 | 🚧 | P0 必选 | 真实模型/应用评测与发布 profile | 质量/延迟/成本/版本可复算；hash fallback/tiny fixture 仅作合同证据。 |
| M44-A07 | 🚧 | P0 必选 | 工业诊断、业务分析、知识/资产助手三条旅程 | 嵌入式和真实 Server/SDK/MCP，覆盖九模型职责、权限/删除/失败/重开及批准写回。 |
| M44-A08 | 📋 | P1 条件 | provider 原生流式及中断/预算 | 部分现有 provider 为完整响应；先对拍能力发现、首 token、取消、成本及续流。 |
| M44-A09 | 📋 | P1 条件 | 有界 GraphRAG 证据扩展 | M40 适用 gate；真实对照收益，不足时降级、不编造路径。 |
| M44-A10 | 📋 | P2 后续 | 高级离线/多模态/自适应模型候选 | 有任务、资产许可及质量/内存证明再单项纳入，不承诺训练平台。 |

逐项设计与评测见 [M44 专题](docs/design/sonnetdb-45-ai-applications.md)。应用评测不关闭 M27 双网或 M35/M40 底层容量门禁。

### RAG 文档摄取与资产检索下一阶段

2026-12-30 起，SonnetDB RAG 按自己的原生体系推进。外部项目只提供机制参考，不引入 RAGFlow、MinerU 或其它项目的运行时、专用中间格式和整套服务栈。详细数据合同、执行顺序和退出条件见 [SonnetDB 原生 RAG 体系与实施合同](docs/design/sonnetdb-native-rag.md)。以下规划项代表实际待实现或待验收范围，不代表已经创建 issue、PR 或已经交付。

#### SonnetDB 原生 RAG 体系

```text
源对象 → 文档快照 → 结构化内容节点 → 检索投影 → generation 发布
       → RagSearchPlan → 混合召回/重排/父上下文 → EvidenceSpan
       → 有界多轮检索 → 带证据的回答或明确拒答
```

体系必须保持以下边界。

- 原始证据是事实来源，检索投影和知识编译结果都是可重建派生数据。
- 结构节点、父上下文、表格行、证据范围和知识工件共享同一来源身份。
- 权限、generation 和资源预算在召回及模型输入构造前生效。
- 模型只能生成候选查询或候选派生内容，不能扩大授权集合、修改来源身份或伪造引用。
- Core 保持 Safe-only、NativeAOT 兼容和零第三方运行时依赖。
- 复杂工件质量不足时回退原始全文、向量和混合检索。

| ID | 状态 | 优先级 | 实际交付 | 退出条件 |
|---|---|---|---|---|
| **M44-A11** | 📋 planned | P0 | 表格以行级向量为主要检索单元，表格标题、章节路径、表头和首列身份进入行上下文，单元格保留页、表、行、列引用。对比整页、单元格和行级三条路径 | 真实 token、费用、向量数、Recall@K、引用准确率和混引率均有回执，旧整页路径保持兼容 |
| **M44-A12** | 📋 planned | P0 | PDF 多栏、页眉页脚、脚注尾注、目录、浮动对象、文本框和跨页表格的有界阅读顺序，输出结构节点和回退诊断 | 固定版面样本顺序可回读，来源定位不丢失，证据不足时保留原顺序，取消和超时有测试 |
| **M44-A13** | 📋 planned | P0 | 建立授权工程手册、参数表、检修规程、设计说明和图纸文字评测集，统一记录质量、成本、资源和失败原因 | 真实 provider、真实 token、真实费用、真实引用和真实失败案例独立留证，fixture 不再代替生产结论 |
| **M44-A14** | 📋 planned | P1 | 先完善 Visio 语义引用，再分别评估 DWG、DXF、DGN 的只读解析，记录图幅、比例、单位、图层、布局、块、文字、标注、标题栏和实体身份 | 真实样本、许可证、NativeAOT、跨平台、恶意文件预算和外部引用边界完成评估。转换成 PDF 不计为 CAD 支持 |
| **M44-A15** | 📋 planned | P1 | 把文档、表格、PDF、CAD、OCR、引用、权限、删除、重开、恢复、NativeAOT 和许可证纳入统一质量报告 | 报告能够区分源码、fixture、真实服务、发布物和现场证据。权限泄露目标为零 |
| **M44-A16** | 📋 planned | P0 | 在现有快照和来源位置之上增加文档、页、章节、段落、表格、行、单元格、图片和图纸实体的结构化内容节点 | 节点身份带 database、stream、generation、document、sourceHash 和权限边界，更新、删除和回滚不产生悬空节点 |
| **M44-A17** | 📋 planned | P0 | 增加全文、向量、关键词、自动问题、摘要、元数据和事实候选投影，新增可复算的 `RagSearchPlan` | 过滤在召回前生效，投影能回指原始节点，parser/profile/model/projection 变化能够失效和重建 |
| **M44-A18** | 📋 planned | P0 | 增加 `EvidenceSpan` 和 `ClaimEvidence`，让参数、步骤、事实、摘要和回答逐条回指原文范围 | 文本更新、删除或权限变化后旧证据失效。无证据内容不得进入有出处回答 |
| **M44-A19** | 📋 planned | P1 | 增加文档导航树、章节摘要、PageIndex 类导航、原子事实、术语表、时间线和设备关系等版本化编译工件 | 工件可增量编译、回滚、删除和重建，质量低于原始检索时自动回退 |
| **M44-A20** | 📋 planned | P1 | 增加有界 `RagSearchRound` 状态机，支持查询分类、子查询、证据合并、充分性判断和无证据拒答 | 最大轮次、模型调用、prompt token、候选数、时限、取消、超时和失败都能回读，首版不执行数据库写入 |
| **M44-A21** | 📋 planned | P1 | 在解析快照缓存和移动段落向量复用之上增加投影、向量和编译工件缓存，支持可恢复的文档级和数据集级任务 | 缓存绑定源版本、解析版本、profile、model、projection 和权限。旧任务不能覆盖新 generation，缓存故障不影响已发布结果 |
| **M44-A22** | 📋 planned | P1 | 将同一套 profile、权限、generation、预算、SearchPlan、EvidenceSpan 和工件合同接入 Server、CLI、SDK 和 MCP | 同一 generation 的读取结果一致，JSON 使用 source-generated context，NativeAOT 和 trim 不增加警告 |

#### 实施顺序

1. 先做 M44-A11、M44-A12、M44-A13，解决表格成本、复杂版面和真实质量基线。
2. 再做 M44-A16、M44-A17、M44-A18，建立结构节点、检索投影、SearchPlan 和证据范围。
3. 接着做 M44-A21，扩展解析缓存、移动段落复用和可恢复编译任务。
4. 然后做 M44-A19，先实现确定性导航树，再选择摘要、事实和跨文档工件。
5. 在有真实质量收益后做 M44-A20，增加有限多轮检索和无证据拒答。
6. 通过 M44-A22 接入所有正式入口，再按 M44-A14 和 M44-A15 做 CAD、发行和生产边界验收。

每个实现 PR 只关闭一个可审查切片。只有代码、适用测试和证据门禁全部完成后，规划项才能从 `planned` 变为 `implemented` 或 `verified`。

CAD 范围继续保持只读合同。默认不执行脚本、不加载外部引用、不解析网络路径、不写回原图。图纸预览、OCR、几何实体和原生文字分别记录证据层。

## Milestone 45 — 聚合与持续计算深化

覆盖关系、measurement、文档可适配数据及增量，不限设备分析。复用 M31 类型、DISTINCT 子集、时间函数、M33 下推/sketch、M37 全量物化、M41 GROUP BY spill 和 M43 持久滚动/滑动/会话窗口。首批TAG/time分组已归档，通用列/扩展表达式分组矩阵仍待补；有 `Merge` 不代表可撤回，持久数值窗口拒绝坏值/NULL 也不自动等价 SQL 忽略 NULL。

| ID | 状态 | 优先级 / 范围 | 增量交付 | 依赖与退出条件 |
|---|---|---|---|---|
| M45-C01 | 🟡 | P0 必选 | 扩展已交付 TAG/time 分组的支持矩阵，统一类型、NULL、空集、溢出与名称边界 | 已有 HAVING、复合投影、排序分页、Int64 mode 和 #437 受支持关系统计聚合。剩余预算及完整类型/空集统一继续推进。[十任务验收](docs/audits/implementation-batch-01-20261015.md) · [GH-Issue #437](https://github.com/IoTSharp/SonnetDB/issues/437) |
| M45-C02 | 📋 | P0 必选 | 版本化聚合 state 与 Add/Merge 复用 | 分别声明结合/交换/顺序敏感性；COUNT/SUM merge 不冒称幂等，投递去重在输入身份层。 |
| M45-C03 | 📋 | P0 必选 | 支持源的 before/after、retract、更新/删除修正 | 非可逆 MIN/MAX/sketch 有界重算或拒绝；缺 before-image 不静默按追加处理。 |
| M45-C04 | 📋 | P0 必选 | 有限 SQL 的增量物化/rollup 与有界回填 | 复用 generation/位点/调度；快照增量无缺口、失效重算、原子发布与依赖变更。 |
| M45-C05 | 📋 | P1 必选 | SQL 批流窗口及分区 event-time 推进 | 复用窗口；乱序/迟到/idle、水位回退/关闭及回填可对拍。 |
| M45-C06 | 🟡 | P1 必选 | 精确/近似分位、distinct/sketch 准确性和资源 | 已有 Int64 distinct_count 与旧 HLL 回退、关系精确去重和 TDigest 近似分位。剩余为完整误差、merge、偏态、种子及资源矩阵。[GH-Issue #437](https://github.com/IoTSharp/SonnetDB/issues/437) |
| M45-C07 | 📋 | P1 必选 | 时间加权、率、积分、采样/填补边界和 state | 核对已有函数；边界点、重复时间、counter reset、缺失及最大跨度。 |
| M45-C08 | 🟡 | P1 必选 | 聚合 state 预算、落盘及恢复 | 已有 TDigest/HLL/Histogram 状态守卫，#437 的关系统计状态已计入查询预算。高基数准入、spill/V45-X02、取消/磁盘满及完整恢复分别验收。 |
| M45-C09 | 📋 | P0 必选 | 批流、内存/落盘、跨端对拍和观测 | 同事件日志离线/增量等价；重投/更新/删除/重开，计数精确、浮点误差有声明。 |
| M45-C10 | 📋 | P2 条件 | ROLLUP/GROUPING SETS、扩展窗口与 ASOF | 真实查询驱动单项选择；CUBE/count/state/change windows/ASOF 不全部默认纳入。 |

冻结首批源、AST、聚合及变更种类；不支持的 JOIN/递归/UDF/事务在计划阶段拒绝。M45 负责计算语义与状态，M43 负责运输、位点、订阅及任务生命周期。详见 [M45 专题](docs/design/sonnetdb-45-aggregation-continuous-compute.md)。

## Milestone 46 — 存储编码与执行成本优化（压缩深化）

M46 把现有可选 codec 收敛为可验证的自适应压缩路线：一级按类型做无损编码，二级按 Block 选择可选的通用压缩，编码膨胀时回退 raw，并同时测量完整物理文件成本、解码工作量、读写放大和恢复代价。当前 `SegmentWriterOptions` 的时间戳和值编码默认均为 `None`；现有 V2 为 Timestamp delta-of-delta + ZigZag varint、Float64 简化 Gorilla XOR、Boolean RLE、String 字典；2026-11-05 GH-Issue #367 增加显式 Int64 的独立v7 RLE及raw回退，旧V2 Int64仍为raw 8B，详见[实际文件与恢复审计](docs/audits/issue-367-20261105.md)。Vector/GeoPoint仍raw，WAL仍是逐条原始payload + CRC。v6起已内嵌HNSW/sketch；mmap仍有复制，解码缓存按reader设置，共享HNSW缓存及KV I/O预算另有实现。不能把此切片当作S02/S09完整交付，或把可选编码、局部压缩率、mmap与局部额度写成默认压缩、zero-copy或进程总内存上限。

| ID | 状态 | 优先级 / 范围 | 增量交付 | 依赖与退出条件 |
|---|---|---|---|---|
| M46-S01 | 📋 | P0 必选 | 冻结真实语料、Block 大小、raw/legacy V2/候选 Auto、持久性与收益门槛 | 同一 commit、硬件、配置下记录 payload、header、字典、checkpoint、index、CRC、HNSW/sketch、WAL 和临时文件；默认是否切 Auto 由完整证据决定。 |
| M46-S02 | 🟡 | P0 必选 | 完整 Int64 自适应编码：RLE、ZigZag/delta、delta-binary-packed/FOR、bit-pack 与 raw fallback | 覆盖完整 Int64 值域、差分溢出、counter reset、重复、乱序、随机高熵和 Block 边界；保留 v6 `DeltaValue` 的 raw Int64 含义，不偷改旧标志。 |
| M46-S03 | 📋 | P0 必选 | Float64 canonical Gorilla window reuse 与 Boolean RLE/bit-packing hybrid | 保留 NaN 位模式、±0、Infinity；高熵浮点和交替/随机 Boolean 必须可回退；CHIMP/ALP 只作为有同语料证据的候选，不默认量化或有损压缩。 |
| M46-S04 | 📋 | P1 必选 | 有界 String dictionary、bit-packed index、稀疏 presence 与大值回退 | 字典条目数、总字节和构建工作集有上限；Unicode、空串、NULL、缺失、false/零值分开；超预算回退或拒绝，不截断、不合并语义。 |
| M46-S05 | 📋 | P1 必选 | Timestamp 自适应编码、restart checkpoint、分块与范围解码 | 在 delta-i、delta-d、RLE、Simple8b/bit-pack、varint、raw 之间按完整成本选择；窄读、跨 checkpoint、全扫描分别测实际 I/O、CPU、分配和读放大。 |
| M46-S06 | 🟡 | P0 必选 | 统计跳读精度 guard | 2026-10-15 对 Int64 distinct_count 拒用旧 double 来源 HLL 并扫描原块；其它统计精度、剪枝差分及旧段回读继续逐项验收，必要时关闭不安全快路径。 |
| M46-S07 | 📋 | P1 必选 | 解码分配、缓存、预算与读成本接线 | 接 V45-X01/X02；租约、取消、淘汰、mmap 复制、解码缓存和共享 HNSW 竞争可观测，不新造平行资源管理器。 |
| M46-S08 | 📋 | P1 必选 | 二级 LZ4/Zstd 边界、WAL 批压缩、small-segment 与 compaction 成本 | 热路径与冷 compaction 分开测；Core 零第三方运行时依赖、AOT、许可和平台边界单列；写放大、fsync、临时空间、合并读尾延迟、WAL replay 和故障恢复共同验收。 |
| M46-S09 | 🟡 | P0 必选 | 统一语料、codec ID/版本、兼容/损坏/迁移及性能验收 | commit/硬件/配置/原始样本可复算；旧格式可读，新 codec 从持久 metadata 解码，不兼容旧 writer 明确拒绝；CRC、长度、截断、非法 run/varint、混合段、升级/回退、收益与代价分别留证。 |

指标包含磁盘字节、读写放大、解码 CPU、P95/P99、分配/GC 和恢复，不预设倍数。落盘改动先设计版本/CRC，遵守格式升级、CHANGELOG、迁移或显式拒绝规则。详见 [M46 专题](docs/design/sonnetdb-45-storage-performance.md)。

M46 的编码选型采用“一级类型编码 + 二级可选压缩 + raw fallback”。选择器必须把完整载荷、字典、checkpoint、索引、CRC、解码工作量和临时分配计入成本，不能只比较小样本 payload。热写/窄读优先低 CPU 和可定位解码，冷 compaction 才评估更高压缩等级；Zstd/LZ4 适配器在 Core 之外单独核对许可、NativeAOT 和平台支持，不能用未验证的第三方运行时依赖改变 Core 合同。

首批顺序为 S01/S09 基线与格式合同、S02 Int64、S03 Float64/Boolean、S04 String、S05 Timestamp/范围解码，再接 S07/S08 的缓存、二级压缩、WAL 和 compaction。Auto 先作为显式策略；只有真实语料、CPU、尾延迟、恢复和兼容证据全部达到冻结门槛，才评估新数据库默认启用。Vector、GeoPoint、关系行存储、KV、文档、对象、MQ、图和向量索引继续按各自模型合同接入，不能用时序 Segment 压缩率代表九模型整体收益。

## Milestone 47 — 统一数据库管理工作台与三面发布（UI）

<a id="workbench-preview-1"></a>

### 首个预览版的范围

M47 继续采用一套共享核心和 Web Admin、Studio、VS Code 三个宿主。已交付的外壳、七模块导航、九模型资源身份、结果/草稿/历史/审批、模型页和宿主合同进入 CHANGELOG，不重新作为实施任务。设计与交互基线见 [M47 专题](docs/design/m47-unified-management-workbench.md)及[设计评审包](docs/design/m47-unified-management-workbench/README.md)；预览顺序以本根路线图为准，旧 [WB 队列](docs/design/m47-unified-management-workbench/work-queue.md)用于追溯证据。

| 发布面 | Preview 1 范围 | 放行条件 / 延期规则 |
|---|---|---|
| **Web Admin + 匹配的 Server 宿主** | **已交付限定R1**：真实登录、七模块导航、受限SQL/关系/measurement读取、单行关系插入审批和当前结果窗口操作 | candidate12/P07/P08已闭环；Document、KV、FullText、Vector、Object、MQ、Graph七个专用工作台延期，不把导航/资源身份当作已验全部模型操作。 |
| Studio Windows | 后续独立桌面预览候选；已有 bridge/Managed Local/本机恢复证据复用 | 当前包的干净 Windows/WebView2、安装/升级卸载、承诺的文件对话框及生命周期未通过前，不纳入公开安装包清单。 |
| VS Code | 后续独立扩展预览候选；已有资源树、深链接、基础 Host 和查询合同复用 | 完整 Query/history/退出与所承诺能力、新不可变版本 VSIX、安装/兼容/哈希通过后独立纳入。现有 Marketplace 0.4.1 不代表本次 M47 更新。 |
| AI/MCP 入驻、完整治理、全部模型写/恢复矩阵、Notebook/高级分页等 | 首版未验收的增量先延期；已有公开入口逐项评估并写入 P01 范围表 | 延期不删除既有能力，也不放宽已有权限、预算、未知写结果及安全合同；正式版按后续 U02～U09 验收。 |

Graph 继续声明 **Beta**。MQ 在数据库资源树中以 `database + Topic` 作逻辑身份，物理持久化仍为实例 `.system/mq`；单库备份不能称为覆盖实例 MQ。SQL 名称合同、只读边界、一次审批、取消不等于回滚、网络未知结果不重放均保持。

### Preview 1 按顺序收口

以下 `M47-Pxx` 是本地规划 ID，不是已创建 GitHub issue/PR。每项围绕一个实际缺口实施；已有功能只做与候选相关的必要回归，不重新补造实现。

| ID / 优先级 | 状态 | 具体交付 | 完成与验收证据 |
|---|---|---|---|
| **M47-P01 / P0** | ✅ 限定R1 | candidate12沿用已冻结的Windows R1 Web范围与分发白名单 | 完成依据[候选12](docs/design/m47-unified-management-workbench/preview-1-candidate-12.json)、[P07评审](docs/design/m47-unified-management-workbench/preview-1-p07-12.json)和[P08回读](docs/design/m47-unified-management-workbench/preview-1-p08-12.json)。旧候选失败/延期保留；只限Windows R1 Web，不扩为全部九模型或三宿主。 |
| **M47-P02 / P0** | ✅ 限定R1 | Web smoke与候选12适用门禁已进入同候选放行清单 | 完成依据[候选12](docs/design/m47-unified-management-workbench/preview-1-candidate-12.json)、[P07评审](docs/design/m47-unified-management-workbench/preview-1-p07-12.json)和[P08回读](docs/design/m47-unified-management-workbench/preview-1-p08-12.json)。旧候选失败/延期保留；只限Windows R1 Web，不扩为全部九模型或三宿主。 |
| **M47-P03 / P0** | ✅ 限定R1 | 限定R1的真实登录、授权、预算、审批和终态已验收 | 完成依据[候选12](docs/design/m47-unified-management-workbench/preview-1-candidate-12.json)、[P07评审](docs/design/m47-unified-management-workbench/preview-1-p07-12.json)和[P08回读](docs/design/m47-unified-management-workbench/preview-1-p08-12.json)。旧候选失败/延期保留；只限Windows R1 Web，不扩为全部九模型或三宿主。 |
| **M47-P04 / P0** | ✅ 限定R1 | 4.5.0-preview.1.12/source5bcd3b81的Web/Server与290项库存/哈希已验证 | 完成依据[候选12](docs/design/m47-unified-management-workbench/preview-1-candidate-12.json)、[P07评审](docs/design/m47-unified-management-workbench/preview-1-p07-12.json)和[P08回读](docs/design/m47-unified-management-workbench/preview-1-p08-12.json)。旧候选失败/延期保留；只限Windows R1 Web，不扩为全部九模型或三宿主。 |
| **M47-P05 / P0** | ✅ 限定R1 | 原候选实物首次启动、拒绝/查询/导出/恢复等限定旅程已验收 | 完成依据[候选12](docs/design/m47-unified-management-workbench/preview-1-candidate-12.json)、[P07评审](docs/design/m47-unified-management-workbench/preview-1-p07-12.json)和[P08回读](docs/design/m47-unified-management-workbench/preview-1-p08-12.json)。旧候选失败/延期保留；只限Windows R1 Web，不扩为全部九模型或三宿主。 |
| **M47-P06 / P0** | ✅ 限定R1 | 四附件说明、独立archive digest和分发清单已冻结 | 完成依据[候选12](docs/design/m47-unified-management-workbench/preview-1-candidate-12.json)、[P07评审](docs/design/m47-unified-management-workbench/preview-1-p07-12.json)和[P08回读](docs/design/m47-unified-management-workbench/preview-1-p08-12.json)。旧候选失败/延期保留；只限Windows R1 Web，不扩为全部九模型或三宿主。 |
| **M47-P07 / P0** | ✅ | 完成：更新分发工具后P07 READY，12/12门禁、8/8验收：[候选12评审](docs/design/m47-unified-management-workbench/preview-1-p07-12.json)，原工具/审批策略历史保持。 | 原完整同source门禁和验收已通过，公开交付见P08。 |
| **M47-P08 / 发布** | ✅ | 已发布，匿名四附件/290项库存及Chrome/Edge本机首跑通过：[4.5.0-preview.1.12](https://github.com/IoTSharp/SonnetDB/releases/tag/workbench-preview-1.12)、[P08记录](docs/design/m47-unified-management-workbench/preview-1-p08-12.json)。maikebing已实际自批，正常停止/独立进程审计通过；只限Windows R1 Web预览。 | 预览、源码、四附件及原审批/回读/首跑无损证据全部归档，M47三面正式验收继续。 |

现有发布验证读取 [release-readiness policy](eng/release-readiness-policy.ps1)：Workbench 五个 job 及要求的 artifact，CI/Format/AOT、适用 CodeQL、Parity light/full、soak/容量合同和发布/连接器等检查按原 policy 执行。排除首版 Studio 或 VS Code 下载物，不等于可以跳过其既有基础 CI job。七天 scheduled Parity 保持独立非阻断观察，不将其误设为首个 Web 预览必须等待七天，也不把缩规模验证当固定硬件/生产证据。

历史宿主审查入口为[2026-10-10发布审查](docs/design/m47-unified-management-workbench/release-readiness-2026-10-10.md)；Windows R1 Web的完成状态以candidate12/P07/P08为准。Studio WB80已证明本机A/B选择、重启被动恢复B/真实查询/正常关闭；WB61旧失败只保留历史，不继续作为“恢复从未通过”的理由。VS Code WB83未建立该次真实Server/Code旅程，完整发布验收仍需补证。WB85～WB98 pending诊断集成不作为已发布Web预览的默认先决任务。

### 首版之后：Studio、VS Code 与正式版

| 顺序 / 原始归属 | 状态 | 剩余交付 | 退出条件 |
|---|---|---|---|
| **下一宿主：M47-U06 / M29** | 🚧 | Studio 当前候选包的原生文件对话框、Managed Local/Remote、干净 Windows/WebView2、安装/升级卸载与端口/进程生命周期 | 复用 WB13/15/39/40/80，补当前包与源码来源绑定、承诺文件操作和实机旅程；不推断 Server 优雅关闭、任意崩溃恢复或旧失败原因。独立通过后发布桌面预览。 |
| **下一宿主：M47-U07** | 🟡 | 基于 VS Code 0.4.2 的 Web Admin 嵌入和只读工具，补足统一工作台范围的 Query/history/正常退出、分页、Notebook、LSP、EXPLAIN 及治理深链接 | 复用 WB14/16/48/58/59。代码和真实 VS Code 宿主分列。对应候选绑定 VSIX、SHA-256、组件映射和语言服务文件，独立验证安装及约定旅程。 |
| **正式版：M47-U02 / U03** | 🚧 | 三宿主共享合同实际消费、完整分页/取消/离线、身份隔离、结果/草稿/历史和审批组合 | 共用 typed client/能力/权限/资源合同；按宿主与真实服务分别取得证据，未支持路径明确拒绝，局部切片不计整包完成。 |
| **正式版：M47-U04 / U05** | 🚧 | 九模型剩余写/维护/导入导出、显式恢复、完整权限/只读、全链路资源预算与 Web 治理 | 按模型单项收口；Graph 完整身份/edge/import、Object Multipart/大文件、KV 原子/TTL/Int64、MQ Nack/实例恢复、Vector Profile/完整写和 FullText 高级读取各自验收。当前窗口导出不代替全库快照。 |
| **正式版：M47-U08 / U09** | 🚧 | WorkBuddy/Claude/Cursor/Codex AI/MCP onboarding、自检、凭据隔离、逐页视觉/可访问性与三面版本兼容矩阵 | typed MCP/stdio 既有实现不重做；补真实配置/稳定宿主能力、只读工具与数据外发边界。七导航、30全局页/166任务页签的设计覆盖不计逐页生产完成。 |
| **条件项：M47-U10 / P2** | 📋 | manifest/签名、插件/连接器目录、权限撤销、升级回滚与市场治理深化 | 核心工作台与安全评审完成后单项纳入；首版必需的版本/哈希/发布清单由 P01/P04/P06 完成，不以 U10 条件项延期这些基本交付。 |

M47-U01 的设计基线及既有页面/合同切片已归档，后续不重新派单。Studio/VS Code 延期只调整首版预览的分发范围，4.5 正式版原 M47-U01～U09 必选合同继续保留。任一宿主未通过自己的实物安装/真实服务/用户旅程，不能把三面整体标为发布完成。


<a id="milestone-48"></a>

## Milestone 48 — 单机日志与事件分析

目标是把日志从可靠接入推进到检索、统计、排障、告警、保留与恢复，复用已有文档/全文/时序、M43 订阅与 DLQ、M45 聚合和 M47 Workbench。LogStream 是已有模型的逻辑资源，不新增第十模型。**当前只完成规划；以下 24 项全部 `📋 planned`，不是已创建的 Issue 或已交付功能。** 详细字段模型、状态机、实现边界与逐项验收见 [M48 专题](docs/design/m48-single-node-log-event-analytics.md)。

### 首版范围与工作包

R1 代码候选必选 **L01～L20A**（原 24 个工作包因 L20 拆分为 L20A/L20B 后形成 25 行）：一个节点可以接收多主机日志；先支持 .NET 结构化日志与 Web 访问日志、真实 Logstash HTTP 批量适配、Web 日志探索及一个受控 Webhook 通道。L01 冻结目标版本、软件平台、真实语料、负载和代码门槛；固定硬件、现场环境和长稳转入 L20B/环境路线，不自动扩大既有 4.5 发布范围。P0/P1 均为 R1 代码候选必选，P2 为后续条件。

| ID / 优先级 | 状态 | 具体交付与主要依赖 | 完成与验收条件 |
|---|---|---|---|
| M48-L01 / P0 | 📋 | 源码缺口复核、真实日志语料、范围/版本/负载 profile；复用 V45-X06 | 固定预期结果、来源/哈希、硬件/持久性/内存/SLO；复现候选窗口与 10000 条边界，未校准不称达标。 |
| M48-L02 / P0 | 📋 | 事件信封、时间/精度/字段/来源身份；依赖 L01 | 缺失/NULL/整数、时区/源精度、数组/点号/大小写、重复身份冲突均明确；DTO/source generation 与拒绝矩阵齐全。 |
| M48-L03 / P0 | 📋 | LogStream 目录、模板、分区与滚动；依赖 L02 | 默认按摄取时间/容量滚动，event_time 用于检索；并发写/崩溃后单一写目标，schema/流重建代际不串用。 |
| M48-L04 / P0 | 📋 | 批量接入、逐项/通用批次确认、幂等/未知提交；依赖 L02/L03 | 区分已接收/耐久/可搜索；混合有效无效、ACK 丢失、重复冲突、超限/满盘可对账，不把内存入队当持久。 |
| M48-L05 / P0 | 📋 | 版本化处理管线、模拟、转换/脱敏/失败分流；依赖 L02/L04 | 两类真实模板、日期与类型错误、脱敏失败、配置换代和原版本重放；禁止无界匹配/任意脚本。 |
| M48-L06 / P0 | 📋 | .NET 示例和真实 Logstash HTTP/json_batch；依赖 L04/L05 | 固定消费者版本，实际 JSON 数组/鉴权/重试/429/503/断网；HTTP 成功不可掩盖未处理的批内失败。 |
| M48-L07 / P0 | 📋 | M43 spool/检查点/重投/背压/DLQ 日志集成；依赖 L03/L04 | 来源位点不先于持久决定；提交前后/ACK 丢失/暂停/隔离/重放/满队列恢复，未知状态明确交接。 |
| M48-L08 / P0 | 📋 | 文本+时间+精确字段+权限统一过滤；依赖 L02/L03 | 纯过滤、窗口外命中、超过 10000 条与全扫描参考对拍；总数/分面不再冒称候选窗口为完整集合。 |
| M48-L09 / P0 | 📋 | 磁盘全文块访问、缓存、批量段/Top-K/合并；复用 M35/M42/M46 | 大于内存工作集、冷读/损坏/取消/满盘和前后台竞争；不全量加载或无界合并后宣称预算成立，格式升级可回退。 |
| M48-L10 / P0 | 📋 | 固定读取视图、稳定时间排序/游标、上下文/有界导出；依赖 L03/L08/L09 | 写入/滚动/删除/同时间戳/撤权/过期不静默漏读重复；资源租约与游标绑定明确，当前窗口导出与完整导出区分。 |
| M48-L11 / P1 | 📋 | 全过滤集合 facet/时间桶/统计列/精确和近似聚合；依赖 L08～L10/M45 | UTC 半开桶、missing/NULL/多值/Top-N、Int64/误差与高基数验证；派生水位/代际可查，批流同一致性点对拍。 |
| M48-L12 / P1 | 📋 | 保留、封存、回收和归档；依赖 L03/L07/L09/L10 | 迟到、未来时间、保留缩短、活跃视图与删除中崩溃；原事件/索引/派生引用一致，归档不冒称可直接查询。 |
| M48-L13 / P0 | 📋 | 采集/读取/管理权限、隔离/审计/原文与 DLQ 脱敏；贯穿 L03～L20A | 两库及多身份真实拒绝，hits/facet/总数/上下文/导出/规则一致；现有权限不足时用数据库隔离，不靠 UI 隐藏。 |
| M48-L14 / P0 | 📋 | 全链路预算、公平性、取消与观测；复用 M42/V45-X01/X02，贯穿 L04～L20A | 解析/候选/posting/排序/聚合/响应/spool/合并费用归属，临时峰值计费；超限明确拒绝，取消释放，有限指标标签。 |
| M48-L15 / P1 | 📋 | Web 日志探索/时间轴/筛选/详情/上下文；依赖 L08/L10/L11/L13/L14 | 真实 Server/浏览器完整旅程，迟返/撤权/资源错误/视图过期可理解；消费实际 typed 入口。 |
| M48-L16 / P1 | 📋 | 保存查询、轻量看板、联动/共享/导出；依赖 L10/L11/L13/L15 | 定义版本/权限/恢复、流删除/schema 改变失效、多面板预算与下载；不保存 token 或静默跨库。 |
| M48-L17 / P1 | 📋 | 阈值规则、持久状态/静默/恢复通知/Webhook outbox；依赖 L07/L11/L13/L14/M45 | 迟到/重复/零分母/规则换代/数据中断/发送回执丢失；Unknown 不当作零或恢复，外部通知至少一次。 |
| M48-L18 / P0 | 📋 | 备份恢复、强杀/磁盘故障/版本迁移与回退；依赖已交付核心切片 | 目录/事件/源位点/幂等/派生/定义/规则逐项对账；外部 spool 或 `.system/mq` 单列，kill 不代替掉电。 |
| M48-L19 / P1 | 📋 | typed SDK/CLI/能力发现、真实示例与迁移运维说明；依赖实际入口 | embedded/REST/适用 Frame 独立矩阵，字段转换与失败回执可重现；不承诺原 ES 客户端/Kibana 即插即用。 |
| M48-L20A / P0 | 📋 | 支持矩阵、候选清单、AOT/安装脚本、本地可复现证据与操作手册；依赖 L01～L19 | 功能、权限、预算、恢复和本地候选证据齐全；不等待现场长稳。 |
| M48-L20B / 环境资格 | 📋 | 固定硬件、线上 Demo/现场生产、真实采集器、168 小时、安装首跑与发布资格；转入[环境路线](docs/roadmap-environment-validation.md) | 同一候选的环境日志、容量、恢复、长稳、AOT/安装和独立回读齐全；缺现场证据保持 `NOT_RUN/DEFERRED`。 |
| M48-L21 / P2 | 📋 | OTLP Logs 接收与真实 Collector 适配；R1 后条件项 | 独立冻结 transport/encoding/partial success/字段/精度；Logs 不自动涵盖 Metrics/Traces。 |
| M48-L22 / P2 | 📋 | Trace 接收/查询与日志关联视图；依赖 L21/独立 span 合同 | 真实 span/父子/采样/迟到/重复验证；相同 trace_id 日志聚合不称完整 APM。 |
| M48-L23 / P2 | 📋 | 语义日志与设备/业务关联；复用 M27/M35/M44 | 真实相关性/误报/成本、ACL/删除/模型换代及有证据解释；hash/合成不计语义质量。 |
| M48-L24 / P2 | 📋 | 扩展采集器/字段包和必要的协议迁移子集 | 具体消费者、版本/请求/错误矩阵与许可评审；不默认重做完整 ELK/Fleet/插件生态。 |

### 依赖与阶段退出

1. **G0 合同与基线：** L01/L02 及 L13/L14 合同；先复现并冻结语料/范围/门槛，不把已有分词、BM25、窗口或页面重新派单。
2. **G1 可靠接入与基础查询：** L03～L08 + 适用权限/预算；真实采集器、持久确认和过滤通过后只标受限 pilot。
3. **G2 容量与生命周期：** L09～L12、完善 L13/L14 与 L18 基础恢复；大于内存工作集、固定视图、统计/保留及故障可对账。
4. **G3 排障闭环：** L15～L19；两条真实日志旅程、保存查询/看板、规则通知、运维与完整恢复，按实际宿主分别验收。
5. **G4 R1 候选：** L20A 汇总 L01～L20A；同候选代码/权限/恢复/AOT/安装脚本和本地可复现证据齐全即可形成候选。固定硬件、Demo/现场、168 小时和发布资格由 L20B 转入[环境路线](docs/roadmap-environment-validation.md)；L21～L24 独立评审。

L13/L14 从 G0 贯穿，L18 的故障验证从 G1 累积。R1 候选由 L01～L20A 的能力和代码证据收口；环境资格、现场运行和正式发布由 L20B 单独记录。R1 不提供分片/复制/自动接管、任意外部副作用 exactly-once、完整 Elasticsearch API/Kibana 兼容或完整 SIEM/APM。近期首个实施切片为 L01，不因本规划提交自动启动采集或功能开发。

## 4.5 跨模型能力与性能闭环

沿用既有归属，不重复建设核心服务。
<a id="milestone-49"></a>
## Milestone 49 — 连接器/嵌入式拆分、九模型访问与有界批处理

2026-11-11核查：C01首次范围冻结完成；C02/D01/F01/C03～C06/R01～R03已有部分实现或codec切片，C07/C08/R04/R05的新合同仍待交付。[实施矩阵](docs/design/m49-implementation-matrix.md)跟踪实际边界。`connectors/` 为各语言原生 HTTP/2 二进制 Frame，平行 `embedded/` 为托管 .NET 与统一 AOT C ABI 绑定。远程八语言，嵌入式六语言；VB6/PureBasic 仅远程，VB6 固有 x86 不需要 32位 AOT 桥接。Linux/Windows/macOS、适用 x64/ARM64/glibc/musl 按每批矩阵验收，普通32位后续；Java8兼容，FFM按需。用户明确直接重构，不保留旧兼容层。

当前状态（2026-11-11）：🟡 / 🚧。SQL Execute、SendStreamingAsync和typed KV Get/Put/Scan/GetAndDelete已有产品入口及局部真实h2c/候选消费者证据；TLS/ALPN、九模型typed矩阵、C及其它语言原生远程、embedded拆分和新包矩阵尚未完成。逐包见[生态核查](docs/audits/roadmap-audit-20261111/ecosystem.md)，不能把旧codec或桥接当作新链路。

**首批只做九模型数据访问，允许分批正式发行，剩余语言/平台/能力后续完成。** AI/RAG、通用流处理/CDC/备份治理API后续；现有鉴权授权、资源预算、持久性和恢复验证继续执行。当前Frame操作不完整，F01必须补齐，不能经REST绕过；仅确有语言限制才讨论有证据的例外。已存在的批量/参数/类型/多结果和 M41/M42/M46 实现继续复用，物化缺口仍需端到端修复。

| ID | 状态 | 优先级 / 依赖 | 工作与退出条件 |
|---|---|---|---|
| M49-C01 | ✅ | P0；先行 | 冻结首批九模型操作、两条产品线、每批语言/64位平台与证据基线；复现物化，核 Java 8/BASIC HTTP/2 候选，分批正式发行范围可审查。 |
| M49-C02 | 🟡 | P0；C01 | 冻结精确类型/参数、批 schema、预算/终态/错误/未知提交与 ABI/Frame 版本；共享语义和黄金语料，不强制远程复用 C ABI，不维护旧 API 兼容层。 |
| M49-D01 | 🟡 | P0；C02 | 直接拆分 connectors/embedded 的目录、包、依赖与构建入口；.NET 嵌入式托管，非 .NET 共用 AOT；BASIC 仅远程，去除旧门面/桥接依赖；不改磁盘格式。 |
| M49-F01 | 🟡 | P0；C02；与 D01 按切片衔接 | 逐模型补齐 HTTP/2 Frame 服务端操作、参数/适用事务、完整错误/终态/取消与必要认证路径；远程不得以 REST/HTTP1 回落代替缺口，例外逐项留证。 |
| M49-C03 | 🟡 | P0；D01/F01、R01/R02/R03 对应切片 | 打通 .NET 托管和 C→AOT 嵌入式，以及 .NET/C 原生 Frame 远程路径；精确类型、九模型、批次/取消/重开与适用 AOT 分别验收；生态接口按新边界调整。 |
| M49-C04 | 🟡 | P1；C03 对应切片 | Go/Rust 各实现原生 Frame 远程 SDK 与独立 embedded FFI；惯用迭代/批写、context/取消、RAII/所有权和 database/sql 适用语义逐端实跑。 |
| M49-C05 | 🟡 | P1；C03 对应切片 | Java 8 兼容原生 Frame 远程库与 JNI 嵌入式绑定；AutoCloseable/精确类型/取消/异常和缓冲生命周期实跑；必要时拆 Java8 包，FFM 可选。 |
| M49-C06 | 🟡 | P1；C03 对应切片 | Python 原生 Frame 远程 SDK 与 embedded ctypes 分开交付；DB-API/有界批与可选 Pandas 映射，dtype/NULL/时间/大整数和整结果容量明确。 |
| M49-C07 | 📋 | P1；F01/C02 对应切片 | VB6/PureBasic 仅实现原生远程 Frame；允许系统网络库，验证实际 HTTP/2、二进制/Int64/取消与适用订阅；不建 AOT/x86 引擎桥接，缺授权工具链保留 NOT_RUN。 |
| M49-C08 | 📋 | P1；本批适用 C03～C07/R05 | 按本批语言/平台/操作交付正式候选包、匹配共享库/头文件、模型 demo、文档与干净消费者；批次可独立完成，构建/发布/下载回读分列，不等全矩阵。 |
| M49-R01 | 🚧 | P0；C01/C02 | 复用 M41/M42 为有限关系/measurement 扫描建立 pull/批执行；不先生成全量 Rows，排序/JOIN/聚合等阻塞路径明确预算/spill/拒绝。 |
| M49-R02 | 🟡 | P0；R01/C02、D01/F01 对应切片 | 托管/AOT 嵌入式与 Server→Frame→各语言原生远程路径贯通批大小、背压、能力/版本与完整终态；不经 C ABI 中转远程，缺 end 不算成功 EOF。 |
| M49-R03 | 🚧 | P0；C02，贯穿 R01/R02/C03/F01 | 接 V45-X02，对执行/编码/解码/预取/缓存租约及累计请求计费，验证公平准入与取消/关闭释放；估算预算与实测 RSS 分列。 |
| M49-R04 | 📋 | P1；R01～R03、M46 适用切片 | 列/时间裁剪、范围解码、批传递和复制成本优化；宽/窄、冷/热、稀疏/高熵对拍，不牺牲精确类型和取消安全。 |
| M49-R05 | 📋 | P1；本批适用 C03～C07/R01～R04/F01 | 每批分别验收目标语言的 embedded/真实 HTTP2 Frame、失败/取消/断连/重开、资源/性能和新版本协商；公开限制，单端 PASS 不升级未交付矩阵。 |

推进顺序：**C01 → C02 → D01/F01 + R01/R02/R03/C03 → C04～C07 → R04/R05 → 按批 C08**，依赖按可验收切片处理。建议先 .NET/C 的 Windows/Linux x64，再扩语言与平台；正式批次只声明实际通过的矩阵，不等待整个M49完成，也不把局部PASS升级为九模型全部支持。详细边界见 [M49 专题](docs/design/m49-connector-analytics-bounded-batches.md)与[确认需求](docs/design/connector-embedded-split-requirements-20261016.md)。

不改变磁盘格式规则，不盲重放未知写，不隐藏全量物化/无界预取。外部对象存储、普通32位库、平台能力API与通用历史修订保持后续边界；Core Safe-only、零第三方运行时依赖、source-generated JSON 与适用 AOT 零警告保持。已开始 Native SQL reader 生命周期与唯一 AOT 工程迁移；Core 物化、远程新 SDK、性能和包验收不能从本片推断通过。


| ID / 归属 | 状态 | 优先级 / 范围 | 交付与验收 |
|---|---|---|---|
| V45-X01 / M41、M42 | 🟡 | P0 必选 | #440 已覆盖受支持的直接 measurement 与关系表有序结果。继续用 M49-R01/R02 接通新增形态的执行器→REST/Frame→ADO/SDK 批读取，验证首行、取消、断连、行/字节准入、工作集及阻塞算子的 spill 或拒绝。 |
| V45-X02 / M42 | 🟡 | P0 必选 | 已有 SQL worker、按库请求准入、阻塞算子内存预算及 KV I/O 预算。剩余为数据库/进程总预算、分类归属与跨模型公平，接 M49-R03 批次/编码/预取/消费，治理 reader 缓存、共享 HNSW 及 AI/后台竞争。 |
| V45-X03 / M43 | 📋 | P0 必选 | 已有本地 CDC/桥接/任务之外的有界远程合同：schema/version、历史增量、冲突/删除/TTL、续传/积压/offset；首批限定源和拓扑，不把副本称为 HA。 |
| V45-X04 / M36、M43 | 🟡 | P0 必选 | MQ实例离线snapshot/inspect/restore已实现；剩余是与数据库/身份配置/外部对象恢复组合，对账 offset、任务/checkpoint、物化结果、派生 AI 索引/模型引用的一致性点与顺序，公开 RPO/RTO 和非原子边界，单库备份不含 `.system/mq`。 |
| V45-X05 / M35、M36、M29 | 🚧 | P1 必选 | 全文相关性/重建、filtered ANN/Recall、KV continuation/TTL、对象高变更率分页与大文件校验、图有界结果、SDK/CLI/Workbench 对拍；按明确缺口实施，UI 不先于入口。 |
| V45-X06 / 既有证据里程碑 | 🚧 | P0 必选 | 固定语料/机器/版本/持久性/客户端；分开功能、质量、容量、恢复及长期报告，九模型/AI/聚合/编码可复算，失败样本保留，冻结适用门槛。 |
| V45-X07 / M43 架构决策 | 📋 | P2 条件 | 主备/复制先定义模型边界、fencing、单写者、日志缺口、未知提交、RPO/RTO 和 split-brain 矩阵；真实需求及一致性证据后单独实现，不承诺 4.5 自动 failover/完整分片。 |
| V45-X08 / M36、M44、M45 | 📋 | P1 必选 | measurement/TAG/FIELD 上的设备/业务实体模板、静态属性映射、稀疏观测及跨实体分析；复用关系实体，不新增原生模型，名称/类型/模板演进与普通 SQL 一致。 |
| V45-X09 / M42 | 🚧 | H01～H07A 必选 | H01 基线工具已实现，正式门槛单列。H02 继续冷热调度，随后推进锁范围、异键并发、组提交、同键分组及代码候选。H07B 归 ENV-01/02/04。[热点写专题](docs/design/m42-relational-hot-write-concurrency.md) |

### 九模型验收与参考负载

| 模型 | 验证重点 | 对照方式 |
|---|---|---|
| 时序 | 高基数、稀疏/乱序、TAG 分组、rollup、编码/恢复 | TDengine/IoTDB/TimescaleDB 等同语义子集，embedded/server 分开。 |
| 关系 | 分组/窗口、精确类型、增量修正、JOIN/排序及首行内存 | PostgreSQL/SQLite/DuckDB/ClickHouse 分 OLTP/OLAP 负载。 |
| KV | 大 keyspace/TTL、MultiGet、热点、游标/冷读 | 复用 Redis parity，恢复/缓存/网络分开。 |
| 文档 | 索引聚合、TTL/更新删除、million/ten-million 与恢复 | MongoDB 语义参考，不承诺 BSON/wire/官方 Driver。 |
| 全文 | 多语言、精确/模糊词、ACL、相关性/重建 | 复用 Meilisearch，Elasticsearch 作评测设计参考。 |
| 向量 | 过滤选择率、Recall@K/nDCG、换代、ANN/scan 内存 | Qdrant/pgvector 同维度/度量/召回档，合成不替代真实语义。 |
| 对象 | continuation、高变更率、大文件/Range/checksum/恢复 | MinIO 已支持合同，不外推完整 S3/SigV4。 |
| MQ | 至少一次、offset、重投、backlog/实例恢复 | NATS JetStream；TMQ/Kafka 概念参考不构成协议兼容。 |
| 图 | 路径/过滤、引用、算法、容量/恢复 | Neo4j/PostgreSQL、LDBC/Graphalytics，Graph gate 独立。 |



全仓优先级只见[当前推进顺序](#当前推进顺序)。本节模型负载与各专题内部依赖继续适用；已发布预览和已完成切片不再排入基础实现。

<a id="milestone-50"></a>

## Milestone 50 — 时序时间戳精度与无损时间链路

2026-11-02 新增独立规划：**真正保存 ms/us/ns，默认 ms，创建数据库时固定并持久化时序精度。** 输入单位、存储单位与来源授时准确度分别定义；现有 ms 库不自动改精度，迁移采用新库和显式对账。当前只完成规划，以下 **30 项必选、2 项条件任务全部为 `📋 planned`**，不是已创建的 GitHub Issue/PR，也不是新精度已经实现。

这是存储、查询/物理时长、协议/SDK、工具和迁移/恢复的中大型改造。初估嵌入式闭环 10～15 工程人日，完整首版累计 40～70 工程人日；硬件、长稳和发行等待另计，T01 复核后重估，不能当作日历承诺。详细源码归属、兼容决策、逐项交付物/验收、阶段退出与来源见 [M50 详细设计](docs/design/m50-timeseries-timestamp-precision.md)。

| ID | 状态 | 优先级 / 依赖 | 工作与退出条件 |
|---|---|---|---|
| M50-T01 | 📋 | P0；无 | 逐链路登记毫秒假设，冻结 legacy/新合同、首批矩阵、负基线与估算；未校准不预填收益。 |
| M50-T02 | 📋 | P0；T01 | 精确整数/单位/时长、checked 缩放/商余、DateTime 100ns 与查询界限；不经 Double。 |
| M50-T03 | 📋 | P0；T01/T02 | 创建时固定单位，打开/挂载校验身份/版本；真实旧引擎须在修改前拒绝高精度库。 |
| M50-T04 | 📋 | P0；T03 | WAL 编码/滚动/replay 绑定精度，保留确认/fsync；相邻 1ns 经强杀重开不丢失。 |
| M50-T05 | 📋 | P0；T03/T04 | Segment/Block 上下界、时间索引、raw/codec/range decode 保真，格式/极值/损坏明确拒绝。 |
| M50-T06 | 📋 | P0；T04/T05 | flush/compaction/墓碑/checkpoint 保持单位，合并/删除/恢复不误读、不误删。 |
| M50-T07 | 📋 | P0；T02/T05/T06 | 精确范围、DESC/latest-N/稀疏合并与裁剪，游标/缓存绑定单位及代际，与扫描参考对拍。 |
| M50-T08 | 📋 | P0；T02/T07 | SQL time/参数/now/duration/分桶/日期互转统一绑定；空结果保留精度，亚毫秒不先转 ms。 |
| M50-T09 | 📋 | P1；T08 | 速率/积分/PID/预测归一物理时长一次；同一过程三精度结果对齐，未知函数提前拒绝。 |
| M50-T10 | 📋 | P0；T02/T03/T06/T07 | NowFn/TTL/cutoff 与后台物理时长分开，边界/回拨/溢出不误删；不是全局乘倍率。 |
| M50-T11 | 📋 | P0；T03～T10 | 三精度真实 create→write→query→flush→reopen→delete；旧 ms 语义与不支持路径明确。 |
| M50-T12 | 📋 | P0；T03/T11 | Server 建库/注册/挂载/列表/权限/能力、源生成 DTO；多库精度上下文不串用。 |
| M50-T13 | 📋 | P0；T02/T12 | 独立 Protocol 的参数/结果/批次/终态/版本协商，真实 HTTP/2 纳秒往返，旧端明确拒绝。 |
| M50-T14 | 📋 | P0；T02/T12 | REST/SQL/NDJSON 使用精确整数文本及单位元数据；>2^53、零行/NULL 与取消不丢精度。 |
| M50-T15 | 📋 | P0；T02/T11 | LP/JSON/BulkValues 原始时间先保留，在库边界只换算一次；余数/溢出/批次错误可查。 |
| M50-T16 | 📋 | P1；T12/T13/T14/T15 | Influx HTTP/UDP/MQTT/CoAP 与固定 ms 来源保留输入默认值；真实监听对拍，发送不等耐久。 |
| M50-T17 | 📋 | P0；T11/T13/T14/T15 | .NET SDK/Data/ADO 精确类型、builder/writer、schema 和日期转换；实际包消费者/AOT 分列。 |
| M50-T18 | 📋 | P0；T13/T17 | C/NativeAOT 版本化 ABI/头文件/所有权，原生远程与 embedded 两路精确消费者各自验证。 |
| M50-T19 | 📋 | P1；T13/T18 | Go/Rust 原生 Frame 与 FFI 精确时间映射、取消/重开；不以别的语言 PASS 代验。 |
| M50-T20 | 📋 | P1；T13/T18 | Java8 Instant/long 与 Python 整数/可选 DataFrame，时区/NaT/非整 us 值有明确合同。 |
| M50-T21 | 📋 | P1；T13 | VB6/PureBasic 仅远程，精确文本/高低位不经 Double；缺实际工具链保持 NOT_RUN。 |
| M50-T22 | 📋 | P1；T12/T13/T14/T17 | CLI/Web/Studio/VS Code 精确输入/排序/游标/导出及能力提示，三个宿主分别真实验收。 |
| M50-T23 | 📋 | P1；T08/T09/T10/T13 | 持久窗口/水位、CDC/桥接与派生 checkpoint 版本；不同单位不静默混算，不另造流引擎。 |
| M50-T24 | 📋 | P0；T03/T06/T23 | 备份 manifest/inspect/restore 保留单位和恢复域，错目标/旧恢复器拒绝，不暗中变精度。 |
| M50-T25 | 📋 | P0；T11/T24 | dry-run、目标库有界迁移/续传/余数与碰撞对账、切换/回退；保留源并处理切换后新写。 |
| M50-T26 | 📋 | P0；T11/T13/T14/T15/T17 | 黄金整数/旧 ms 夹具、新旧矩阵及固定外部版本对拍；时间戳严格相等，light/full 分列。 |
| M50-T27 | 📋 | P0；T06/T23/T24/T25 | WAL/维护/迁移/恢复的强杀/损坏/满盘/取消；确认等级可对账，拒绝打开无副作用。 |
| M50-T28 | 📋 / 环境资格 | P1；T26 | 固定 x64/ARM64、两类同物理/更高信息量语料，测尾延迟/CPU/RSS/I/O/压缩；转入[环境路线](docs/roadmap-environment-validation.md)，不预填倍数。 |
| M50-T29 | 📋 / 环境资格 | P1；T27；本批适用 T16～T23 | 同候选多库混合精度与维护/消费者 168 小时；转入[环境路线](docs/roadmap-environment-validation.md)，不阻断 T01～T27 代码交付。 |
| M50-T30A | 📋 | P0；T24～T27；本批声明矩阵 | 代码/协议/格式、旧端拒绝、AOT/包消费者、迁移/恢复和可复现门禁；不等待现场长稳。 |
| M50-T30B | 📋 / 环境资格 | P0；T28～T29、T32 | 固定 x64/ARM64 成本、168 小时多库混合精度、现场生产消费者和真实授时；统一转入[环境路线](docs/roadmap-environment-validation.md)。 |
| M50-T31 | 📋 | P2 条件；对应基础与外部接收能力已冻结 | 按 M48/实际消费者冻结 OTLP/Arrow 单位/NULL/时区和纳秒往返；不自动建设 APM/全部接收器。 |
| M50-T32 | 📋 | P2 条件；有明确硬件/设备/现场授权与 profile | 获明确硬件/现场授权后验证打戳位置、时标/偏差/抖动；ns 存储不等于 1ns 授时准确度。 |

推进顺序：**G0 T01～T03 → G1 T04～T11 → G2 T12～T18 → G3 T19～T23 按批 → G4 T24～T27 → G5 T30A**；T26/T27 的正确性与恢复用例从对应切片累积。T28/T29/T32和T30B转入[环境路线](docs/roadmap-environment-validation.md)。首个实施任务为 T01，先冻结 ms 兼容、精确换算、真实持久格式防护与首批 .NET/C 矩阵；存储/恢复和维护未闭环前不开公开高精度建库。

M50 复用 M36、M41/M42、M43/M45、M46、M47/M48 与 M49 的实际切片，不要求等待这些里程碑整体完成。目标版本与首批范围由 T01 独立冻结，不自动改变现有 4.5、已发布 Workbench 预览或 M49 批次门槛；分批正式发行只声明实际通过的矩阵。设置只影响时序 measurement time，不把关系日期、MQ、文档 TTL 或网络超时统一改成库单位。

<a id="milestone-51"></a>
## Milestone 51 — WorkBuddy 生态集成与 SonnetDB 全生命周期闭环

目标：让 SonnetDB 用户通过 WorkBuddy 完成部署、安全连接、九模型访问与使用，以及升级、备份、恢复、维护和排障。连接器负责 MCP 接入/授权，Skill 负责操作流程，资料库负责可追溯公开知识，专家负责统一助手入口，Buddy 应用负责已验收的完整场景封装；不要求五类资产同时发布。M51 独立冻结版本和每批范围，不改变既有 4.5、M47 预览或 M49/M50 门槛，也不将 Graph Beta 升格为正式稳定能力。

### 已完成基线与当前接入合同（2026-11-04）

以下仅说明实际完成的切片，不代表 M51 整体完成或平台已批准。

| 证据 ID | 状态 | 本次成果与验收边界 |
|---|---|---|
| M51-B01 | 🟢 本地草案完成 | 当前连接器/Skill为0.2.0，目标SonnetDB 5.0的43工具以tools/list和schema发现；默认目标库Read，用户已明确授权且有Write grant时使用独立写工具，query_sql仍只读。43工具生产切片49731955/PR391已进入主线；部署、升级和服务重启需另有授权，不能由工具存在推断授权。 |
| M51-B02 | 🟢 公开资料初次归档 | 闭环指南、九模型手册、提交清单已建于 `docs/workbuddy-sonnetdb-*.md`，并归档至 [IoTSharp 公开空间](https://www.workbuddy.cn/space/s/dQLhaiG6IukkkFwHCd8Rzj)。后续本地纠偏与最新报告尚未同步在线，不能把初次上传视为内容持续一致。 |
| M51-B03 | 🟢 历史 Docker 基线 | 2026-11-03官方 `iotsharp/sonnetdb` 5.0.0，revision `455bf3b53b1e56df0064d8f574b0595cbb0b609e`，digest `sha256:6c5974f4ba4e81fd12a82cb08a6265c959d3c63f589f325df7d02ff9a1d81597`；该镜像只公布九工具。两轮回环容器/独立卷正常停止并保留，未接生产库；不作为当前43工具的Docker/宿主验收。 |
| M51-B04 | 🟢 历史协议分层通过 | 2026-11-03 r2报告仍为19通用检查、原生九模型、重启读回九模型、MCP六模型，KV/对象/MQ的MCP三项not_available；日期/source不改写。当前脚本改为43工具发现与Read凭据九模型读取/写拒绝，不把本次离线校验写成新版实调PASS。正常重启不等于升级、备份恢复或掉电恢复。 |
| M51-B05 | 🟢 测试端纠错可追溯 | 首轮 MCP 六项因脚本未解码 `JsonElementValue` 比较失败，修复 typed cell 解码后用独立第二轮容器复验通过；保留两轮报告及实际 `tools/list` schema，不覆盖失败。报告为本地 HTTP 客户端证据，不是 WorkBuddy 宿主证据。 |
| M51-B06 | 🟡 0.1.1 本地修复完成 | 0.1.0 在真实平台因 URL 模板无显式 scheme 解析失败；已改为 `https://${SONNETDB_HOST}/mcp/${SONNETDB_DATABASE}`，host/database/token 三字段，版本 0.1.1，六组静态检查与五文件清洁包检查通过。0.1.1 重新上传解析尚无回执；0.1.0 不再使用。 |
| M51-B07 | 🟡 控制台入口已打开 | 已登录并进入连接器发布流程；本会话浏览器无文件上传接口，需用户手动选择新 ZIP。**NOT_SUBMITTED：尚无正式送审、审核通过或发布回执**。资料库公开不等于连接器送审。 |

证据入口：[验收脚本](eng/workbuddy-sonnetdb-verify.py)、[连接器说明](connectors/workbuddy-sonnetdb/README.md)、[闭环指南](docs/workbuddy-sonnetdb-closed-loop-guide.md)、[九模型手册](docs/workbuddy-sonnetdb-model-playbook.md)、[提交清单](docs/workbuddy-sonnetdb-submission-checklist.md)。历史脱敏报告/工具schema保存在outputs并保留日期/source；ZIP仅本地重建，W16绑定最终候选SHA256，不能沿用0.1.0/0.1.1或r2九工具报告代表0.2.0/43工具。后续公开空间同步和宿主/HTTPS验收仍待完成；历史随机凭据未落盘，不假定旧环境仍可登录或Token已全部撤销。

### 后续工作包

状态按各行实际切片记录；规划编号本身不表示已创建Issue/PR。43工具生产切片已验，不重复实施，集成与平台门禁继续独立验收。

| ID | 状态 / 范围 | 待交付工作 | 依赖与退出条件 |
|---|---|---|---|
| M51-W01 | 🟡 P0 必选 | 0.2.0的43工具及默认Read/授权Write文案已形成；下一批冻结精确source/package/schema与发布矩阵 | 当前用户已明确授权补齐写工具；按tools/list、schema与实际grant绑定能力，不能把发现等同授权或把数据面写权限当运维权限。 |
| M51-W02 | 📋 P0 必选 | 0.2.0 平台解析与上传自测 | 使用新五文件包，保留0.1.0/0.1.1历史失败/未知状态；检查HTTPS模板和三字段映射，取得真实平台解析回执，解析成功不等于送审。 |
| M51-W03 | 📋 P0 必选 | WorkBuddy 真实宿主安装、表单、连接、重连与卸载验收 | W02；有效 HTTPS/证书和审核网络可达；现场调用工具，验证 401/403、只读、截断及新旧 Token 轮换交互，不能复用脚本 PASS 代验。 |
| M51-W04 | 📋 P0 必选 | Token 生命周期、隐私/外发与白名单安全合同 | 最小 Read、密钥脱敏、撤销/到期/轮换、重定向与日志边界；先明确请求白名单与回调白名单的配置对象、实际认证方案和通配支持。用户提出的 `https://*.tencent.com`、`https://*.workbuddy.cn`、`https://*.workbuddy.ai`、`https://*.codebuddy.cn` 仅记为待核需求；当前 Token 模式无 OAuth 回调，不盲目开放 CORS/回调。 |
| M51-W05 | 📋 P0 必选 | 证据/文档收口与公开空间同步 | 将本地纠偏、分层矩阵和审核清单更新至指定 IoTSharp 空间；固定版本/来源及脱敏报告索引，检查框据实更新。仅上传公开内容，不上传 Token、客户数据和内部敏感日志。 |
| M51-W06 | 🟡 主线已整合 / 宿主待验 | 复用主线九模型MCP43工具，补客户端与平台验收 | 生产切片49731955/PR391已在当前主线，历史权限/预算与NativeAOT43/36、118/89证据保留；不重复开发。当前0.2.0更新能力声明/规则，宿主/HTTPS/平台/发布门禁仍按实际渠道验，不把带副作用消费称为只读。 |
| M51-W07 | 📋 P1 全量模型批次 | 九模型 MCP 与真实宿主联合回归 | W06 及对应模型合同；原生 API、MCP、宿主分层测试，覆盖权限、预算、分页、取消/超时、删除/恢复和不支持路径。Graph Beta 及模型能力限制继续公开。 |
| M51-W08 | 📋 P0 按批适用 | 知识 provider 与工具/schema 合同回归 | docs_search/skill_search/skill_load 的成功、不可用及不可信内容；错误码、超时/取消、契约版本与安全工具发现；CI 使用合成数据，输出脱敏可复算证据。 |
| M51-W09 | 📋 P1 运维批次 | 管理执行能力与人工审批模型设计 | 管理面与只读面隔离；显式计划、作用域/目标、dry-run、二次确认、审计、取消和失败终态。禁止凭只读 Token 提权或开放任意 shell。 |
| M51-W10 | 📋 P1 运维批次 | 部署、健康检查、升级/回退闭环 | W09；冻结目标平台/发行物/镜像 digest，验证真实首次部署、版本兼容、维护窗口、升级失败和回退；本次正常重启不能代替。 |
| M51-W11 | 📋 P1 运维批次 | 备份、恢复、对账与故障排查闭环 | W09；区分数据库与实例恢复域，真实备份到隔离目标恢复、校验数据/权限及适用 MQ 位点，验证错版本/损坏/取消/满盘；不覆盖生产源，明确 RPO/RTO。 |
| M51-W12 | 📋 P1 必选 | 独立 Skill 包、共享来源与独立审核 | 先核实实际平台提交格式；复用连接器内置 Skill 的单一来源/版本，避免规则分叉。验收无连接器、无权限、不支持模型和危险操作时的正确引导。 |
| M51-W13 | 📋 P1 必选 | SonnetDB 专家统一入口与发布 | W03/W05，按批引用 W12；组合连接器、Skill、公开资料，继承用户授权，不夹带 Token、不绕过审批；部署/查询/运维旅程及拒绝路径验收后独立送审。 |
| M51-W14 | 📋 P2 条件 | Buddy 应用可行性及范围冻结 | 先核实平台应用能力、审核形式、用户价值和维护成本，决定是否独立发布；不是仅为凑齐资产而重复封装连接器。 |
| M51-W15 | 📋 P2 条件 | Buddy 应用建设与完整旅程验收 | W14 放行且所承诺模型/运维切片已通过；验证登录/数据隔离/出域/人工审批/恢复，未实现能力隐藏或明确降级，再按实际入口独立审核。 |
| M51-W16 | 📋 P0 按批必选 | 清洁发行包、审核材料与正式提交 | W01～W05/W08 及本批适用项；复核版本派生文件名/README和报告指纹，白名单打包，核对实际 ZIP/CRC/SHA256/来源与许可；记录提交版本/时间/回执、反馈修订及审核结果。 |
| M51-W17 | 📋 P0 按批必选 | 审核通过后的发布、回读与维护 | W16 取得真实批准后按用户授权发布；独立安装/公开入口回读、版本兼容、反馈渠道、回滚/下线与定期回归。连接器/Skill/专家/应用各自保留状态，不以任一已发布代替其它资产。 |

### 阶段与接续入口

1. **G0：W01 冻结范围 → W02 新包解析 → W03/W04 宿主与安全 → W05/W08 资料及合同收口。** 首先处理0.2.0新候选的实际解析；若平台仍拒绝，保留错误并出新候选，不继续声称可安装。
2. **G1：限定只读批次按 W16 送审 → W17 审核后发布。** 发布只声明已验证模型/工具；无需等待全部运维、专家或 Buddy 应用完成。
3. **G2：W06/W07主线九模型工具的真实宿主验收，与W09～W11管理运维分批实现。** 每批都重复适用宿主、安全、清洁包及审核门禁，不自动扩大旧包权限。
4. **G3：W12 独立 Skill 与 W13 专家统一入口分别验收/送审；G4：W14 决策后才做 W15 Buddy 应用。** 应用不先于所承诺完整场景闭环。

完成判定：全部本里程碑必选工作及各批适用矩阵取得真实证据；条件项明确实施或延期。部署指导不算自动部署，原生九模型不算九模型 MCP，MCP 客户端成功不算宿主成功，静态包通过不算平台解析成功，上传不算送审，送审不算批准，批准不算已发布。仅在实际完成后更新状态，不重做 B01～B07 已保留的有效切片。

<a id="环境与现场资格路线"></a>

## 独立验证里程碑

固定硬件、线上 Demo、现场生产、物理掉电/介质恢复、168 小时/7 天长稳、干净安装与外部发布验收统一登记在 ENV-00～ENV-06。每条证据绑定目标和候选，条件具备时执行。[验证里程碑](docs/roadmap-environment-validation.md)

能力路线只保留代码、协议、确定性恢复、旧格式拒绝、损坏/满盘、取消、未知提交和本地/CI可复现门禁。环境资格缺少目标机或日志时标记 `NOT_RUN/UNKNOWN/DEFERRED`，只阻断对应 Demo/Preview/Beta/Production 或环境 issue，不阻断已经满足代码合同的普通切片。用户后续提供 Demo/现场日志后，按环境路线的 ENV-00～ENV-06 分析版本、机器、时间窗、负载、故障、恢复、资源趋势和证据缺口。

| 原路线来源 | 环境路线归属 | 能力路线保留 |
| --- | --- | --- |
| M19 #125、M25 #174 | ENV-CAPACITY / ENV-02 | profile 定义、runner/verifier、代码正确性和本地缩规模回归 |
| M20 七天 scheduled | ENV-SOAK / ENV-04 | parity harness、场景合同和可复现本地门禁 |
| M39、M41、M42 | ENV-SOAK / ENV-02/04 | 查询、事务、预算、取消、故障和本地性能计量 |
| M40 #352/#367 | ENV-RELIABILITY / ENV-SOAK | Graph API、存储、evaluator、quick kill/reopen、代码回归 |
| KV-LSM G9、M50 T28/T29/T32 | ENV-02/03/04 | G1～G8/G10～G12 的代码/本机门禁；M50 T01～T27/T30A |
| 关系表分批迁移 #439 | [固定硬件容量、长稳与现场重开](docs/roadmap-environment-validation.md#439-关系表分批迁移环境验证) | Legacy/LSM 分批迁移、确定性强杀恢复和真实客户端回归 |
| M42-H07B、#438/#440 | ENV-01/02/04/05 | H01～H07A、已交付排序、受控空间配额及故障清理 |
| M17 Grafana Catalog、M29/M47 宿主、#425 公开包及镜像 | ENV-06 | Server 九模型探测与指标，宿主代码合同，#425 业务消费者故障矩阵 |
| M48-L20B、GH-Issue #398/#399/#402 | ENV-01～ENV-06 | M48-L20A候选、安装脚本、支持矩阵和发布合同 |

2026-12-26 [194 现场日志分析](docs/audits/iotsharp-194-20261226.md)通过 ENV-05 的本实例验收。已核对 IoTSharp 的实际部署、属性写入、时序确认和原生收件箱进度。固定硬件、日增一亿点、混合负载长稳及异机恢复仍待独立验收。各目标见[状态矩阵](docs/roadmap-environment-validation.md#当前状态)。

## 待补验收证据

### M20 — Parity nightly

历史 verifier 已核对 2026-11-24～30 UTC 的七个 scheduled run，原始 light/full 证据 READY 7/7。候选 verifier 继续核对同提交/版本十二类 workflow、最新 attempt、真实 backend 与原始 artifact。scheduled 观察独立于普通代码交付。[逐次回执](docs/roadmap-environment-validation.md#当前状态) · [9/25 历史回读](docs/audits/m20-nightly-readback-20260925.md) · [9/26 历史候选](https://github.com/IoTSharp/SonnetDB/actions/runs/36211622630)

### M19 / M25 — 容量与环境资格

沿用[环境与现场资格路线](docs/roadmap-environment-validation.md)、[固定硬件容量合同](docs/benchmarks/m19-capacity-hardware.md)及 Document verifier；缩规模 hosted validation 仅证明对应行为。固定规模、硬件真实性/attestation、恢复及性能分别验收，代码任务不等待这些环境资格。

### M27 / M35 / M36 / M40 / M41 / M42

已有合同与 gate 不因新里程碑重编号、降门槛或重新声明完成。见[provider profile](docs/benchmarks/m27-provider-model-profile.md)、[M35 质量/预算](docs/m35-filtered-search-budgets.md)、[对象合同](docs/object-client-contract.md)、[Graph gate](docs/m40-graph-367-production-gate.md)、[SQL 内存边界](docs/benchmarks/m42-sql-result-bounds.md)。

## Milestone 43 — 十四套能力与生态发布总收口

#382~#384、本地 CDC/窗口/任务/DLQ/自动投递/桥接及汇总工具移至 CHANGELOG；这里只保留剩余。M44 应用、M45 计算语义、M46 编码各自归属新里程碑。

| 范围 | 状态 | 剩余交付 |
|---|---|---|
| M49（两条产品线） | 🟡 / 🚧 | C01完成，剩余包按模型/操作/语言批次交付；复用已验h2c与typed KV，不扩大为九模型完成。 |
| #385~#390 | 🚧 | 远程同步、schema/冲突、离线续传、客户端及现场故障/容量。 |
| #391~#395 | 🚧 | 远程投递/接管、权限、业务副作用边界与现场恢复，已有本地底座不重做。 |
| #396 | 🚧 | 十四能力完整入口/权限/失败/取消/重启/对账及远程组合。 |
| #397 | ⏳ | 真实发布级原始报告，汇总工具不等于证据。 |
| #398~#402 | ⏳ / 草稿已有 | release 绑定、外部提交/反馈、公开案例、最终验收；提交/收录/排名分开。 |

既有细分与退出见[总索引](docs/roadmap-total-milestone.md)，外部 issue 见[路线快照](docs/github-issues-roadmap.md)。

CAP 生态适配新增统一 `SonnetDB.CAP` 项目（2026-10-09），按用户最新要求合并存储与传输，并通过 Data SDK 覆盖嵌入式与远程；Document 存储、MQ 传输、单 collection 业务+Outbox 事务、幂等索引和持久消费组登记已实现。真实本地/Server/CAP 定向验证及 NuGet 候选包见[集成合同](docs/design/cap-integration.md)；代码/候选验证与 Linux/强杀留在能力路线，掉电、固定硬件与长稳统一见[环境路线](docs/roadmap-environment-validation.md)。EF Core/ADO SQL 存储、MongoDB wire、跨 collection 事务和跨进程消费者租约不在本片交付中。

## 性能观察项

| 编号 | 状态 | 候选 | 进入条件 |
|---|---|---|
| PF1 | 📋 | 级联删除按选择率切索引/哈希 | 1/10/50/100 父键矩阵收益及回滚等价。 |
| PF2 | 📋 | fuzzy 高基数词典结构 | 100k/500k term 证实瓶颈及收益；原至少 2 倍候选门槛保留，不是当前性能声明。 |
| PF3 | 📋 | ANN tombstone 区间/gate | 墓碑是主要成本且不降召回/精确语义。 |
| PF4 | 📋 | `pg_vectorsearch` / PRISM 分区式 ANN | 作为 2026-10-13 Tiger Data alpha 的外部候选，对比 HNSW、IVF-Flat、IVF-PQ 与精确扫描在长尾/分区倾斜/高频更新下的 Recall@K、尾延迟、建索引时间、磁盘/内存和重建成本；厂商自测与 alpha 结果不计入门禁。 |

候选不自动转为必选；有基准后并入 M46/V45-X05 单项评审。

## 4.5 完成与发布判定

1. 必选代码入口、矩阵、回归及适用 AOT/兼容完整；条件项明确交付或延期，不掩盖必选残余。
2. 三条 AI 旅程有真实模型/数据的可复算质量与成本；九模型职责、ACL/删除/取消/恢复和显式写回可追踪。
3. 支持子集的批流/增量/重算等价，迟到/更新/删除和不支持路径明确；至少一次与计算幂等分层，不承诺未知副作用 exactly-once。
4. 编码无损、统计剪枝正确、旧新格式恢复及高熵回退通过；默认由基准决定，优化不牺牲确认写持久性。
5. 适用远程、容量、恢复、跨架构及代码候选证据绑定候选；固定硬件、Demo/现场、物理掉电、安装和长期证据统一按[环境路线](docs/roadmap-environment-validation.md)登记，保持 scheduled 独立观察与 Graph Beta gate。
6. 主路线、总索引、专题、能力索引及 CHANGELOG 状态一致；研究/规划只记录文档已变更，未来功能实际交付后才进 CHANGELOG。

## 已完成范围索引

见 [2026-10-10 Workbench及完成范围归档](CHANGELOG.md#roadmap-completed-archive-2026-10-10-workbench)、[2026-10-03 4.5归档](CHANGELOG.md#roadmap-completed-archive-2026-10-03-45)及[2026-09-21归档](CHANGELOG.md#roadmap-completed-archive-2026-09-21)。归档不关闭本路线保留的剩余验收，也不宣布预览或正式版发布。

## 历史链接兼容锚点

旧链接保持可达，当前计划以本文工作包、真机待办和 CHANGELOG 证据范围为准。旧完成度/实施状态入口改指向上方完成归档。

<a id="当前完成度一览2026-10-06"></a>
<a id="m47-实施状态索引2026-10-06"></a>

<a id="milestone-12--函数与算子扩展pid--forecast--udf"></a>
<a id="milestone-17--可观测性与运行时可见性-observability--runtime-visibility"></a>
<a id="milestone-18--vs-code-数据库扩展sonnetdb-for-vs-code"></a>
<a id="milestone-19--生态适配底座能力关系--kv缓存--对象桶--大量-measurement"></a>
<a id="milestone-19--生态适配底座能力关系--kvcache--对象桶--大量-measurement"></a>
<a id="milestone-20--多模能力对齐与平移测试-parity"></a>
<a id="milestone-24--sonnetdb-studio-管理体验升级document-管理面"></a>
<a id="milestone-25--document-store-验收文档与发布治理"></a>
<a id="m40-修复与发布执行顺序2026-08-23-复盘"></a>
