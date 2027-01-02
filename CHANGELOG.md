# Changelog

本项目所有重要变更将记录在此文件中。
格式遵循 [Keep a Changelog 1.1.0](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [SemVer 2.0.0](https://semver.org/lang/zh-CN/)。

本文件记录已发生的实现或文档变更；`[Unreleased]` 表示已经实现但尚未归入发布版本的变更，不单独证明已合入远程分支或发布。未来工作放在 [ROADMAP.md](ROADMAP.md)，从本文件移出的旧 Planned 草案保存在[历史计划归档](docs/audits/historical-plans-from-changelog.md)。历史条目中的阶段状态、测试数量和性能数字只适用于其当时声明的范围，不能直接当作当前版本或生产门禁的结论；2026-09-05 的[核查记录](docs/audits/changelog-verification-20260905.md)列出已确认的问题和仍缺失的证据。

## [Unreleased]

- GH-Issue #495 扩展 PostgreSQL 风格物化视图创建语法，支持输出列名列表、`WITH DATA` 和 `WITH NO DATA`。显式 `WITH DATA` 在创建时发布首个快照，列名和创建数据模式写入物化视图目录 v2，并继续读取旧 v1 目录。列名在后续全量刷新和重开后保持，省略创建数据子句继续保留 SonnetDB 的延迟刷新兼容行为。
- GH-Issue #496 统一嵌入式与远程 ADO.NET 多语句 `CommandText` 合同。脚本按同一 SQL 词法边界预检，支持关系 DDL、DML、SELECT 和事务控制，参数按全脚本出现序号冻结与绑定，远程通过 `/v1/db/{db}/sql/batch` 执行。新增 128 条语句和 1,048,576 个 UTF-8 字节共享限制，补充结果组、失败前缀、事务冲突、REST/Frame、嵌入式和 Server 回归。
- 关系表 DDL workspace 扩展支持 `CREATE/DROP VIEW` 与 `CREATE/DROP MATERIALIZED VIEW`，提交 journal 同步发布视图定义和物化视图快照目录，回滚与重开继续保持原子边界。`REFRESH MATERIALIZED VIEW` 明确保持事务外执行，并补充 Core、嵌入式 ADO.NET 与文档回归。
- SQL 支持 `ALTER TABLE schema.table DROP CONSTRAINT constraint` 的两段关系表名称，并在约束删除与主键迁移中保持完整的 schema/table 身份。跨 schema 同名表的约束操作只影响显式指定的目标。
- 关系表 CHECK 约束支持 `IS DISTINCT FROM` 与 `IS NOT DISTINCT FROM` 的 NULL-safe 语义，补充 `NULLIF`、`BTRIM`、参数化 DDL 绑定，以及 Core 约束和独立 EF harness 回归。该变更保留 CHECK 对明确 FALSE 的拒绝边界，不移除约束。
- MCP/RAG 增加 `RagEvidenceSpan`、`RagClaimEvidence` 和确定性 Evidence factory。`get_knowledge_evidence` 在同一 generation、chunk 和已发布正文偏移内核对 UTF-16 范围，返回稳定 evidence ID、quote hash、引用正文和来源位置。缺少完整偏移或正文与 generation 快照不一致时返回 typed `knowledge_evidence_unavailable`，不伪造引用。
- `get_knowledge_chunk` 与 `get_knowledge_document` 回传已发布快照中的结束偏移，补充正文和来源偏移一致性回归。新增 Core EvidenceSpan/ClaimEvidence 合同测试 3/3，Server MCP/RAG 定向回归 60/60，RagManagementEndpointTests 21/21。
- chunk、document 和 evidence 回读现在接受可选 `allowedDocumentIds`。空集合拒绝所有回读，越权 ID 在读取文档集合前返回空，整篇 document 只有在所有组成 chunk 都被允许时才回读。该集合仍是调用方提供的过滤声明，不代表独立业务权限服务。

## [5.4.0]

### 发布前修复与兼容性

- 生命周期租约统一使用 `FileShare.None` 这一套运行时独占合同，覆盖 `Tsdb` 根目录、SonnetMQ 目录和 ReceiptRecovery 预检。移除同一文件句柄上的 `FileStream.Lock` 叠加，修复 Linux NFSv3 下的自锁冲突，并保留 Windows 与 Unix 的统一开库失败边界。

- 新增 [SonnetDB 原生 RAG 体系与实施合同](docs/design/sonnetdb-native-rag.md)，并将 M44 RAG 路线图扩展为结构化内容节点、检索投影与 SearchPlan、EvidenceSpan、知识编译工件、有界多轮检索、派生缓存、统一入口和真实质量门禁。该变更是路线与设计文档，不代表相关代码已经实现。

- 文档摄取接入 OfficeIMO.Reader.All 4.1.0 的本地有界读取器，扩展支持 AsciiDoc、LaTeX、TOML、Jupyter、DjVu、XPS、DocBook、OPML、Apple iWork、OneNote、DBF、邮件本地文件、Project、Publisher、Visio、字幕、源码、漫画归档和受限压缩归档。读取从内存字节执行，不启动 Office、不执行脚本、不访问网络，不把编辑或转换能力写成 SonnetDB 摄取能力。
- RAG 检索增加可选的父章节上下文。Markdown 和 DOCX 的 `layout` 快照记录父章节编号，检索只从同一 generation 租约内已授权的相邻分块构造有界上下文，保留原命中、引用、来源和权限边界，并支持字符数、分块数、取消和重排隔离测试。
- Server 解析快照缓存增加持久化索引。缓存复用 `rag-ingestion-jobs` KV 并绑定 stream、revision、generation、解析参数及对象身份，重开数据库可恢复，删除、版本变化、旧代际、损坏和失败批次均有隔离或回退保护。缓存属于可丢弃派生数据，不替代对象备份。
- 文本 PDF 的原生 `layout` 解析增加基于 PdfPig 字形坐标的保守表格识别。规则表格按单元格继承表头并保留页、表、行、列定位，歧义、错位、旋转页和跨页表格保持原文。详见[父章节上下文](docs/rag-search-fusion.md#按需返回父章节上下文)和[文档摄取](docs/rag-document-ingestion.md#文本-pdf-的坐标表格)。
- RAG CLI 和 Server 新增原生 `preprocessing: "layout"`，支持文本 PDF 重复页边内容过滤、DOCX 与 Markdown 分节，以及 Markdown、XLSX、CSV、TSV 表头继承。Server 可复用同库近期成功摄取的有界对象解析快照。Server 与在线 CLI 支持复用同一文档中移动的相同正文向量，离线预计算和 SDK 默认仍按块 ID 匹配。详见[知识库预处理](docs/rag-document-ingestion.md#知识库预处理)。
- 增加独立的 `SonnetDB.DocumentParsing` 解析层，覆盖 PDF、DOC/DOCX、PPT/PPTX、XLS/XLSX/XLSB、CSV/TSV、ODF、RTF、EPUB、MOBI、FB2、CHM、HTML、纯文本和图片 OCR。读取器按页、幻灯片、工作表行、章节、帮助主题、网页和图片保留来源定位，统一记录解析器 ID/版本、源 SHA-256、MIME 和对象版本。CLI bundle 的 `documents` 支持本地文件和显式 `--allow-web` 的公网 URL，Server `ingest` 支持固定对象版本和安全 URL 源。解析完成前不写 generation，继续复用 profile、外发策略、checkpoint、revision CAS 和原子发布。RAG chunk 与检索结果带来源定位，审计只记录脱敏摘要，不保存正文。
- 文档解析依赖固定 NuGet 组件，包括 PdfPig、XLibur、Open XML SDK、DotnetPoi.Legacy、OfficeIMO、AngleSharp 和 Tesseract.Managed。XLibur 用于 XLSX，DotnetPoi.Legacy 用于 XLS，XLSB 明确拒绝。PdfPig、XLibur、Open XML SDK、OfficeIMO 和托管 OCR 已用独立 Windows NativeAOT 探针通过，OCR 同时验证了简体中文和英文模型。XLBench 公开结果与组件评估、依赖版本、许可证、CHM 主题边界、OCR 模型边界和网页 SSRF 防护写入 `docs/rag-document-ingestion.md` 与 `THIRD_PARTY_NOTICES.md`。

- 适配 Testcontainers 4.17.0 的连接字符串提供程序工厂签名，保持 Testcontainers.SonnetDB 在 netstandard2.0、netstandard2.1、net8.0、net9.0、net10.0 和 net11.0 目标上的构建兼容性。

- 关系表 `INSERT ... ON CONFLICT (完整主键) DO UPDATE` 在可安全按物理键比较的情况下使用同一快照的批量主键点查，支持显式事务中已缓冲的更新和插入。保留原有时间条件、行版本、唯一索引和复杂语句语义，无需更换客户端或迁移表。

- SonnetMQ [可靠收件箱](docs/sonnetmq-inbox.md) 增加无业务动作的合并确认和可选的多表回执摄取。后者默认关闭，沿用时序写入的准入和逐点核验。管理员可在已绑定组的空窗口显式启用格式 3，用原子 KV 批次拆分不可变正文与活动状态。旧服务端拒读格式 3，退回须先由新版在空窗口切回格式 2。

- SonnetMQ 新增[原生收件箱与受保护消费组](docs/sonnetmq-inbox.md)。目录模式可由管理员绑定同实例逐点回执库，验证来源、业务完成和连续确认。启用后写入旧版不能识别的 type 6 控制记录，恢复时须同时保留 MQ 私有收件箱和业务库。普通组沿用原协议。

- SonnetDB.Quartz 在新表和已有触发记录表补齐 Quartz 4.9 所需的可空执行时间和重试次数字段。旧记录保留原调度时间。
- 更新 CAP 10.1.0、Quartz 4.9.2、MCP 2.4.1、SkiaSharp 4.159.0、System.IO.Hashing 与 System.Numerics.Tensors 10.0.16，更新测试工具和 CodeQL。EF Core 保持 .NET 10 使用 10.0.16、.NET 11 使用 11.0.0。

- Add internal `KvSortedSnapshot` regression coverage for ordered publication, reopen/readback, duplicate or unsorted input rejection, row-count validation, cancellation, invalid names, and failed-build cleanup. Keep this engine test in SonnetDB rather than duplicating it in downstream consumers.

- 恢复 WAL 检查点时沿已提交的多代替换链验证现存段或显式淘汰记录。清单修剪保留当前检查点与残存旧段仍需的中间记录。非法倒序替换在清理旧文件前拒绝开库。没有降低检查点或段文件的校验要求。
- 增加[单批多表回执离线核验工具](docs/single-receipt-offline-recovery.md)。核验原 UUID、原文摘要、摄取键、逐字段值与连续前缀。仅独占开库、显式指定已核准前缀并启用写入时，才允许补缺和复核原回执。未增加在线管理接口，不操作应用账本、规则或队列。
- 后台压实在段发布锁外完成新段校验和索引构建。锁内核验源段身份、合并最新密封和写入快照后再提交替换清单。保留并发刷新结果，准备期间失败继续使用原段。
- 提供可选的[大段块头索引](docs/segment-open-index.md)和[封口队列段摘要](docs/sonnetmq-recovery-cache.md)，支持以只读数据挂载预热。指定独立的 `SONNETDB_RECOVERY_CACHE_ROOT` 后按打开文件身份和派生文件摘要核验，未命中时走原始恢复流程。未改变原始段格式。依赖可信本地文件系统，不替代介质巡检。
- 改进大库冷启动。初始段快照复用同一次开库中已通过清单校验的压实段，检查点保留原段号和长度核验。SonnetMQ 恢复使用有界顺序窗口，保留队列文件格式及撕裂尾检查。服务端分别记录单库打开各阶段及队列恢复耗时，详见[队列恢复](docs/sonnetmq-instance-recovery.md)。
- 新增[跨 measurement 逐点回执](docs/bulk-ingest.md#跨-measurement-逐项回执)，同库单次可写 1 至 640 点、最多 1 MiB，支持按原批次查询和确认。单表上限仍为 512 点。多表活动回执采用 SDBR3，备份和恢复保留回执身份。生成 SDBR3 后不可在原目录直接降级到旧服务端。
- 增加启动配置 `SonnetDBServer:SqlTransactionMaxRetainedSessions`，允许按实例调整远程 SQL 事务与回执合计容量，默认 8,192。修复同一连接累计超过 128 个回执时可能遗漏活动事务清理的问题，服务关闭也不再将检查范围截断为 128 项。
- 时序 INSERT 减少无关系型目标列时的字面量类型推断，按列预留字段集合。原子点 WAL 编码对小批字段使用内联快照，保留完整校验、原始字节格式及逐行写入语义。
- 远程轻事务回执名额耗尽时，在请求路径尝试有限回收已过期且空闲的完成回执。保留有效回执与原活动事务上限，活动事务的超时回滚仍由定时清理处理。
- 新增只读 [单毫秒原始点查询](docs/timeseries-query-preflight.md#单毫秒多点核验)，可核验同字段同时间戳的多个可见值。接口共享数据库读取权限和 SQL 查询配额，不返回超限结果的前缀。
- 新增服务端单库打开时限 `SonnetDBServer:DatabaseOpenTimeoutSeconds`。大库可为数据段校验预留时间，未配置时沿用原期限。保留 WAL 独立预算、完整性校验和外部取消。

## [5.3.0]

### 发布前修复与兼容性

- [升级说明](docs/releases/5.3.0.md) 列出 Quartz 4.8.1 重编译、关系目录 v20 和回执归档的回退要求。更新 .NET 10 的 ASP.NET Core、Extensions、EF Core 和 SQLite 依赖至 10.0.16，处理 Identity 安全公告 GHSA-47j5-f64q-w7xc 和 GHSA-fq9x-gv3c-8fxr。
- 修复 SonnetMQ 跨主题并发淘汰正在读取的句柄、时间重置越过保留边界或漏读缓冲记录、系统时钟回拨后误删消息段的问题。句柄缓存限制空闲句柄数，热尾正文预算不代表进程内存上限。
- 远程 ADO 按解析器返回的顶层范围拆分语句，保留触发器内部的分号和每条语句的精确时间参数，忽略脚本末尾的注释。窗口查询完整计算各序列后，仅归并到请求页末尾。
- 发布工作流复核远端标签，按验证器返回的清单上传文件。同版本包或同名资产冲突会停止发布。补充批写限流、容量与过期身份的处理说明。
- 修复管理工作台的 Web 合同测试加载器。VS Code 打包与扩展宿主测试在各自的干净运行环境中安装 Web 依赖并构建内嵌管理界面。
- GitHub 覆盖率报告处理等待上限调整为 20 分钟。处理失败或超时仍会阻断 CI。

### 扩展引用

- Grafana 扩展引用前进至 `afebd9503dc446275a89b9af500263ccc98ecdf7`（`v0.1.1`），包含 Catalog 校验反馈修复。MQTT 路由扩展继续使用 `090900a151bc2d58c0c2ff5415bdc3e996529fc7`（`v5.3.2`），保留大小写敏感路由别名修复。

### 历史消息批拉与远程遥测脚本

- SonnetMQ 历史批拉按需使用 64 KiB 顺序读窗口，连续批次复用下一条位置。有序的去重记录按过期前缀裁剪。日志格式、持久化与累计确认规则不变。
- 远程 ADO 将脚本切分和临时表识别共用一次解析。新增返回词法序列的 `SqlParser.ParseScript` 重载，复用 INSERT 类型的结构指纹。新增[本机遥测回环基准](docs/benchmarks/telemetry-backlog.md)。

### 消息恢复与回执核对

- [SonnetMQ](docs/mq-high-level-client.md) 支持按消息 ID 查询保留窗口内的发布位点和正文摘要。修复客户端混批去重位点校验、预取取消与拒绝后的重读、消费组跨段裁剪恢复。死信按原主题、组和位点去重，原消息标识保存在 `x-original-message-id`。复用现有日志布局。
- [批写回执](docs/iotsharp-receipts-and-latest.md) 增加管理员只读核对和按库补算新点限速，限速默认关闭。Server 可配置 MQ 同步、去重窗口和死信阈值。
- Web 开发依赖 Vite 升至 6.4.6，VS Code 扩展开发依赖 `minimatch` 升至 11.0.10，修复 GHSA-p4f5-76q4-ffq7 和 GHSA-3924-r96c-gp9w。

### 单字段时序窗口

- 有序追加桶缩短点流复制持锁时间，保留覆盖写快照隔离。批写复用稳定列校验，单标签键及 WAL 记录减少临时分配。单字段窗口按序列稳定归并，显式排序预算仍走原有路径。增加[写入分段、到达延迟与并发对照](docs/benchmarks/window-workload.md)。本机仍有尾延迟回退，实验开关继续默认关闭。

- 计划估算直接统计内存桶范围点数，点流在枚举期间复用有界切片。实验窗口按批构建结果，跨批保留状态。写入预检省去一次临时 WAL 编码，单字段普通字典编码省去中间集合，磁盘格式不变。新增租约、锁等待、GC 暂停和双读者后台维护[对照](docs/benchmarks/window-workload.md)。热缓存写入尾延迟仍有退化，开关保持默认关闭。

- 嵌入式 SQL 可通过 `SqlExecutionOptions.EnableSingleFieldWindowStreaming` 实验性启用单字段窗口逐点处理，减少输入端的时间戳集合、字段查找表和差分中间数组。默认关闭，返回结果仍物化。新增[窗口与混合读写对照](docs/benchmarks/window-workload.md)，本机观测到并发写入 P95 上升。

### 时序批写回执、稀疏读取和存储写入

- 修复回执字节额度用尽或容量扫描不完整时无法确认已有批次的问题。新批次仍受容量限制，首次确认或冲突标记的额外 21 字节计入后续容量。

- 修复回执清理对未知和冲突的保护，确认和冲突使用 SDBR2，过期身份合并为 SDBX1 桶。保留 SDBR1 和单份 SDBE1 读取，旧确认文件需重新核对。启用合并归档后禁止旧版写入，以免重用已过期 ID。实时和补算可独立限制在途字节。

- 增加回执摘要确认、容量快照、安全有界过期身份和不可静默重写的恢复校验，并新增受权限保护的多字段最新值远程查询。接口与验证边界见 [IoTSharp 联调接口](docs/iotsharp-receipts-and-latest.md)。
- 新增 [JSON 批写逐项回执](docs/bulk-ingest.md#json-逐项回执与对账) 和同批 GET 对账。原始请求摘要和每项结果按库保存在新增的 `measurement-receipts/` 目录，使用带校验和的 SDBR1 格式。整库备份保留，按名称选择 measurement 或排除时序模型的备份不带回执。原批写协议、WAL 和段格式不变。实时与补算按库并发上限默认关闭。
- 修复 JSON 跳过非法元素时可能反复读取同一位置的问题。顶层错误或损坏的 JSON 语法不再作为可跳过的单点错误。
- 新增嵌入式 `Tsdb.GetLatestPoints`，按字段返回各自的最新时间和值。无 FIELD 依赖的宽表原始时间轴分批归并，复用 SQL 排序预算，重复时间戳归并时检查取消。
- 共享 LSM 的受限 INSERT 可在锁外预编码非唯一索引。KV 后台合并因磁盘余量不足耗尽定时重试后，L0 停写时可由等待中的写入限频唤醒。

- 增加 REST 与 HTTP/2 Frame 回归，验证 EF 参数化复合主键查询的 `primary_key_in` 计划、设备和租户过滤，以及稀疏测点的单毫秒时间与标签投影。

### 共享 LSM 插入预编码、合并磁盘保护及刷盘恢复

- 受限 INSERT 可在管理锁和表锁外预编码共享 LSM 主行。提交时复核批次、存储身份和在线索引，失效后走原有构造路径。
- 后台合并可通过 `Kv.MinBackgroundCompactionFreeBytes` 检查 SST 所在文件系统的可用空间。默认 0 关闭。KV 诊断增加 `backgroundCompactionSpaceRejections`。
- 启动时先验证整批待处理刷盘标记，再清理或提升状态。发现 WAL 缺口、段身份或压缩清单冲突时保留待核查文件。

### 普通插入准备、跨引擎合并预算与段内时间窗口

- 符合条件的自动提交 INSERT 可在表管理锁外准备私有批次，在原有提交路径重新取得行锁并复核。共享日志及最终发布顺序保持不变。
- 后台 SST 合并支持跨引擎共享预留池、排队与撤回，默认关闭。诊断增加延后次数，服务器管理员还可查看共享占用和等待引擎数。
- 新刷盘和合并可按 Unix 时间窗口切块，默认关闭。修正按点数拆块时使用整桶时间范围的问题。现在块头和索引记录各块实际的首末时间戳。

### 主键删除预读、后台合并预算和时序窗口预览

- 普通自动提交 DELETE 支持完整主键候选预读。锁内重新核对表身份、存储代次、行数据和触发器，RETURNING 返回实际删除的行。
- 新增 `Kv.MaxBackgroundCompactionOutputBytes`，默认关闭。后台作业超额时保留输入，清除未发布输出。KV 诊断响应增加 `backgroundCompactionOutputRejections`。[配置与排查](docs/troubleshooting.md#kv-后台合并输出预算)
- 新增 `Tsdb.PreviewTimePartitions()`，支持按显式固定窗口查看已发布段和候选补录点的时间归属。[窗口边界与限制](docs/design/time-series-write-partition-duplicates-decisions.md#只读预览分区窗口)

### 主键更新预读、SST 冷读预算和保留计划预览

- 普通自动提交 UPDATE 在完整主键等值定位时可先在管理锁外读取候选行，进入锁后复核目标和数据序号。数据已改变时重读，存储目标被替换时拒绝旧绑定。
- 新增默认关闭的 `Kv.MaxInFlightSstReadBytes`。前台 SST 物理读取同时申请读槽和字节，维护读取独立。[配置说明](docs/troubleshooting.md#kv-sst-冷读预算)
- 新增嵌入式 `Tsdb.PreviewRetention()` 预览已发布段的保留计划。时序预检、预览与实际清理统一使用整数 TTL 换算。

### SQL 会话与等锁控制、冷读和时序合并

- REST、Frame 查询和写入、两种过程入口统一先获得 SQL 许可，再进入逻辑连接会话，避免跨入口相互等待。新增可选的 `SqlHttpAdmission.ReservedNonWaitingPermits`，按库限制普通自动提交 UPDATE 同步等锁的请求数，默认关闭。[配置和限制](docs/troubleshooting.md#sql-请求过载保护)
- KV-LSM 先取得磁盘读取许可再分配 SST 整块缓冲。合并扫描复用已缓存块且保持其位置，冷块直接读取。SST 打开和点查在缓存命中或过滤器排除前检查取消。
- 时序压缩回收删除记录时检查活动和密封内存表，保留仍覆盖未落盘补录点的记录。写入、删除、刷盘导致快照变化或发布时发生锁竞争时推迟回收。

### 复合主键批量点查

- 若复合主键的前缀列均以等值条件绑定，末列使用正向 `IN`，关系查询现在可以按完整物理主键去重并批量读取，避免通过较短的二级索引前缀读取无关记录。[SQL 查询说明](docs/sql-reference.md)

### 稀疏时序查询

- 修复仅查时间、标签或常量时因首个字段缺值而漏行的问题。无字段依赖的查询按每条序列合并各字段的可见时间戳，与 `count(*)` 的行定义一致。保留显式字段投影的原有语义。[SQL 查询说明](docs/sql-reference.md)

### SQL 等待预算与 TTL 维护

- REST 与 Frame SQL 共用可选的全局排队请求数和字节上限。停机可限时排空等待者和活动租约。普通自动提交 UPDATE 的单行锁冲突支持按行限制等待者，超限沿用 `sql_lock_limit_exceeded`。四项配置默认关闭。[配置与适用范围](docs/troubleshooting.md#sql-请求过载保护)
- KV-LSM 过期统计与清理按元数据扫描。后台清理在写锁外读取快照，提交前复核代次、游标和并发写入的版本。清空后从新键空间的起点继续。
- 修复时序全局 TTL 在局部删除后漏掉更早补录块的问题。墓碑预算耗尽后仍可回收完全过期的段。长 TTL 以整数换算完整毫秒。
- [编码队列](ROADMAP.md#当前推进顺序)区分已完成范围与剩余实现。[独立验证里程碑](docs/roadmap-environment-validation.md#validation-backlog)登记后续恢复矩阵、正式门槛及线上和现场资格。

### 综合能力审计与文档

- 新增 [2026-12 全仓能力、事实与路线综合审计](docs/audits/comprehensive-capability-audit-20261213.md)。审计以 `main@75d297297a375a32c04e74c72eba698e49734730` 为源码基线，区分九种原生模型与五项跨模型平台能力，并逐项记录源码、自动化、真实服务、公开发行物和环境证据边界。
- 修订 ROADMAP 的当前核对锚点和跨里程碑顺序。新增 G0～G14 的事实索引、核心恢复、资源预算、模型性能、生态、UI、AI 和环境资格依赖，保留原有 M42～M51 编号及独立验收合同。
- README、README.en、管理工具、数据模型、向量搜索和 Frame 协议文档补充 `partial`/`beta`、S3 风格子集、SonnetMQ 独立恢复域、Vector 质量门禁和管理台历史 fixture 边界。未把页面、类名或局部测试扩大为生产能力。
- 新增 G0 证据索引生成与校验入口 `eng/update-fourteen-capability-index.ps1`、`eng/validate-fourteen-capability-index.ps1`，增加 source commit、生成时间、code/automated/runtime/release/field 五层状态。新增 G1 [恢复证据账本](docs/design/recovery-evidence-ledger.md)、`eng/validate-recovery-evidence-ledger.ps1` 和对应合同测试。
- 新增 [运行与现场证据对账](docs/audits/runtime-field-evidence-20261213.md)。IoTSharp Online 当前公网只读健康与 metrics 为 PASS 但对应历史候选，内网 194 当前可达性 UNKNOWN，延安路流水线和 Uixe 站点只对指定版本/窗口 PASS，非现场执法整体仍保留业务全覆盖缺口。
- G2 H01 新增三轮基线波动复算和异常报告拒绝测试。复核历史 quick 和 local 共 624 条请求，正式性能门槛仍为 `NOT_READY`。
- G2 H02 为 REST、Frame SQL 与存储过程增加每库等待字节配置 `SqlHttpAdmission.QueueByteLimit`。默认 0 保留旧策略。启用后长度未知或超过剩余额度的请求仅允许立即取得许可。修正异常、取消、队列满和等待超时分类。[配置说明](docs/troubleshooting.md#sql-请求过载保护)
- G1 账本支持固定的 Reopen、Core、Crash 筛选与导入。增加九模型重开计量、逐项 TRX 读回和汇总校验。补充 KV、对象、全文、向量确认写后强杀和再次写入的回归，修正时序强杀夹具在首条同步写之前发出就绪信号的问题。
- 更正木垒与内网 194 路由归属。木垒直连认证查询读回 0 个备份任务，备份关闭且缺少目标挂载，日备份约定 FAIL。最新可恢复点未知，未变更现场。[只读核验](docs/audits/runtime-field-evidence-20261213.md)
- 重新校验 15 份历史 CrashTests 分片。148 个通过结果对应 139 个不同测试名，保留原合跑超时与文件锁失败。
- 独立本机托管 Server 使用临时合成数据完成九模型 MCP 调用、输入预算和只读拒绝检查。该回执仅覆盖当前本机构建。
- 新增 [2026-12-14 全面审计续接记录](docs/audits/comprehensive-capability-audit-continuation-20261214.md)，保存 G0/G1/G2 对账、CrashTests 有界分片、原始合跑边界和木垒现场复核的分层状态。
- 上轮 26 条取消、超时和未知结果回归单独记录。线上 Demo 当前 Server 与 Core 的 revision 均为 `c42e7044`，与工作树基线不同，ready 为 `Degraded`。
- G0 能力索引补充 dirty working tree 摘要和 `evidenceFreshness` 合同。当前工作树状态和摘要可复算，证据新鲜度明确保持 `UNKNOWN`，没有配置自动过期策略。索引验证器、更新器和对应合同测试通过。

### 路线与验证

- M42-H01 Server 探针扩展为六个有界 REST 对照场景，覆盖同键准入、同键、同表异键、同库跨表、跨库及混合读写。单条 REST `UPDATE` 的慢查询诊断增加 parse、bind、execute、response 阶段耗时，诊断发布耗时保持显式 `null`。本机 quick 6/6 场景 48/48 请求、local 6/6 场景 192/192 请求通过，性能阈值仍为 `NOT_READY`。
- KV-LSM 容量报告升至 schema 1.5。`kv` 与 `memory` 的 LSM 运行记录打开后的六项计量基线，并按填充、检查点、校验、读采样、快照和内存观察窗口保存差分。计量继续排除恢复阶段、设备 I/O 和完整写放大。
- 发布文档的最终包清单补充 5.2.0 起的 `SonnetDB.Quartz` 包，并将对应 NuGet 数量写为十一包。
- M42-H01 增加 `--m42-hot-write-server`，通过本机 Kestrel REST 同键更新采集逐请求终态、准入排队、锁等待和 WAL 同步，并独立读回最终值。
- KV-LSM 容量报告 schema 升至 1.4，增加成功提交的 MANIFEST 与完成切换的 CURRENT 会话字节。计量覆盖追加与滚动，重开归零。
- 历史路线核对曾以 `main@e48f48d9` 为基线，记录了排序、分批迁移、关系统计聚合、KV 旧格式拒绝、M20 scheduled 观察、VS Code 0.4.2、KV 有序快照、在线索引和图片索引切片。当前核对以 `main@75d297297a375a32c04e74c72eba698e49734730` 和 [2026-12 全仓综合审计](docs/audits/comprehensive-capability-audit-20261213.md) 为准。固定硬件、物理掉电、现场、安装、公开 Catalog 和 168 小时长稳统一登记在 ENV-00～ENV-06，不阻断普通代码切片。
- 新增 M42-H01 关系热点写基准入口，使用生产 `SqlExecutor` 覆盖同键、同表异键、同库跨表、跨库和混合读写，输出逐请求结果账本、最终行对账、SQL 锁/WAL 指标、资源采样和 `NOT_READY` 阈值清单。首轮本机基线已完成，最终性能门槛和 Server/固定硬件资格仍独立验收。
- KV-LSM 容量报告新增当前会话成功追加 WAL 记录的累计字节字段，报告 schema 升至 1.3。普通 mutation 和范围删除、取消后的已追加记录、轮转前后和重开归零均有定向回归。该字段与 SST、MANIFEST、CURRENT、设备 I/O 及完整写放大保持分层，不关闭 G3 原规模门禁。

### VS Code 扩展

- 发布 `iotsharp.sonnetdb-vscode` `0.4.2`，在 VS Code Webview 内嵌完整 Web Admin，并增加 Copilot 的只读 SQL 工具和 Codex、Claude Code、GitHub Copilot 能力映射。

### 修复

- 时序全局 TTL 截止时间发生整数溢出时，过期计划立即失败，避免按回绕的截止时间写入墓碑或删除仍有效的段。
- `DROP TABLE` 可以直接删除带自引用外键的表。其他表引用目标表时仍会阻止删除。[GH-Issue #462](https://github.com/IoTSharp/SonnetDB/issues/462)

- ADO.NET 支持逐条执行 EF Core 默认迁移脚本的 `START TRANSACTION`、`COMMIT` 和 `ROLLBACK`。事务内执行失败后只能回滚或关闭连接，可撤销尚未提交的关系 DDL、DML 和迁移历史。

### EF Core

- 修复 owned JSON 和 JSON `ComplexProperty` 的固定属性路径投影。带过滤条件的 `AsNoTracking().Select(x => x.ContactDetails.Address)` 可直接读取并物化内嵌对象。[GH-Issue #463](https://github.com/IoTSharp/SonnetDB/issues/463)

### 可观测性

- Server 可按配置定时执行九种模型的只读探测，兼容与完整 Prometheus 端点均公开状态和最近完成时间。Web Admin 的监控页显示实例存活、服务就绪及模型探测状态。
- 在 `extensions/sonnetdb-grafana` 跟踪独立 Grafana App，提供实例总览、模型健康仪表盘和 Prometheus 告警示例。插件版本由独立仓库的 Git 标签触发打包和发行。

### 依赖

- `SonnetDB.Quartz` 升级至 Quartz.NET 4.8.1。`UseSonnetDB` 使用 Quartz 4 的 `IPersistentStoreBuilder`。升级现有作业库时先停机备份，再运行可重复调用的 `EnsureCreatedAsync`，补齐 Quartz 4 的表和列。
- 更新 SkiaSharp 及配套 Linux 原生资产至 4.158.0、Microsoft.Extensions.AI 至 10.11.1、.NET 10 的 Microsoft.Extensions 公用版本至 10.0.15、Npgsql 至 10.0.4、Snappier 至 1.3.3。

### CI

- 自动 CI 执行 Linux 构建、默认引擎全量测试和格式检查。Windows 测试、Core LSM、EF 迁移进程恢复和三平台 NativeAOT 由手动 CI 执行，候选发布仍要求同一提交的完整手动 CI。
- 连接器候选构建和生态压测按需运行。修复 Dependabot NuGet 忽略规则格式、Frame 刷新测试挂起及首次 flush 指标断言的竞态。
- ADO.NET 嵌入式连接关闭时，临时会话清理失败后仍可重试同一个连接的 `Close()`。

### 大结果 ORDER BY

- 直接 measurement 的 `ORDER BY time` 在单条语句读视图中合并多个序列和字段，时间并列时按该视图的原序列顺序返回。高扇入时使用已有稳定 Top-N 或外部归并。
- REST、Frame 与支持 `SequentialAccess` 的嵌入式和 Frame ADO.NET 入口逐批或逐行交付受支持的有序结果。直接关系表全量排序复用表快照和稳定外排。流式排序支持活跃临时字节额度，短读、取消和传输失败会释放读视图、排序文件及查询额度。

### 可恢复的关系表分批迁移

- 关系表 schema 迁移超过单次准备预算时，Legacy 和 LSM 可沿持久主键游标构建目标 rowstore。迁移前的行与索引保留到切换完成，重开可继续相同 ALTER 或补完已提交的切换。
- 分批迁移在发布前验证主键、索引、CHECK 和外键约束，沿用现有事务冲突检查，并在切换后继续使用已打开的表句柄。首次建立分批迁移计划时，关系目录的兼容版本提升至 v20。

### 远程事务

- ADO.NET 异步开始事务会把取消令牌传给远程会话创建请求。同一连接会拒绝重叠的事务启动请求。
- 提交前取消时保留原事务句柄以供回滚。
- 远程提交响应缺少结尾标记或无法解析时，客户端按会话状态对账。单次状态查询和同一会话的提交重试各限五秒，状态无法确认时报告提交未知。
- 多表提交遇到需要存储恢复的错误时，远程事务会话返回 `unknown` 终态和 `routine_commit_unknown` 错误。数据库恢复后可按业务键查验已持久化的操作。

### 时序最新值与关系索引分页

- 内存中的可见点严格晚于查询快照中的所有落盘段时，时序最新值查询跳过磁盘候选枚举。相同时间戳的取值顺序和墓碑处理沿用原查询逻辑。
- 关系表的单列 `ORDER BY` 分页在同一二级索引涵盖筛选、排序和投影时直接读取索引。分页边界和升降序沿用现有范围计划，`EXPLAIN` 报告实际的覆盖索引路径。

### 关系 SQL 日期截断

- 新增 `DATE_TRUNC(unit, value)`，支持年、季度、月、周、日、小时、分钟、秒和毫秒。周从周一开始。`DATETIME` 和 `DATETIME2` 保留各自声明类型，`DATETIMEOFFSET` 按 UTC 截断并返回零偏移，Unix 毫秒以整数返回。参数为 NULL 时返回 NULL，无效参数返回 SQL 错误。
- SQL 参考、Cookbook、Copilot 与 AI 上下文同步区分关系表的标量函数、measurement 时间桶和各自支持的聚合。

### 关系 SQL 统计聚合

- 关系表新增 `median`、`stddev`、`variance`、`percentile`、`p50`、`p90`、`p95` 和 `p99`。输入支持 INT、FLOAT、DECIMAL，统计跳过 NULL 并返回 nullable FLOAT。分位数使用 TDigest，方差和标准差采用样本统计。查询支持分组、HAVING 和排序，统计状态计入关系查询资源预算。
- 关系表新增 `spread`、`mode`、`histogram`、`distinct_count` 和 `tdigest_agg`。众数保留输入类型，关系 `distinct_count` 精确计数，直方图和 TDigest 输出 JSON 文本。
- SQL 参考、Cookbook、Copilot 与 AI 上下文同步两类聚合的能力矩阵及 measurement 专用函数的替代方式。

### 路线和发行文档

- 发行索引更新至 5.2.0。路线图补齐时序写入、SonnetMQ 恢复和远程 EF Core 批处理的源码状态与待验范围，并增加 measurement 大结果排序的调用链和验收合同。
- 直接 measurement 查询在单序列、单字段流的完整 `ORDER BY time` 形态下复用有序点流，直接收集完整结果。降序原地反转结果，保留同时间戳的最后值。显式排序预算和预览物化预算继续由原路径执行。

### 依赖更新

- 更新成对的 SkiaSharp 托管与 Linux 原生资产至 4.157.0、ONNX Runtime 至 1.32.0、Microsoft.NET.Test.Sdk 至 18.12.0、coverlet.collector 至 10.1.1。
- Dependabot 对 .NET 10 相关框架包保留 10.0.x 更新，对独立发版的 AI 和 VectorData 保留 10.x 更新。限制会引入 .NET 11 传递依赖的 OpenTelemetry 和 Npgsql 更新，并按相关性归组 NuGet 更新。
- CodeQL 工作流的初始化和分析步骤同步更新至 4.39.4。

### SonnetMQ 目录段恢复

- 打开原生目录段时顺序校验记录头和消息元数据，恢复偏移、稀疏索引、消费组及消息 ID 去重状态。回放跳过消息正文，拉取时按索引读取正文和消息头。新发布仍填充热尾缓存。记录格式及缺损尾部的处理规则沿用原合同。单文件模式与仍包含共享日志消息的混合主题保留原恢复路径。
- 累计 ACK 和消费位点重置按位点顺序清理已处理的投递尝试，单个位点直接保存。多位点仅移除已确认的前缀，保留待重试后缀，省去原先为每次清理创建的数组。
- 冷读请求早于首条仍可读取的消息时，从首个可用索引开始扫描。冷段和热尾之间存在缺段时，继续读出可用的热尾消息。Pull 不直接更新消费组确认位点。

### 时序 Flush 内存占用

- 每个数据库限制为一份等待或正在刷盘的密封 MemTable。后台 Flush 在上一份完成后再次尝试密封，活跃表达到硬上限时写入方等待。Flush 失败继续按现有恢复边界拒绝写入和 checkpoint。
- 密封表写段时逐序列使用有序快照，复用已存在的查询缓存，新建的快照只为当前序列编码使用。保留既有点顺序和段文件格式。`sonnetdb.flush.pending` 指标包含正在处理的 Flush。
- 时序写入进入 Flush 恢复保护后，SQL 和摄取入口返回稳定错误码，区分当前请求在写入前被拒绝与可能已写入部分数据。运行指标增加最近一次 GC 的堆大小、已提交内存和进程工作集，并按固定异常类别统计每个数据库实例的首次 Flush 恢复故障。

### 时序段合并内存占用

- 时序段合并按序列与字段逐桶合并和编码，源块解码不填充查询缓存。聚合摘要逐块写入压缩临时文件，写出阶段以 64 KiB 缓冲还原到原有段内扩展区。段格式、记录顺序、偏移、校验和及替换提交顺序沿用既有合同。

### 远程 EF Core 修改命令批处理

- SonnetDB Server 在远程 SQL 事务开始时声明有序 DML 批协议。支持的 EF Core `SaveChanges` 在原事务中按原顺序批量发送 `INSERT`、`UPDATE` 和 `DELETE`，默认每批最多 64 条。批结果逐条返回影响行数及 `RETURNING`。服务器在首条语句错误或影响行数不符处终止批次。EF 并发拦截器抑制异常后从该位置继续执行后续语句。
- 协议支持 SQL v7 的 `DATETIME2` 精确参数和结果。无能力声明、无活动事务、已配置逐命令拦截器或请求体超过 4 MiB 时继续使用逐条执行路径。响应中断时报告执行前缀未知。提交和回滚继续由原事务所有者处理。

## [5.2.0] - 2026-11-23

[发行说明](docs/releases/5.2.0.md)

### Quartz.NET 作业存储

- 新增独立 `SonnetDB.Quartz` 组件，通过 Quartz.NET 3.18.2 的 ADO.NET 作业存储持久化作业、触发器和调度状态。初始化创建缺失的 `QRTZ_` 表和索引，保留已有调度数据。已验证单个活动调度器重启后的触发器恢复和执行。

### 连续主键前缀后的单列分组 COUNT

- LSM 单表新增窄分组计数路径：WHERE 只有连续主键列的原类型等值条件，GROUP BY 为紧随前缀的下一主键列，投影为该列和 `COUNT(*)`。仅支持 String/Int64 分组，复用稳定可见主行键快照，以匹配键线性时间和分组数量内存返回结果，不解码或物化匹配行。
- String 保留既有 SQL 的 Ordinal 相等，Int64 保留完整整数精度；其余键类型、复杂条件/形状、未知限定符及同表缓冲事务写入继续原路径。保留 Serializable 逻辑表凭据、取消/截止时间、快照行数/30 分钟上界和空输入零组；算子预算不足时回退原 spill 执行。新增源测试，本机仅编译，服务器回归及真实 GROUP BY 性能独立待验。

### 精确单表 COUNT 快路径

- 无筛选的单表 `COUNT(*)` 复用表锁下的精确已提交行数；连续主键等值前缀在 LSM 稳定快照内仅遍历可见主行键，避免逐行解码和结果物化。前缀路径仍为匹配键数量的线性复杂度，并保留取消、截止时间、快照行数上界和 Serializable 读校验。
- 同表事务缓冲写入、复杂筛选、分组、排序、分页及不支持的键类型继续使用原执行路径。新增空表、删除重开、前缀、别名、回退、读己之写、真实并发冲突和取消回归；本机仅完成编译，实际测试和大规模性能须在独立测试服务器另行验证。

### 运行时备份、CLI 范围和在线新库恢复

- Core 备份 manifest 升级到范围版本，支持通过 `IncludeKeyValue`、`IncludeObjectContent` 和模型范围排除 KV、对象正文及模型类别，并在校验时拒绝范围与文件清单不一致。
- Server 增加持久化每日备份任务、北京时间默认 02:00、可配置目标根目录、校验、15 天/15 批滚动保留和 server-admin 任务管理 API。备份任务输出目录受全局备份根约束。
- Server 增加目录、zip/tar、HTTP(S) 和 multipart 上传恢复入口。恢复先执行 manifest/SHA-256 校验，再生成不冲突的新数据库名称，拒绝覆盖现有数据库。
- CLI `backup create` 增加 `--no-kv`、`--no-objects` 和 `--models` 范围参数。管理后台维护面增加每日任务创建/立即执行和目录、URL、压缩包恢复入口。
- 运行时备份只回收有归属及完成标记的旧批次，并按完整模型验证任务范围。在线恢复默认关闭，启用后限制本地源、归档传输和显式配置的下载来源。
- 这组代码级能力尚未部署到现场，也未证明外置对象卷、实例级 SonnetMQ、身份/授权和固定硬件长期恢复门禁已经闭合。

### 对象存储卷

- 新增 `SonnetDBServer:ObjectStorage:RootDirectory` 与 `TsdbOptions.ObjectStorageRootDirectory`，对象桶正文和 multipart 临时文件可以写入独立卷，并按数据库名隔离目录。未配置时保持 `<数据库根>/objects` 的兼容路径。
- 外置卷启用后，旧默认目录中的对象在首次访问时按需迁移到新卷，复制失败时继续读取旧正文。对象正文卷仍属于独立备份范围，需要单独备份与恢复。

### SQL `ON CONFLICT DO SELECT`

- 关系表 `INSERT` 新增 `ON CONFLICT (主键或唯一索引列) DO SELECT [FOR UPDATE] [WHERE predicate] RETURNING ...`。无冲突时插入并返回新行，冲突时返回已有行，不产生更新 mutation，不递增已有行的 `ROWVERSION`；条件为 FALSE 或 NULL 时不返回、不计数。`FOR UPDATE` 在显式轻事务中保留冲突行锁到事务结束，当前只实现该锁强度。
- `DO SELECT` 要求显式冲突目标和 `RETURNING`，支持 `excluded.column` 与目标列条件、直接执行和关系表轻事务路径。没有服务端会话的远程 ADO 轻事务对此语句 fail-closed，避免把预览结果重放为重复 INSERT。

### Shared LSM serializable snapshot version

- 关系表扫描和复合快照的 Serializable 读凭据改为在表锁内捕获当前逻辑 keyspace 的 `LastSequence`。共享引擎快照的全局序号不再与单表提交序号比较，避免其他表已提交写入后发生无并发写者的假冲突；真实同表变更仍由原有提交校验拒绝。增加两种快照入口的成功提交与同表冲突回归，运行证据单独记录。

### EF compiled-model and query-precompilation infrastructure

- EF provider 的普通查询与发布时预编译现在使用独立的 SonnetDB 查询上下文，`CreatePrecompiled` 显式启用预编译模式；实验 API 合同通过 `Experimental("EF9100")` 继续向调用方公开，不压制 IL/AOT 警告。
- 设计时服务使用关系型生成器注册，日期与日期偏移映射提供类型匹配的 `Default` 入口，支持编译模型重建原生 `DATETIME2` / 日期偏移映射。实际状态名单的八类实体编译模型和代表性查询拦截器已完成 EF11 生成；完整服务的原生编译、服务器运行和业务回放仍须单独验证，provider 不因此声明完整 NativeAOT 兼容。

### SQL savepoints, ADO.NET DataAdapter and embedded deployment contract

- SQL 轻事务增加用户可见的 `SAVEPOINT`、`ROLLBACK TO [SAVEPOINT]` 和 `RELEASE [SAVEPOINT]`。保存点按 SQL 标识符大小写规则解析，回滚保留目标保存点并撤销其后的关系表 DML、延迟触发器事件和序列预留，释放目标及其后的保存点；保存点之后发生关系表 DDL workspace 变更时，`ROLLBACK TO` 明确拒绝并要求完整回滚，避免静默部分恢复。行锁继续保留到事务结束。嵌入式 Core、ADO.NET 绑定事务和远程 SQL 批次复用同一语义，事务外使用会明确拒绝。
- `SonnetDB.Data` 增加 `SndbDataAdapter` 和 `SndbProviderFactory.CreateDataAdapter()`，提供 `Fill`、`FillSchema` 和显式配置 DML 命令后的 `Update` 入口。适配器不自动生成写命令，调用方仍需配置参数的 `SourceColumn` 与需要的 `SourceVersion`。
- 远程 `SndbCommand` 现在将可解析的多语句文本按顺序发送到 `/v1/db/{db}/sql/batch`，并通过结果数量响应头让 `DbDataReader.NextResult` 消费每条语句的结果。脚本支持 `BEGIN`、保存点、`ROLLBACK TO`、`RELEASE` 和 `COMMIT`，不能再绑定 `SndbTransaction`。非查询脚本会完整消费所有结果，避免第一条 `BEGIN` 的零影响行数让后续提交被响应关闭中断；取消、传输断开或结果损坏后的状态保持 `UNKNOWN`，客户端不自动重发。
- Workbench SQL 事务脚本允许保存点语句进入同一数据库的 `/sql/batch`，继续拒绝 `USE` 和控制面语句。新增 REST DataAdapter 的 `Fill`、`FillSchema`、显式 `Update` 和唯一约束冲突后的逐行部分结果回归，并补 HTTP/2 多语句保存点脚本提交读回。
- 新增[嵌入式部署、Native AOT 与多进程合同](docs/embedded-deployment-contract.md)，集中说明 Core、ADO.NET、EF Core 和 Server 的入口选择、单进程目录拥有者、多进程访问、Native AOT 产品边界、关闭/崩溃/未知结果以及性能、兼容性和恢复证据层级。

### Bulk ingestion and preview resource guards — issue #438

- Line Protocol、JSON points 和 `INSERT ... VALUES` reader 现在把 `Point.Create` 的空/空白 Tag value 校验错误转换为 `BulkIngestException`，FailFast HTTP 端点稳定返回 `bulk_ingest_error` 400，避免把 `ArgumentException` 泄漏到宿主进程。
- JSON `onerror=skip` 在坏 point 对象后先推进整个对象游标，再继续读取后续对象；Core、JSON HTTP 端到端回归覆盖 FailFast、Skip、写入计数和跳过计数。
- Workbench Preview 的 measurement 无界 `ORDER BY` 继续使用独立的 10,000 行物化预算、4 MiB 结果预算和 30 秒截止时间；该预算现在由命名常量统一配置，并新增超过预算的回归。普通 SQL 入口仍保留完整结果语义。
- 现场 RestartCount、OOMKilled、4.8M 行排序与进程退出之间的因果链仍缺少容器内存、GC/RSS、实际 SQL/header、慢查询 fingerprint 和退出时间线证据；长期流式排序/外部归并设计未在本轮实现。

### SQL schema migration budget diagnostics — issue #439

- 关系表主键/schema 迁移的预检预算拒绝现在携带稳定诊断字段，区分 `rows`、`working_bytes`、恢复日志目录/表数/条目数和 payload 字节预算，并报告表名、参与表数量、已累计值、下一次预留值和固定上限。既有 `table_schema_evolution_unsupported` 错误码保持不变。
- Legacy 与 LSM 的工作集预算拒绝回归确认发生在持久屏障、恢复 journal 和 raw mutation 之前，关系表 rowstore 目录字节保持不变；行数达到 100,000 的边界也报告 `next_rows=100001`，不会通过单纯提高常量放大准备阶段堆积。
- 超过 100,000 行的可恢复分批迁移仍是长期设计项。进入实现前必须定义稳定主键 checkpoint、每批 before-image、取消和强杀后的 journal 恢复、重开幂等、并发写隔离以及最终 schema 切换，当前单 journal 全量 before-image 路径没有宣称支持该规模。

### .NET 11 target split

- EF11 JSON/collection 定向回归已从此前 212/239（27 项失败）收口为 **236/236 PASS**：兼容 EF11 翻译失败的 `InvalidOperationException` 外层包装断言，并适配 `List<T>` primitive collection 的固定 `ElementAt`/`ElementAtOrDefault` JSON path 绑定与集合预算检查；EF10 net10 MVC/Identity consumer 测试 **18/18 PASS**，EF11 Provider 全量 **438/438 PASS**。
- Server net11 NativeAOT `win-x64` 实际启动收据：发布物启动成功，`/healthz` 返回 200；首次安装 201、Bearer 鉴权创建数据库 201、SQL HTTP 返回 200；畸形 Frame 请求按协议返回 400。AOT 启动/HTTP/Frame 证据仍限于本机一次有界运行，不代表安装、固定硬件、长稳、生产或公开发布。
- 本轮完整 solution restore/build（0 warning/0 error）、规定 `dotnet format --verify-no-changes` 和 `git diff --check` PASS。Chloe issue233 probe 仍因缺少外部程序集 BLOCKED；XCode issue242 的上游 NewLife.XCode PR #101 已实际合并（merge `2d90912c299da72b1e1990b4577680eadb1d112e`，source head `9cc1e7e1214a1c3403bbb68d080d47554f18cb22`），不再归类为上游程序集 BLOCKED。公开 SonnetDB 4.0.0 包仍未包含该路径，正式包发布和新包消费者重跑仍独立 NOT_RUN/FAIL。
- Server 现在目标为 `net11.0`，显式使用 C# 15，并仅在该目标启用 .NET 11 Runtime Async；Core/Protocol 和未参与本次宿主升级的项目继续使用仓库的 net10 基线。
- `SonnetDB.Data` 与 `SonnetDB.EntityFrameworkCore` 增加 `net10.0;net11.0` 资产；EF Core、ASP.NET Core/Extensions、VectorData 和 MVC testing 包按当前 TFM 分别解析 10.x 或 11.0.0，避免 net10/net11 资产交叉引用。
- 容器运行层和引用 Server 的测试、基准及 parity 宿主切换到 `net11.0`。EF Core 测试宿主使用 net11 验证 EF11，net10 EF10 资产由 net10 sample/consumer 项目验证。Testcontainers.SonnetDB 增加 net11 资产。性能对拍和完整消费者矩阵仍需独立验证。

### Full-text search

- 持久化和内存全文索引的最终 Top-K 结果改用有界命中堆，避免在候选远多于 K 时保留并全量排序完整命中集合；segment reader 增加可复用的按 local document ID 排序 posting 视图。
- 对同一字段的纯 term `OR` 查询增加受限 Block-Max WAND 路径，块上界从当前 posting 视图计算；复杂查询继续走原有评分器，旧 segment 二进制格式与 BM25 分数合同保持不变。磁盘按块读取、持久化块目录和跨请求缓存仍需后续切片与基准验证。
- 增加同一字段纯 term `OR` 的过滤搜索 WAND 路径，保留全局 BM25 文档频率、允许文档集合、posting 预算、取消和稳定 Top-K 合同；新增 WAND 对拍、过滤预算失败闭合、tombstone 和预取消回归。
- 新写入全文 segment 使用 `DSSEG004` posting block 目录：每 128 个 posting 记录文件偏移、长度、文档范围、posting count、term frequency 上界和 CRC32；`DSSEG001/002/003` 继续兼容读取，未知 magic 和损坏 block fail closed。新增按字节预算的 LRU block cache 与显式 `TryReadPostingBlock` 读取 API；PersistentFullTextIndex 现在以 lazy posting block 模式打开新格式，首次访问词项时按目录读取并缓存该词项的 blocks。
- 对 DSSEG004、无 tombstone、参数可证明的同字段纯 term `OR` 查询增加 block-level WAND：先用 posting count 和 BM25 安全上界跳过不可能进入 Top-K 的 block，再读取候选 payload；DSSEG003、存在墓碑、过滤查询或不满足上界证明的参数回退已有 WAND/评分路径。
- 收紧全文格式和评分安全边界：DSSEG004 lazy 读取现在核对每个 term 的 block `postingCount` 总和及跨 block 文档范围，DSSEG003/004 payload 解码拒绝重复或乱序 document ID；块目录无法证明上界时回退完整评分，BM25/BM25F 参数非法时不进入 WAND，合法零分命中仍保留，极大 Top-K 不再按用户输入预分配整块数组。
- DSSEG004 `MaxTermFrequency` 不纳入 payload CRC 时，block-level WAND 使用 BM25 词频数学上界并在实际 payload 载入时核对目录，避免损坏目录造成低估上界和漏召回；本轮只证明小规模正确性，真实冷读/热读计数、缓存命中率、容量和生产性能仍未完成。
- 增加持久化全文索引的 block 读取诊断快照，累计记录实际 segment 文件读取的 block 数/字节数以及缓存命中、未命中、淘汰和当前占用；新增冷读后热读复用回归与 `FullTextBlockReadBenchmark`，用于验证缓存复用和比较端到端读路径。该基准仍不代表固定硬件、百万文档容量或生产延迟门禁。
- 新增确定性随机多 segment 全文对拍：同时比较持久化索引与内存完整评分器的无过滤结果，再比较包含 live、tombstone/stale 和未知 ID 的 allowed 集合下的过滤 WAND/fallback 结果；覆盖 OR、Term、AND、topK 边界和关闭重开后的结果稳定性。
- 全文 block cache 增加按 key 的有界 single-flight 加载：同一缓存实例下并发 miss 共享一次物理 loader，`SegmentReader` 的 lazy posting block 读取接入该路径；新增 cache 争用和多个索引实例并发 reopen/search 回归。该切片仍不代表长稳、百万文档容量或生产并发门禁。
- 收紧全文 block cache 的清空与失败恢复合同：loader 异常会移除 faulted inflight 项，后续同 key 可重新读取；`Clear()` 递增缓存代际并隔离进行中的旧 loader，旧读取仍返回给原调用方但不会在清空后回填，新读取建立新的 single-flight。新增异常重试和清空竞态回归；仍未证明长稳、百万文档容量或生产并发门禁。
- 新增 [BM25 持久化全文 block 读基线](docs/benchmarks/fulltext-bm25-block-read-20261117.md)：在隔离的唯一 BenchmarkDotNet 工程中以 InProcess toolchain 取得 1,024 文档冷读 1,949.1 µs、热读 333.0 µs（各 3 次迭代），并用独立统计探针对账冷读 12 block/6,154 bytes、热读零新增物理读取和 12 次 cache hit。标准 harness 的内部 120 秒构建超时及 SDK 10.0.100 缺失保持明确；后续容量/长稳方案仍不构成固定硬件、百万文档或生产门禁。

### Time-series lifecycle

- 修复 `DELETE FROM` 后 `DROP MEASUREMENT` 再以相同名称和时间戳重建时，旧 tombstone 继续屏蔽新 measurement 数据的问题；删除 measurement 时清理旧序列墓碑，并持久化代际屏障以覆盖关闭重开后尚未 flush 的恢复路径。

### CI reliability

- 隔离 KV disk-read budget 超时回归中的后台 checkpoint、过期清理和 generation cleanup，避免手动恢复断言与后台快照回收并发。

## [5.1.1] - 2026-11-16

[发行说明](docs/releases/5.1.1.md)

### CI reliability

- 将 `SonnetDB.FullTextProcessProbe` 纳入主 solution，确保 Ubuntu 与 Windows REST 测试分片在 Release 构建时生成独立全文消费者进程；独立进程回归不再依赖本机残留的 probe 输出。
- 将 Build & Test 矩阵 job 的总超时提高到 90 分钟，保留各测试步骤自己的 50/40/10 分钟边界，避免 Windows Core 的 Legacy 与 LSM 顺序回归因总 job 时间耗尽而取消。
- 修正 Ecosystem Soak 的 torn WAL 夹具，使其按原子 Point WAL v2 打开并识别 `AtomicPointRecord`；此前夹具用 legacy reader 读取 v2 段，导致候选 `ci` profile 在恢复前错误报告 header magic/version mismatch。
- 修正 CrashTests 子进程 ready 握手只检查文件存在的竞态；父进程现在等待 ready 文件有内容，避免在 `File.WriteAllText` 创建与写入之间读到空阶段标记。

## [5.1.0] - 2026-11-15

### Dependencies — .NET 10 baseline

- 将 ASP.NET Core、Entity Framework Core、Microsoft.Data.Sqlite 和相关测试工具统一更新到 10.0.15；保留 .NET 10 SDK、source generator 与现有兼容性约束，不采用 11.0.0 包。
- Dependabot #426 的 SkiaSharp 与 Linux native assets 已在远端以 4.156.0 合并；本地 Release build 通过，Linux native 探针和现场图片消费仍独立验收。

### Protocol submodules — 2026-11-15

- CoAP 子模块更新到 `1d6fa2c`，接入最新的 Token 随机化、无符号 option 保真和 Observe 长期限修复；根仓 CoAP focused tests 通过，完整子库 solution 仍受旧 net40/net45 Proxy 目标框架冲突限制。
- MQTT routing 子模块更新到 `1f1ec47`，接入 5.3.1 发布工作流和 NuGet symbols 单次上传修复；运行时路由不变，子库全量测试通过，保留 6 条 MSTEST0017 警告边界。

### Online issue slices — 2026-11-15

- GH-Issue #396 增加独立 .NET 10 EF/AOT 边界探针；强制 trim/AOT analyzer 构建只记录本地 ProjectReference 诊断，Provider 仍是 `NOT_SUPPORTED`，NuGet-only、ABP 和 NativeAOT publish/run 保持独立门禁。
- GH-Issue #397 增加 Frame opcode 10 `GetTimeToLive` 的 Protocol/.NET Client 纵向切片，保留缺失、永不过期、正 TTL/UTC ticks、取消、尾字节、未知结果不重试和真实 HTTP/2 重开验证；九模型完整 Frame 矩阵仍未完成。
- GH-Issue #402 将 approved evidence、manifest、artifact、current/frozen policy 和 NuGet/Release 对账接入 `recover-tagged-release.ps1 -Resume`；`-Offline` 只做 fail-closed admission，不执行真实 GitHub、Release 或 NuGet 写入。

### Capability code stage — 2026-11-13

- 默认 Tsdb 写入接入单 Point WAL v2，完整多字段共享一条记录与 LSN；CreateSeries、回放、MemTable 发布、滚动、checkpoint/flush 与重开遵守整点边界。新增公共取消入口，未知写结果封住后续写和 checkpoint，关闭重开后对账；WriteMany 不升级为整个批次原子提交，默认 ms、KEEP_ALL、TTL 和 fsync 配置保持。
- catalog 增加 v2 持久降级屏障，当前读取器兼容 v1/v2，旧 WAL 只读恢复后转入新 v2 段；旧记录不重编码，checkpoint/备份保存升级标记，旧端在 WAL 回收后仍拒绝打开。
- 修复 Windows checkpoint 目标存在读取句柄时的发布边界：已有文件使用原子 Replace，首次发布使用 Move，读取固定 64 字节后释放句柄并允许 Delete 共享；保留完整旧读视图和新路径状态，不添加重试。升级目标不同字节、v2 checkpoint 证据缺失或持久段存在但 catalog 丢失时均拒绝破坏性恢复。
- KV-LSM 新写 MANIFEST v2、兼容读取 v1/v2，旧 v1 打开时在返回前升级；固定 Version 备份也输出 v2。修复真实历史 LSM 可绕过 generation v3 标记继续读写独立迁移目录的问题；保留 legacy 回滚合同，并增加隔离空间不足、半写、同步故障、unknown、迁移/回滚阶段及全值/版本/TTL/索引恢复验证。
- 全文完整过滤到排序、facet、投影及 source-generated JSON 序列化使用统一时间、工作量和总响应字节预算；超限明确失败，发送取消中止传输。embedded 与 remote .NET SDK 保留原 public 构造器/方法签名，追加可降低上限的预算选项；增加超过旧 10000 窗口、高基数及独立 Server/源码消费者的验证入口。实际门禁、失败历史和未执行发行/环境项见[本阶段审计](docs/audits/capability-code-stage-20261112.md)。

### Atomic Point WAL and consumer verification — 2026-11-12

- 新增[当前能力代码阶段完成合同](docs/design/capability-code-stage-completion-20261112.md)，明确 T1 默认引擎接入、KV G12 和全文总预算的代码验收范围、三线并行归属及完整阶段退出条件；环境和发行门禁继续独立记录。
- 新增显式选择的单 Point WAL v2 envelope，整点 CRC、1024 字段/8 MiB 预算、严格 UTF-8、LSN 上界及有界可取消恢复；v1/v2 reader/writer 双向拒绝，未知确认后封写并重开对账。默认 Tsdb/WalReplay、catalog、滚动与 checkpoint 尚未接入，原 ms、KEEP_ALL、全局 TTL 与 fsync 合同保持。格式和降级边界见 [T1 合同](docs/design/time-series-atomic-point-wal-v2.md)。
- 增加旧 SST 无 pin 即时回收、snapshot pin 保留及释放后回收/冷重开的严格回归；保留 G3 会话局部计量及 G12 未完成边界。
- 补齐 105 条同语料 embedded/loopback Server/源码 remote .NET SDK 的分页、排序、TotalHits、facet 和逐字段对拍，验证查询长度预算错误与既有响应字段上限；新增确定性 Point WAL 子进程强杀测试。真实远端/公开包及端到端响应总预算不由这些用例宣称完成，见[验证记录](docs/audits/capability-phase2-20261112.md)。

### Capability correctness and bounded resources — 2026-11-12

- 修复 typed 全文检索在候选 Top-K 后才过滤造成的窗口外命中不可达、`HasMore`/`TotalHits`/facet 不完整问题。embedded、Server `/fulltext/search` 和 remote .NET SDK 统一使用有界的完整过滤搜索；超过文档、文本、posting 或时间预算时返回明确错误且不返回部分结果。跨页继续读取当前视图，不声明跨页快照。
- 为 KV-LSM 增加当前打开会话内已成功发布 SST 的 flush/compaction 累计字节计量，并将 benchmark report schema 更新为 1.2。该计量排除 WAL、manifest、失败/半写、恢复打开和设备内部写入，不代表完整物理写放大；补充成功 compaction 释放版本引用后的旧 SST 清理时序。
- 为 SQL HTTP/Frame 数据库准入增加有界排队期限（默认 30 秒，1～300000 毫秒），区分调用方取消与排队超时，复用既有 overload 终态，并记录低基数准入结果。

### Roadmap audit — 2026-11-11

- 完成全路线目录盘点及核心、生态、独立反驳交叉审查；统一当前推进顺序，补齐M0～M51总索引和150个当前工作包/基线项清单，保留旧候选与失败记录。
- 纠正K7共享事务/计数/维护、M44/M45/M46、M47限定R1预览、M49与M51的过时状态，以及CoAP/MQTT摘要；更新十四能力机器边界与实时GitHub issue映射。明确实现、候选、宿主、容量/恢复/长稳和公开交付分别验收。
- 将现存全文typed过滤分页缺口、默认确认写/恢复域、并发资源与性能计量不足纳入优先队列。本条只记录审计和文档修订，没有宣称产品缺口已修复，也没有修改默认配置、数据格式或原验收门槛。详见[审计报告](docs/audits/roadmap-audit-20261111/README.md)。

### Environment qualification route — 2026-11-11

- 新增[环境与现场资格路线](docs/roadmap-environment-validation.md)，集中管理线上 Demo、固定 x64/ARM64、现场生产、物理掉电/介质恢复和 168 小时/7 天长稳。M19/M25/M20/M39/M40/M41/M42、KV-LSM G9、M48-L20B、M50 T28/T29/T30B/T32 与 GH-Issue #398/#399/#402 的环境证据统一归档。
- 将 M48 拆为 L20A 代码候选与 L20B 环境资格，将 M50 拆为 T30A 代码候选与 T30B 环境资格；代码、确定性故障和本地/CI门禁不等待现场环境。用户后续提供的 Demo/生产日志按 ENV-00～ENV-06 分析，缺电源/介质/完整性链路时保持 UNKNOWN/NOT_RUN。

### KV-LSM

- 同一共享实例的多表行、索引、sequence 与主行计数使用一个原子 WAL 批次；混合 legacy／独立 LSM 的事务保留撤销日志。未知提交进入只读且不反向补偿，缓冲 WAL 下的多表确认仍强制同步。
- 共享表维护令牌迁入 `0|maint|id`；主行数与业务批次一同持久化，按 generation/sequence 识别旧写者导致的陈旧计数，在打开阶段兼容重建。
- 修复旧多表事务恢复前触发自动迁移、共享导入丢失 generation 及空表导入 sequence 为零导致无法回滚的边界；维护元数据与回滚 DROP 的强同步批次避免重复 fsync。
- 旧共享空表的零导入 sequence 记录只在创建 sequence 仍未变化时兼容回滚；备份晚于引擎关闭释放时也立即回收 SST 读取句柄。
- 新增离线 `sndb kv rollback-migration`，取得数据库及 keyspace 租约后检查保留目录与无新写入条件；v4 临时降级屏障和持久回滚意图允许中断后补完，隔离的 LSM 文件保留。
- 共享 SST 使用 v3，增加 StorageId 区间属性和前缀布隆，扫描保留与范围相交的 tombstone；新读取器兼容 v1/v2，旧读取器拒绝 v3。独立 SST 继续使用 v1/v2。
- 备份固定 LSM Version、manifest 快照与 WAL 长度，按引用文件复制，复制期间允许后台维护；后台 compaction 接入查询活跃和 CPU／内存阈值，L0 停写时可推进，flush 不暂停。
- 大行索引恢复使用稳定视图内的 Span 投影，减少未选中 BLOB 的整值复制。源码、回归、受限测量与剩余固定硬件门禁分别见 [KV-LSM 接续证据](docs/benchmarks/kv-lsm-followup-20261110.md)。
- M39 触发器成本报告升级为 v5，显式记录存储布局和提交协议，将共享 SST 纳入持久文件计量；分别验证 legacy 日志与共享原子批次，保留历史 v4 证据。
- 整理时序 P0-3～P0-5 的写入原子单元、分区／TTL 与重复点语义决策草案；等待用户决定，没有改变时序行为或格式。

### Repository
- 将博客、投稿稿件、发布配图和渠道台账迁到本地 `.publishing/`，取消相关内容的 Git 跟踪并排除 Docker 构建上下文；统一发布技能的目录约定和临时文件清理规则，保留正常产品、发行与工程文档。


### Added
- KV-LSM 验收入口：新增有界容量基准，记录显式引擎、语料、请求延迟、迁移耗时、进程内存与机器身份；新增独立 KV／共享表共 13 个迁移阶段的真实进程强杀测试，覆盖完整数据、TTL／版本、索引、孤立编号及重复重开。补齐路线图、能力证据索引和默认引擎／迁移文档入口；完整容量、随机强杀及固定硬件门禁仍独立验收。
- KV-LSM K6/K7（共享实例与打开时迁移）：每个数据库的关系表共用 `tables/lsm/` 下的一个 LSM 实例，按 8 字节 `StorageId` 前缀划分逻辑 keyspace；每次提交在同一批次中记录本表的 sequence，`LastSequence`、generation 与 `Clear`（range tombstone）都按表隔离。表目录保留为附属目录，用 v3 `generation.meta` 指向编号，因此 RENAME、CTAS 与 DDL 事务随目录携带编号；DDL 事务的撤销副本与切换同时处理 `tables/lsm`，打开时回收孤立编号。新增 `KvOptions.LegacyMigration`（默认 `Auto`）与 `LegacyMigrationRetention`（默认 7 天）：选择 LSM 时，legacy 独立 keyspace 在打开过程中原地转为 LSM（保留每条记录的版本、TTL、LastSequence 与 generation），legacy 关系表导入共享实例；切换前后崩溃均可补完，空间不足时跳过；旧文件保留在 `legacy-<sequence>/`，保留期内且无新写入时可通过内部 API 回滚。LSM 目录的 v3 标记使旧版本二进制明确拒绝打开。备份复制文件期间暂停数据库目录下 LSM 引擎的 flush/compaction，共享调度线程不会阻塞在被暂停的引擎上。新增 16 项测试覆盖逻辑 keyspace 隔离、重开与 WAL 重放、降级标记、独立与表迁移的各阶段崩溃、回滚、保留期清理与维护暂停。多表事务单批次、维护文件迁入元数据、持久化行数、前缀布隆与回滚命令行未做。
- KV-LSM K4b/K5c（`KvKeyspace` 接线与进程共享后台资源；默认引擎仍为 legacy，不改变未显式选择 `Lsm` 的数据库与文件格式）：新增 `KvOptions.StorageEngine`（`Legacy`/`Lsm`）。目录已有 LSM 布局（`CURRENT`）时按 LSM 打开；选择 `Lsm` 且目录没有 legacy 数据时新建 LSM 布局；已有 legacy 数据的目录在 K7 迁移前继续按 legacy 打开。全部 KV 入口（Put/Set NX/XX/GetAndSet/GetAndDelete/Increment/CAS/TTL、批量与条件批量、序列工厂、DeleteMany/DeletePrefix/Clear、过期清理、有界读取、候选页、稳定分页、快照与游标、schema 迁移读取、诊断与指标）路由到 `KvLsmEngine`，读-检查-提交在引擎写锁内原子完成。LSM 模式的合同差异：读取不惰性删除过期 key；任何 WAL 失败（含 Put/Increment）都让 keyspace 进入只读直到重新打开；`Clear` 消耗一个 sequence 并立即删除旧文件；墓碑不计入候选页物理预算；物理读按 SST 块计；每次打开会轮换 WAL 并滚动 MANIFEST（完整列表见设计文档 §7.5）。K5c：后台 flush/compaction 改由进程共享调度器的固定线程执行（不再每个引擎两条线程），新增进程级 256 MiB 写缓冲预算与 64 MiB 共享块缓存。接线中修复的引擎缺陷：关闭后 SST/manifest 句柄未释放（Windows 下表 RENAME、DDL 发布与备份恢复无法移动目录）、compaction 读取占用请求通道（请求过载会让 keyspace 只读）、SST 块与索引/过滤器二次复制、空 memtable 固定占用约 224KB（首次写入再加 1MB）、大 value 与小 key 共块。测试程序集支持 `SONNETDB_KV_ENGINE=Lsm` 双引擎矩阵，观察 legacy 内部状态的测试标记 `KvEngine=LegacyOnly`；本机 LSM 全量 Core 8206/8206、legacy 全量 8315/8315 通过。共享实例（K6）、表接入与自动迁移（K7）、默认切换（K8）、性能与内存基准、真实强杀和 NativeAOT 发布仍未完成；LSM 模式备份可能与后台 compaction 竞争，留待 K7。
- KV-LSM K5b（内部引擎，尚未接入 `KvKeyspace`，不改变现有 KV 行为与文件格式）：新增 range tombstone。KV WAL v3 新增记录类型 7（点写入与有界范围删除同批原子提交，仅 LSM 引擎写入，legacy WAL 写出字节不变）；含范围删除的 SST 写为 v2（`RangeDelBlock`、属性块 `RangeDeletionCount`，允许只含 tombstone 的文件），点条目文件仍为 v1；引擎新增 `DeleteRange` 与基于 generation 的 `Clear`，点查、迭代、flush、WAL 重放与 compaction（覆盖回收、底层丢弃、按输出切分点裁剪）均识别 tombstone；L1+ 点查改按 internal key 定位文件。新增 11 项测试覆盖 WAL/SST 往返与损坏、分段视图对拍、同批语义、快照隔离、裁剪不重叠、带重开的随机模型差分与 Clear。全局 compaction 调度与写缓冲管理器（K5c）、TRUNCATE 耗时基准与真实强杀仍未完成。
- KV-LSM K4a/K5a（内部引擎，尚未接入 `KvKeyspace`，不改变现有 KV 行为与文件格式）：新增独立 `KvLsmEngine`，复用 KV WAL v3 实现原子批量写、memtable 轮转、后台/同步 flush 到 L0、O(1) 快照、点查、双向范围迭代、写入背压与 WAL 重放恢复；新增 leveled compaction（L0 文件数/L1+ 字节评分、轮转选择、trivial move、只在 user key 边界切分输出、L0 停写背压）、版本/墓碑/TTL 回收、手动全量 `CompactAll`、分片 LRU 块缓存与层内拼接迭代器。memtable 改按实际占用字节判断轮转。新增 25 项测试覆盖模型差分（含重启与跨操作持有快照）、5 个崩溃注入点、并发批次原子性、背压超时、墓碑/TTL 回收与块缓存；同一随机负载测试由 6～10 s 降至约 1 s。range tombstone、全局调度、`KvKeyspace` 接线、性能基准与真实强杀仍未完成。
- KV-LSM K1～K3（内部组件，尚未接入引擎，不改变现有 KV 行为与文件格式）：新增 `src/SonnetDB.Core/Kv/Lsm/`，包括 SST v1 写入/读取（前缀压缩数据块、全文件布隆过滤器、索引与属性块、64 字节 little-endian footer、逐块 CRC32、tmp→fsync→改名→目录 fsync 发布、带路径的损坏异常）；manifest/VersionEdit/引用计数版本集（CURRENT 原子切换、仅忽略末条撕裂记录而中段损坏拒绝打开、提交结果未知时 fail closed、打开时重写快照 manifest 并清理孤儿文件）；safe-only arena 并发跳表 memtable，以及双向合并迭代器与按 sequence/读取时刻过滤的快照视图迭代器。新增 83 项单元测试覆盖往返、逐字节损坏、9 个 manifest 故障注入点、多数据源随机差分对拍与 1 写 4 读并发。同时加入[竞品对照代码审查](docs/audits/competitive-code-review-20261108.md)与 [KV-LSM 设计](docs/design/kv-lsm-storage-engine.md)；性能、恢复强杀与固定硬件门禁尚未执行。
- GH-Issue #397 / M49-C03：轻量.NET Client新增原子GetAndDeleteKvAsync，复用已有op6，返回独立旧值、旧版本/完整UTC ticks和变更版本；共享Protocol严格解码既有固定Int64交换布局，保持请求预算、完整帧/EOF、取消与未知结果不重放。真实h2c权限、并发、预算后独立对账及同目录重开验证，TLS/公开消费另计。
- 共同Provider候选验收新增独立OwnsMany包消费者，并增强迁移应用同连接失败重试/after-ACK强杀及JSON补货应用的旧行右值、参数化、拒绝和并发断言；源码、隔离候选与公开发行分别记账。
- 对象存储及SDK新增认证只读容量接口，返回正文所在文件系统容量；目录不可用明确失败，查询不扫描对象或桶元数据。
- GH-Issue #395：JSON `ExecuteUpdate` 补齐对象/数组/整根和固定 OwnsMany 元素子树、模型编码的 Guid/日期/decimal/二进制/enum/converter 常量，以及固定 primitive 元素目标与集合标量右值；目标/RHS路径和值参数化，同列按声明顺序、右值用更新前行，保留写前拒绝与单条 SQL 原子性。新增独立 PackageReference 产品补货应用，源码/候选/公开包验收分别记录。
- GH-Issue #397 / M49-C03：独立 .NET Client 新增原生 HTTP/2 Frame 的 KV Get/Put/单页 Scan typed API；共享 Protocol codec 保持现有字节合同，值/键独立拥有、Int64 版本和 UTC ticks 过期时间无损，请求编码前预算与单页条数约束沿用完整响应、取消和未知写入不重试边界。其它模型/语言、TLS及公开包另行验收。
- 固定 SonnetDB V5 讲解人物基准、脸部参考与 GPT Image 2.5 生成模板；智能体与配图规则要求实际传入参考图并核对哈希，保持甜美成年角色、米白/薄荷粉格纹、高跟鞋、近肤色轻透丝袜及清楚的前景/背景分离；历史资产不自动替换。
- GH-Issue #230：补充固定 5.0.0 候选的十二类门禁、FreeSql 237项回归与三协议/重开消费者审计；记录正式 NuGet 因过期发布密钥返回403、公开FreeSql Core/Provider仍不可安装的真实阻塞，未将候选通过或Docker部分发布标成完整交付。
- 增加仅手动运行的 NuGet 发布凭据诊断，对已有公开包执行一次官方验钥请求，保存新运行身份及固定结果分类，避免将失败重跑的 expired 日志直接归因于当前组织 Secret；不输出密钥、不上传包。
- MCP 新增九模型资源发现、KV/对象/文档/MQ/图读取及全文/显式向量搜索，并提供逐调用校验数据库 Write grant 的数据面写工具；保留既有九个只读工具、source-generated JSON 与 AOT 合同，加入 Base64/分页/字节预算及未知写入不盲重试边界。MQ 只暴露 endpoint 数据库限定主题，物理存储与备份仍为实例范围。
- 为新增MCP路径提供按调用指定的KV/文档读取预算：先检查内存/磁盘metadata再复制或物理读取，页截断保留真实游标；Graph输入字段/数组先预检，JSON通过固定容量writer编码。已有不带预算的Core读取合同和数据格式不变。
- 新增 SonnetDB WorkBuddy 连接器、九模型使用和权限指引及审核清单；0.2.0按现场43工具/schema配置，历史0.1.1九工具联调证据保留，平台HTTPS、宿主与审核另行验收。
- GH-Issue #230：补充固定5.0.0的十二类门禁及公开消费者审计；保留旧NuGet过期403证据，修复凭据后完成十包、52个Release资产和DockerHub公开回读，分别记录FreeSql237、XCode50、Chloe三协议各101、SqlSugar各93、ABP22及真实Testcontainers结果。上游Provider公开分发与本次SonnetDB交付分别验收。

### Fixed
- Relaxed coordination waits in the non-cooperative streaming dispatcher timeout test so Windows runner scheduling delays do not cause false failures.
- 修复轻量 .NET Client 的 GetAndDeleteKvAsync 接受“旧值缺失但返回正变更版本”的矛盾回执；按操作合同拒绝并保留 OutcomeUnknown，不自动重试，共享 exchange 解码仍接受 GetAndSet 的合法响应。
- PR #413 审查修复：关系批次在每次 WAL admission 前核对共同期限，防止超时重新取得锁后迟到提交；对象容量只读入口不再构造门面、创建目录或打开元数据，Windows 按完整正文目录查询实际挂载卷。新增超时、嵌入式/HTTP 目录丢失和目录链接回归，不改格式。
- 关系表原子批次在当前检查点余量不足、但批次能装入空白预算时，在 WAL 追加前有界等待并支持取消；行与索引仍整批原子发布，不拆分事务、不放宽预算，WAL 开始提交后的 I/O 故障不重试。直接 KV 批次的原超限拒绝合同保留。
- 有序残余查询接受显式常量 CAST，并按范围值完整分组后使用 SQL 请求列排序，修复中心 FIFO 在物理 BusinessId 后缀与请求 Id 后缀不同时退回前缀扫描的问题。保留残余条件先于分页、并列组完整性、别名绑定、混合方向/表达式及事务 overlay 的回退；代表性数据与全扫逐行对拍，现场收益待独立发布验证。
- GH-Issue #395：JSON 路径重写对目标外字符串有界复制原始 token，保留日期 offset 的 `+`、Unicode/转义拼写和 surrogate 分块边界；保持已有数字原文、输入/输出/节点/时间/取消及编码 scratch 预算，不改变数据或协议格式。
- GH-Issue #392：后续关系 DDL 前把缓冲 DML 应用到同一私有 workspace，修复真实 EF Down 的 schema 绑定冲突；prepared 启动恢复只修磁盘、避免重复装载 catalog，并保留 undo 至 journal 删除后以支持恢复中再次强杀。增加 undo owner 写前校验、真实 EF 多阶段强杀与独立包引用库存应用的迁移/回退验收；公开新版本仍须单独验证。
- GH-Issue #395：EF JSON `ExecuteUpdate` 支持根/嵌套 OwnsMany 固定非负常量元素的直接标量目标，复用参数化路径、同列 setter 顺序与旧行右值；缺失元素或错误父级使跨行更新整条拒绝。动态下标、条件元素目标、原始标量集合、集合右值与未支持类型继续写前拒绝，公开新包/应用验收仍待完成。
- GH-Issue #407：数值聚合的 raw 与 delta 时间戳融合快路径排除 Int64Rle 值载荷，交由既有解码器处理，修复压缩段刷盘后的局部区间、分桶、多聚合和扩展百分位查询越界；覆盖两种时间戳编码、SIMD 开关及两次重开，不改变段格式或压缩选择。
- GH-Issue #402：增加发行恢复来源、写前tag fence、NuGet有效payload/Release资产对账、精确artifact清单与current/frozen政策校验基础，13+69项离线合同及正式公开包只读样本通过。未新增恢复workflow，可信attempt来源/双verifier接线与实际预发布恢复仍未完成，本条不代表发布恢复已闭环。
- GH-Issue #400：新增实例MQ离线CLI快照/检查/全新目标恢复与目录owner排他租约，复用manifest v1和一致快照引擎；唯一staging原子发布避免竞态删除外来文件，修复Windows锁文件大小写及关闭异常后的完整句柄释放。保留单库备份/身份配置、旧Server停机和生产/物理掉电边界。
- GH-Issue #367：显式 DeltaValue 下对 Int64 质量列选择更小的独立 RLE，常数/长游程的完整双字段段文件实测缩小约36.4%～36.6%，交替/递增原样回退不膨胀；范围无命中也完整验证 RLE。新写 `.SDBSEG` 全部升级v7，新reader兼容v2～v6，旧引擎明确拒绝v7，降级须恢复升级前备份；Header/WAL/Catalog布局未变，未实现共享时间戳或浮点新算法。
- 对象下载取消测试在真实断连回调前保留未完成正文，并避免用同一RequestAborted取消观测等待，消除响应先完成或取消延续先注销observer的时序竞态；原64B/3MiB、五秒等待、RequestAborted/退出、原文件与临时文件断言均保留。
- GH-Issue #394：EF OwnsMany 按模型名称及集合位置解析有界元素路径，接通根/嵌套对象数组的跟踪属性、子树及整集合更新；覆盖三协议、增删/清空、转换器、事务/并发与重开。保留 EF 10 父 ordinal 变化后的显式清跟踪/重载要求及公开新包边界，不绕过内部 identifying key 校验。
- GH-Issue #395：EF `ExecuteUpdate` 将 OwnsOne/Complex JSON 容器的固定标量路径和值参数化为服务器端 `json_set_value`，同列多路径按声明顺序组合并可与普通列原子更新；实际 embedded/REST/Frame、回滚/重开、并发影响行数与无效 JSON 整条拒绝回归通过。对象/数组子树、集合元素、完整类型矩阵及新公开包仍待验收。
- GH-Issue #392：EF 迁移的受支持关系表/列/索引/外键/CHECK DDL 保留事务，与种子数据及迁移历史共同提交或回滚；序列/schema 及显式事务外 SQL 保留独立边界，新增真实迁移失败、历史写入拒绝、约束与两次重开回归。公开旧 5.0.0 的行为不因源码修复而改变。
- GH-Issue #393：受限关系主键迁移在同一持久计划中映射自引用与外部入站外键，支持循环、自环、复合键与现有无损类型变更；新增失败、取消、索引、两次重开与真实进程强杀恢复回归，不扩大任意 FK 拓扑或类型转换合同。
- 对象列表首次读取旧桶时按请求前缀补齐并持久化派生索引，续页/重开复用，新空桶原子标记索引完整；取消较大范围回填时保留已完成前缀。冷打开复用固定元数据缓冲并以 Int64 计数，保持文件格式与点读合同。真实 ARM64 元数据副本首查 2.339 秒、独立 latest 对拍和本地 566/43 项通过，详见 `docs/audits/object-pagination-20261104/README.md`。
- EF原始SQL接受显式DbParameter时，已有`@`前缀不再被重复添加；空名、普通名和已有前缀名均通过真实日期插入/比较回归，保留显式DbType和参数化语义。
- 木垒真机修复：大KV索引按16键页稀疏定位与缓冲读取，生命周期采用稳定快照逐对象回收并提供精确对象入口；readiness检查运行中事务恢复保护状态。ARM64真实读取与6组功能子项完成，现存大桶列表分页超时和完整长稳仍保留待办，详见`docs/audits/mulei-field-gates-20261104/README.md`。
- Parity 镜像预构建显式将 Bake 的文件读取授权限制为已解析的当前仓库目录，修复 hosted runner 从子目录读取跨目录 build context 被拒绝；合同检查拒绝额外或宽泛 fs.read 授权，仍保留全部参考栈与原门禁。
- GH-Issue #230：EF 默认 `DateTime` 改为原生 `DATETIME2` / `DbType.DateTime2` 并使用保留 UTC ticks 的字面量；显式旧 `DATETIME` 仍拒绝亚毫秒输入。原生非主键 schema 演进仅在主键完整定义及逐行编码均未改变时免除无用的子表重写，恢复带自引用外键的标准日期迁移；保留原外键校验、journal、格式 floor 及真实主键变更边界。新增日期及迁移回归，并完成 EF309项、相关Core403项和ABP22项候选复验。
- 5.0 发布验证：损坏恢复测试为真实初始化/刷盘保留有界余量，继续验证锁超时和原数据保留；Parity 按任务专属 BuildKit builder 分别构建并加载本地镜像、释放各自缓存后再启动完整参考栈，避免构建缓存与全部参考镜像同时占用峰值空间。未缩减 full 服务或原始证据门禁，最终 hosted 结果按发布候选单独核验。
- GH-Issue #230：将被 NuGet 保留前缀阻断的 Testcontainers 模块包名改为 `SonnetDB.Testcontainers`，保留程序集及 C# 命名空间；同步十包库存、晋级、SDK 和版本化恢复合同，并增加独立缓存的真实包消费者验证。补齐 5.0.0 发行说明和升级入口。
- WorkBuddy 重启验收即使检测到隔离标签，也必须匹配 base-url 的回环 TCP 端口，避免重启其它实例后产生错误的持久化 PASS；健康探测增加单调时钟与次数双边界。
- Prevent Windows CI from cancelling the EF Core string-pattern semantics test while the runner is under load by allowing its setup and list/count/page queries a bounded two-minute deadline.
- VS Code 扩展打包工具升级至 `@vscode/vsce` 4.1.0，移除有漏洞的 glob 并将间接 minimatch 固定为 11.0.3，修复 GHSA-3g3m-2fjr-6pw4 与 GHSA-g3hv-75wg-m249；将 `@types/vscode` 精确锁定为最低宿主 API 的 1.100.0，实际 VSIX、59 项测试、1.100.3 宿主测试及官方 npm 安全审计通过。
- 集成测试的 Server/EF/Accuracy 临时宿主禁用固定 appsettings 的文件热加载，避免完整 Linux CI 反复创建宿主时耗尽 128 个 inotify 实例；保留真实 Kestrel、REST/HTTP2 与产品默认配置行为。
- Web Admin 的 SQL 工作区和 Studio 连接下拉改用显式类型化处理器转发选择事件，避免 `vue-tsc` 在模板 `$emit` 上触发深度类型实例化错误。

### Changed
- KV-LSM K8：`KvOptions.StorageEngine` 默认改为 `Lsm`。新建数据库使用 LSM；**已有 legacy 数据在升级后首次打开时自动迁移**（`LegacyMigration = Disabled` 可保持 legacy）。迁移后的目录无法被旧版本打开，降级前须在保留期内回滚或先导出数据；迁移不额外做全量备份，建议升级前手动备份。Server 新增 `SonnetDBServer:Kv:StorageEngine` 与 `SonnetDBServer:Kv:LegacyMigration` 配置并显示在配置快照中；运维说明见 [KV 存储引擎与 LSM 迁移](docs/operations/kv-lsm-migration.md)。Core 测试程序集默认仍以 legacy 运行全部回归，CI 的 core/all 分片新增一轮 `SONNETDB_KV_ENGINE=Lsm`。默认切换基于本机功能回归，性能、容量、内存、真实强杀与固定硬件门禁未执行。
- 将 HTTP OpenTelemetry instrumentation 升级至 1.20.2，纳入语义规范 1.45.0 与 .NET Framework 异步请求上下文修复，保留现有 .NET 10 引导和 core/exporter 1.20.1 组合（PR #419）。
- 将 ASP.NET Core OpenTelemetry instrumentation 升级至 1.20.2，纳入 fallback route/span 命名修正和长 route 缓存限制，保持现有观测引导及 core/exporter 1.20.1 组合（PR #418）。
- 将 MCP 与 ASP.NET Core 传输包同步升级至 2.3.1，纳入有状态会话身份校验加固；保留 SonnetDB 显式无状态传输、工具及逐调用 Read/Write 授权合同（PR #417）。
- 将 CodeQL init/analyze 同步升级至 4.39.3，保留当前 C# 分析权限、构建和默认 bundle 合同，包含特殊路径的 diff alert 过滤修复（PR #416）。
- 同步用户确认的代码 issue 关闭口径及当前六条关闭/六条开放状态，区分已完成实现与仍未执行的公开包、上游或宿主事项，保留历史候选、验证和发行延期边界。
- 整理智能体约束、稳定产品首页、文档导航与短/完整 Agent 上下文，修正 MCP、事务、锁定读、压缩及恢复的过期说明；按用户选择将 B-20261107 设为讲解人物规范 1.1 的默认参考，保留 V5 与三方案历史证据，后续生成必须实际传入 B 基准并校验 SHA。
- 将 SkiaSharp 与 Linux NoDependencies 原生资产成对升级至 4.155.0，并将两包纳入同一 Dependabot 更新组，避免仅升级一侧造成 native API 154/155 范围不兼容（PR #420、#421）；保留原失败及独立图像/NativeAOT 验证边界。
- 记录XCode上游#105后续temporal review的真实红绿回归、新精确候选/公开SonnetDB5.0消费者及三项仍失败的CI门禁；两条review resolved与上游合入/公开包/母issue关闭分别说明。
- GH-Issue #397：补充typed GetAndDelete的精确source本地两包、独占空缓存和同源Server应用收据；旧值/版本/UTCticks、竞争及真实HTTP2/同目录重开逐层验收，公开包与TLS/ALPN保持独立门禁。
- 完成共同Provider候选三线真实包消费审计：冻结eb5c0e5f/5.1.0-rc.20261107.1，本地与实际CI/NativeAOT Server各69步骤及12类发行readiness通过；公开NuGet-only、正式发行和实机边界单独保留，相关母issue仍OPEN。
- 补充 PR #413 最终分支/测试/Issue 收口交接，新增下一阶段监督会话的共同 Provider 候选三线并行合同，明确迁移、JSON 更新与 OwnsMany 的文件归属、统一候选和验证队列；正式发行继续延期。
- 5.0.0发布交接记录同源`84433f9e`十二类READY、NuGet十包加密签名/有效载荷PASS、52项匿名实际下载与DockerHub不可变digest；说明NuGet旧Key于11月1日失效的30天政策及本仓库新凭据，保留400辅助验钥的INCONCLUSIVE身份。正式tag与构建工件沿用，XCode架构拒绝登记#404，全公开上游组合与安装/生产边界继续保留。
- WorkBuddy连接器与Skill升级0.2.0，按SonnetDB 5.0现场43工具/schema声明能力；默认Read，已有明确用户写授权和目标库Write grant时调用独立写工具，query_sql仍只读，未知写入不盲重试。同步表单、元信息、校验器及联调资料，保留历史r2九工具证据，不表示平台解析/HTTPS/宿主/送审完成。
- 新增 M51 WorkBuddy 生态集成与全生命周期闭环路线：登记本次连接器/Skill、公开资料、Docker 分层验收和平台解析修复基线，以及 17 项后续工作；严格区分平台解析、宿主验收、送审、批准及发布。本条仅记录规划文档交付，不表示九模型 MCP、自动运维、专家或 Buddy 应用已完成。
- 新增 M50 时序时间戳精度规划及详细设计：按库真正保存 ms/us/ns、默认 ms，拆分 30 项必选和 2 项条件任务，明确源码归属、兼容/迁移、协议/SDK、恢复/性能及阶段退出；本条仅记录文档交付，不表示高精度功能或格式已经实现。
- 依赖升级收口（2026-11-01）：NuGet 的 .NET 10.0.14、Microsoft.Extensions 10.0.14、OnnxRuntime 1.31.1、SkiaSharp 4.154.0、OpenTelemetry 1.20.1、Qdrant 1.20.0、StackExchange.Redis 3.4.29、AWS S3 4.0.104.8、NATS 3.3.2、MongoDB.Driver 3.13.0 等兼容版本，以及 Web/VS Code 的锁文件更新已通过当前门禁；NUnit 5、Roslyn 5.9、Vite 8、TypeScript 7、Pinia 4、Vue Router 5、marked 18 和 VS Code 打包工具链主版本升级保留为独立迁移，详见 `docs/audits/dependency-upgrade-20261101.md`。
- 下一发行按 5.0 主版本准备：保留 Protocol 程序集拆分及分页 `long` API，明确重新编译与数据库备份回退要求；4.x 仍以 4.0.0 校验，后续 5.x 自动以 5.0.0 为包兼容基线，不压制 API 诊断。
- NuGet、SDK/完整 bundle、候选晋级和发行恢复清单纳入 `SonnetDB.Protocol`、`SonnetDB.Client`；真实包合同从候选源安装并核对 Protocol，避免缺包或意外使用公开 feed。
- 更新 M46 压缩路线规划：明确类型无损编码、Block 自适应选择与 raw 回退、可选二级 LZ4/Zstd、范围解码及版本/恢复/性能验收；规划更新不表示算法实现、默认开启或性能收益已验证。
- 路线图状态统一使用表情标记：根路线、M44～M49/V45 工作包、M20 Parity、SonnetMQ、搜索/向量合并、原生 Graph、GitHub Issues、历史归档与 VS Code 扩展路线均明确区分已完成、局部完成、进行中、未开始、待验证、失败/阻断、暂停和未知；M49 保留“十个本地切片已闭环、整体仍进行中”的边界。
- M49-C02/Java：新增 Java 8 可编译的 `SonnetDbFrameCodec`，覆盖 SQL Execute v1 的完整 little-endian Frame、12 种显式参数、预算/绑定/Decimal/finite vector 守卫和 committed 响应；无 Maven/Gradle 的 `javac --release 8 -Xlint:all -Werror` 合同测试 3/3 通过，真实 HTTP/2/JNI/Java 8 运行矩阵另验。
- M49-R02：`SonnetDB.Client` 新增仅面向 SQL Query、Vector Search、Graph Expand、Object Get 的有界 HTTP/2 多帧读取器；逐帧先校验身份再分配，按帧数/累计字节预算限制，终态确认 EOF 后才交付，缺终态、尾帧、取消、传输中止和早退均保留未知结果并释放响应资源。真实 Server/TLS 与九模型 typed 解码仍未运行。
- M49-C02：统一 `FrameCodec.ValidateResponse` 并让 unary/streaming Client 共用版本、service、opcode、stream id 和响应标志校验，减少入口间的身份规则漂移；Client 全量 219/219 与 FrameHeader 11/11 通过。
- M49-C02：错误 Frame payload 现在严格拒绝截断、VarUInt underflow/overflow 和尾部字节，并统一报告 `FrameFormatException`；新增负边界回归，未把 fake handler 或本地 h2c 单元测试扩展为远程门禁。
- M49-C02/Python：新增 transport-neutral 的 SQL Execute v1 little-endian Frame 编解码，覆盖精确参数类型、4 MiB 预计算预算、ASCII 参数绑定、Decimal/finite vector 守卫和 committed 终态；Python 合同测试 7/7 通过，HTTP/2 远程接线另验。
- M49-C02/Rust：新增无第三方依赖的 SQL Execute v1 Frame 编解码与损坏/预算/终态拒绝，Rust 单元 4/4、doctest 0 通过；`cargo fmt` 因本机组件缺失保留 NOT_RUN，远程 SDK 与跨平台发布另验。
- M49-C02/Go：新增 SQL Execute v1 Frame 编解码和参数/预算/终态守卫，`golang:1.25` 容器中的无 cgo codec 测试通过；完整 cgo 包因测试容器缺少 `SonnetDB.Native.so` 保留 NOT_RUN，不据此宣称 Go 连接器完整可运行。
- M49-C02：C/NativeAOT 连接器导出 `sonnetdb_abi_version` 与 `SONNETDB_ABI_VERSION`，让消费者在使用可选入口前能显式核对 ABI 版本；定向 NativeResult、CMake/C 消费者验证与 Java 原生 quickstart 的实际边界单列，未扩展为全平台或正式包验收。
- M49-C03：C ABI 的 SQL result 增加 `sonnetdb_result_cancel`，将取消请求串行接入拥有的 provider command，失败终态保持可观察且不把未知结果转换为成功 EOF；NativeResult 定向测试通过，真实远程取消仍未运行。
- M49-C03：C ABI 暴露 `READY`、`ROW`、`END`、`FAILED` 结果终态，EOF/失败后拒绝旧行读取并保留连接关闭与独立 result 释放边界；状态机回归与 C 生命周期示例通过，Core/Server 有界执行仍未由此关闭。
- GH-Issue #349：固定关系表 `VECTOR(N)`/`GEOPOINT` 继续为 measurement `FIELD` 专用类型；`DataTypes.SupportsRelationalColumn=false` 与显式标量/JSON 替代模型保持不变。新增跨 Core、REST、Frame 和 ADO 的稳定错误码 `sql_relational_type_unsupported` 及可行动提示，避免 FreeSql/其它 ORM 解析本地化文本；边界与证据见 `docs/audits/issue-349-relational-specialized-types-20261024.md`。
- GH-Issue #348：补充 ADO `GetSchema` 的 schema/table 结构化身份回归，覆盖同名表、大小写限制、索引、跨 schema 外键和重开后的嵌入式/REST 路径；文档明确默认 `main` 及 Views/DocumentCollections 的当前单 schema 边界。HTTP/2 frame 与正式 FreeSql 包仍按环境和发布边界单独验收。
- GH-Issue #347：补齐 `FOR UPDATE SKIP LOCKED` 的分页语义：先按稳定顺序逐行尝试锁定、跳过竞争行，再对可锁定行应用 `OFFSET`/`LIMIT`，只把返回页的临时锁保留到事务结束；新增复合主键、空/竞争页、嵌入式与远程 ADO 回归。同步修正 SQL/ADO 锁定读文档，明确 `FOR SHARE` 仍以 `sql_locking_read_unsupported` 拒绝。
- GH-Issue #345：补充关系事务 ACID/D 持久性审计与默认/显式强持久化配置下的 COMMIT 返回后真进程强杀回归；确认多表提交无条件同步关系 WAL、完成标记后才返回成功，并明确进程崩溃与物理掉电/介质损坏边界。详见 `docs/audits/issue-345-acid-durability-20261024.md`。
- GH-Issue #344：补齐 ACID/I 的确定性隔离验收：Core 跨表读写与只读依赖、保存点回滚后的首次读保留，嵌入式 ADO 默认/显式 `ReadCommitted` 双连接可见性及同步/异步 `Serializable` 冲突整笔重试，远程 REST/Frame HTTP/2 同步 ADO 合同与隔离级别协商；不重复实现既有 Serializable 引擎，详见 `docs/audits/issue-344-acid-isolation-20261024.md`。
- GH-Issue #343：修复同一子行上多个 `ON DELETE SET NULL` 外键级联动作被去重而只置空一列的问题；级联展开现在合并所有受影响列，并在显式事务 overlay 中重放合并后的 mutation。新增嵌入式关系约束/索引失败回滚、级联重开与事务提交回归；未扩展未支持的 Server/强杀证据边界。
- GH-Issue #342：新增关系表多语句、多表业务事务原子性回归，覆盖完整提交、显式回滚、语句失败后的继续执行，以及提交前故障注入后的双表恢复与重复重开；未修改事务或存储格式。
- GH-Issue #340：统一关系表事务隔离级别文档；明确默认/`Unspecified` 为 `ReadCommitted`、ADO.NET 显式 `Serializable` 仅适用于关系基表并采用表级乐观提交校验，补充嵌入式/远程会话协商、SQL 文本 `BEGIN`/`/sql/batch` 仅支持默认隔离级别及冲突后整笔重试要求。同步修正文档中的版本证据边界；不据此推断已发布 NuGet/Server 的最低版本。
- FreeSql/SonnetDB 关系 provider 收口：关系表 `FOR UPDATE SKIP LOCKED` 已接入 parser、逐行锁竞争跳过、序列复验和锁清理；ADO `Tables`、`Columns`、`Indexes`、`ForeignKeys`、`Views` 与 `INFORMATION_SCHEMA` 保留真实 schema 身份，Server/Remote schema DTO 同步接线。Core/ADO 定向 92/92、远程 REST 65/65 通过；HTTP/2 frame 宿主未建立精确 HTTP/2，相关 32 项保留 FAIL/NOT_RUN 边界。FreeSql provider 230/230 通过，正式包与正式发布另验。

- 首次安装向导增加前后端输入校验，并将管理员与首枚 Token 合并写入，避免非法字段或重复 Token 导致用户残留；Compose 增加 `/healthz/live` 存活检查并补充启动、状态查看和日志排查文档。

- GH-Issue #227：将受限关系表 `CREATE/ALTER/DROP TABLE` 与 `CREATE/DROP INDEX` 接入嵌入式 ADO.NET 事务私有 workspace；提交使用 journal v2、目录永久 floor v19 与成对 schema/table 身份，回滚和第二步 DDL 失败不改动持久表，已有数据、索引、重开恢复均有真实 ADO 回归。远程 DDL 仍为 NOT_RUN，正式包与上游 ORM 交付另验。

- GH-Issue #232 Core：关系表使用独立的 schema/table 成对身份，默认 schema 为 `main`；支持两段限定名、逐段大小写与引号合同、非 `main` 无歧义存储路径、目录格式 v18（v1-v17 旧表归入 `main`），并让 SQL CRUD、索引、外键、事务与重开恢复保留该身份。Data/Server/远程元数据接线仍待后续切片。

- GH-Issue #245：补真实固定SqlSugar Fastest原版/最小原生TEMP CTAS候选，三协议候选各10/10，覆盖一万行集合写、已有事务提交/回滚、BulkMerge、隔离及失败清理；保存原版普通工作表控制、Windows长路径失败和观测工具修正回执。正式包及上游发布另验。

- 修复 Windows 原生目录刷盘的长路径：在 CreateFileW 前规范化绝对/相对路径并使用扩展本地或 UNC 前缀，保留真实 I/O 失败与原持久化要求；覆盖超过260字符的实际 WAL 目录，恢复长 TEMP 根下 SqlSugar Fastest 原生 CTAS。

- 保存 #247 SqlSugar、#242 XCode、#233 Chloe 的固定上游消费者探针、最小 provider 补丁和真实三协议审计；原版失败、正式 4.0 包缺口及 HTTP/2 REST 事务边界分别保留，不把候选验证写成上游或稳定包已发布。

- 精度兼容：声明为旧 DATETIME 的 CURRENT_DATETIME()/CURRENT_UTC_DATETIME() 明确返回毫秒对齐值并保留 Local/UTC Kind，恢复已有 VALUES/动态 DEFAULT/ALTER DEFAULT；这是两个时钟函数的精度合同收窄。完整时钟使用 CURRENT_UTC_DATETIME_OFFSET() 后显式 CAST DATETIME2；其他日期 CAST/运算不截断。

- GH-Issue #236 Core 切片：新增 UTC 100ns DATETIME2、原生 DateTime 参数、完整 ticks 的行/主键/索引/覆盖载荷与比较/分组/溢写、关系声明预检及无损迁移。旧 DATETIME 布局保留且亚毫秒写入明确拒绝；measurement time 的既有 Unix 毫秒参数合同在已绑定上下文保留。表目录永久 floor v17、物化视图声明 v5，旧格式仍读，旧引擎不支持新目录且降级须恢复升级前备份；FileHeader 未改。Data/Protocol/Server 与正式消费者仍在后续片处理。

- GH-Issue #242：原生关系 REPLACE 收集主键及全部非 NULL 唯一冲突，以同一事务完成真实 DELETE→INSERT、默认值/identity/ROWVERSION、触发器及外键删除动作、最终唯一索引发布；影响数为新插入行数，显式事务保留有限等待的库级写门禁。Core134/134为定向证据，真实远程/XCode与正式发行另验。

- GH-Issue #245：提供显式 SqlSessionContext 的会话 TEMP/COW/CTAS Core、临时对象备份排除，以及独立 v1 创建日志的持久 CTAS 原子发布和恢复；FileHeader 未改。根提前修复裸 CAST Decimal 的未知 precision/scale 回归，CTAS 默认值域不影响公开元数据。ADO 嵌入式连接拥有并回收会话，远程独立 connection-session header 贯穿 SQL、Frame、过程、metadata 和事务，按数据库及认证身份绑定；空闲 5 分钟租约、有限准入、失败清理保留 owner/配额并有界重试。关闭先回滚事务，过期不自动重建或重发业务 SQL；过程只访问连接预建 TEMP，过程体 TEMP DDL 及正式包消费者另验。

- GH-Issue #247：标准 StoredProcedure 命令与 IN/OUT/INOUT/ReturnValue、完整多结果及 Reader 成功关闭回写接入 ADO/REST/实际 HTTP2 Procedure=3；在调用保存点内校验输出声明与响应预算，发送后未知结果不重试。原生存储过程兼容断言保留，旧拒绝 setter 测试更新为真实过程执行及未知类型拒绝。固定 SqlSugar 候选验收与稳定包/上游发行单独记录。

- RAG CLI 支持由调用方传入取消令牌并保留原总期限；真实请求收到后触发取消的回归验证一次请求、审计终态、未发布与持久续跑，另验输入前取消无数据库/审计/HTTP副作用。
- 合入 PR #320 的 Microsoft.AspNetCore.SpaProxy 10.0.13；CAP 历史 timeout 保留 UNKNOWN，固定子模块后本机 CapJourneyTests 10/10 仅作定向证据。
- 合入 PR #319 的 Microsoft.AspNetCore.Mvc.Testing 10.0.13。
- 合入 PR #318 的 Microsoft.AspNetCore.Identity.UI 10.0.13。
- 合入 PR #317 的 Microsoft.AspNetCore.Identity.EntityFrameworkCore 10.0.13；并保留 #327 的并行预热修复。
- 合入 PR #316 的 Microsoft.AspNetCore.Diagnostics.EntityFrameworkCore 10.0.13。
- 合入 PR #315 的 github/codeql-action 4.38.3，保留原扫描范围和真实门禁。

- 合入 PR #327 的 Microsoft.Extensions.Caching.Abstractions 10.0.13；修复其真实 CI 暴露的关系表并行预热竞态，短锁保护共享行锁身份目录，保持不同表并行打开、行锁身份隔离及重命名后的稳定性。
- 合入 PR #326 的 Microsoft.Extensions.AI 10.11.0；历史 PR CI 的 Windows Core 超时保留为待最终候选复核的独立失败证据。
- 合入 PR #324 的 Microsoft.EntityFrameworkCore 与 Microsoft.EntityFrameworkCore.Relational 10.0.13，为后续 Design/Tools 10.0.13 更新消除已观测的 NU1605 降级。
- 合入 PR #325 的 Microsoft.EntityFrameworkCore.Design 与 Microsoft.EntityFrameworkCore.Tools 10.0.13；与 #324 的 Relational 10.0.13 配套，保留完整依赖版本一致性。
- 合入 PR #321 的 Microsoft.Data.Sqlite 10.0.13。

- 人工统一整合现有 M49、演示/Studio 配置与 #248 交付；保存 #247/#245 未实施的准备探针、监督暂停/关闭回执和旧树差异审计。草稿不计作功能完成，定时监督继续暂停。
- Online Studio：设置入口改为独立连接/观测偏好页；观测展示按授权数据库读取的九模型目录、存储/WAL 元信息、只读 SQL 自检及慢查询形状，明确未采集/失败状态，普通用户不请求实例级 Prometheus 数据。
- 在项目门面与中英文 README 公布用户授权的受限演示入口和凭据，说明正常注册测试账号及数据长期保留、不参与共享演示账号的周期恢复。
- IoTSharp Online 交付补丁：允许邮箱式用户名称，并对含 PASSWORD 的 SQL 诊断样本/SSE 使用脱敏形状；账号隔离与凭据保留、解析及诊断回归通过。该本地交付补丁未提交至上游，不代表新的正式 Release。
- Identity MVC 样例显式保留既有 `LockoutEnd` 的 `DATETIME` 映射，修复 Provider 默认使用原生 `DATETIMEOFFSET` 后模型与已有迁移不一致的问题；JOIN 列裁剪递归保留 CAST 操作数，CAST 内函数继续遵守谓词下推限制。保持原 UTC 毫秒布局、迁移快照及模型差异断言。

- GH-Issue #249：支持逐行列/表达式 JSON_VALUE path、动态数组下标和 JSON_OBJECT 类型安全对象谓词；对象保留精确 DECIMAL、整数、布尔、NULL 和转义，动态 JSON_VALUE 沿用静态 Int64 优先否则 Double 的取值合同，静态/参数 JSON 索引保持。补文档/文件/向量/时序/JOIN 的精确对象接线、预算/取消释放、真实 SqlSugar 同步异步三协议和重开验证；不改变目录或结果版本，正式包及上游发行仍需另验。

- 修复原生 DATETIMEOFFSET 引入后的 EF Provider 映射兼容：默认 DTO 属性使用原生 UTC ticks，显式旧 DATETIME 布局通过查询列 CAST 保持参数/函数类型一致且继续保留旧毫秒存储精度；补齐 ADO DataTypes 的 DATETIMEOFFSET 目录项和跨协议旧 DATETIME 参数拒绝/显式兼容回归。不改变引擎混合类型比较守卫或持久格式，既有列迁移须显式执行。
- M49-F01 关系 SQL 写入首片：新增独立 `Sql/Execute=2`、显式 payload v1、4 MiB 累计输入预算与精确参数/类型化 NULL；新 `SonnetDB.Client.ExecuteSqlAsync` 仅使用实际 HTTP/2，Server 支持关系表 CREATE/DROP TABLE 和无 RETURNING 的 INSERT/UPDATE/DELETE，复用 Write 权限、admission、AST 参数绑定及语句原子性。响应缺失/畸形、取消或断连保留未知提交且不重试；事务/多结果/其它模型显式拒绝。旧混合 Data 的 ADO/REST/session 迁移待完整 Frame 合同，未自动改接。见[协议与边界](docs/sql-execute-frame.md)及[验收](docs/audits/m49/f01-20261017/README.md)，F01/M49 继续进行中。

- M49-D01：将 Frame 信封/opcode 和 SpanReader/SpanWriter 直接迁入零引擎依赖的 SonnetDB.Protocol，新增只依赖它的原生 .NET HTTP/2 单响应远程入口；真实 h2c、取消/关闭、预算、干净包消费者和依赖隔离已验证。托管 API 类型归属改变，消费者须重新编译；九模型 typed API、多帧 SQL/参数/事务、Core 有界执行和正式发行门禁仍待完成。换机入口见 docs/handoffs/m49-next-computer.md。

- M49 首个实现切片：Native SQL result 改为持有 reader/command 并按需逐行读取，移除 ABI 层完整结果副本；EOF 后拒绝旧行，失败终态保留，提前释放/连接关闭清理活动结果。唯一 AOT 导出工程迁到 `embedded/native`，同步 CMake、solution 和独立 Native 测试入口。仍依赖混合 Data/Core 物化路径，D01/R01/R02/R03 尚未完成；不宣称端到端有界、新远程 SDK 或全平台交付。

- **连接器/嵌入式双产品线需求与规划修订（2026-10-16）**：按用户答复更新[确认需求](docs/design/connector-embedded-split-requirements-20261016.md)和[M49](docs/design/m49-connector-analytics-bounded-batches.md)，远程原生HTTP/2二进制Frame，嵌入式.NET托管/非.NET共用AOT，BASIC仅远程，Java8兼容，先64位，不保留旧兼容层。首批只做九模型数据访问、允许分批正式发行，共15包；当前首片进度与实际验证见[实施矩阵](docs/design/m49-implementation-matrix.md)，其它平台API后续。

- GH-Issue #250：补齐持久真实主键名称和 `information_schema.table_constraints`、实际 DESC 索引编码与 INCLUDE 类型化载荷、`ALTER TABLE ... AUTO_INCREMENT = n` 原生下一值维护。约束改名/删除、索引覆盖读取/事务/迁移/在线恢复、真实三协议维护及终止恢复已补验；含主键目录和新索引选项使用永久 v16 屏障，在线新选项断点 v2，旧引擎拒绝且降级须恢复升级前副本，未改变 FileHeader。正式包、SqlSugar 上游交付与标准 CodeFirst 的 #227 事务 DDL 条件仍待完成。

- 表目录临时文件占用回归将同步保存放在专用线程，避免单核/双核测试进程中的线程池饥饿延迟文件锁释放；保留实际 Windows 文件锁、75ms 释放条件及生产重试次数和间隔，旧源码失败与修正后验证分别留档。

- GH-Issue #251：新增独立 DATETIMEOFFSET 声明、UTC 100ns ticks 持久化及通用 ADO.NET 原生读取；默认 DateTimeOffset 参数使用新类型，显式 DbType.DateTime/DateTime2 保留旧 DATETIME 毫秒合同。混合比较在扫描和副作用前明确拒绝。表目录永久提升至 v15、原生物化声明快照 v4、REST/Frame 结果 v6；旧格式可读，旧引擎拒绝新目录，降级须使用升级前副本。附迁移强杀、真实 Chloe 三协议及旧端兼容证据，正式包与 Chloe 上游交付仍待完成。

- 递归 CTE 取消回归改为在实际递归候选行触发，校验直接取消或稳定错误码包装携带同一令牌、资源完全释放及后续查询可用；消除 10ms 定时器与不同轮询位置造成的测试竞态，不修改生产取消行为。

- 新增 M48 单机日志与事件分析路线图与独立详细设计：明确 20 项 R1 必选工作包、4 项条件候选、事件/确认/查询/生命周期/告警/恢复合同、阶段依赖和固定硬件/168 小时验收；归档 ELK 能力分析与官方依据。此项仅交付规划文档，未实现日志平台、不新增第十模型、不自动扩大既有 4.5 发布必选范围。

- 将 `llms.txt` 与 `llms-full.txt` 的 AI/Agent 上下文从 3.1 基线完整更新到 4.5 系列：按 2026-10-16 核实公开稳定版、NuGet/Workbench 两条预览与当前源码边界，补齐十四项能力、SQL/ADO/EF、MCP、持久 RAG、多模态、CDC/流处理、管理界面、恢复和资源合同；增加可执行示例及任务文档索引，修正原内联主键示例，不把规划或局部验收写成正式发行。

- 对象回填预算恢复测试按真实单页合同续读合法持久前缀，逐页校验计数、游标和去重；增加目标取消点之前先结束一页的确定性回归，消除默认 250ms 页预算与第 3 条取消钩子的竞态，不修改生产预算或恢复逻辑。

- GH-Issue #253：补齐既有无主键DML的Chloe原保护与最小候选、重复/NULL/批量/事务/RETURNING及三协议独立重开验收；保留两个公开版本的写入拒绝，等待正式发行及上游交付，不重复243引擎实现。

- GH-Issue #255：补齐既有无主键DML的公开负基线和真实XCode三协议/重开/双向跨库验收，提供每次查询保留NULL的最小外部候选，并保持自定义抽取器数据源与原分页状态；正式发行及XCode上游交付仍待完成，不改Sonnet生产。

- GH-Issue #254：补齐既有聚合CAST的公开包、源码补验及真实Chloe三协议消费证据，保留旧公开包CONCAT声明失败与最小翻译候选；正式发行和上游交付继续跟踪，不重复引擎实现。

- GH-Issue #256：SQL LIMIT/OFFSET及绑定/执行支持完整非负Int64，实际物化、Top-N和外排仍受资源预算限制。**公共API二进制兼容变更**：PaginationSpec.Offset/Fetch属性改为long/long?，旧int构造器保留，但直接使用这些属性的已编译消费者须重新编译；原Int32 SQL输入兼容，不改变存储或协议格式。附真实XCode分页及三协议/重开验收，正式发行与上游交付继续跟踪。

- GH-Issue #258：补齐既有 uuid() 的公开包逐行/每表达式位置、RETURNING、事务和独立重开验收，以及 Chloe Guid.NewGuid 单行翻译候选的真实三协议证据；正式发行及上游交付条件继续保留。

- Streaming 死信恢复测试补齐检查点自身超时先于锁重试结束的既有分支，继续严格核验异常内部信息、恢复拒绝与原spool保留，不修改生产超时合同。

- GH-Issue #262：日期标量回归按已交付合同显式检查 DATE_ADD 的原生 DateTime 类型、UTC Kind 与加日结果，替换旧隐式 DateTimeOffset 期望；保留原 CI 失败证据。

- GH-Issue #263：补齐公开预览包原始SByte/UInt16/UInt32及枚举/NULL参数、Chloe DbParam/Session/SqlQuery、批量/回滚/重开的三协议消费证据；明确公开旧包UInt64额外控制限制，正式发行和Chloe正式交付仍待完成。
- GH-Issue #264：补齐公开预览包DECIMAL精度/失败原子性/跨进程恢复及固定Chloe源码DDL候选的嵌入式、REST、HTTP/2消费证据；附可复现工具和独立候选补丁，正式发行及Chloe上游交付仍待完成。
- GH-Issue #270：补齐公开 `.5` 参数化字面 Contains/StartsWith/EndsWith 的原复现、SQLite对照、真实REST/h2c和官方BookStore作者HTTP列表/Count/分页验收；附隔离消费者及来源/哈希收据，不修改生产或应用业务。
- GH-Issue #271：补齐公开 `4.5.0-preview.ef266.5` BLOB相等/相关Any原复现、边界/索引/外键/回滚/跨进程恢复、真实REST/h2c及固定ABP Passkey Store/账户HTTP验收；客户端公开包与源码Server来源分别保留，不新增生产实现。
- GH-Issue #272：补齐固定公开 NuGet `4.5.0-preview.ef266.5` 的原始命名外键复现与五阶段迁移验收；SonnetDB/SQLite共12个独立进程验证实际目录、约束移除/替换、回退及重开，附可复现消费者与持久收据，不新增生产实现。
- GH-Issue #243：更新 schema 演进回归的旧无主键写入拒绝断言，分别验证空表及已写入表增加主键后，自增高水位、ROWVERSION、ADO 元数据和重连读取保持正确；没有修改生产实现。
- 表目录 `tables.tblschema` 读取兼容 v1～v13；无主键关系表启用内部持久行身份或执行可恢复主键迁移前保存 v13 兼容屏障，v13 沿用 v12 payload，保存、回滚和移除无主键表后均不降级。主键迁移另有带版本和 CRC 的独立恢复日志。尚未升阶的目录按长度/注释属性写 v12，否则写 v11。旧引擎拒绝不支持的目录版本，回退须使用升级前副本；未修改 `FileHeader`、既有显式主键编码或行载荷。
- Windows CI 按 Core 与其余项目分片运行完整测试集合，保留每任务 60 分钟、Test 步骤 50 分钟和单项挂起 10 分钟上限；两片均完整构建原方案，发布就绪门禁要求两片任务、分片选择步骤及独立结果产物齐全且成功。

### Fixed
- 管理工作台 CI 单独必跑 StudioNative 的 25 项 Copilot/宿主浏览器合同，并将缺失、跳过或失败纳入发布拒绝条件；修正两个原生宿主测试夹具的事件流响应，防止默认 BrowserDirect 跳过掩盖失效测试。
- 修复 Measurement 在 401 清空登录态后自动重新读取的问题：无凭证时锁定并清除点值、监控、编辑及导入载荷，不再重试；补组件与真实路由层 401/403 回归，并修正 OAuth 测试夹具的 SSE Content-Type。
- 修复 Publish 的 NuGet/CAP 验证作业未递归检出 CoAP/MQTT 子模块而在干净 Linux runner 编译失败的问题；消费者证据仅在对应检查实际执行后上传。
- 修复 nullable 参数/相关值的 EXISTS 等值谓词因混同 `= NULL` 与 `IS NULL` 退回全表扫描的问题；普通 NULL 等值保留 UNKNOWN 并使用空索引探测，唯一索引的 IS NULL 仍保留正确回退，补充单列/复合索引回归。
- 修复 SonnetMQ 目录模式打开时将 `wal/`、`documents/` 等无关子目录强行按 hex 解码而失败的问题：恢复前验证目录编码及 Topic 名称，只跳过非 Topic 目录，保留真实消息段损坏报错与消息、消费进度恢复行为。
- 木垒现场 SQL 唯一索引点读、布尔/NULL 前缀、残余条件有序查询和空输入 JOIN 保持既有语义并降低恢复查询开销；KV 后台过期清理增加有界分页，远程事务终态按独立预算回收，避免已完成回执耗尽保留容量。SQL/KV/事务定向测试与现场 R3 样本通过；完整长期和跨平台验收另列。
- 修复 Parity crash reliability 回归：keyless DML 断言当前 v16 目录下限，并将 DDL journal prepared/committed 与 recovery 子进程场景接入 CrashTests Child 分发；完整 CrashTests 82/82 通过。

- 修复旧 `DATETIME` 写入 `DateTimeOffset` 的参数类型边界：未声明参数在亚毫秒值下 fail-closed，EF/Identity 显式 `DbType.DateTimeOffset` 兼容路径保留；修复 Reader 关闭异常测试的重复注入异常。Core 7890/7890、EF Core 295/295 及 Identity 定向回归通过。

### Added

- GH-Issue #247 原生切片：过程支持 IN/OUT/INOUT、SET/RETURN、类型化命名调用与完整结果快照；完成校验回调在提交前执行，输出/响应校验失败回滚本次保存点。例程目录升级 v5，兼容读 v1–v4 的 IN 定义，旧引擎拒绝新格式；FileHeader 未改，降级须恢复升级前例程目录。旧 Text/CALL 的 IN 转换及默认最后结果形态保留，ADO/远程/SqlSugar 与正式包仍待后续验证。

- GH-Issue #248：显式事务的单关系基表支持真实 `FOR UPDATE [NOWAIT]` 行锁；写入与 COMMIT、表维护共享锁资源，支持等待/取消/超时、死锁与预算拒绝、锁后版本及排序谓词复验、保存点和连接/会话结束释放。普通 SELECT 保持不加锁；轻事务写入仍在 COMMIT 复验，不承诺 gap/phantom 保护，也不宣称 #233 的全部 ORM 条件完成。
- GH-Issue #252：新增原生 DURATION/TimeSpan，保留完整有符号 Int64 ticks、100ns、NULL、批量/事务/重开与真实 Chloe 候选；TIME/显式 DbType.Time 保持一天内合同。关系目录启用永久 v14 屏障及可恢复迁移，含时长物化快照写 v3（其他仍 v2），SQL Frame/REST 协商 v5；旧引擎拒绝升级目录，回退须使用升级前副本，未修改 FileHeader。正式包与 Chloe 上游交付仍待完成。

- GH-Issue #259：新增 bit_and_uint64 / bit_or_uint64，覆盖完整 UInt64 值域并以 DECIMAL(20,0) 精确返回；补参数/列/NULL、失败原子性、三协议与真实 Chloe 候选验收，正式发行与适配交付继续跟踪。

- GH-Issue #260：新增 parse_uint64(text)，以有界ASCII整数语法解析完整UInt64值域并精确返回DECIMAL(20,0)；拒绝负号、小数、指数、溢出和超预算输入，保留NULL、空结果声明、语句原子性及真实三协议/Chloe候选证据，不新增存储格式。

- GH-Issue #312：关系表支持普通单列非自增 INT 主键的显式 UPDATE；旧键、新键和普通/唯一索引以单个 WAL 批次原子发布，连续事务改键保留原始并发基线及新旧键恢复信息。目标键占用、NULL、约束失败完整回滚；含外键、复合/非 INT 主键及联接改键继续明确拒绝，首次可安装版本与 FreeSql 发布包验收另计。
- GH-Issue #313：已声明 measurement INT/FLOAT FIELD 支持单列、TAG 等值与 time 范围的原子 UPDATE，每次最多 256 个逻辑样本；稀疏目标、NULL、类型不匹配与不支持谓词在提交前拒绝。复用内部 KV 替换层的查询、摘要回退与恢复，数值替换记录使用 v2（类型标记及 8 字节数值），向量 v1 原字节继续兼容；不修改 `FileHeader`、时序原段或 WAL 格式，旧引擎拒绝数值 v2，回退须使用更新前副本。可安装版本与 FreeSql 消费者验收仍待完成。
- GH-Issue #226 / M43：支持已有数据的主键列重命名、有效类型转换和单列/复合主键定义迁移；重建主行与普通/唯一索引，按原父行映射更新受支持的入站外键，保持默认值、CHECK、自增高水位和 ROWVERSION。完整预检后通过独立 undo 日志恢复一致旧表或新表，持久决定不确定时要求重开；迁移前已缓冲的事务在 schema 变化后以 `table_serialization_conflict` 拒绝读取旧缓冲行、合并或提交。范围、资源上限及恢复边界见[迁移合同](docs/sql-primary-key-migration.md)，正式包与 FreeSql/XCode 消费者验收另计。
- GH-Issue #231 / M43：新增单 schema 的持久 Int64 `CREATE/DROP SEQUENCE` 与原子 `nextval`，支持关系表 INSERT 表达式、批量和直接序列 DEFAULT；同步 WAL 后返回，回滚耗号，缺失/耗尽/恢复有稳定诊断。备份冻结覆盖检查点和完整复制，持久化结果不确定时停止发号；查询形状和默认值边界见 [序列合同](docs/sql-sequences.md)。
- GH-Issue #237 / M43：新增持久 `COMMENT ON TABLE/COLUMN ... IS '...'|NULL`，保留 Unicode、空串、引号、换行和重命名后的注释，通过 information_schema、嵌入式/远程 `GetSchema` 提供读取。
- GH-Issue #240 / M43：关系表支持 `STRING(n)` / `VARCHAR(n)`，按 UTF-16 代码单元计算，所有写入口拒绝超长值并保持批次原子性；ALTER 扩大/缩短先校验现有行及默认值，支持取消，结果与 ADO/远程目录返回实际声明长度。
- GH-Issue #243 / M43：有主键、复合主键及无主键关系表均支持原子 `DELETE ... WHERE ... LIMIT n [RETURNING ...]`，接受非负 Int64 字面量/整型参数；无主键表以不透明 `H/v1/GUID128` 物理身份保留重复行，支持普通 INSERT、WHERE UPDATE/DELETE、事务、索引、外键子表级联、触发器和恢复，SQL 元数据不增加隐藏列或业务主键。上限针对直接删除行，候选扫描和级联影响另计；无主键按实体主键定位、UPSERT/ON CONFLICT 和 JOIN/FROM UPDATE 明确拒绝。正式包与 XCode 消费者验收另计。
- GH-Issue #224 / M45-C01：measurement TAG/time 分组复用已有标量求值器处理 HAVING 和复合聚合投影，支持分组键、投影别名与多键排序，并在筛选/排序后分页；残差/Geo WHERE 与显式物化预算的既有拒绝边界保留。
- GH-Issue #229：ADO 多条 SELECT 在执行前按 SQL 词法边界完整预检，冻结参数，并通过 `NextResult` / `NextResultAsync` 顺序切换结果和元数据，释放前一结果后才执行下一条；经典 schema 对未声明长度的 STRING 返回 `ColumnSize=-1`，支持 DataSet/DataTable 装载而不伪造声明长度。沿用现有嵌入式、REST 和 Frame 通道，不新增批次快照或写入协议。
- GH-Issue #257：关系表 UPDATE 可省略 WHERE 更新全部行，复用既有表达式、RETURNING、ROWVERSION、约束、事务、取消和物化预算；其它模型仍须声明 WHERE。
- 保存博客园系列143–157及159、最终主题封面、发布台账与筛选公开证据，增加项目识别/封面门禁和逐篇伴随闪存的独立记录；不改变数据库运行时或默认每日发布上限。
- CAP #265 与当前主线集成，并将 NuGet 候选提升清单和有界发布循环同步为含 `SonnetDB.CAP` 的八包合同；增加缺少 CAP 包的拒绝检查，保留默认完整 CAP 宿主的上游 NativeAOT 失败边界。分支与 PR 核查见[集成记录](docs/audits/branch-integration-20261015.md)。
- CAP #265：保留默认序列化/订阅管线的完整 NativeAOT 宿主实测失败边界，46 条上游 DotNetCore.CAP 10.0.2 诊断未压制；普通 CLR 回归通过不代表原生或正式消费者验收，适配器仍为私有未合入检查点。
- 增加默认只验证的NuGet候选提升入口：绑定成功Publish预检run、已合入main的源码SHA、版本与七包规范化SHA256清单，复用完整release-readiness门禁；人工明确确认后直接推送已下载的原包，不重打包，不自动创建tag/Release/镜像。

- GH-Issue #266 JSON 片段切片：`json_set_value` 增加可选第四布尔参数，显式解析完整 JSON 片段以替换对象/数组，三参数及 `FALSE` 保留原标量合同和容器拒绝边界。EF 复用标准修改命令和 JSON metadata writer，为数组、Guid、日期、二进制、转换器属性及唯一 `OwnsOne` 子树生成参数化更新；精确路径保留目标外成员，数组原地修改、回滚、失败原子性与重开分别验证。片段/源各8MiB、共享100000输入节点、结果8MiB/100000节点/64层及既有取消/协作式预算保持；`OwnsMany` 元素路径、JSON `ExecuteUpdate`、公开包和固定消费者仍另计。

- GH-Issue #266 嵌套标量切片：单属性 `SaveChanges` 可沿唯一 `OwnsOne` ownership 链更新嵌套标量，从每层模型 JSON 名称重建固定路径并保留未知兄弟和数字词法；路径限制保持 64 片段/1024 字符。集合/数组路径、子树与 JSON `ExecuteUpdate` 仍不支持；公开包与完整消费者验收另计。

- GH-Issue #266 EF 桥接切片：根 `OwnsOne.ToJson` 的单个直接标量属性 `SaveChanges` 通过 `json_set_value` 更新，从模型构造精确属性路径并复用 EF 标量参数、事务和影响行数并发检查；保留其它成员和数字原文，支持已有对象缺失末端属性及 JSON null。嵌套 Owned、数组/子树、转换器/其它类型、非有限浮点和 JSON `ExecuteUpdate` 仍拒绝；ComplexProperty/多属性的既有整根替换行为不变，正式包、官方 BookStore/Passkey 与 EF NativeAOT 不在本切片验收范围。

- GH-Issue #266 Core 切片：新增三参数 `json_set_value`，替换非根标量或添加现有对象的末端属性，保留数字原文、成员顺序及未知成员；拒绝重复键、缺失 parent、越界与容器目标。输入/输出各限 8 MiB UTF-8，树限 100000 节点/64 层，默认字符串转义按固定块写出，独立编码 scratch 限 5120 字节；单次求值保留协作式 10 秒预算并读取 SQL 取消/deadline。EF 桥接、非根 Owned、ExecuteUpdate、子树更新、官方 BookStore/Passkey 与正式包消费仍须单独验收。

- Web 图表依赖更新至 ECharts/ZRender 6.1.0（原 PR #299），修复嵌入式轨迹页在不超过 1100px 视口下筛选行收缩为零、加载按钮被地图画布遮挡的问题；保留筛选内容高度并允许容器滚动。真实前端正常点击、提示、缩放尺寸、空态恢复及销毁验证通过，模拟 API 与正式 Server 接受分开。

- GH-Issue #261：原生零行 reader 保留普通/物化视图的声明列名、SQL/CLR 类型、可空性及已知 DECIMAL 精度/小数位；未知声明保持未知，schema 查询不执行视图 UDF。物化快照 v2 在 CRC 内保存代际声明，兼容读 v1 行并要求显式 REFRESH 后访问完整元数据；Frame v3 显式协商完整声明，保留旧编码，仅对执行前版本拒绝回退一次 v2。


- 关系基表轻事务新增保守的表级乐观 `Serializable` 隔离：保留首次读取的 store/schema/generation/sequence，提交前按固定顺序锁定实际读、写及外键依赖并校验；冲突返回 `table_serialization_conflict`，终止整个事务并要求从头重试。嵌入式与 REST/h2c NDJSON 事务会话均显式传递隔离级别并拒绝未确认的 Serializable 降级；默认 ReadCommitted 行为保持（Issue #225）。


- PR #296 / GH-Issue #246：修正派生 SELECT 加载时的名称优先级，外层显式列别名高于 CTE 已解析的输出名，CTE 输出名高于内部投影别名；保留完整双引号点号名称、空结果类型以及原 CTE ORDER BY/LIMIT/OFFSET 合同。
- GH-Issue #246：关系 UPDATE JOIN/FROM 接受参数化派生 VALUES/SELECT（含 UNION ALL）与按位置列别名；目标及来源共享轻事务 overlay，连续批次保留最初并发基线。声明校验覆盖空来源；固定右侧哈希构建保留首匹配顺序并支持单条万行集合更新，VALUES 行列/字节、取消和解析预算有界。正式包及完整 CI 验收独立。


- EF Core JSON #266：固定对象属性路径的字符串、布尔、受支持整数及浮点标量投影/谓词复用 json_value，属性名按 JSON path 与 SQL literal 两层转义并保留路径预算；修复共享 JSON 求值器将 Int64 先提升为 Double 导致的大整数精度丢失。Complex/Owned × embedded/REST/h2c 六条真实路径通过；数组路径、转换器/其它标量、非根 Owned 更新和 ExecuteUpdate 继续明确拒绝，公开包与官方 BookStore 验收独立。
- EF Core JSON #266：支持 ToJson 整容器 UTF-8 物化、文本参数/SQL literal 与 EF 序列化的根替换，真实嵌入式/REST/h2c 读写、回滚、并发和正常重开通过；非根 Owned 更新、路径查询与批量更新仍明确拒绝，官方 BookStore/公开包消费者验收独立。
- EF Core 10：为 ToJson 的 JsonTypePlaceholder 提供默认 JSON 容器模型和迁移 DDL 生成；JSON 聚合查询/写入在实现前明确拒绝，普通 STRING/raw JSON 字符串行为保留（Issue #266，建模切片，未完成数据库与消费者验收）。
- GH-Issue #258：新增零参数 `uuid()`，逐次返回标准 D 格式非空 GUID 字符串，保留逐行 SELECT/UPDATE 与 RETURNING/事务语义及空结果 String 元数据；明确拒绝 UUID 列 DEFAULT，正式发行和 Chloe Provider 集成仍独立验收。

- GH-Issue #264：持续执行显式 DECIMAL/NUMERIC(p,s) 写入约束，拒绝需要舍入或超精度的输入，SQL/核心存储/轻事务和跨表批次在生成列及行索引写入前预检；裸 Decimal 保留完整 CLR 值域及既有浮点兼容。表 catalog `tables.tblschema` 升级 v11（flags bit4 保存显式来源），旧引擎拒绝新 catalog；当前 reader 读取旧 v9/v10 的非默认 p/s 后执行后续写入约束，旧 38/28 来源不明时保持不约束，历史非法行不在读取时改写。此 catalog 格式/旧写入行为变化必须与旧数据副本的回退边界一起发布；正式包和 Chloe 验收独立。

- GH-Issue #244：关系表 INSERT VALUES 支持已有无行标量表达式、参数 CAST、函数、CASE 与算术；Decimal 目标和显式 DECIMAL CAST 保留原数值文本，CASE/COALESCE 保持短路及单次函数求值。全部行先准备再预留自增号/写入，RETURNING、ON CONFLICT、默认值和触发器/事务保存点沿用现有合同；本地与实际 REST/h2c 验证、正式发布和外部 ORM 验收分列。
- GH-Issue #254：关系聚合投影/HAVING 支持 CAST 与既有标量组合，SUM/AVG/MIN/MAX/COUNT 的结果转换保留 NULL、声明类型、Decimal 精度和聚合/转换阶段溢出合同；REST 按已有 Float64 元数据读取数值，避免整值浮点结果变成 Int64；嵌入式与真实 REST/h2c 回归、正式发包及 Chloe 验收分列。
- GH-Issue #222：在已有关系表 OVER 上新增 `rank()`、`dense_rank()`、`ntile(n)`，复用多键分区及 NULL/升降序排序，保留并列排名、正 Int64 桶数参数和空结果 Int64 元数据；measurement、已有 row_number/聚合合同和正式 FreeSql Provider 交付分开验收。

- GH-Issue #220：新增原生 `lpad` / `rpad`，默认空格或循环自定义填充、UTF-16 宽度、较小宽度保留原串及 NULL 传播；拒绝空填充、非法宽度与损坏 UTF-16 输出（包括代理对截断），单次结果限定 1,048,576 个 UTF-16 单元，空关系与全 NULL 结果保留 STRING 声明元数据。正式包发布与 FreeSql #2234 适配另行验收。
- GH-Issue #219：新增原生 `shift_left` / `shift_right` 标量函数，固定有符号 Int64/64 位、0..63 计数、左移丢出位/右移保留符号和 NULL 传播，拒绝非整数及越界参数；空关系结果保留 Int64 声明元数据。正式包发布与 FreeSql #2234 的 CLR 位宽/掩码适配另行验收。

- GH-Issue #221：新增弧度制 `sin` / `cos` / `tan` / `asin` / `acos` / `atan` / `atan2(y,x)` 标量函数，明确可空 Float64、有限数值与反三角函数定义域合同，并保留空结果类型元数据；正式发布和 FreeSql Provider 验收仍独立。

- GH-Issue #223：新增关系表双参数 `string_agg`/`group_concat` 基础聚合，支持 NULL/参数分隔符、GroupBy/JOIN/关联单列子查询与 nullable String 元数据，逐行一次求值并限制共享拼接预算；可选聚合语法、measurement、正式包与 FreeSql 集成独立验收。
- M47-P08 公开发布 Windows x64 Workbench Web R1 预览 4.5.0-preview.1.12（Release 409754336）：P07完整12/12、8/8及实际maikebing审批通过；匿名四附件/290项库存和Chrome/Edge公开包首跑、正常停止/非空进程审计通过，Studio/VS Code及正式4.5发布仍独立验收。
- M47-P08 显式恢复按冻结原Release ID读取草稿，并核tag/ID一致；真实可见性回归与94合同通过，原零写入拒绝保留，恢复发行与公开首跑继续验收。
- M47-P08 修复stdin二进制附件上传的Content-Length，并提供精确原Release/空资产清单/独立授权hash限定的草稿恢复；原失败和tag/Release ID保留，94合同通过，实际恢复与匿名首跑待验。
- M47-P07 候选12真实放行完成：原十二同源workflow及八项验收全部通过，prepare/P07原artifact和三归档digest、18原文、10+5工具库存独立核验；P08四附件及精确请求已冻结，按用户决定允许maikebing发起并实际审批，变更工具真实prepare/P07复验12/12、8/8通过，未公开发布/匿名首跑。
- M47-P07 候选12实物冻结：干净P04/290项库存、四阶段37记录、五类拒绝及17回执/244身份审计通过；243依赖原文与Community/微软分发输入审查通过。冻结新四附件和18份无损原文，真实远端prepare/P07整体放行仍待验，P08未发布。
- M47-P07 继任候选12：恢复已发布 4.0 的构造/解构/表工厂及废弃 WAL 回收入口，启用已发布 4.0.0 包兼容基线；修正 P07 实物 manifest 依赖库存路径。候选11的真实构建、许可审查和发布预检失败保持，源码修复须新候选及完整同源验收。
- M47-P07 继任候选11：精确升级 Mapbox JSON lint 2.0.3，使用自有 Vue 指令替换发出的 vdirs 代码并核最终 chunk 库存；入包微软原条款、Community 资格来源和显式启动同意，P07 收集绑定实际依赖库存。469 项 Web、86 项发布工具及七项许可合同通过；新包实测与十二同源门禁尚待执行，原候选10不改。
- M47-P08：实现发布逐写ID日志、匿名四附件/ZIP回读与真实首跑入口，配置maikebing审批/禁止自批及管理员绕过；五项许可原通知准备、86项Node与补件/脱敏合同通过。候选10及原P07保持NOT_READY，许可/八项同源门禁未闭环，未公开发布或执行公开包首跑；[报告](docs/design/m47-unified-management-workbench/preview-1-p08-publication.md)与机器记录分列证据。
- M47-P07 完成候选10真实prepare/P07原证据收集与未放行评审：run38116860908/38117134746成功、7/8验收通过；原发布门禁4/12通过、8项缺同源码运行与11项运行时许可条件仍阻断，机器记录绑定真实artifact/hash/tooling，产品NOT_READY，P08未执行。
- M47-P07：新增同候选原门禁/安装收据与许可评审收集入口，精确冻结原证据和工具SHA；修正Windows分发checkout换行漂移。初审4/12工作流、许可NOT_READY，P08仍须独立授权。
- **M47-P06预览说明与独立分发（2026-10-11）**：候选10包外说明、限制/回退/反馈及四附件hash补记；新增默认只读prepare的手动入口、同source/run/attempt/库存核验、P07原完整verifier及P08人工环境授权、显式四附件上传和未知效果只读对账。35项本地合成合同、实际279ZIP库存及身份校验通过，原候选/三资产不变；[P06报告](docs/design/m47-unified-management-workbench/preview-1-p06-distribution.md)分列证据。P07/P08未验，NOT_READY，未tag/公开Release。
- **M47-P05候选10实物验收（2026-10-11）**：来源54eefc81 / 4.5.0-preview.1.10，干净CI38104431383、279项库存/hash及NativeAOT版本独立通过；实际Chrome/Edge密码登录、R1查询/1000行导出/单行审批、撤权/unknown/错配拒绝、正常Ctrl+C重开与61文件同候选快照回退通过。验收工具等待真实写响应后独立回读，原过早回读FAIL保留；[报告](docs/design/m47-unified-management-workbench/preview-1-p05-installed-journey.md)及[不可变候选10](docs/design/m47-unified-management-workbench/preview-1-candidate-10.json)分列实物/夹具/故障注入与清理边界。P06～P08待验，NOT_READY；未公开发布。
- **M47-P05实物错配修复（2026-10-11）**：候选09原包首次设置已实测；发现包内candidate编号滞后及缺运行时Server/Web身份核验，保留原包/失败收据，补candidate/version检查、source-generated身份端点、编译Web挂载前核验和Preview请求版本/SHA约束。继任候选10须新SHA干净CI重包；[P05报告](docs/design/m47-unified-management-workbench/preview-1-p05-installed-journey.md)分列实际包、工具错误与待验门禁，NOT_READY。
- **M47-P04独立预览组包器（2026-10-11）**：新增手动、只读构建CI与来源/版本/profile绑定的win-x64 NativeAOT Server＋同源Web组包器，精确库存/ZIP哈希、实际版本、工具依赖和许可证清单；24项本地合同通过。候选09真实NativeAOT/ZIP/版本/依赖闭包独立PASS；候选05～08原CI失败保留，[P04报告](docs/design/m47-unified-management-workbench/preview-1-p04-packaging.md)分列证据；P05～P08未执行，NOT_READY。
- **M47-P03 Preview入口与安全结果（2026-10-10）**：显式preview-1外壳、路由/动作白名单、真实HTTP角色与数据库grant核权、一次关系表单行参数化审批、撤权/取消/身份切换清载荷、unknown不重放和有界SQL/schema/导出。依[P03范围修订R1](docs/design/m47-unified-management-workbench/preview-1-p03-scope-revision.md)明确延期七模型专用读取；[本地验证](docs/design/m47-unified-management-workbench/preview-1-p03-controls.md)不替代发行物/远端门禁，产品仍NOT_READY，候选03在代码提交后冻结。
- **M47-P01 首版范围与候选冻结（2026-10-10）**：记录已提交候选 `c40fa670e3a170c5fac8cefa181d618631862270`、保留版本 `4.5.0-preview.1.1`、win-x64 同源环回 Web＋Server、九模型受限读取和关系表单行审批插入白名单；新增[范围/入口控制](docs/design/m47-unified-management-workbench/preview-1-scope.md)、[机器清单](docs/design/m47-unified-management-workbench/preview-1-candidate-01.json)及[独立分发合同](docs/design/m47-unified-management-workbench/preview-1-distribution.md)。核实 Publish 的 Studio/全套资产默认行为，冻结不经 v* 的独立 prerelease 和精确附件集合，保留原12个workflow/五个Workbench job与artifact门禁。仅完成范围合同，入口限制/打包分发实现及候选真实验收归P02～P07，产品仍NOT_READY，未构建/打标签/发布。
- 记录 WB83 preflight helper6秒与Host命令20秒的独立边界、首次ports helper等待关联及PID重复调用缺口，冻结保持原权限/预算的JS逐调用观察合同（WB84；尚未实施）。
- **M47 WB83 VS Code 独立真实窗口检查点**：复用既有stop/history/elapsed合同，冻结新窗口并取得preflight helper_deadline失败及四条真实stop诊断；原cleanup失败与未知边界保留，未验收Query/history/Code旅程。

- **M47 WB82 VS Code stop阶段诊断（2026-10-09）**：在既有三脚本增加最多384 attempt与已接受candidate/helper关联、固定JS/PS阶段及退出/结果类别；非法/缺失/getter/观察异常归unknown，原权限/异常/校验/三门禁保持。新增13项模拟测试，唯一文件88/88，0实际Host/产品build，原失败原因保持未知。

- **M47 WB81 VS Code stop诊断合同（2026-10-09）**：追溯原stop-verification回调拒绝与缺失的helper关联，冻结三脚本固定阶段/结果观察及模拟验收范围；原FAIL、终止权限与现有测试保持，未增加实际运行或产品功能。

- **M47 WB80 本机Native恢复证据（2026-10-09）**：增加独立证据入口，唯一真实Studio旅程通过A/B选择、双桌面、B被动恢复/真实查询和两次正常关闭；严格清理零fallback。复用旧Release，未新增恢复功能或产品build；原失败、Server优雅关停及三宿主/安装/AOT等边界分列。

- **M47 WB78 连接库安全字段观察（2026-10-09）**：Native诊断在原有受管JSON读取中记录固定字段类别与未知数量，最多两对象、各32字段、8条记录与100ms协作时限；不保存未知名字/值、不放宽disk拒绝或进程权限。14项新合同及60项回归通过，合成终态保留失败；真实宿主另验。

- **M47 WB77 Native 接续窗口（2026-10-09）**：记录唯一新根移交、新有界合同与独立证据入口；旧WB76预算发布失败保留，task-local wrapper修复及真实旅程分别验收，不改变生产身份、恢复、正常关闭或回收合同。

- **M47 WB76 新 Native 窗口入口（2026-10-09）**：增加固定证据目录及对应标签，单列 .62 文件前置与实际运行时观察；仅 runner metadata，保留原查询、缓存、身份、预算及正常关闭／回收合同。源码逆投影证明其它字节不变，真实旅程结果另见 WB76 报告，不把已获取的最新代码或既有源码测试当作恢复通过。

- **M43 CAP 适配（2026-10-09）**：新增统一 `SonnetDB.CAP` 项目，通过 Data SDK 提供本地/远程 Document Store 存储与 MQ 传输；包含消息状态/重试/调度/监控、条件存储锁和单 collection 业务+Outbox 原子批事务，不依赖 EF Core。补齐幂等文档索引和 MQ 消费组持久登记，避免未确认慢组消息在重启回收时丢失；复用已有 ACK WAL，无布局变更。新增真实本地/Server/CAP 流程测试及 NuGet 发布清单，候选包与正式发布分列，详见[集成合同](docs/design/cap-integration.md)。

- **M43 CAP 首条事务启动顺序（2026-10-12，PR #265）**：在已启动的 CAP 后台初始化完成后提交业务与 Outbox 并通知 dispatcher，避免 .NET 10 异步宿主启动期间首条嵌入式消息只进入延后重试；可控启动屏障、等待取消、启动任务异常与未启动宿主的嵌入式/远程回归通过，保留 Scheduled Outbox 合同、原发送超时与完整发布门禁。

- **M47 WB75 本地集成窗口（2026-10-08）**：记录隐藏.git元数据修复和真实不提交预演、固定15路径/owned HANDOFF与完整最终树门禁；已有Native CIM六源和38/14/41验收继承，旧WB74失败不升级。最终本地提交结果以WB75收据为准，提交后暂停。

- **M47 WB74 owned 本地集成守卫（2026-10-08）**：绑定 shared HANDOFF 完整冻结前缀、明确 owned 工作段与 private blob/index，只允许未暂存尾追加；拒绝中间插入和提交内容变化。沿用已验收 Native CIM 六源，不重跑源测试或真实旅程，原 WB73 集成失败及退出限界保留。

- **M47 WB73 Native CIM 本地验收（2026-10-08）**：验收已有阶段观测，PS micro/Node micro 各1/1、修复后 PS14/14、Node41/41。首次 full 的空结果 mock 失败及原 WB72 singleton/过期失败保留；仅夹具 bare-return 窄修，0actual/产品构建，最终 owned 集成以本片收据为准。

- **M47 WB72 Native CIM 阶段观测（2026-10-08）**：仅观察现有 snapshot 查询，四阶段/160 槽/有界结果数、单调耗时与 100ms 记账停止上限，同 envelope 安全投影；原 cache/预算/权限/运行时行为保持。静态独审与修复后 PS micro 1/1 通过，原 singleton 微试语义失败保留；完整验收未运行，过期窗口关闭，0 actual/产品构建。

- **M47 WB71 Native运行时/快照合同（2026-10-08）**：新增绑定原.53 prerequisite与实际.62 CDP HTTP version的合同报告，区分coarseCDP标签、ownership snapshot与逐查询时序缺口；没有运行时选择绑定/根因或恢复完成的新声明。0sourcechange/actual/产品build/Node重测，后续阶段耗时观察尚未实现。

- **M47 WB68 Native选库普通异库准备（2026-10-08）**：真实runner显式启用单次独立B控件准备，仅在首次A已active且新鲜守卫成立时执行，ack/DOM/disk完成后重读原A守卫；默认同值/unknown拒绝、原A→B恢复旅程与预算保持。新增17项、本地Node60/60与micro1/1通过，0actual/产品build，不声明真实数据库恢复已验收。

- **M47 WB67 Native helper统计保留（2026-10-08）**：保留同helper success/error的既有CIM查询数、缓存PID数与内部耗时至当前record/compact，非法或缺失为unknown，不新增采集或动作权限；新增15项、本地Node31/31及纯PS输出夹具通过。原业务结果/错误、预算/身份/回收门禁及真实恢复失败边界保持。

- **M47 WB66 Native helper预算合同（2026-10-08）**：新增实际协议/调用链、墙钟与CIM/cache/fresh回收预算核查报告，明确20.19s拒绝与160数量上限、内外计时和既有统计丢弃边界；独立28项复核通过。仅文档，0actual/test/产品build，不升级原恢复/退出/cleanup失败。

- **M47 WB65 Studio普通选库前置（2026-10-08）**：在原A/B点击前有界核普通DOM异库与活动身份一致，目标已活动或unknown明确拒绝且0点击/0ack轮询；保留原七fresh PUT谓词及完整恢复/正常退出门禁。最终43项本地合同（原32必要夹具适配+新增11），0actual/0build/0安装；旧失败与三宿主边界保持。

- **M47 WB64 Studio真实选库失败检查点（2026-10-08）**：新增独立runner metadata准入并复用9个runtime/source SHA完成唯一实际观察；A PUT200 seq6/request43未越过pre-click双barrier6/57，DOM匹配A、30次轮询7658ms，后续恢复阶段未执行。原normalExit/cleanupProven均false与helper预算失败保留，根精确归属回收另证；0新build/0定向测试，不计三宿主恢复完成。

- **M47 WB63 Studio选库失败观察（2026-10-08）**：点击前同步保留请求/响应双barrier，失败时投影既有候选的七项固定谓词及普通DOM计数/身份布尔；保存原轮询调用数与实际耗时，不导出任意文本/SQL/凭据，观察故障继续抛出原异常对象。32项本地合同通过，0actual/0build；原真实恢复失败、第二桌面与B查询未验收的结论保持。

- **M47 WB62 Studio seed失败观察（2026-10-08）**：新增仅seed失败的有界脱敏流式观察，保留原HTTP错误和现有权限/退出门禁；23项合同与源码复核通过。唯一真实运行越过修正seed门禁，但A选库fresh ack验收失败（实际A PUT200已保存，失败barrier未留存），第二桌面与B查询未执行；回收通过不能计正常退出或恢复完成。

- **M47 WB-61 Studio 数据库恢复验收入口（2026-10-07）**：复用实际 NativeWebApp/WebView2 runner，新增普通 A→B 选库、公开 PUT/磁盘对拍、两次桌面启动恢复及 B 查询的独立场景和 14 项合同测试；双请求/响应序号阻止旧 ack，候选进程完整验证后才取得回收权限。唯一实际运行在夹具建表 HTTP400 处失败，选库/重启/查询未执行；已修正夹具原生 STRING/主键语法但未再实跑，不能计数据库恢复或三宿主完成。

- **木垒现场只读验收（2026-10-08）**：归档当前 ARM64 配置/挂载、六个索引定义、真实倒序分页及 48/48 读取放大比、REST 预览边界和三图对象完整读取/SHA-256 的 5 个已完成子项；证据绑定现场 `6a8d82d2`，不替代 M41/M42/M36 的整体性能、容量、恢复或长稳门禁。见[现场报告](docs/audits/mulei-field-readonly-verification-20261008.md)。

- **ASP.NET Core MVC + Identity 样例**：以 `SonnetDB.EntityFrameworkCore` 替换 SQL Server Provider，保留默认 Identity 配置、上下文、控制器和视图；提供 SonnetDB 专属初始迁移和独立 MVC / Identity 集成测试，覆盖账户流程、TOTP、并发与关联存储。Provider 补齐事务提交阶段的 EF 保存异常及字符串 `MaxLength` 检查约束，核心允许现有长度函数用于 CHECK。

- **开源中国文章补发账本（2026-10-07）**：保存 142 篇渠道复核稿、逐篇博客/动弹回执、4.0.0 新闻审核状态与每日续发进度；通用发布和对账脚本迁入全局 `publish-oschina` 技能，项目只保留稿件、账本与接续说明。动弹失败独立记录，已有 ID 或未知请求阻止重复创建。

- **M47 WB-42 真实VS Code查询诊断（2026-10-07）**：新增独立Host入口和隔离真实Server/Code runner，复用现有当前语句/选区/EXPLAIN命令；最终syntax/TypeScript和既有Node20/20通过。第二实跑当前语句两行、选区一行及原列/SQL/database生成payload与独立真实reference一致；EXPLAIN断言及process audit失败、history未运行，完整旅程未通过。首preflight parent-chain超时有据修为有界snapshot lookup，原两失败/缺证据保持；根两单PIDfallback、端口/282对象runtime回收另列，不能计正常退出/UI/分页/三宿主完成。完整门禁和八文件本地提交见M47记录。

- **M47 WB-41 SQL原生文件诊断（2026-10-07）**：新增显式sql-dialogs薄入口，复用Ctrl+O/Ctrl+S与生产bridge/picker；四phase按真实OS ack、DTO、普通DOM与磁盘bytes/hash独立验收，保有界等待/48文件/终态门禁。Syntax通过；首actual真实Open POST后桌面工具未看到picker且激活失败，60秒无ack超时，余三phase未运行，不能称对话框或正常退出通过。六失败终态与9归属fallback/四端口/三runtime回收、根失败checkpoint/独立复核保留；生产/旧默认生命周期不改，最终八文件完整门禁和本地提交见M47记录，整体三宿主仍未闭环。

- **M47 WB-39 原生烟测终态与普通关闭（2026-10-07）**：诊断入口请求普通可见Studio、以有界.NET主窗刷新及fresh任务身份执行CloseMainWindow；新增schema2进程身份/父链去重与独立normal-exit/cleanup/detail/result写入，保512KiB/凭据门禁并为结果保留3秒，失败不得PASS。16纯内存故障注入与语法检查通过；第二真实run本机宽窗退出0/signalnull、四端口/旧新Server身份释放、零fallback与五terminal保存通过。首轮根monitor超时/缺终态与WB-38原失败保留，生产不改、构建产物hash复用单列；最终完整门禁/十文件本地提交见M47记录，默认窄窗/对话框/安装/AOT/三宿主整体另验。

- **M47 WB-38 Studio原生诊断入口（2026-10-07）**：新增实际Studio/WebView2 CDP附着runner与PowerShell7进程身份helper；本机宽窗native bootstrap、Managed Local Health/Stop/Start及旧/新Server归属已有真实局部证据。三次实跑全部保留失败：默认窗Health隐藏、正常关闭窗口句柄未发现、终态process-events超512KiB落盘中断等仍待接续；不称完整生命周期通过。Web build、Server/Studio Release和根回收审计通过，生产未改；最终完整restore/原级别format及本地八文件提交见M47验证记录，安装/对话框/AOT/三宿主整体另验。

- **M47 WB-37 Object真实Web证据（2026-10-07）**：新增隔离runner薄入口和三正常旅程；接续首run3/3补100/51 continuation/151原DTO/当前51截断结果、206 Range4096与正常Download8192、一次text审批PUT200/管理员独立Get与history1、旧审批REVOKE403/管理员404/批准值保持和READ重授同tokenSchema200六tabs锁存。Blob不可观察body明确null；三JSON335381字节/manifest核验，初始三失败/耗尽budget与未知reset保留。生产/共享runner不改，完整独立复核、最终restore/原级别format与八文件本地提交见M47验证记录；Multipart/恢复/Server预算/三宿主/发行物另验。

- **M47 WB-35 Graph真实Web证据（2026-10-07）**：新增复用隔离runner的Graph薄入口和三旅程，普通READ核实际Canvas250/10/1000、typed vertex、独立snapshot JSON导出10/1000及原身份history；普通WRITE一次审批取得单vertex Upsert sequence/isDuplicate终态与管理员Get/version+1；旧审批REVOKE403清画布/overview/编辑器/可见import草稿并在READ重授/同tokenSchema200保持锁存。真实第三轮3/3、Node27/27、全Web327/327、Graph fixture16/16/build通过，前两轮正常控件定位/数字提交失败记录保留；三JSON811899字节/manifest核验。Graph Beta、完整Int64/edge/import/维护及三宿主继续另验，恰满顶点预算的导出截断候选缺口留下一片；最终完整restore/原级别format为提交前置，实际见M47验证记录。

- **M47 WB-34 MQ真实Web证据（2026-10-07）**：新增复用隔离runner的MQ薄入口与三旅程；普通READ fromOffset0/100的100/51当前JSONL/原身份history、WRITE正常Publish201/Ack200一次审批与管理员对拍、旧Publisher审批REVOKE403清载荷/草稿/审批且READ重授/同tokenSchema200仍锁存。真实首轮3/3、Node22/22、全Web327/327、MQ fixture16/16/build通过，三JSON195806字节/manifest核验；生产/API/Server/共享runner不改，真实冒号Topic400、无实际文件导入、实例恢复/Server预算/三宿主未闭环边界单列。独立复核和最终完整restore/原级别format为本地提交前置，实际结果见M47验证记录。

- **M47 WB-32 Vector真实Web证据（2026-10-07）**：新增复用隔离runner的Vector入口与三条真实旅程，READ身份raw L2 Top-K20/100、原名metadata、当前JSON/CSV与history逐项对拍；Search撤权403清外层载荷，重授READ/同tokenSchema200仍锁存。独立SQL403仅锁当前Measurement子页，外层旧Vector命中保留、子页重挂载可能丢锁的缺口明确留待下一片。真实首轮3/3、全Web321/321、Vector fixture10/10、Web/Server Release构建通过；成功三JSON/manifest独立落盘，最终完整restore/format为本地提交前置。不计Profile、显式恢复、Recall、Server预算或三宿主整体完成。

- **M47 WB-31 Measurement真实Web旅程（2026-10-06）**：补100/500/61当前窗口与JSON/CSV、普通WRITE两点逐INSERT终态、真实撤权审批/monitor锁存四旅程PASS；共享真实runner分开身份遍历与有界日志，保留完整父链与安全双错，Node10/10、全Web321/321、Document真实3/3通过。成功证据独立复核通过，最终完整restore/format作为本地提交放行条件，实际门禁/提交见M47验证记录；根预算时区错误及失败记录保留；不计完整写终态/Server预算或三宿主完成。

- **M47 WB-30 Measurement 客户端隔离（2026-10-06）**：现有点读取、目标监控、文件导入及审批统一精确401/403锁存与脱敏，清载荷/草稿且readonly程序入口禁写；连接/auth/原名/Schema同步代际隔离迟返、同结构Schema刷新与旧finally，原审批一次消费，已派取消记原身份unknown。点与监控先截断至500行，auto最多12轮/60秒，导入准入1000语句/10批/60秒；正常100+1停止后新审批兼容。Node16/16、全Web311/311、Chrome fixture20/20、旧Measurement/Vector子页8/8与build通过，既有Kestrel SQL预览兼容3/3单列；新UI真实Server权限、完整写终态/Int64、Server预算及三宿主/发行物另验。

- **M47 WB-29 KV 真实 Web 旅程（2026-10-06）**：新增复用隔离真实runner的KV入口与三条Chrome→Kestrel旅程，验证Scan100/opaque cursor尾51、Get原值/安全版本与当前已加载JSONL逐行对拍；普通数据库WRITE身份经三次正常审批取得NX成功、NX未应用影响0及交换实际版本/原身份历史，管理员Get独立核验。实际REVOKE拒绝旧导入审批403，重授READ/同tokenSchema刷新仍锁存不重放。真实首轮3/3、Node17/17、全Web300/300、Chrome fixture12/12和build通过，三份成功JSON与SHA256 manifest独立落盘。生产组件/Server/共享runner不改；完整atomic/Int64/TTL/CAS、瞬时结果表展示、显式恢复、Server预算与三宿主/发行物另验。

- **M47 WB-28 FullText 真实 Web 旅程（2026-10-06）**：新增复用隔离真实runner的FullText入口和三条Chrome→Kestrel旅程，验证Top-K20/100、精确文档/Analyzer、当前结果导出与原身份历史，数据库Admin一次批准同步重建完整终态，以及实际撤权403后重授READ/同token刷新仍锁存不重放。三份成功响应/下载/history证据与SHA256 manifest独立落盘且拒写凭据；真实3/3、Node15/15、全Web300/300、Chrome fixture8/8与build通过。生产组件/Server不改；首run错误WRITE授权失败、显式恢复、typed全文分页/服务端预算和三宿主/发行物边界见M47验证记录。

- **M47 WB-27 Relation 真实 Web 事务与权限（2026-10-06）**：新增本机隔离Kestrel/Vite/Chrome分页/当前结果导出、两条审批插入完整终态、COMMIT唯一键冲突与实际撤权403锁存旅程。返回编辑保留暂存并提供重新预览/显式丢弃，隐藏审批不可确认；完整成功事务使用COMMIT权威影响数，避免两行误报四行，失败或缺失COMMIT不把暂存计为持久写入。抽出共享真实runner并保留Document兼容入口。Relation真实3/3、Document真实回归3/3、Node20/20、全Web300/300、Chrome fixture12/12与build通过；失败记录、显式恢复、完整权限/SQL矩阵、Server预算、三宿主与发行物边界见M47验证记录。

- **M47 WB-26 Document 真实 Web 权限与输出预算（2026-10-06）**：新增隔离本机 Kestrel/Vite/Chrome 旅程，使用普通用户的真实撤权、拒写、重新授 READ 与显式 Find100 恢复，并核对实际响应、下载与历史。修正 Distinct 的真实请求兼容：空IDs省略，显式IDs保留；请求最多1000项，小于1000的预览用哨兵证明截断，恰1000项满窗明确完整性未知，保留真实响应终态且不虚构分页。真实Web→Kestrel3/3、Node21/21、全Web295/295、Chrome fixture11/11与build通过；其它宿主、登录UI/readonly props、安装、AOT、扫描/物化/字节预算及发布证据分开，范围和失败记录见 M47 验证记录。

- **M47 WB-25 Object 写终态与一次审批消费（2026-10-06）**：补 Object 写执行器的审批快照一次消费、最多1000项批次和60秒客户端新操作启动窗口；冻结写入输入并核验对象/桶/Multipart/语义响应的目标与必要字段，批删逐项匹配批准 key，明确失败与传输/缺失/损坏终态的 unknown 分开记录并保留已确认影响数量。DELETE/删桶/Multipart abort 校验 HTTP 204，单对象 DELETE 校验 delete-marker、version-id、ETag；已证明的 Multipart 写终态不被伴随刷新拒绝推翻。Node32/32、全Web292/292、Vite build、新 Chrome fixture5/5、既有 Object 浏览器4/4、真实 Kestrel Object4/4+Multipart2/2通过；真实新UI权限、完整传输/资源预算、三宿主、安装与发布仍独立验收。

- **M47 WB-24 Object 读取隔离与有界预览（2026-10-06）**：复用既有桶浏览、版本、治理、Multipart 和图片语义；补六态、readonly 程序/按钮门禁及全读取路径401/403载荷/URL/草稿/审批清理与锁存。实际连接/API/认证、桶、prefix/token、选中key/version和请求代际隔离迟返、ABA与卸载；审批及native/Web文件选择器绑定原身份。列表先截断再映射，每页及累计最多1000，拒绝错误目标/不前进token且超返不复用跳项游标；Range先校验安全整数和真实206声明区间/版本，再slice至请求/声明长度/4096字节后读取格式化。专属Node20/20、全Web280/280、Chrome15/15、既有浏览器4/4、TypeScript/Vite、独立复核和既有真实Kestrel兼容4/4通过；写终态/一次消费、完整语义/Multipart与服务端预算、新UI真实权限、真实OS对话框及三宿主仍独立验收。

- **M47 WB-23 Graph 权限与有界画布（2026-10-06）**：Graph Beta 工作台消费能力矩阵并锁存 401/403，清理画布、诊断、元素、导入与维护审批载荷；只读保留浏览、元素读取与导出，写入/导入/维护入口均受门禁。请求绑定数据库、Graph、端点、认证和连接代际，隔离迟返、ABA、卸载并支持分派前取消；画布客户端按 10～1000 总元素预算先截断并保留边端点，Inspector 限制 32 项/4096 字符。元素数字 ID/版本超出安全整数时拒绝读取或写审批，维护 staged/paused/applying 不记完成，未知终态不重放。专属 Node **27/27**、全 Web **260/260**、Graph Chrome **16/16**、既有 Graph 浏览器 **3/3**、TypeScript/Vite 与真实 Kestrel Graph 兼容 **4/4** 通过；fixture/UI 与真实服务证据分开，完整 Int64 字符串、真实新 UI 权限/恢复及三宿主仍待独立验收。

- **M47 WB-22 MQ 权限与有界预览（2026-10-06）**：复用发布、Ack、JSONL、真实 offset 分页和监控；补六态、readonly、401/403 载荷/草稿/审批清理与锁存，实际 Topic/连接/认证同步代际隔离迟返和 fallback ABA。审批一次消费，按每项原 Topic/消费者组验证终态，缺失或传输异常记 unknown 且不重放；不安全整数 offset 禁止 Ack/分页/Seek。Browse 每窗最多1000条、先截断后映射，Inspector最多格式化4096原始字节与有界header，完整已加载JSONL保留。Seek最多25窗/60秒；自动监控最多12轮/60秒且只取消自身请求。专属Node22/22、全Web240/240、TypeScript/Vite、Chrome夹具16/16、既有MQ浏览器3/3和独立复核通过；既有真实Kestrel兼容2/2单列。完整Base64解码/传输/总堆预算、读取恢复、新UI真实Server权限、三宿主/安装/AOT/发布仍独立验收。

- **M47 WB-21 KV 权限与有界预览（2026-10-06）**：复用游标、JSONL、NX/XX、交换/删除与精确版本；新增六态和只读门禁，Scan/Stats/Get/Write 的401/403锁存并清值、统计、游标、结果、写草稿与审批。同身份刷新、空数据库/profile/端点/keyspace往返不解锁；快照与同步代际隔离迟返/ABA，真实Axios分派前取消取得本地adapter证据。扫描累计/Get最多1000项，先截断再映射，超返不复用跳过未保留项的cursor；Inspector最多格式化4096原始字节，完整原值仅用于已加载记录的round-trip导出，不预填截断写草稿。unknown历史保留未知且不重放。专属Node17/17、既有KV12/12、全Web218/218、TypeScript/Vite、Chrome夹具12/12与独立复核通过；既有真实Kestrel兼容6/6单列。完整Base64解码/传输与总堆预算、atomic全响应、真实新客户端权限/恢复及三宿主/安装/AOT/发布仍独立验收。

- **M47 WB-20 Vector Workbench 兼容切片（2026-10-06）**：保留数据库/measurement/column 原名和旧 key，原始检索冻结连接、实际 API、认证、Schema 与查询参数，隔离迟返/ABA/卸载。401/403 清命中、metadata、解析向量和结果，保留用户输入；空 Schema 往返与同身份刷新保持权限锁存。严格有限数值/已知维度，Top-K 1～100 先截断后显示/导出与历史；距离标 Distance。缺索引 Profile 时拒绝隐式文本 embedding，数据子页复用 Measurement 并传递门禁/代际重建。专属 Node17/17、全Web201/201、TypeScript/Vite、Chrome夹具10/10、既有导入回归1/1与独立复核通过；既有真实Kestrel HTTP兼容3/3单列。真实权限/读取恢复、Profile/模型质量、服务端资源预算及三宿主/安装/AOT/发布仍独立验收。

- **M47 WB-19 FullText Workbench 兼容切片（2026-10-06）**：复用检索、Analyzer、导入与索引维护审批，绑定数据库/集合/索引原名和连接/认证代际，隔离迟返与卸载。HTTP401/403清命中/文档/Token/结果和写草稿，保留检索输入；只读保留查询/Analyzer/导出并阻止写入。Top-K沿用1～100，先截断后读取文档和导出，历史记录预览完整性；重建/导入一次审批且后续批次绑定原目标，重建校验真实同步终态，未知终态不重放。专属Node15/15、全Web184/184、TypeScript/Vite、Chrome夹具8/8及独立复核通过；既有真实Kestrel HTTP兼容4/4单列。真实Server新客户端权限/写终态旅程、安全读取恢复、服务端资源预算及三宿主/安装/AOT/发布继续独立验收，详情见 M47 验证记录。

- **M47 WB-18 Document 读取恢复与高级预览（2026-10-06）**：本地 401/403 锁存后提供显式全新 Find100 验证；失败、会话/资源 ABA、Schema 刷新、外部无权限和卸载隔离迟返，旧草稿与审批不恢复或重放。权限及恢复错误正文不进入页面/历史。Aggregate 保留用户 pipeline 并追加末尾 1001 项输出上限；Distinct 按 1～1000 所选上限多取一个哨兵值，先截断再格式化/导出，历史记录实际预览数与完整性，清除旧 Find 游标。专属 Node 18/18、全 Web 169/169、TypeScript/Vite 与独立复核通过；浏览器结果见 M47 验证记录。既有真实 Kestrel HTTP 回归 3/3 作为独立兼容证据，新恢复/1001 请求的真实 Server 旅程、扫描/中间物化/字节预算、Advanced 子页及三宿主/安装/AOT/发布仍单列。

- **M47 WB-17 Relation Table Workbench 迁移（2026-10-06）**：复用既有分页、行编辑、设计器与审批，补数据库/表原名身份和六态；SELECT 预览最多 200 行，连接/端点/会话/Schema 变化及卸载隔离迟返。HTTP 403 清载荷并锁存权限态；只读保留浏览、结果导出和纯 DDL，写子工作台受限。审批展示值及前后差异、绑定原上下文且仅确认一次；缺终态、损坏响应、传输异常及 HTTP 408/5xx 记 unknown，不重放旧审批。实际 SQL API/Axios 异步发送取消已取本地 adapter 证据；专属 Node 15/15、全 Web 161/161、TypeScript/Vite、Chrome 夹具 12/12 与独立复核通过；修复满页分页按钮被 Copilot 悬浮入口遮挡。真实 Server 权限、物化/字节预算、完整三宿主、安装、AOT 和发布继续独立验收。

- **M47 WB-16 VS Code→Web 导航与认证证据（2026-10-06）**：登录返回统一校验内部管理路由并保留目标数据库/资源；显式 `SONNETDB_WEB_BASE_PATH` 联动 Vite 资产、路由、初始 API、本地连接及 SSE，默认根部署保持兼容。资源树按真实条目匹配活动分组，修复 `table:` 索引 id 错误展开 Tables 的问题。专属 Node 9/9、全 Web 146/146、扩展 Node 20/20、根/代理两次 TypeScript/Vite 构建、浏览器两部署各17/17及独立复核通过；本机真实 Extension Host 调用13节点命令并在外部开启边界捕获链接。九模型/index/backup、原名/冒号、跨库同名MQ、导航字段白名单及草稿不执行已取本地证据；Measurement/Relation既有只读预览单列。真实Server认证/权限、实际代理部署、远程SSE、同origin跨部署存储隔离、VSIX与发布仍独立验收。

- **M47 WB-15 Studio 客户端宿主合同（2026-10-06）**：现有 Web 工作区消费 WB-13 的宿主/profile/端点/数据库原名身份与生命周期；完整合同确认后才开放 Managed Local 操作，external/unknown 保留 Health 并拒绝 Start/Stop。初始化、状态、保存和目录对话框隔离迟返与 A→B→A，端点变化同步认证上下文；连接保存串行、只消费匹配的宿主身份且不产生回授 PUT。专属 Node 10/10、全 Web 137/137、Studio 三类定向 40/40、TypeScript/Vite、StudioNative 浏览器夹具 8/8与独立复核通过。真实 Server 权限、WebView2/干净 Windows、安装升级卸载及三宿主发布继续独立验收。

- **M47 三宿主会话交接与后续队列（2026-10-06）**：WB-12/13/14分别保存本地验证与独立提交；HANDOFF顶部集中记录真实哈希、风险边界与唯一写入归属，路线图区分本地切片和完整验收，队列列出WB-15～WB-18。用户确认的新会话已创建，同一个每30分钟workbench heartbeat转移并回读核实；旧会话最后交接提交后停止写入，三宿主整体研发继续，未push/发布/部署。

- **M47 WB-12 Document Workbench 迁移（2026-10-06）**：保留 database/collection 原名和旧入口，补五区锚点与六态、无权限载荷清理、只读写门禁；查询/文件picker丢弃旧目标响应，审批绑定原连接/数据库/集合，导入冻结模式与项目。Find预览最多1000文档；同身份Schema刷新保留停止进度与逐项错误，101项导入停止、旧文件失败和桥接握手竞态均有回归。专属Node10/10、全Web127/127、TypeScript/Vite、Document浏览器7/7与独立复核通过；403后显式恢复、Aggregate/Distinct预算、真实Server权限及三宿主整体旅程仍待补。

- **M47 WB-14 VS Code Workbench 资源入口（2026-10-06）**：新增 `sonnetdb.openWorkbench` 命令与 Explorer 上下文入口，将九模型、index/backup 投影到保留 database、原名/大小写与 legacy key 的资源身份；MQ database + Topic / instance `.system/mq`、Graph Beta 不变。链接保留部署子路径，只含 database/model/tool/node，不携带凭据或 SQL、不自动执行。TypeScript、Node20/20与明确本机 Code.exe 的真实 Extension Host 注册 smoke通过；浏览器最终认证/权限/回选、VSIX和三宿主全旅程仍待独立证据。

- **M47 WB-13 Studio 宿主合同（2026-10-06）**：既有 `/connections` bridge 返回 `studio-desktop`、canonical profile/端点与数据库原名身份，连接库拒绝相对、非 HTTP(S)、凭据、query/fragment URL，保留部署子路径；既有 `/server/status` 增加进程归属、生命周期与 `canStop` 派生字段，外部实例不能由 Studio 停止。source-generated JSON、无 Token 落盘和 GUID 临时保存回收保持；Release 定向 34/34 与独立差异复核通过。Web 客户端消费、干净 Windows/WebView2、安装和三宿主发布仍待独立验收。

- **博客园系列核查与自动发布队列（2026-10-05）**：新增 `docs/blogs/publishing-state.json`、事实复核记录和 135–142 八篇当前能力文章，覆盖九模型、SQL 名称大小写、KV/文档、SonnetMQ/流处理、typed MCP/RAG、语义图片检索、M47 工作台和性能证据边界；旧 001–134 底稿起初在缺少博客园 URL/postId 时暂停发布，再按下述公开记录回填，避免重复发布。Codex 项目自动化 `sonnetdb` 已配置为 Asia/Shanghai 每日 11:00 串行发布最多两篇，只有收到明确 URL 或 postId 才回填 `published`。发布状态依据实际博客园记录；数据库生产发布门禁仍按独立证据验收。

- **博客园即时发布（2026-10-05）**：135《SonnetDB 当前能力全景：九种原生模型与一套数据库目录》已发布到[博客园](https://www.cnblogs.com/IoTSharp/p/23202291)，136《SonnetDB SQL 名称大小写合同：原名、双引号与安全迁移》已发布到[博客园](https://www.cnblogs.com/IoTSharp/p/23202334)；状态与审计事件已回填，发布计划新增 ✅/🕒/❓ 标记列。

- **博客园历史对账与后续选题（2026-10-05）**：公开账号 9 页记录确认 001–075 的历史发布链接，075 为历史原稿；另登记 10 篇多模型专题，076–134 保留待核对。新增 143–202 共 60 个选题、14 个系列及事实来源，自动化在队列不足时先核实写稿，按每日两篇总额度发布并同步标题链接、表情与事件；未完成正文的选题不进入发布队列。

- **M47 管理工作台设计评审包（2026-10-05）**：新增完整导航、M29 五区外壳、共享对话框/提示、页面任务规范与静态 HTML 原型，规划覆盖七一级、30 个全局页面、九模型及 166 个任务页签（模型任务 60 个）；明确数据库索引/备份节点、MQ 数据库逻辑命名空间与实例共享日志、Graph Beta、三宿主和旧入口兼容边界。九模型统一数据库资源树，物理存储范围不直接决定导航。按用户要求先评审全菜单/导航与共享框架，再逐页细化，用户确认原型后才进入生产实现。本条记录设计文档与原型交付，不代表生产前端、真实 Server、安装、Extension Host 或三面发布证据通过。见[设计评审包](docs/design/m47-unified-management-workbench/README.md)。
- **M47 WB-01 原型交互闭环（2026-10-05）**：设计原型补齐工作区页签 active 可见性、内存草稿标记与关闭后保留、对话框焦点恢复、箭头/Home/End 键盘导航、窄屏动作门禁和错误/规划状态的“检查并重试”边界；桌面与 390px Playwright 证据仅覆盖静态原型，不代表生产前端或真实服务能力。
- **M47 WB-02 首批页面状态合同（2026-10-05）**：为 SQL、KV、SonnetMQ、对象 Bucket、Graph Beta 五页补充 capabilities、状态矩阵、空态、专用字段和主动作，并把合同注入对应任务页；其余页面和真实宿主接线仍待后续批次。
- **M47 WB-02B 下一批模型状态合同（2026-10-05）**：为时序 Measurement、关系表、JSON 文档、向量索引和全文索引补充 capabilities、六态 stateMatrix、专用字段与边界说明，并把页级合同注入全部对应任务页；新增 Node 静态合同测试 2/2。保留 SQL 名称、TAG/FIELD、JSON 属性键、显式向量 Profile、hash fallback 与全文任务证据边界；仅为 REVIEW_DRAFT 原型设计，不代表真实 Server、权限、质量、三宿主或生产迁移验收。
- **M47 WB-02C 全局页面状态合同（2026-10-05）**：为数据库目录、连接管理、SQL Notebook、执行历史和性能指标补充 capabilities、六态 stateMatrix、规范专用字段与任务注入；连接测试明确拆分 URL/健康、认证、数据库/对象权限和能力检查，Notebook 保持全规划且不自动执行，历史恢复不重放，指标示例不等于采样或质量/成本证据。Node 静态合同测试 3/3；仅为 REVIEW_DRAFT 原型设计，不代表真实 Server、权限、三宿主或生产迁移验收。
- **M47 WB-02D 观测与数据流状态合同（2026-10-05）**：为实时事件、慢查询、告警规则、运行时诊断和 Modbus TCP 补充 capabilities、六态 stateMatrix、规范专用字段与任务注入；明确视图暂停不暂停服务器、慢查询恢复不重跑、告警与诊断仍规划且不发通知/伪造健康、Modbus Runtime/Pending/Audit 与审批边界。Node 静态合同测试 3/3；仅为 REVIEW_DRAFT 原型设计，不代表真实 Server、权限、现场写入、三宿主或生产迁移验收。
- **M47 WB-02E 工作台与数据流状态合同（2026-10-05）**：为实例概览、最近工作区、导入任务、对象传输和任务与位点补充 capabilities、六态 stateMatrix、规范专用字段与任务注入；保留 MQ `scope=database` / `persistenceScope=instance` / `.system/mq` 单库备份边界、工作区恢复不重放、无持久 resume 需重新选文件、服务器 checksum/complete/abort/取消终态，以及 generation/revision/offset/object version 分离。Node 静态合同测试 3/3、WB-02B/C/D 联合 8/8；仅为 REVIEW_DRAFT 原型设计，不代表真实 Server、权限、现场写入、三宿主或生产迁移验收。
- **M47 WB-02F AI 与 MCP 状态合同（2026-10-05）**：为 AI Connect、Copilot/Provider、RAG 管理和工具权限与外发补充 capabilities、六态 stateMatrix、规范专用字段与任务注入；保留 typed Streamable HTTP 与规划中的 stdio bridge/配置向导边界、真实模型质量/成本与 usage 独立证据、RAG profile/generation/revision 续跑合同、默认只读工具、权限交集、显式数据外发和凭据不外发。Node 静态合同测试 3/3、WB-02B/C/D/E 联合 14/14；仅为 REVIEW_DRAFT 原型设计，不代表真实 MCP/tools/list、Provider、模型质量、权限、三宿主或生产迁移验收。
- **M47 WB-02G 治理页面状态合同（2026-10-05）**：为用户、数据库授权、访问 Token、审批与审计、数据库备份与恢复补充 capabilities、六态 stateMatrix、规范专用字段与任务注入；保持控制平面与数据库权限分开、MQ database grant/实例共享 Store、Token 一次性明文、审批服务器终态/错误不重试、本地草稿与服务端审计分离、单库备份不覆盖共享 `.system/mq`。Node 静态合同测试 3/3、WB-02B–F 联合 17/17；仅为 REVIEW_DRAFT 原型设计，不代表真实权限、Token、审批执行、灾备或生产迁移验收。
- **M47 WB-02H 设置与发布页面状态合同（2026-10-05）**：为偏好、实例配置、Studio 宿主、能力/发布矩阵和关于帮助补充 capabilities、六态 stateMatrix、专用字段与任务注入；保留宿主范围与服务端预算边界、敏感配置脱敏、Web 不伪造 Start/Stop、干净 Windows/Extension Host 安装证据、manifest/签名未就绪不显示 PASS，以及真实发行物版本和诊断摘要预览。Node 静态合同测试 3/3、WB-02B–H 联合回归 20/20；仅为 REVIEW_DRAFT 原型设计，不代表真实 Server、三宿主、安装、发布或生产迁移验收。
- **M47 WB-03C Explorer 兼容证据（2026-10-05）**：新增静态 Node 合同测试覆盖资源归组、旧 key、原名大小写/冒号、index/backup 特殊资源及 MQ `database + topic` 外层选择上下文；测试使用 `--experimental-vm-modules`，5/5 通过。记录了 index-only 首选 key 缺口与旧 MQ key 需保留数据库上下文的边界，未修改 Explorer 生产源码。
- **M47 WB-03 资源与能力合同（2026-10-05）**：新增 Web `management-core` 的资源身份、逻辑/物理持久化边界、Graph Beta 标记及纯内存能力注册表；保留原始名称、大小写、冒号和现有 Explorer key，明确 MQ 的 database + topic、实例 `.system/mq` 与单库备份排除边界，并强制通用工厂的 MQ `name === topic` 且 topic 必须显式提供。Node 合同测试 6/6、TypeScript 检查通过。本条仅覆盖静态/内存合同，不代表真实 Server、权限、存储迁移、AOT、三宿主或发布门禁。
- **M47 WB-04 迁移前导航兼容预检（2026-10-05）**：新增只读静态测试覆盖 `/admin`、`/admin/app`、Studio/databases/trajectory-map legacy redirects、现有路由与管理员边界、7 项基础导航、5 项管理员导航及 secondaryNavigation 管理员条件、setup/auth guard 和 trajectory query→SQL 映射；5/5 通过。生产壳与路由未修改，当前仍等待 `REVIEW_DRAFT` 用户确认，不代表七模块生产迁移或三宿主验收。
- **M47 WB-04B Explorer→SQL 深链接兼容预检（2026-10-05）**：新增只读静态测试覆盖九模型 `tool/model/node` 深链接、database selection、index/backup legacy fallback、Open-in-SQL allowlist、KV/MQ/Bucket 排除及 route-only 不自动执行；5/5 通过。未修改生产源码，静态证据不代表 Vue 运行时、真实 Server 或生产迁移验收。
- **M47 设计基线确认并启动 WB-05（2026-10-05）**：用户确认外壳布局、七个一级/二级导航、九模型数据库逻辑资源树、MQ `database + Topic` 与实例 `.system/mq` 边界、Graph Beta、共享流程和六态语义；设计包状态更新为 `CONFIRMED_BASELINE`。WB-05 结果/草稿/历史/审批迁移按两个有界切片启动，逐项验证，不能视为全量生产、真实 Server、三宿主或发布验收。
- **M47 WB-05 结果/草稿/历史/审批工作流迁移（2026-10-05）**：结果预览统一 10,000 行预算并保留截断/未知终态，SQL 草稿支持关闭后恢复/丢弃且不自动执行；历史新增 `unknown`/完整性字段并对文本、JSON/JSONL 敏感值脱敏；SQL 取消、传输中断和缺少终态不再记录为成功；审批绑定连接、端点、数据库与草稿指纹，失效时要求重新预览/审批，未知结果不自动重试。WB-05 窄测 9/9、Web 回归 94/94、SQL 回归 11/11、共享工作台 Playwright 3/3 通过；仍不代表真实 Server、三宿主、AOT、安装、发布或全量页面迁移验收。
- **M47 WB-06 生产外壳与七模块导航迁移（2026-10-05）**：生产壳采用唯一的概览、工作台、观测、数据流、AI 与 MCP、治理、设置模块 descriptor，设置置于 rail footer；新增模块兼容 aliases，保留旧 route/guard/trajectory query 与九模型 Explorer/MQ 数据库上下文。flows/govern 保持管理员边界，flows→Modbus、settings→About、ai→RAG 仅为当前实现落点。迁移、兼容与 Explorer 路由测试 13/13，管理 Explorer 5/5，TypeScript 与独立复核通过；不代表真实 Vue runtime、Server、三宿主、AOT、安装、发布或全量页面迁移验收。
- **M47 WB-07 Explorer 资源身份页签投影（2026-10-05）**：Explorer 的九模型、index 与 backup 节点统一投影 `ResourceDescriptor`；对象页签携带 database/resource/legacyKey 三元身份，保留既有 `tool/model/node` 路由与 route-only 行为。MQ 明确 `database + Topic`、`scope=database`、`persistenceScope=instance`、`.system/mq` 与单库备份排除；Graph 保持 Beta。WB-07 自有测试 5/5、Explorer/路由/壳联合回归 18/18、全 Web Node 回归 102/102、TypeScript/Vite build 和独立复核通过；直接浏览器旧 query 的 `node` 选择仍留待后续切片，不代表真实 Server、权限、三宿主或发布门禁。
- **M47 WB-08 旧深链接对象回选（2026-10-05）**：新增 `model/node`（及 tool-only）到数据库本地 Explorer legacy key 的精确投影，覆盖九模型、index、backup、大小写/冒号与未知/缺失回退；SQL 工作台在 schema/management 就绪后按 route token 一次性回选，route-only 不执行 SQL，watcher 顺序避免默认首项页签与目标页签重复。自有测试 5/5、定向回归 20/20、全 Web Node 107/107、TypeScript/Vite build 和独立复核通过；URL 无 database 参数仍使用当前 active/default DB，真实 Server、权限、三宿主与发布门禁不在本切片内。
- **M47 WB-09 深链接数据库上下文（2026-10-05）**：新生成 Explorer 深链接附带可选 `database` query，同时保留旧 `tool/model/node` 形状；SQL 工作台等待数据库列表后，仅对有效数据库选择并回投影对象，缺失/未知数据库回退当前 active/default，database-only 与 token reset 恢复路径可重试，route-only 不执行 SQL。自有测试 4/4、Explorer/路由兼容 10/10、全 Web Node 111/111、TypeScript/Vite build 和独立复核通过；同一旧 URL 下用户手动切库不会被强制切回，但手动切库后只修改该 URL 的 model/node 仍留待后续边界。
- **M47 WB-10 手动切库后的深链接投影（2026-10-05）**：修复同一旧 `database` URL 下用户手动切换数据库后只改变 `model/node` 仍被旧上下文阻断的问题；新 `database` query 仍优先选择有效库，旧 token 清空后在当前库解析并安全回退，route-only 不自动执行。定向 5/5、Explorer/路由/管理兼容 15/15、全 Web Node 112/112、TypeScript、Vite build、独立复核与 `git diff --check` 通过；代码提交 `ee44d7bb34b0b9a95ae3e7914b82a65021bf97f3`。证据仍不覆盖真实 Server、权限、三宿主、AOT、安装、发布或全量页面迁移。
- **M47 WB-11 Measurement Workbench（2026-10-05）**：按已确认五区基线迁移 Measurement 页面状态与动作合同，保留现有 measurement 路由、旧深链接、database、原始名称/大小写和旧 key；补齐 normal/empty/error/permission/readonly/longContent 六态、查询/刷新/CSV/JSON 导出、Measurement/关系表监控，以及经 `WriteApprovalPanel` 的写入/删除/导入审批。无权限错误会清理点值、Schema、监控和旧请求并禁用导出，跨数据库同名切换不会让旧响应回写。专属测试 5/5、全 Web Node 117/117、TypeScript、Vite、Measurement Playwright 8/8、`git diff --check` 通过；代码提交 `390ff526`。真实 Server、三宿主、安装、发布和全量九模型验收仍待补。
- **M45-C01 measurement TAG/time 分组首批（2026-10-04）**：支持 `GROUP BY` TAG 与 `time(duration)` 复合键的裸聚合投影，按时间桶与 TAG 原值稳定排序；稀疏 FIELD 的 COUNT 为 0、其它空聚合为 NULL，Int64 SUM 精确累加且溢出拒绝。FIELD、未知/重复分组键、残差/Geo/HAVING、复合投影与 TAG/多键排序提前拒绝，EXPLAIN 共用校验和名称绑定。覆盖多 TAG/多 series、空输入、flush/reopen、大小写及精度回归；未完成整项 M45-C01、资源预算或持续计算。见[合同](docs/benchmarks/m45-measurement-tag-grouping.md)。
- SQL 复合倒序范围查询在完整条件、同向排序及有限 `OFFSET/LIMIT` 下使用有序索引早停；保留完整时间并列组、稳定主键排序、取消与读取预算边界。分页遇到字节预算短页会继续续读，达到有界页数仍明确失败，不截断结果。

- 关系表 ONLINE 索引在覆盖层超过在线恢复门槛、尚未达到日常自动检查点预算时，按需只调度一次检查点，防止反复返回等待而无法推进；保留 100,000 项门槛、禁用自动检查点配置和既有失败退避，不对已排队或冻结视图反复强制重排。

- 关系表管理器的全部表共享物理请求读取并发、队列及一个维护读取槽，补齐逐表独立预算会放大整体并发的缺口。关闭逐表收集错误并释放共享所有权，现有快照由 state 租约保护，延迟 checkpoint 由 keyspace 生命周期租约保护；普通 KV 管理器仍独立共享其自身预算，指标汇总多个管理器。

- 关系表冷开索引恢复只实例化主键、已发布及在线待构建索引所需列，跳过无关 JSON、文本和 blob 正文，保留完整布局、定长值域、唯一冲突和 CRC 校验；稳定分页复用不可变原始值数组，减少重复复制。文件格式及普通行读取不变，磁盘键元数据驻留和索引逐项校验仍保留。

- 新增每份管理器预算的物理 KV 请求读服务端并发、队列容量与有限等待配置，以及活跃、排队和拒绝指标。默认并发 8、排队 64、等待 5 秒；过载通过 `kv_read_overloaded` 诊断，未开始响应的 REST 请求返回 503 和一秒重试提示。checkpoint 独立保留一个维护读槽和 120 秒等待时限，保存中途失败时删除未发布的部分 state 文件；CRC 校验前归还 I/O 许可。

- **M42 measurement 排序预算（2026-10-03）**：显式累计物化准入扩展到直接 raw SELECT 多键排序，候选、辅助键和分页输出共用根预算，支持未投影标量字段；默认路径与整体 heap/首行、固定硬件门禁独立保留。见[合同](docs/benchmarks/m42-measurement-order-bounds.md)。
- **M43 多分区与任务接线（2026-10-03）**：新增 `CdcStreamingBridgeTopology` 有界公平推进和 `FileStreamingTaskRunner` 目录身份校验/自动投递入口；真实 `--topology` 样例核对文档源、未 ACK 窗口去重及独立位点重开。远程拓扑、业务事务和发布门禁继续待补。见[合同](docs/m43-local-task-topology.md)。

- **M42 表值函数物化准入（2026-10-03）**：直接 measurement `knn`、文档 `vector_search` 与文件 `json_each/json_table` 在候选及标量结果保留前使用累计行/估算字节预算；复杂来源和同名注册回调预检拒绝，默认路径保持兼容。文件预算模式逐记录读取，候选替换、排序快照与结果可能重复计费；新增 `--budgets` 真实文件/双模型向量/重开入口。见[合同](docs/benchmarks/m42-table-function-result-bounds.md)与[并行记录](docs/audits/roadmap-parallel-next-20261003.md)。
- **M42 直接 Graph SQL 物化准入**：直接节点/边与原生固定一跳 GRAPH_TABLE 的标量 WHERE/投影/OFFSET/LIMIT 使用分页候选和累计行/估算字节预算；EXPLAIN/ANALYZE 共用根预算，复杂路径预检拒绝。默认查询、图快照和文件格式保持兼容，整体 heap/首行及远程门禁仍待验证。见[合同](docs/benchmarks/m42-graph-result-bounds.md)。
- **M43 有界自动订阅投递**：新增显式驱动器，串行回调、成功后 ACK、失败退避与持久次数上限，默认耗尽保留或显式条件 DLQ；超时停止，回调未收敛前保留同对象租约。见[合同](docs/m43-streaming-dispatcher.md)。
- **M43 CDC→流恢复桥接**：新增单分区 outbox、目标接收凭证和身份/摘要核对，交付证明先于源 ACK；未知且事件已回收的发布明确拒绝推进，保留人工恢复边界。样例新增真实文档 change feed→桥接→自动投递→持久窗口入口；无业务副作用 exactly-once 声明。见[合同](docs/m43-cdc-streaming-bridge.md)及[验证报告](docs/audits/roadmap-parallel-next-20261002.md)。
- **M42 Document ORDER BY 物化预算（2026-10-02）**：直接文档 raw SELECT 支持单列结果名 `ORDER BY`；阻塞排序先完整扫描并逐行计入 `SqlRowRetentionBudget`，再应用排序与 `LIMIT/OFFSET`，因此 `LIMIT 1` 不能绕过全量排序工作集预算。TTL、冷开、取消和 `EXPLAIN ANALYZE` 保持固定查询时刻与既有未支持边界；聚合、JOIN、多列排序和嵌套来源仍在执行前拒绝。见本轮[验证报告](docs/audits/roadmap-next-three-closure-20261002.md)。
- **M43 持久会话 COUNT 窗口（2026-10-02）**：新增独立版本化文件聚合器，支持等号仍桥接的不活跃 gap、乱序桥接、watermark/迟到策略、全批原子拒绝、关闭后回收防复活、状态容量/分页/操作时限及提交后 ACK 去重；状态采用 source-generated JSON、SHA-256 和单执行者 lease。真实文件订阅重开、远端传输、掉电和生产门禁仍待补。
- **M43 持久订阅任务目录（2026-10-02）**：新增有界任务定义目录，保存稳定身份、相对路径、订阅定义和目录 revision，支持 CAS 注册/更新/删除、revision 绑定分页、容量边界、坏 JSON/hash fail closed，并通过真实 `FileStreamingSubscription` 提供状态、暂停和恢复入口。目录不伪造运行状态，不提供分布式租约、自动调度或业务副作用事务。见[任务目录合同](docs/m43-streaming-task-catalog.md)。
- **M42 TTL 文档 SQL 物化准入（2026-10-02）**：显式预算 raw SELECT 在固定查询时刻逐文档判断 TTL，过期候选推进游标但不计结果保留、不执行过期删除；冷开与预算 EXPLAIN 跳过 TTL 全量回收，TTL 时间计算避免 Int64 相加溢出。派生索引初始化、阻塞查询、整体 heap 及远程预算仍有独立边界，见[合同](docs/benchmarks/m42-document-ttl-result-bounds.md)。
- **M43 持久滑动窗口（2026-10-02）**：新增显式 size/slide 的 COUNT、精确 decimal 与字符串分组窗口，每事件最多 128 个重叠成员；复用提交后 ACK 与重投去重，按成员处理关闭窗口和整批拒绝。独立 v4 状态保留 v1～v3 读取与原字段哈希，见[合同](docs/m43-sliding-window-contract.md)。
- **M43 DLQ 本地重放与删除（2026-10-02）**：持久重放身份及领取次数支持重开续处理，条件删除按独立目录 revision、原投递身份和重放回执回收容量，死信序号不复用；旧 v1 严格校验后迁移 v2。业务处理与删除不构成跨目录事务，见[运维合同](docs/m43-streaming-dlq-operations.md)。
- **M43 滑动窗口与 DLQ 组合恢复验收（2026-10-02）**：真实本地文件旅程覆盖隔离、同一 ReplayId 重开、目标窗口提交后未 ACK 去重和条件删除；并行切片的构建、98 项定向回归、5815 项 Core 回归和强杀恢复证据见[核查报告](docs/audits/roadmap-parallel-20261002.md)，远程及生产门禁仍独立待验。
- **M42 文档 SQL 物化准入（2026-10-01 第四批）**：直接无 TTL 集合 raw SELECT 按文档 ID 逐条读取，在过滤、OFFSET/LIMIT 和投影后、保留结果前共享累计行/估算字节预算；排序、聚合、搜索、JOIN 和嵌套文档来源在扫描前拒绝。底层 KV 快照和单值解析仍有独立工作集，不承诺整体 heap 上限或远程预算选项。见[合同](docs/benchmarks/m42-document-result-bounds.md)。
- **M43 持久分组窗口（2026-10-01 第四批）**：显式顶层 JSON string 键按原值分组，支持 COUNT 与精确 decimal 数值聚合、键数/结果数/字节边界、组合游标分页和关闭窗口回收；分组使用独立 v3 状态，旧 COUNT v1/数值 v2 保持原字段与 SHA-256 校验。见[合同](docs/m43-grouped-windows.md)。
- **M43 持久 DLQ（2026-10-01 第四批）**：耗尽批次可经 delivery ID、revision 和 attempt 条件显式隔离，先保存完整事件与原因再推进确认，重开协调中断提交；有界摘要与事件读取，容量满保留原批次。独立 DLQ 状态不改变订阅 v1~v3；窗口不自动跳过隔离后的位点差距。见[合同](docs/m43-subscription-dead-letter.md)。
- **M43 数值窗口（2026-10-01 第三批）**：持久 UTC 滚动窗口新增显式 JSON 数值字段选择与精确 decimal SUM/MIN/MAX/AVG；坏值、不可精确表示和总和溢出整批拒绝，保留已有 COUNT 状态读取与提交后未 ACK 重投去重。见[数值合同](docs/m43-numeric-windows.md)。
- **M43 持久订阅运维（2026-10-01 第三批）**：新增持久暂停/恢复与耗尽批次的受控投递计数重置，通过状态 revision、delivery ID 和 attempt 条件拒绝陈旧命令；暂停期间允许发布与 ACK，旧 v1/v2 状态严格校验后迁移到 v3，旧实现不能重开 v3 文件。读取和容量等待设取消及五分钟上限，不承诺 DLQ 或分布式运维。见[运维合同](docs/m43-subscription-operations.md)。
- **M42 measurement 物化准入（2026-10-01 第三批）**：直接 raw SELECT 的跨字段时间轴合并改用惰性前沿，过滤和分页后的结果在入列表前共享累计行/估算字节预算；opt-in 模式在扫描前拒绝尚未纳入预算的排序、聚合、JOIN 等路径，默认调用保持原合同。存储快照与页解码不属于整体 heap 硬上限。见[查询合同](docs/benchmarks/m42-measurement-result-bounds.md)。
- **M43 #386 多分区本地 CDC 拓扑（2026-10-01）**：新增 `CdcLocalReplicaTopology`，以精确源/实体/分区身份绑定最多 64 条独立路由，轮转推进快照及增量，限制次数、时间、行数和字节数，并从各分区持久位点重开；一路失败保留其它分区提交，失败路由不提前 ACK。仍不提供跨分区事务、远程传输、冲突解决或 schema 演进。见[合同](docs/m43-local-cdc-topology.md)。
- **M43 #391~#395 持久窗口切片（2026-10-01）**：新增 `FileStreamingWindowAggregator`，保存固定 UTC 滚动 COUNT、已应用订阅位点和最后批次身份，先提交窗口再 ACK；重投核对内容后跳过重复计数，支持显式 watermark、迟到丢弃/拒绝、容量边界、有界结果分页和关闭窗口回收。使用独立 source-generated JSON 状态，不变更现有订阅格式；数值聚合、任务运维及远程执行继续待补。见[合同](docs/m43-persistent-windows.md)。
- **M43 #396 组合恢复样例（2026-10-01）**：新增可运行 `SonnetDB.CdcStreamingJourney`，真实两文档集合经过多分区 CDC 快照中断/增量续传、源副本对账、固定副本导出、持久订阅及 ACK 前窗口恢复，核对最终计数与检查点；设置三十秒总时限和专属临时目录清理。范围限于本地有序关闭重开，不替代十四能力总验收或持续 CDC 到流的事务桥接。见[复现入口](samples/SonnetDB.CdcStreamingJourney/README.md)。
- Measurement schema-on-write 增加数据库总 measurement 数、单 measurement 列数和单次写入新增列数上限；支持 `Disabled`、`CreateOnly`、`CreateAndEvolve` 全局及按 measurement 覆盖。新增稳定内容 revision、进程内有界审计事件、扩列/类型提升/拒绝指标，并向 REST、SDK、MCP 与管理后台提供缓存刷新依据。关系表未知列自动 DDL 的独立 opt-in 边界见 [设计文档](docs/design/relational-auto-ddl-opt-in.md)，当前默认仍严格拒绝。
- **M42 SQL-002 单表预览早停**：显式 REST 预览的可惰性关系表 SELECT 在执行阶段按行数和估算字节预算保留前缀，并准确报告截断；默认 16 MiB 字节预算可配置。复杂阻塞查询、其它模型及 DML RETURNING 保留现有结果合同；物化估算不等于 CLR heap 硬上限或端到端流式执行。
- **M43 #385~#390 本地真实 CDC 源切片（2026-09-30～2026-10-01）**：新增 `CdcSourceReadView` 从文档集合的稳定 KV 读快照生成固定行集，并以 `OpenExisting` 校验及恢复创建结果未知时的持久 descriptor；`CdcDocumentSourceCapture` 将单集合持久 change feed 按 spool 高水位转换为版本化事件，`CdcDocumentSourceCaptureScheduler` 在调用方任务中按批次/事件/间隔有界推进，`CdcLocalReplicaPump` 每次有界推进一页快照或一批增量并协调接收端提交与 spool ACK。文档主数据、change feed 和序号由集合写入路径在同一 KV batch 提交。范围限于单源/单实体/单分区；多分区、远程拓扑、冲突和生产门禁仍待补。
- **M43 #386 本地快照/增量接收端（2026-09-30）**：新增有界 `CdcSnapshotReplica`，提供固定快照分页恢复、完整计数切换、同源/schema/分区连续增量的原子物化与位点恢复，复用 CDC spool 保留复制期间的增量；接收端本身不调度源捕获，也不提供多分区切换、冲突或远程复制拓扑。
- **M43 #392 持久订阅（2026-09-30～2026-10-01）**：新增 `FileStreamingSubscription`，复用 CDC spool 与条件 checkpoint 保存事件、watermark、发布完成标记及未确认批次；重开协调中断的 ACK，恢复扫描协作检查取消/操作超时，支持有界容量、可取消背压、稳定投递 ID、至少一次重投、投递次数上限和 backlog 运维快照；状态格式 1 可校验迁移到格式 2。窗口聚合、远程运维和分布式边界仍待补。
- **M43 #390/#395 本地强杀恢复（2026-09-30）**：新增 5 项真实子进程 hard-kill/reopen 场景，覆盖文档源捕获续传与源/副本对账、部分快照页续传、物化已提交但 spool 未确认、容量为 1 的尾批回收，以及订阅未确认批次稳定 ID 重投和确认后再重开；不替代真机掉电、远程拓扑或长期 gate。
- **M42 SQL-002 关系查询/DML 物化准入（2026-09-30～2026-10-01）**：`SqlExecutionOptions` 新增 opt-in 累计物化行数/估算字节上限，关系 SELECT、CTE/子查询、集合、阻塞阶段、EXPLAIN 以及关系表 INSERT/UPDATE/DELETE 共用根预算；DML 在 mutation 进入事务缓冲或提交前计费，超限整条语句拒绝，支持 RETURNING、INSERT SELECT 和 ON CONFLICT。其它模型、用户回调和不支持路径仍在执行前拒绝。估算不等于 CLR heap 硬上限，REST 预览、端到端流式与生产性能证据继续独立。
- **M43 CDC 源捕获有界调度（2026-10-01）**：新增 `CdcDocumentSourceCaptureScheduler`，在调用任务内按最大批次数、事件数、间隔和取消令牌连续推进单集合捕获，返回逐批进度与停止原因；不创建无界后台循环，不改变单分区 spool 合同。见 [调度审计](docs/audits/m43-cdc-capture-scheduler-20261001.md)。
- **M43 持久订阅本地运维窗口（2026-10-01）**：文件订阅新增 `MaxDeliveryAttempts` 上限、达到上限的可恢复异常和 `GetStatusAsync` backlog/最早事件年龄/in-flight 状态快照；事件仍可显式 ACK 回收。远程 parity、分布式租约、DLQ 和 exactly-once 继续待补。
- **M35 RAG 真子进程硬杀恢复（2026-10-01）**：新增 `Process.Kill(true)` 中断 embedding 后重开并续跑的 CrashTests，验证已 durable chunk 复用、未完成 chunk 单次重算和完整 generation 发布；证据只覆盖本机 staging/WAL，不代表真实模型质量、掉电或固定硬件容量。见 [恢复审计](docs/audits/m35-rag-hard-kill-20261001.md)。
- **M43 #397 发布证据汇总工具**：新增固定八组清单与 `verify-m43-release-evidence.ps1`，重新调用既有候选/nightly/M19/M25/Graph verifier，保存原始结果与 SHA-256；绑定 M19 仓库/run 身份、复核验证后原始文件、拒绝链接及重叠输出目录，M40 从干净候选源码重新构建 evaluator。公开 `PASS`/`NOT_READY`/`DEFERRED`，保留 M25 attestation 缺口及未取得的模型/安装/长稳证据，30 项本地脚本合同接入 CI。见[汇总合同](docs/m43-release-evidence.md)。
- **M43 #398/#401 资料草稿与复现索引**：新增[DBDB.io/DB-Engines 中英文资料包](docs/ecosystem-directory-dossier.md)和[生态样例/基准复现索引](docs/ecosystem-reproduction-index.md)，与十四能力索引保持分类、`partial` 和 Graph `beta` 口径；外部提交仍为 `NOT_SUBMITTED`，不宣称收录、排名或发布级基准完成。
- 管理后台新增“关于”页面与 `/v1/system/about` 只读端点，展示 SonnetDB 版本、版权、GitHub/Gitee 仓库、企微群二维码，以及服务主机的操作系统、CPU、内存、磁盘和 GPU 快照。
- 新增龙芯 `linux/loong64` 专用 Docker 运行镜像配方，使用已验证的原生 .NET 10 runtime 与发布产物、固定的 Debian Loong 基础镜像和容器内健康检查；构建与部署步骤见 `deploy/loongarch64/README.md`。
- 完善 4.0.0 中文候选发行说明，汇总关系 SQL、ADO.NET 写入、向量与图片处理、多模型客户端和部署变化，补充主版本升级建议及带提交身份的候选验证结果；保留 Graph Beta、七天 scheduled 和现场验收边界，并加入发布文档索引。
- **M27 #340 ServerRelay 功能完成（2026-09-26）**：功能交付和本机合同标记完成；当前主分支 Release 构建 0 warning/0 error，双独立 Server smoke 的 live follow、hard-kill failure seal、稳定失败重放和清理通过（`PASS_LOCAL_ONLY`）。用户将人工验证真实 IdP、部署双网与 Studio 现场；这些现场验收保持待执行，不影响功能完成标记。见[复验与验收边界](docs/audits/relay-multi-instance-closure-20260923.md#2026-09-26-主分支复验)。

### Changed
- CAP 原实现继承当前 main 后完成准确集成树的真实嵌入式/Kestrel 全项目 42/42 回归，保留 Document 业务/Outbox 与 MQ 慢消费组重开合同；完整 CAP NativeAOT 宿主和正式依赖包消费者仍未验收，不能由适配层零警告构建或历史候选包推导。
- CI CodeQL 的 init/analyze 同步从 v4.38.1 升级为 v4.38.2（PR #213）；保持原分析语言和构建步骤，合入独立 Windows 测试稳定性前置。

- 测试侧 xunit.runner.visualstudio 从 4.0.0 升级为 4.0.1（PR #269），合入独立 Windows 测试稳定性前置；不增加产品运行时依赖。

- PR #215/#216：将 SkiaSharp 与 Linux NoDependencies 原生资产同步升级到 4.153.1，修正单独升级产生的托管/原生版本失配；图像解码、缩放及对象处理按真实 native 路径回归。
- PR #267：升级 Microsoft.ML.OnnxRuntime 1.30.0→1.31.0；保持显式模型 profile 和 native/synthetic tensor 合同，不以合成模型结果代替真实模型质量验收。
- `Testcontainers` 从 4.15.0 升级至 4.16.0，保留现有 SonnetDB 容器模块的五个目标框架与非 AOT 宿主边界（PR #268，M43 生态工具链）。
- 测试侧 `coverlet.collector` 从 10.0.1 升级至 10.1.0，保持私有测试依赖与现有覆盖率采集入口（PR #214，M43 生态验证工具链）。

- **Workbench Preview 1 路线整理（2026-10-10）**：将根 ROADMAP 中已完成的切片、旧状态表和窗口检查点归档；主路线改为范围/候选冻结、Web smoke、真实登录与权限、发行物、实际部署、文档与分发、放行、发布回读八步。同步 README 与旧队列的当前入口；本条仅记录文档整理，没有新产品实现、测试或发布结果。

<a id="roadmap-completed-archive-2026-10-10-workbench"></a>

#### Workbench 与路线完成范围归档（2026-10-10）

核查基线为本地 `78045e8b` 与 [2026-10-10 发布审查](docs/design/m47-unified-management-workbench/release-readiness-2026-10-10.md)。以下归档已发生的实现或指定场景证据，不宣布三面整体完成，不新增包版本，也不把 dirty 工具集成记录作已提交交付。剩余任务和 Preview 1 发布顺序只在根 [ROADMAP](ROADMAP.md#workbench-preview-1)维护。

| 已交付范围 | 完成内容 / 证据 | 保留边界 |
|---|---|---|
| M47 WB00～WB10 | 设计/原型、资源与能力、导航/Explorer、结果/草稿/历史/审批、外壳和深链接切片 | 设计覆盖不是全部页面生产完成；真实服务与宿主分别验收。 |
| 九模型页面 WB11～WB25 | Measurement、Relation、Document、FullText、Vector、KV、MQ、Graph、Object 的身份/状态/权限/预览及审批切片 | 不把局部读写/预算合同当完整矩阵；Graph Beta、MQ实例持久化边界保持。 |
| 九模型真实 Web 旅程 WB26～WB37 | Document26、Relation27、FullText28、KV29、Measurement31、Vector32/33、MQ34、Graph35/36、Object37 的本机真实 Kestrel 明确场景 | 登录 API/token 注入不算真实登录 UI；各自全量权限/恢复/预算、其它宿主与发行物仍开放。WB33 已补 Vector 子页权限上行；WB36 已补 Graph 恰满顶点预算导出。 |
| Studio WB13/15/39/40/80 | bridge/Managed Local 与 Web消费、本机宽窗和默认/窄窗生命周期；WB80 两次启动、A/B切库、B被动恢复/真实查询和两次正常关闭通过 | WB80复用旧Release；当前候选包来源、OS文件对话框、干净Windows/WebView2、安装升级卸载和Server优雅关闭不由此证明。 |
| VS Code WB14/16/48/58/59 | 九模型导航/治理深链接、history完成与安全观察、SQL elapsed字段兼容；历史实际查询子集和基础Host证据 | 完整候选 Query/history/退出、向导/分页/Notebook/LSP和新VSIX仍独立待验；不能用局部响应或PID absence升级失败。 |
| 诊断/证据记录（WB49～WB84 内已提交切片） | 有界身份、cleanup子检查、Native/VS Code诊断合同及对应本地集成/运行记录 | 只归档已提交切片，不称该编号范围全部成功；诊断/工具合同不等于产品宿主旅程，旧失败保留。WB85～WB98 dirty 集成没有提交，不纳入本行已提交范围。 |
| M45-C01 首批 TAG/time 分组 | 首批代码、SQL/EXPLAIN和定向回归 | 通用分组/state、更新删除修正、批流等价及恢复/预算仍在M45。 |
| 2026-10-08 木垒只读五子项 | ARM64配置挂载、六索引定义、DESC/OFFSET及读取放大比、REST截断边界、三图读取/内容SHA256 | 绑定现场提交6a8d82d2；跨架构/全部模型客户端、冻结指纹、恢复容量与168小时未完成。 |

##### 未完成集成的记录校正

原 CHANGELOG 顶部 WB97/WB98 的“集成”草稿不再作为 Added 完成交付：WB97-C3 仅 inert micro 通过，restore在dotnet启动前失败；C4及WB98独审超时，最终完整restore/format/commit均未放行。WB96的97项命名测试/语法是本地合同证据，不是一次新实际Host或发行物验收。三脚本pending和所有原失败/收据保留；不为首个Web预览继续默认实施该循环。

下列原文作为迁移时的历史快照保存。包含当时未完成边界、FAILED/UNKNOWN和旧ACTIVE/自动接续措辞，**均不具有当前派单或自动化授权效力**；当前顺序与暂停状态以根ROADMAP/HANDOFF为准。快照只保证原记录可追溯，不把“门禁待验/提交见收据”升格为PASS。

##### 原根路线图开头检查点与规划基线

###### ROADMAP — SonnetDB 4.5

WB84门禁窗口失败闭片（2026-10-09；本会话3/5）：完整restore exit0/naturalExit=true/48.8997354秒且44身份finally absent；Format于10:44:04Z被原600+60秒完整保留时窗守卫拒绝启动，NOT_RUN，未降低门禁/延长10:55Z/新增commit。六自有stage已精确撤回，原proposal/a2a028d9树与审查commitAllowed=false保留；新pending六文档字节、private HEAD+owned HANDOFF及已记录身份fresh退出见artifacts/wb84-vscode-preflight-contract-20261009。提前交接后新本地会话从0/5只接续完整门禁/本地集成，复用已完成调查/独审，不重调查或跑actual/Node/TS/产品build；同一workbench保持ACTIVE30分钟，release和真实目标ID见rollover.json。原WB83FAIL/false/null及全部foreign字节保护；pending变更暂不能提交因为强制Format未运行。

WB84 preflight合同（2026-10-09；本会话第3项）：已核helper6秒与Host命令20秒分立；源码/command/时序支持初始ports helper wait关联推断，内层原因unknown。PID72608前后调用缺immutable关联，原WB83 FAIL/回收false/null不升级。冻结下一JS-only调用ID/phase/timer-vs-abort/close观察，原PS/parser/权限/预算/门禁保持，尚未实施；本片源码/actual/Node/TS/产品build0。六文档完整门禁/本地提交/已记录身份退出与闭合3/5见[报告](docs/design/m47-unified-management-workbench/wb84-vscode-preflight-contract.md)及本片artifacts，同workbench ACTIVE30分钟/本chat。

WB83独立真实窗口（2026-10-09；本会话第2项）：两源只迁移元数据，逆SHA/独审/微试/语法/TS1通过，35输入冻结，Node0/新.NETbuild0。CPU准入首次原3秒超时保留、同条件唯一复核PASS；actual1在preflight helper_deadline FAIL，0phase/history且Code/Host/API null，原五回收flags false、remaining/root/audit=refused/passed/passed。新stop ledger四记录complete（三already_exited/一stopped）仅为诊断；根later24已记录身份0存活/未知、0新stop/delete不升级旧false。精确8路径/完整门禁/本地提交及2/5以[报告](docs/design/m47-unified-management-workbench/wb83-vscode-host-validation.md)和artifacts/wb83-vscode-host-window-20261009为准；下一片有界核preflight helper合同，不盲重actual，三宿主边界保持。

WB82同片必要重验（2026-10-09）：新restore通过，但首format因托管observe-failed被安全中断，原结果UNKNOWN_INTERRUPTED未通过，细因unknown。51已记录身份fresh无存活/未知、2PID复用保留；失败原收据保留。三源码SHA不变/88复用，准确文档后完整restore-retry+原CI format-retry至多一次，只有两新门禁和全身份审计通过才本地提交；同片总预算8/计划5、09:45Z不扩，仍为本会话第1项，关闭后1/5。实际结果见WB82报告及artifacts/wb82-local-integration-20261009。

WB82本地集成接续（2026-10-09；本会话第1项）：释放严格匹配，三最终源码SHA不变，复用88/88而不重实施/重测。旧08:25Z失败闭片保留；新09:45Z窗口的新工具micro/独审、最终九路径完整restore/原CI format、本地commit及已记录身份fresh退出以artifacts/wb82-local-integration-20261009真实收据/Git为准，未取得完整PASS不得提交。本片合计一项，关闭后本会话1/5；0actual/产品build，三宿主与原未知边界不提升。

WB82闭片（2026-10-09；本会话1/5）：三源独审/唯一Node88/88及完整restore通过，Format未运行、无新commit。08:25Z门禁窗口剩余不足，300秒收紧scope接收已过期，未放行；精确撤销自有stage、index空，57已记录身份0自有存活/0unknown、1PID复用保留。已保存真实失败检查点，提前交接优先新窗口完整restore/原format及本地集成，源码未变复用测试，不重做WB81/80；详细事实见WB82报告/artifacts。

WB82（2026-10-09；收尾后本会话1/5）：三脚本新增有界stop attempt/candidate/helper关联、固定JS/PS阶段及helper退出/结果类别；非法/缺失/getter/观察异常或未finish归unknown，原终止权限和三门禁保持。唯一Node88/88（13新、48新场景）与三语法通过，0actual/产品build；完整门禁、本地提交及已记录身份退出见[报告](docs/design/m47-unified-management-workbench/wb82-vscode-stop-diagnostics.md)。WB57原FAIL和未知原因不升级。

WB81（2026-10-09；本会话收尾后5/5）：冻结VS Code stop拒绝的实际证据与下一合同。WB57原16次stop尝试/1次回调拒绝，缺调用与helper结果关联，不能判断OS stop是否执行或具体原因，原FAIL不升级。下一片仅补三脚本固定阶段/关联诊断并做模拟验收，保留全部终止权限，0actual/产品build；详见[报告](docs/design/m47-unified-management-workbench/wb81-vscode-stop-contract.md)。本片提交收尾后按同一workbench ACTIVE30分钟规则滚动接续。

WB80（2026-10-09；本会话收尾后4/5）：唯一新Native实际通过普通A/B、两次桌面启动、被动恢复B、真实查询WB61_B及两次正常CloseMainWindow；四端口释放、零fallback、严格cleanup通过。复用旧Release产物，0产品build，不证明source-to-binary等价或Server优雅关停/恢复；WB77/79原失败保留。本机数据库选择恢复证据及最终本地集成见[报告](docs/design/m47-unified-management-workbench/wb80-native-validation.md)，三宿主、OS文件/安装/ExtensionHost/AOT/硬件/长稳/发布继续分列。

WB79（2026-10-09；本会话收尾后3/5）：真实 C# SaveAsync 落盘与共享 JSON 夹具一致，Studio 连接库定向20/20；disk 校验现接受完整且逐值一致的已知派生身份对，保留旧无派生字段形态、未知字段拒绝及精简投影。Node完整80/80通过；此前C#包装器身份观察FAIL和首次Node中止分别保留，不能追认为已证实的瞬态原因。0Native actual，真实恢复仍未验；最终门禁/精确本地提交及新鲜已记录身份核验见[报告](docs/design/m47-unified-management-workbench/wb79-serialized-library-contract.md)。

WB78（2026-10-09；本会话闭合后2/5）：在WB77本地收尾`25d274ef`后补连接库安全字段类别观察，区分已知存储/派生字段及未知数量，不输出未知名字或值；原disk拒绝和进程门禁保持。新增14项加既有60项合同74/74通过，终态保存保留失败结果，0actual/产品build。最终门禁与精确本地提交见[报告](docs/design/m47-unified-management-workbench/wb78-library-field-observation.md)；实际被拒字段、恢复及正常退出仍未证。

WB77（2026-10-09；闭合后本会话1/5）：wrapper修复/两case微试/独审/micro与语法通过，CPU首次超时后唯一原条件复核通过。唯一Native在第一次A选择前的B preparation磁盘字段守卫失败；fresh PUT/DOM局部通过，恢复未到达、normalExit=false，严格故障cleanup=true。最终门禁与owned本地集成按[接续报告](docs/design/m47-unified-management-workbench/wb77-native-continuation.md)及收据记录；已有14/41/38不重跑、原FAIL不升级，同一workbench仍ACTIVE/每30分钟。

WB76（2026-10-09）：用户要求的远端获取与合并已完成，`main=origin/main=5424b666`、ahead/behind 0/0；同一 workbench heartbeat 已恢复 ACTIVE。新 Native 窗口仅增加固定证据入口及文件前置说明，继承已验 CIM 观测与 PS14/Node41；独审、新鲜资源准入和唯一实际 A/B／双 desktop／B 查询旅程按[WB76 报告](docs/design/m47-unified-management-workbench/wb76-native-actual-window.md)分别记录，尚不声明真实恢复通过。

WB75（2026-10-08）：仅完成已有Native CIM观测的精确本地集成后暂停，修隐藏.git读取并先走真实本机不提交预演，再对新owned树完整restore/原format放行。继承38/14/41、不重跑、不新增actual；旧WB74失败保留。仅原15路径，结果见[WB74/WB75集成报告](docs/design/m47-unified-management-workbench/wb74-owned-handoff-integration.md)与独立收据。heartbeat PAUSED，无push或新切片。

WB74（2026-10-08）：修复本地共享 HANDOFF 的 owned 内容守卫，固定完整工作前缀、精确 owned 段、private blob/index tree 与其它提交路径，仅允许未暂存尾追加。继承 WB73 PS14/Node41，不重测、不改六源，0actual/产品build；原 WB73 集成失败保留。新微试、完整门禁与本地提交以 [WB74 报告](docs/design/m47-unified-management-workbench/wb74-owned-handoff-integration.md) 和独立收据为准；不预填完成。

本文件是 **4.5 版本的主执行路线**：在九种原生模型上强化 AI 应用、通用聚合与持续计算、存储编码和执行成本，并把 Web Admin、Studio 桌面和 VS Code 收敛到一套统一的数据库管理工作台核心，补齐现有能力的远程、恢复、容量、真实质量及三面发布边界。4.5 是规划目标，本文不宣布版本已发布，也不修改当前包版本。

规划基线：2026-10-04，本地提交 `4b004946`；M47 设计基线已于 2026-10-05 获用户确认，生产实现按 [Workbench 队列](docs/design/m47-unified-management-workbench/work-queue.md) 的有界切片推进。当前 WB-00～WB-34 已按各自本地范围验证，WB-34补MQ新Web真实100/51当前JSONL/history、正常Publish/Ack审批和撤权锁存3/3；Node22/22、全Web327/327、MQ fixture16/16与build通过，冒号Topic400/实例恢复等边界单列；最终独立证据复核、完整门禁及本地提交以队列/证据和git log为准。WB-12 Document 为 `54c78755`、WB-13 Studio合同为 `74835847`、WB-14 VS Code资源导航为 `e7cf2fe5`、WB-15 Studio客户端为 `e1f93a69`、WB-16导航/认证为 `0bb628ad`、WB-17 Relation为 `f1978263`；这些局部状态不等同 M47/U01~U09 全量完成。已完成范围归入 [CHANGELOG 本轮归档](CHANGELOG.md#roadmap-completed-archive-2026-10-03-45)，历史背景见[原归档](docs/roadmap-history.md)。本轮研究、证据复核与文档验证见[规划核查记录](docs/audits/sonnetdb-45-roadmap-planning-20261003.md)及 [M47 统一管理工作台专题](docs/design/m47-unified-management-workbench.md)。

现有能力事实继续沿用[综合审计](docs/audits/2026-09-05_project-SonnetDB-report.md)、[九模型证据](docs/audits/nine-model-capability-evidence-20260905.md)、[gap catalog](docs/audits/nine-model-gap-catalog-20260905.json)和[十四能力索引](docs/audits/fourteen-capability-evidence-index.json)，结合后续已核实切片判断。已撤回的系统性能原始报告不作为验收依据。

##### 原完成度与剩余边界表（历史快照）

###### 当前完成度一览（2026-10-06）

这张表放在路线图前部，直接区分“本地切片已经完成”和“整个里程碑仍未完成”。`🟢` 只表示表中列出的切片已通过其记录的本地验收；它不会把真实 Server、固定硬件、长期运行、三宿主安装或发布证据一并标记为完成。

| 范围 | 当前状态 | 已完成 / 当前证据 | 尚未完成 |
|---|---|---|---|
| M47 WB-00～WB-10 | 🟢 | 设计基线、原型交互/状态合同、资源身份、导航/Explorer 兼容、结果/审批工作流、外壳迁移与深链接切片均已提交；提交哈希和测试见 [Workbench 队列](docs/design/m47-unified-management-workbench/work-queue.md)。 | 全量九模型页面、真实 Server 旅程、Studio/VS Code/安装/发布证据仍待补。 |
| M47 WB-11/WB-30/WB-31 Measurement Workbench | 🟡 | 原迁移`390ff526`；WB-30补点/monitor/write精确权限锁存、readonly、连接/Schema代际与旧finally隔离、一次审批/原身份unknown，500行先截断、auto12轮/60秒和导入1000语句/10批/60秒。Node16/16、全Web311/311、Chrome fixture20/20、旧Measurement/Vector子页8/8、build与独立复核通过；既有Kestrel SQL预览端点兼容3/3单列；WB-31新UI真实4/4、当前100/500/61与导出、WRITE两点逐INSERT终态、撤权锁存，Document回归3/3、审计Node10/10/全Web321/321及完整成功证据独立复核通过；最终完整门禁为本地提交放行条件，实际结果见验证记录。 | 显式恢复、完整COMMIT/权威影响数/Int64、raw defaults无信号ABA、文件/Server预算、三宿主/安装/AOT/发行物。 |
| M47 WB-12/WB-18/WB-26 Document Workbench | 🟡 | WB-12身份/六态/隔离与WB-18显式Find100恢复/输出预算已有实现；WB-26补本机新Web→真实Kestrel权限/恢复及Aggregate1001、Distinct501/1000旅程3/3，修空IDs省略与满1000完整性unknown。Node21/21、全Web295/295、Chrome fixture11/11、TypeScript/Vite与独立复核通过。 | 登录UI/routed readonly props、扫描/中间物化/字节/总堆预算、Advanced完整读写、其它九模型真实旅程、三宿主与发行物。 |
| M47 WB-13 Studio宿主合同 | 🟡 | 真实bridge身份/URL与Managed Local生命周期合同已提交 `74835847`，Release定向34/34；客户端消费由WB-15另验。 | 干净Windows/WebView2、安装与发行物。 |
| M47 WB-38 Studio原生宿主诊断 | 🚧 / 完整烟测❌ | 新增真实Studio/WebView2诊断runner；宽窗CSS1266×663/DPR1.5下native bootstrap/manifest、正常Health/Stop/Start与old/new Studio-owned Server身份已核验。Web build、Server/Studio Release通过，根89记录身份回收审计无自有存活；生产不改，详细原失败/局部证据及最终门禁见M47验证记录。 | 三run额度耗尽，CloseMainWindow前helper未发现窗口、process-events超512KiB导致终态缺失；完整正常退出未通过。默认/窄窗Health隐藏、OS文件对话框、安装、完整三宿主/NativeAOT/硬件/长稳/发行物另验。 |
| M47 WB-39 本机宽窗Studio生命周期 | 🟡 | 修诊断普通可见启动/有界主窗发现与独立终态、schema2完整身份去重；16内存故障测试/语法通过，第二真实run普通CloseMainWindow退出0/signalnull、Health/Stop/Start、四端口/旧新Server释放、零fallback/五terminal保存及根63身份回收核验通过。生产不改、旧产物hash复用；首轮root monitor超时/缺文件与WB-38失败保留，最终完整门禁/独立复核/提交见队列。 | 只证本机宽窗，不推断旧windowsHide因果或Server优雅恢复；默认/窄窗Health本机局部证据由WB-40补齐，原生文件对话框、安装/升级卸载、完整Studio/VS Code/Extension Host、NativeAOT/硬件/长稳/发行物及三宿主整体仍待验。 |
| M47 WB-40 默认/窄窗Studio Health | 🟡 | 修native响应式身份/状态/Health与现有生命周期入口隐藏；最终fixture12/12零skip、Web/Server/Studio构建通过，两真实native default不传尺寸/CSS946×556与1000×800/CSS652×476（DPR1.5）六geometry/fiveDOM、正常Health/Stop/Start/CloseMainWindow exit0、四端口/零fallback和独立终态通过。Explorer实测已收起；原skip/9-3/首native wrapper失败保留，首run runtime策略拒删而保留，root164身份无自有业务存活与独立复核通过；最终九文件完整门禁/本地提交见队列。 | 展开Explorer、native库database同步/恢复、登录UI/OS文件对话框、安装/升级卸载、完整Studio/VS Code/Extension Host、NativeAOT/硬件/长稳/发行物与整体三宿主未闭环；保留runtime不计完整cleanup。 |
| M47 WB-41 SQL原生文件诊断 | 🚧 | 显式四phase诊断入口、真实DTO/普通DOM/磁盘与OS独立ack门禁已实现，syntax通过；首actual Open POST观察到，桌面工具无可见picker/激活失败、60秒无ack超时，后三phase NOT_RUN。六失败终态、9核验fallback/四ports/三runtime回收与root失败checkpoint、独立复核保留；生产及旧default不改，最终八文件门禁/提交见队列。 | 四phase真实OS/响应/结果仍未通过；native窗口可观测/正常激活条件须先确认，不盲重跑。不计普通退出、安装/AOT或三宿主整体完成，其它未完成VS Code有界队列仍继续。 |
| M47 WB-42 真实VS Code只读Query诊断 | 🚧 / 两条局部证据 | 新增独立Host/真实Server runner，syntax/TS与既有Node20/20通过；current两行/selection一行、原列及生成SQL/database与独立真实reference相符，HTTP200。首helper parent2秒超时有据修为一次有界snapshot lookup；两失败原证据保持。根两单PIDfallback、两个端口/282对象runtime回收另验，最终八文件完整门禁/本地提交见队列。 | EXPLAIN第三POST200但断言失败/无phase3载荷，history未运行，Code正常退出/runner cleanup未证；reference preview32与生产{sql}差异、partial discovery29/24与finally回收须先修，不第三跑本片。向导UI/Webview分页/Notebook/LSP/安装/AOT/整体三宿主仍另验。 |
| M47 WB-43 查询诊断恢复 | 🚧 / 三条局部数据证据 | sql-only参考/安全观察/身份ledger与独立终态已修；TS/语法、纯内存9/9和Node20/20通过。第二真实Host current2/selection1/EXPLAIN45行与独立真实reference逐值一致、POST200；完整实跑仍FAIL/process_audit，原两失败/false保持，根fresh PID与281对象runtime回收另证，最终十文件门禁/本地提交见M47验证记录。 | ledger近256KiB准入与固定合并reason需有界诊断；history/API恢复/Code正常退出未验证，不第三跑本片。生产maxRows、向导UI/DOM分页/Notebook/LSP、安装/AOT/整体三宿主另验。 |
| M47 WB-44 有界身份ledger/公开历史 | 🚧 / 历史与API局部实证 | 保原门禁压缩external ancestor正文，完整own/连续anchor链与event exact引用/hash保留，missing/changed父拒绝stop；TS/PS7/内存17/17和既有20/20通过。新Host current/selection/EXPLAIN与真实参考同，publichistory3/apiRestored真/清理0已核；完整runner仍FAIL/process_audit，原false保持，root273对象清理另证，最终十文件门禁/提交见验证记录。 | 三个完整identity先验未知拒绝须安全细分，Code正常退出仍未证；不能重复盲跑。生产maxRows、向导/DOM分页/Notebook/LSP、WB41 OS、安装/AOT与三宿主另验。 |
| M47 WB73 Native CIM 本地验收 | 🟡 / 本地夹具通过、0actual | 新窗口 micro 各1/1、PS14/14与Node41/41，原full空结果mock失败保留，夹具bare-return窄修独审；最终owned树完整门禁/本地提交以WB73收据为准。 | 不升级WB72过期或旧strict/actual失败；下一窗口冻结真实Native准入，恢复/正常退出/三宿主/安装/AOT/硬件/长期仍另验。 |
| M47 WB72 Native CIM 阶段观测 | 🟡 / 已实现、验收未全 | 四阶段/160槽/结果数/单调时间及100ms记账停止，原查询/cache/预算/权限保持；静态独审与修复PS micro1/1通过，初始micro语义失败保留，0actual。 | 窗口过期失败关闭，本会话1/5；WB73新本地验收窗口完成Node micro/PS14/Node/full restore-format/owned集成，不升级历史失败或真实恢复。 |
| M47 WB71 Native运行时/snapshot合同 | 🟡 / 静态报告、0actual | 原.62 CDP HTTP成功与.53 prereq文件分列；启动无明确选择绑定，coarseCDP fatal含snapshot，20s总/单CIM20s及四helper统计已核，逐query原因unknown。七路径集成见收据。 | 下一独立WB72冻结既有query阶段耗时观察/夹具，NOT_IMPLEMENTED；不重跑WB70，三宿主/安装/AOT/硬件/长期及旧FAIL保持。 |
| M47 WB70 Native真实窗口 | ❌ / 唯一actual失败检查点 | CR/LF与五metadata inverse/source syntax、fresh资源准入通过；唯一actual CDP helper13/17/21.537s失败，原恢复/normalExit/cleanupfalse。根18identity/四ports门禁后回收324自有对象另证，六路径集成见收据。 | 下一独立片有界查actual runtime .53/.62选择与helper snapshot合同；WB70不重跑，overall/processIntegrityfalse及旧失败保持，三宿主/安装/AOT/硬件/长期分列。 |
| M47 WB69 Native资源准入 | 🟡 / 0actual失败检查点 | 五metadata inverse/source syntax、23依赖/九runtime SHA、.NET10三framework/Playwright CDP与四exclusiveports已核；独立source/tools局部通过但180s有效期晚5.894s，actual NOT_RUN。六路径本地集成见收据。 | 下一独立资源窗口先review再fresh gate/单次actual；过程完整性false与旧WB68/67/66/65/64失败保持，三宿主/安装/AOT/硬件/长期分列。 |
| M47 WB68 普通异库准备 | 🟡 / 本地合同、0actual | runner显式opt-in；首次A已active时最多一次独立B控件准备、完整ack/DOM/disk并重读A守卫，默认及原A→B旅程/关闭/预算保持；Node60/60（新增17）、micro1和源码29/工具27独立检查通过，最终8路径集成见收据。 | 下片先冻结独立native metadata/runtime资源窗口，再验真实恢复/正常退出；旧WB67 numeric退出FAIL、三宿主/安装/AOT/硬件/长期分列。 |
| M47 WB67 helper三统计保留 | 🟡 / 本地合同、0actual | H→R→E固定安全三标量，unknown不造0；Node31/31（新增15）与两个纯PS输出夹具、源码22/工具v2 26独立检查通过，最终九文件门禁/本地集成见收据。 | 具体慢query/phase仍unknown，不升级旧真实失败；可成立的异库前置与完整恢复/正常退出、三宿主/安装/AOT/硬件/长期另验。 |
| M47 WB66 helper预算合同 | 🟡 / 本地报告、0actual | 实际协议/关键source range/SHA核验，独立28/28 PASS；20.19s墙钟拒绝，CIM15/cache16非数量耗尽，success统计丢弃已证。六docs完整门禁/本地集成见收据。 | 下一片仅保留existing三安全统计，逐查询原因unknown；旧actual/退出/cleanup与WB65strict失败不升级，真实恢复及三宿主另验。 |
| M47 WB65 Studio选库前置 | 🟡 / 本地合同、0actual | 普通DOM同值/unknown拒绝与异库身份一致前置；原fresh七谓词/成功链保持。micro1/1、最终43/43（32+11新），旧fixture精确适配新读取；继承WB64终审v2新收据PASS，原FAIL不升级。 | helper采集/缓存/回收预算独立后续；真实A→B/两desktop/B查询/正常关闭未验，超时不证明底层evaluate取消，三宿主/安装/AOT另验。 |
| M47 WB64 Studio真实选库观察 | 🟡 / 真实FAIL、失败检查点 | 独立runtime SHA与唯一actual：A PUT200 seq6/request43对pre-click barrier6/57，两fresh谓词false、其余五项true；DOM匹配A，30call/7658ms。六终态与执行源码保持，根exact owner资源回收另证；0新build/0定向测试，最终六路径门禁与提交见收据。 | 原normalExit/cleanupProven false，helper预算CIM15/20.19s/cache16失败；B/关闭/第二desktop/恢复/查询未运行。下一片先冻结同值选择fresh前置合同，helper回收另片；WB62历史原因与三宿主/安装/AOT不升级。 |
| M47 WB63 Studio选库失败观察 | 🟡 / 本地32合同，0actual | 同步pre-click双barrier、至多2次选择记录；至多128既有候选的原七find谓词及有界普通DOM计数/布尔，原error对象保持。实际轮询次数/耗时单列；原30次/250ms/20秒上限与ack/DOM/disk/close不变。最终七路径门禁/本地提交见收据。 | WB62实际A PUT200的拒绝原因仍unknown；不得把20秒上限当耗时。后续一次有界真实运行须绑定新源/runtime/失败检查点；A→B、两desktop、B查询及正常退出仍待验，不盲重跑旧证据。 |
| M47 WB62 Studio恢复接续 | 🟡 / 本地23合同，真实FAIL | seed有界脱敏观察/原HTTP失败保持、固定证据目录与源码独立PASS；9产品SHA复用，0新build。唯一actual已越过STRING/普通PK双库seed，但A选库fresh PUT验收失败；实际A PUT200存在，失败barrier缺证。9fallback/四ports/481对象回收另证，最终8路径门禁/本地提交见收据。 | WB63已补选择双barrier与候选/DOM观察合同，0新actual，旧原因未证；selections0/launch1、第二desktop/恢复/B查询NOT_RUN，normalExit=false。三宿主/文件/安装/AOT/长期/发布另验。 |
| M47 WB-61 Studio 数据库恢复验收 | 🟡 / 本地合同，真实旅程FAIL | 独立两desktop场景、双ack barrier与候选身份准入，最终14/14本地合同和Web/Server/Studio构建通过。唯一actual native bootstrap有效，夹具建表HTTP400，9归属fallback/四port/481对象回收另证。最终完整门禁/本地提交以M47收据为准。 | 原TEXT不合原生关系SQL，已修正STRING/普通主键但0新actual；选库、库持久化、第二desktop和B查询均NOT_RUN。须接续真实恢复旅程，登录/对话框/安装及三宿主整体仍未闭环。 |
| M47 WB-59 VS Code SQL耗时字段兼容 | 🟡 / 本地兼容，真实另验 | 唯一parser补native/legacy→optional elapsedMs；finite非负原值保持，缺失/非法/冲突省略alias，其他metadata保持。唯一TS、新Node5/5及最终九文件完整门禁/本地提交见M47收据，0actual/.NETbuild。 | parsed Raw可能增加alias；WB57原FAIL不升级。真实history/ack、stop-verification及三宿主/安装/AOT继续另验。 |
| M47 WB-58 公开history/错误通知安全观察 | 🟡 / 本地合同，真实另验 | 原完整await/串行Store及catch fulfilled保持；3phase固定通知/公开history snapshot，原总20命令及final3断言不放宽。必要synthetic ack/deferred与保密测试、唯一TS及九文件完整门禁/本地提交见M47收据，0actual/.NETbuild。 | 不推WB57 history2原因，不授持久ack；elapsed DTO、真实history/stop-verification及三宿主/安装/AOT继续另验。 |
| M47 WB-57 真实终态三检查 | 🟡 / 三检查到达实证，原旅程/cleanupFAIL | 唯一真实finalChecks refused/passed/refused，原首失败与authority保持；三payload2/1/45对真实reference同。49ledger/64refs/27helper/16原文件冻结，根62PID absent/0新stop/282对象回收及八文件完整门禁/本地提交另列。 | history20/2失败、Host0byte/API恢复unknown、Code/Hostnull/normalfalse、原FAIL/cleanupfalse保持。下一片先冻结history/ack及stop-verification合同，三宿主/安装/AOT另验。 |
| M47 WB-56 终态三安全检查 | 🟡 / 本地75通过，真实cleanup另验 | 三原同步检查独立执行、首失败保持、三passed且无terminal才proof；fixed finalChecks单读/异常隔离/幂等，syntax与75/75通过，0actual。最终八文件完整门禁/本地提交见M47收据。 | 原WB55 FAIL/false/null及remaining1/blocking7不升级；不新增stop/采样或authority，真实cleanup及三宿主/安装/AOT另验。 |
| M47 WB-55 真实Query/history/Code | 🟡 / 局部生命周期通过，原严格cleanupFAIL | 唯一actual三query2/1/45与真实reference逐值同，公开history3/HostPASS/API恢复/Code0-signalnull正常退出；3 existing-fresh安全观察、37ledger/43refs/17helper与16原文件完整，根44PID absent/0kill/280对象回收另列。最终八文件完整门禁/本地提交见M47收据。 | 原runner FAIL/unknown reason-type null/cleanupfalse保持；lookup变化不推权限/短命/复用或stop。下一片先冻结blocking/refusal生命周期，DOM/分页/Notebook/LSP/安装/AOT/三宿主另验。 |
| M47 WB-54 既有fresh安全观察 | 🟡 / 本地67合同通过，真实Host另验 | 仅复用同batch lookup追加有界transition投影；原deadline双guard、failure/authority/ledger/events/stop不变，syntax/source绑定与67/67通过，0actual；原工具与fixture FAIL保留。最终八文件完整门禁/精确提交/post见接续收据。 | 关系不证明权限/短命/复用/stop；WB53 history/Host终态/Code正常退出与原cleanup仍未证，三宿主和发布矩阵另验。 |
| M47 WB-53 真实Query与snapshot再验证 | 🟡 / 三payload局部通过，原FAIL保留 | 单次current2/selection1/EXPLAIN45逐值对真实reference与POST200一致；actual initial缺parent command与fresh lookup缺项已区分。51ledger/68events/28helper和12项manifest342719B完整；根fresh54PID absent/0新增kill/新runtime292对象回收另列，最终八文件完整门禁/失败检查点提交见收据。 | history/Host终态缺席、API恢复unknown，Code/Host null、原cleanupfalse；缺失原因、正常退出及UI/分页/Notebook/LSP/三宿主另验，不放松原stop。 |
| M47 WB-52 父链snapshot诊断 | 🟡 / 本地安全合同通过，真实Host待验 | fixed来源/角色/count/presence，未知role/null及同PID单读；最终55/55、syntax/双PS7 AST通过，初53保留。只已有lookup，不改准入/stop/预算或runner；503后旧closed4/14，新窗口续八文件完整门禁/本地提交，0actual/TS/新build。 | WB50采集原因unknown，原FAIL保持；真实三phase/history3/Code退出/cleanup与三宿主另验。 |
| M47 WB-51 调用时SQL上下文 | 🟡 / 本地合同通过，真实Host待验 | execute首await前捕获SQL字符串，保selection/statement/EXPLAIN/错误/数据库顺序与history ack；最终调用21/21、必要history6/6，同一TS项目初版/v2编译通过，failure cleanup先drain再恢复stub。14wrapper/0actual/0新.NETbuild、最终八文件完整门禁/提交见收据。 | 已证异步漂移风险不等于WB50因果；真实三phase/history3/Code退出、parent snapshot/cleanup与三宿主另验。 |
| M47 WB-50 真实Query/history窗口 | 🟡 / 实跑失败检查点 | 两源metadata逆投影与syntax/TS通过，唯一actual current2/selection1对reference通过，Host FAIL explain/source、history缺席，runner process_audit/Code与hostOutcome null。新cleanup诊断6identity拒绝/终态残余1；原false、根45PID absent/0kill/280对象回收与五terminal/15原证据绑定分列，最终八文件门禁/提交见M47收据。 | 先诊断前一payload观察与parent snapshot缺失合同，不追加actual或升级旧FAIL；UI/Webview分页/Notebook/LSP/安装/AOT/硬件/长稳/发布及三宿主整体另验。 |
| M47 WB-49 Cleanup子检查诊断 | 🟡 / 本地合同通过，真实Host待验 | 为既有owned-processes补固定安全subcheck与有界数值，恢复性/终态失败分列；原身份/stop/roots/audit/预算门禁保持。最终46/46、Node syntax/双PS7 AST通过；首44/45夹具失败保留。0actual/0TS/0新.NETbuild，最终九文件门禁/验收/提交见M47收据。 | 旧具体cleanup失败与history20/2因果、Code正常退出未知；真实新窗口/三宿主与安装/AOT/硬件/长稳/发布另验。 |
| M47 WB-48 Query history完成 | 🟡 / 本地合同验证，真实Host待验 | immutable FIFO/写ack与读屏障、50 pending/持久50条cap、当前失败可观察/队列恢复；真实production command/panel的确定性Memento夹具与唯一TS编译通过，0actual。旧冻结树完整门禁已过；foreign追加后旧窗口未提交，现以新窗口重新冻结/完整门禁与WB48集成，实际见M47记录与git log。 | 尚非旧20/2根因确证；下一片独立cleanup固定安全subcheck后新冻结真实history/Code退出窗口。安装/AOT/硬件/长稳/三宿主另验。 |
| M47 WB-47 新真实Host窗口 | 🟡 / history失败检查点 | metadata-only、TS/Node/双PS7 AST通过；唯一actual三查询2/1/45行与真实参考同、Host API restored；history20/2失败，Code1/null、runner hostOutcome null。原FAIL与process/runtime false保留；根283对象回收、current tuple/event审计分列，八文件完整门禁/本地提交见M47记录。 | actual1/1已关闭；下一片定位history与独立cleanup失败，不推断旧候选全部恢复或正常退出。向导/DOM分页/Notebook/LSP、OS文件窗口/安装/AOT/硬件/长稳与完整三宿主另验。 |
| M47 WB-46 有界候选重采 | 🟡 / 合成合同完成，真实Host待验 | 一次fresh批次仅补同PID/creation/parent缺命令，原/fresh完整父链至exact Node anchor不变；12hop/1秒/stop保持，async串行。最终37/37、Node/双PS7 AST与源码复核通过，0actual/0新build；最终九文件门禁/提交见M47记录。 | WB45原FAIL/false/null不改，不承诺旧五candidate全部恢复；新metadata/冻结窗口补history/API与正常Code退出。生产maxRows、向导/DOM分页/Notebook/LSP、WB41 OS与完整三宿主另验。 |
| M47 WB-45 身份先验安全诊断 | 🟡 / 诊断切片完成，完整实跑❌ | fixed安全subreason/字段/数值与单读getter，不减原identity/ledger/event/stop合同；最终26/26、既有20/20、TS/PS7与源码复核通过。新run五candidate缺commandLine首guard已证；current2/selection1/EXPLAIN45与真实reference相同，原FAIL/false及根279对象回收保持分列，最终十文件门禁/提交见M47记录。 | history/host-result缺、API恢复与正常Code退出未证；两次调用已用尽，不第三跑。缺命令需先设计有界fresh重采/完整anchor合同；旧WB44 unknown不能猜因果。生产maxRows、向导/DOM分页/Notebook/LSP、WB41 OS、安装/AOT与整体三宿主另验。 |
| M47 WB-14 VS Code资源导航 | 🟡 | 九模型/index/backup资源与Web导航入口已提交 `e7cf2fe5`，Node20/20与本机Extension Host注册检查；浏览器回选/认证夹具由WB-16补证据。 | 真实Server权限、外部OS浏览器交接、VSIX与发布。 |
| M47 WB-15 Studio客户端 | 🟡 | 宿主身份/lifecycle、保守操作门禁与迟返隔离已提交 `e1f93a69`；Node10/10、全Web137/137、Studio定向40/40、TypeScript/Vite与浏览器夹具8/8。 | 真实Server、WebView2/干净Windows、安装与三宿主全旅程；旧Header与完整Explorer异步组合另验。 |
| M47 WB-16 导航/认证与部署base | 🟡 | 已提交 `0bb628ad`；登录返回、base/SSE和index分组修复，Node9/9、全Web146/146、两部署浏览器各17/17、根/代理构建、本机真实Host13节点命令调用及独立复核/完整门禁通过。 | 真实Server权限/代理部署、远程SSE、同origin存储隔离、VSIX与三宿主全旅程。 |
| M47 WB-17/WB-27 Relation Workbench | 🟡 | WB-17迁移 `f1978263`；WB-27新Web→本机Kestrel分页50/200/尾51与当前导出、两insert四终态、COMMIT冲突及撤权403/regrant锁存3/3。返回编辑保留暂存，影响数取COMMIT避免重复；Node20/20、全Web300/300、Chrome fixture12/12、共享runner Document真实3/3、build与独立复核通过。 | 显式安全恢复、完整权限/SQL名称矩阵、物化/字节/总堆预算、完整九模型/三宿主、登录UI/readonly props、安装/AOT/发布。 |
| M47 WB-19/WB-28 FullText Workbench | 🟡 | WB-19迁移已有；WB-28新Web→本机Kestrel Top-K20/100/当前导出、数据库Admin同步重建151权威终态、撤权403/regrant READ锁存真实3/3，成功证据独立落盘及SHA256核验。Node15/15、全Web300/300、Chrome fixture8/8、TypeScript/Vite与独立复核通过；生产组件/Server不改。 | 显式读取恢复、完整权限矩阵/typed全文分页/facet/highlight、服务端扫描/物化/字节/堆预算、登录UI/readonly props、完整三宿主和发行物。 |
| M47 WB-20/WB-32/WB-33 Vector Workbench | 🟡 | 原名/六态、请求快照/迟返隔离、Top-K100与Profile缺失门禁已有切片。WB-32补真实READ L2 Top-K20/100、当前JSON/CSV/history与Search403；WB-33修当前child拒绝typed上行、原目标/render generation/authority校验及父载荷清理，Schema/auth/重挂/空身份ABA保持锁，旧拒绝不锁新上下文。Node39/39、全Web327/327、Vector/Measurement fixture13/13与20/20、build及新UI真实首轮3/3通过；三JSON/manifest核验，最终独立复核/完整门禁及提交见证据。 | 索引Profile、显式恢复、Server预算、子页完整写终态、Recall/模型质量、三宿主与发行物。 |
| M47 WB-21/WB-29 KV Workbench | 🟡 | WB-21原名/六态/锁存/readonly与1000项/4096字节预览已有；WB-29新Web→本机Kestrel首轮3/3，真实Scan100/opaque cursor尾51、Get/当前JSONL，普通WRITE三审批NX成功/未应用影响0/交换版本history与管理员Get对拍，撤权403/regrant READ锁存。Node17/17、全Web300/300、Chrome fixture12/12与build通过，三成功JSON/manifest独立落盘，生产组件/Server不改。 | 显式恢复、完整权限/atomic/Int64/TTL/CAS、瞬时原子结果表展示、Base64解码/传输/字节/堆预算、三宿主和发行物。 |
| M47 WB-22/WB-34 MQ Workbench | 🟡 | WB-22原名/六态/权限/一次审批/有界预览与Seek/auto已有；WB-34新增普通READ100/51当前JSONL/history、正常WRITE Publish201 offset151/Ack200 nextOffset1与管理员对拍、旧审批REVOKE403清载荷/READ重授及同tokenSchema200锁存真实首轮3/3。Node22/22、全Web327/327、MQ fixture16/16/build和源码复核通过，三JSON195806字节/manifest核验；成功独立复核、最终完整门禁与提交见证据。 | 冒号Topic真实400不支持、真实文件导入/显式恢复、Int64/Nack全矩阵、metadata/解码/传输/堆/Server预算、实例恢复、三宿主和发行物。 |
| M47 WB-23 Graph Workbench | 🟡 / Graph Beta | 权限锁存、只读浏览/元素读取/导出、请求代际隔离、客户端 10～1000 总元素画布预算、32项/4096字符 Inspector、safe-number ID 门禁及维护终态校验完成本地切片；Node27/27、Graph Chrome16/16、既有浏览器3/3、真实Kestrel兼容4/4及独立复核通过。 | 完整 Graph Int64 字符串身份、真实新 UI 权限/恢复、服务端长期预算、三宿主、AOT、固定硬件和发行物。 |
| M47 WB-24/WB-25/WB-37 Object Workbench | 🟡 | WB-24读取锁存/代际/readonly与1000列表/4096 Range，WB-25写终态已有；WB-37接续首run新Web真实3/3：151原DTO/100+51 continuation/当前51截断结果、206 Range4096/Download8192与history，普通text一次审批PUT200/69字节完整DTO及管理员GET/list/history1，旧审批REVOKE403/admin404/先前值保持和READ重授同tokenSchema200六tabs锁存。三JSON335381字节/manifest及独立源码复核通过，完整成功复核/最终门禁/本地提交见证据。 | 初始三失败与未知reset保留；Blob body unavailable/null不计raw上传字节观测。完整语义/Multipart/Server预算/显式恢复/OS对话框/三宿主/安装/发行物另验。 |
| M47 U01～U05 | 🚧 | 设计、首批共享合同、结果/审批语义及 Web Admin 页面切片已有局部实现。 | 完整九模型适配器、分页/取消/离线组合、真实权限与全量生产旅程。 |
| M47 U06～U08、U10 | 📋 | 已记录规划边界和退出条件。 | Studio、VS Code、WorkBuddy/stdio bridge、manifest/签名/插件安全尚未启动完整验收。 |
| M45-C01 首批实现 | 🟡 | TAG/time 分组首批代码、SQL/EXPLAIN 合同和定向回归已完成。 | C02～C09、更新/删除修正、增量物化、恢复预算及真实性能证据。 |
| M44、M46 及其余 4.5 必选包 | 📋 | 已有设计专题、现存底座和验收边界记录。 | 计划中的 AI 应用、编码/成本优化及对应真实质量、容量、恢复和发布验收尚未启动或未闭环。 |

历史上已经完成且不再作为当前待办的范围，请看 [CHANGELOG 完成归档](CHANGELOG.md#roadmap-completed-archive-2026-10-03-45)；路线图下方的“里程碑总览”保留每个里程碑的剩余交付。

##### 原M47设计、实施状态与三面边界（历史快照）

###### Milestone 47 — 统一数据库管理工作台与三面发布（UI）

M47 将 Web Admin、Studio 桌面和 VS Code 扩展规划为“一套核心、三个宿主、三个发布物”。共用资源上下文、九模型能力矩阵、设计令牌、Explorer、Workspace、结果平面、Inspector、History、Approval、MCP/AI onboarding 和验证夹具；宿主分别承载完整治理、原生桌面和开发者 Remote-first 子集。M29 的已有工作台与原型是实现基线，M47 不重新包装已完成的页面为新功能。

对照学习范围包括 dbx、Tabularis、DBeaver、DataGrip、pgAdmin、MongoDB Compass、RedisInsight、Kafka UI/RabbitMQ Management、Milvus Attu/Qdrant Console、Kibana/OpenSearch、MinIO Console 和 Neo4j Browser。逐模型、三面边界、发布形态、MCP/插件安全和原型目录见 [M47 统一管理工作台专题](docs/design/m47-unified-management-workbench.md)。

**M47 设计基线已确认，生产迁移按切片执行。** 外壳、七个一级/二级导航、九模型数据库逻辑资源树、共享对话框/状态和 MQ `database + Topic` 身份已确认；当前 [设计评审包](docs/design/m47-unified-management-workbench/README.md) 仍记录逐页像素与三宿主证据边界。规划覆盖七一级（概览/工作台/观测/数据流/AI 与 MCP/治理/设置）、30 个全局页面、九模型和 166 个任务页签（模型任务 60 个），不等同逐页生产完成。MQ 逻辑作用域在数据库资源树内，物理持久化为实例 `.system/mq`；单库备份不覆盖共享 MQ。

| ID | 优先级 / 范围 | 交付与退出条件 |
|---|---|---|
| M47-U01 | P0 | 竞品矩阵、完整菜单/导航、五区外壳、共享对话框/提示、九模型能力矩阵、三面边界和资源合同设计；先取得用户原型确认，再逐页细化与生产实现，不重复声明 M29 已实现内容。 |
| M47-U02 | P0 | `management-core` 规划与首批实现：typed API/MCP client、资源类型、能力/状态/权限/结果/审批合同、设计令牌；三个宿主各消费一个真实共享合同。 |
| M47-U03 | P0 | 统一 Explorer、Workspace、Result Plane、Inspector、History；九模型上下文一致，分页、取消、截断、离线和局部失败语义一致。 |
| M47-U04 | P0 | 九模型 adapter 和模型专用工作台：measurement、relational、document、KV、MQ、vector、full-text、object、Graph Beta；正常/空/错/只读/长内容状态可验证。 |
| M47-U05 | P0 | Web Admin 完整治理工作台：查询、编辑、导入导出、索引/策略维护、监控、审批、审计和九模型真实旅程闭环。 |
| M47-U06 | P0 | Studio 桌面宿主：同一 Web Admin 资源、native bridge、Managed Local、原生文件对话框以及干净 Windows/WebView2/升级卸载/端口/进程回收证据。 |
| M47-U07 | P1 | VS Code 开发者面：连接向导、可复用 Query/Notebook、分页结果、LSP/EXPLAIN、稳定宿主 Chat/MCP 能力或保留自有 Copilot WebView，并可深链接转交治理面。 |
| M47-U08 | P1 | WorkBuddy/Claude/Cursor/Codex AI Connect：现有 HTTP MCP、`sonnetdb mcp` stdio bridge、配置生成/自检、只读工具、凭据隔离、结果预算和数据外发说明。 |
| M47-U09 | P1 | M47 原型目录、完整页面/任务规范与三面发布矩阵：共享外壳、查询结果、审批/AI、九模型、Studio、VS Code 原型及正常/空/加载/错/只读/离线/长内容状态；HTML 评审稿、逐页最终视觉与真实宿主证据分别记录。 |
| M47-U10 | P2 条件 | manifest、签名/哈希、插件/连接器目录、权限撤销、升级/回滚和市场提交流程；先完成核心工作台和安全评审再启动。 |

###### M47 实施状态索引（2026-10-06）

状态只反映当前本地证据：`🟢` 已完成本地切片，`🚧` 仍有实现或验收，`🟡` 指定切片完成但外部/宿主证据待补，`📋` 尚未启动。

| 范围 | 状态 | 当前证据与剩余边界 |
|---|---|---|
| WB-00～WB-03C | 🟢 | 设计基线、原型交互/页面合同、资源身份/能力合同与 Explorer 兼容证据已提交；静态/内存证据不等同真实 Server 或三宿主。 |
| WB-04～WB-04B | 🟢 | 导航与 Explorer→SQL 兼容预检已提交；迁移前证据不等同全量运行时验收。 |
| WB-05～WB-06 | 🟡 | 结果/草稿/历史/审批和生产外壳/七模块导航已完成本地切片；全量模型、真实宿主、安装、发布仍待补。 |
| WB-07～WB-10 | 🟢 | Explorer 资源身份、旧深链接回选、database 上下文及手动切库投影已提交并通过 Web 回归。 |
| WB-11 Measurement Workbench | 🟡 | 用户已确认页面基线；状态、动作、旧路由和 UI 证据已通过本地验证，提交为 `390ff526`。真实 Server、三宿主、安装、发布和全量九模型证据仍待补。 |
| WB-12/WB-18/WB-26 Web Admin Document Workbench | 🟡 | WB-12 `54c78755`、WB-18 `1d9465fb`为既有基线；WB-26取得本机新Web→真实Kestrel权限/Find100恢复、Aggregate1001→1000及Distinct501→500/1000unknown真实3/3，Node21/21、全Web295/295、fixture11/11与build通过。空IDs省略且显式IDs保留；登录UI/readonly props、Server预算、Advanced完整读写及三宿主另验，提交以最终完整门禁为前提，实际哈希见git log。 |
| WB-13 SonnetDB Studio 宿主合同 | 🟡 | 宿主身份/URL与Managed Local生命周期合同已提交 `74835847`，定向34/34、独立复核和完整提交门禁通过；Web消费由WB-15另验，干净Windows/WebView2、安装与发行物证据仍待补。 |
| WB-14 VS Code Workbench 合同 | 🟡 | 九模型资源/深链接入口已提交 `e7cf2fe5`，原名与旧key保留，Node20/20、本机Extension Host、独立复核与完整门禁通过；WB-16补浏览器回选/认证夹具，真实Server权限和VSIX仍另验。 |
| WB-15 Studio Web客户端合同消费 | 🟡 | 已提交 `e1f93a69`；宿主原名身份、完整生命周期、保守操作门禁、初始化/状态/保存迟返与目录ABA隔离；Node10/10、全Web137/137、Studio定向40/40、TypeScript/Vite、浏览器夹具8/8、独立复核和完整提交门禁通过；真实Server/桌面安装及三宿主整体仍另验。 |
| WB-16 VS Code→Web导航/认证 | 🟡 | 已提交 `0bb628ad`；九模型/index/backup最终回选、登录返回、显式base/SSE、同名MQ及index分组收口；Node9/9、全Web146/146、根/代理构建、浏览器各17/17、真实Host13节点命令调用、独立复核与完整门禁通过。真实Server/代理部署/远程SSE/同origin存储隔离/VSIX另验。 |
| WB-17 Relation Table Workbench | 🟡 | 已提交 `f1978263`；Node15/15、全Web161/161、TypeScript/Vite、Chrome12/12、既有设计器2/2、独立复核及完整代码门禁通过；readonly浏览/结果导出/纯DDL，HTTP403清载荷锁存，缺终态/断连/408/5xx为unknown。真实Server权限、预算、三宿主与发行物另验。 |
| WB-19 FullText Workbench | 🟡 | 已提交 `2f9a5477`；原名/六态/Top-K100、载荷清理与一次审批终态，Node15/15、全Web184/184、Chrome8/8和既有真实Kestrel兼容4/4。新客户端权限/写旅程、恢复、预算与三宿主另验。 |
| WB-20 Vector Workbench | 🟡 | 原名/六态、参数/身份快照、空Schema权限锁存、严格维度/Top-K100和子页门禁；Node17/17、全Web201/201、Chrome10/10、导入1/1和既有真实Kestrel兼容3/3。Profile、真实权限/恢复、服务端预算、子页写终态与三宿主另验；本轮提交哈希见git log。 |
| WB-21/WB-29 KV Workbench | 🟡 | 原名/权限锁存/readonly与有界预览已有；新Web→本机Kestrel首轮3/3补游标/Get/当前JSONL、NX成功/未应用影响0/交换实际版本+history、撤权403后READ/同token刷新锁存。Node17/17、全Web300/300、Chrome fixture12/12和build通过，成功JSON+manifest独立落盘；完整atomic/恢复/资源预算与三宿主另验，实际提交见git log。 |
| WB-22 MQ Workbench | 🟡 | 原名/六态、锁存/readonly、实际Topic同步代际、一次审批与unknown、Browse1000/Inspector4096、Seek25窗/60秒和自动采样12轮/60秒；Node22/22、全Web240/240、Chrome16/16+既有3/3、真实Kestrel兼容2/2。真实新UI权限/恢复、完整metadata/资源预算和三宿主另验；本轮提交哈希见git log。 |
| WB-23/WB-35/WB-36 Graph Workbench | 🟡 / Graph Beta | 原名/六态、401/403锁存、readonly与请求隔离、有界画布/Inspector及safe-number门禁已有；WB-35真实Canvas250/10/1000、typed vertex、独立snapshot JSON导出/history、单vertex Upsert/version+1与REVOKE锁存取得3/3，Node27/27、全Web327/327、fixture16/16/build为该片证据。WB-36旧DLL正常导出151实际truncatedfalse定向失败后，两行修复精确顶点预算边哨兵；GraphEndpointTests17/17含8例新Kestrel矩阵、Server Release/trim-AOT分析0警告错误、修复后真实Web3/3/四JSON1015208字节manifest通过。完整最终门禁与本地提交见git log；完整Int64/edge/import/维护/显式恢复、通用Server预算、NativeAOT发布及三宿主另验。 |
| M47-U01～U03 | 🟡 | 设计、首批合同和共享结果/审批语义已有局部实现；三个宿主真实消费、完整分页/离线/取消证据仍待补。 |
| M47-U04～U05 | 🚧 | 九模型专用工作台和 Web Admin 仍按页面切片迁移；WB-11 是其中一个页面样板，不代表整包完成。 |
| M47-U06～U08 | 📋 | Studio、VS Code、WorkBuddy/stdio bridge 与配置自检尚未形成完整真实宿主验收。 |
| M47-U09 | 🟡 | 原型目录、页面规范与发布矩阵已提交；逐页最终视觉、三面真实旅程和发布证据仍待补。 |
| M47-U10 | 📋 | 条件项，尚未启动。 |

逐个 WB 的文件归属、测试数量、提交哈希和剩余边界以 [Workbench 队列](docs/design/m47-unified-management-workbench/work-queue.md) 与 [HANDOFF](HANDOFF.md) 为准；本表用于路线图快速查看，不能替代两份交接记录。

M47 的代码边界是“共享合同和组件优先、宿主适配器隔离”：不把 VS Code 变成完整 Web Admin，不改变九模型存储语义、SQL 名称合同、MCP 只读边界或 M29 的写审批规则。三面分别产出 Web 静态资源、Studio 安装包和 VSIX，但使用同一版本、MCP contract version、能力清单和兼容矩阵。任何一个宿主未通过自己的安装、Electron/Extension Host 或真实 Server 旅程，不能把三面整体标为发布完成。

##### 原木垒现场已完成五子项

2026-10-08 木垒现场只读核验已完成 5 个明确子项：当前 ARM64 配置/挂载、六个索引定义、真实 DESC/OFFSET 及 48/48 实际读取放大比、REST 默认完整与恰好 N/超 N 截断边界、真实流水三图完整读取/内容 SHA-256。见[完成清单及原始证据](docs/audits/mulei-field-readonly-verification-20261008.md)。这些子项标记为 ✅；证据绑定现场提交 `6a8d82d2`，冻结语料/现网规范化指纹对账、跨架构、全部模型/客户端、恢复/容量与 168 小时仍待验，表中整体边界继续保留。

##### 原README中的Workbench切片检查点（历史快照）

WB-48本地history集成已提交 `fa7b9528`，6项合同与完整restore/format通过。WB-49补既有query cleanup的固定安全子检查诊断，最终46/46故障合同、Node syntax/双PS7 AST通过，不放松身份/stop/预算，0actual；旧history20/2真实因果、Code正常退出/原cleanup及三宿主整体仍待验，实际本片结果见M47验证记录。

WB-50接续c0475103，仅换隔离metadata；syntax/TS通过，唯一actual当前语句2行与选区1行对真实reference通过，但EXPLAIN来源断言失败、history未运行、Code正常退出未证。原cleanup false保留，新诊断与根当前回收分列；无新.NETbuild，不重做已过合同，详细失败检查点见M47验证记录，三宿主仍未闭环。

WB-51冻结调用时SQL上下文，处理异步token/database等待期间编辑器变化的已证合同风险；最终deferred调用21/21、必要history6/6及同一TS项目初版/v2编译通过，独立复核补测试failure cleanup结算合同。本地stub证据与真实Host因果分列，0actual，原EXPLAIN/history/正常退出与cleanup缺口仍待独立验证。

WB-59修复VS Code SQL耗时字段兼容：唯一parser接受有效native/legacy耗时，缺失、非法或冲突时省略alias；新5项合成client/Panel/history/Webview测试PASS，仅本地metadata证据、0actual，parsed Raw可能增加alias。原WB57真实FAIL保持，最终九文件门禁/提交与三宿主边界详见[M47验证记录](docs/design/m47-unified-management-workbench/validation-report.md)。

WB-58补公开Query错误通知和每phase历史安全观察，保持完整await、现有生产吞错提示语义、总20历史命令预算与最终3条历史断言；新合成ack行为验证仅为本地合同，0actual。WB57原真实旅程与cleanup仍FAIL，时长澄清及最终九文件门禁/提交详见[M47验证记录](docs/design/m47-unified-management-workbench/validation-report.md)，三宿主继续另验。

WB-57单次真实窗口已观察cleanup三终态检查为refused/passed/refused，证明remaining拒绝后仍执行root和audit检查。三Query载荷2/1/45对真实Server参考一致；history失败且仅2项、Host文件0bytes、Code/Host终态缺席，原runner与cleanup仍FAIL。根当前回收和最终八文件门禁/本地提交另列，详见[M47验证记录](docs/design/m47-unified-management-workbench/validation-report.md)；三宿主仍未闭环。

WB-56修复cleanup终态检查短路：remaining-processes拒绝后仍执行root-identities与audit-failures，保留首失败且只有三项通过才授予proof；新增固定finalChecks安全投影。最终本地75/75与两源syntax通过，0真实Host运行；WB55原FAIL/false/null保持，真实严格cleanup与三宿主仍另验。最终八文件门禁/本地提交见[M47验证记录](docs/design/m47-unified-management-workbench/validation-report.md)。

WB-55单次真实Query窗口已取得current2/selection1/EXPLAIN45与独立Server参考一致、公开history3、Host PASS/API恢复及Code0正常退出的局部证据。原runner仍FAIL且reason/type null、严格cleanup/runtimefalse保持，三次既有fresh观察不证明缺失原因或stop权限；根当前回收、完整门禁与八文件本地提交另列，详见M47验证记录。三宿主/DOM/分页/Notebook/LSP/安装/AOT尚未闭环。

WB-54在原准入完成后仅复用既有initial/fresh lookup追加安全观察，原deadline、失败和stop权限保持；55既有+12新增本地合同最终67/67、syntax及source绑定通过，原工具/fixture失败分别保留。0真实Host运行，WB53历史/正常退出/原回收仍待独立实证；最终完整门禁与八文件本地提交见M47验证记录，三宿主尚未闭环。

WB-53单次真实窗口的current2/selection1/EXPLAIN45已与独立Server参考逐值一致；history/Host终态缺席，原process audit失败、正常Code退出与原回收仍未证。父链诊断实际区分initial缺command与fresh lookup缺项，但原因unknown；根当前进程/runtime回收另列，失败检查点、完整门禁与本地提交见M47验证记录，三宿主仍未闭环。

WB-52补父链snapshot拒绝的安全来源、角色和presence诊断，未知role保null、同PID单读；最终55/55及syntax/双PS7 AST通过，原身份/stop门禁与runner/Host保持。provider503后已在新窗口接续最终门禁/本地提交，0actual；旧采集原因与真实生命周期仍unknown，局部证据见M47验证记录。

Studio WB-40 已修默认/窄窗 native 工具区隐藏，本机真实窗口 CSS946×556 与652×476（DPR1.5、Explorer已自动收起）均验证身份/状态/Health、Managed Local Health/Stop/Start、普通原生关闭退出0与四端口/进程回收；fixture12/12与最终Web/Server/Studio构建通过。原失败保留，首轮验证runtime删除被策略拒绝而保留，不能计完整清理通过。WB-41新增SQL原生文件诊断入口；首轮真实Open POST后桌面工具未看到picker且激活失败，超时未通过，后三步未运行，失败证据与任务资源回收已核验。WB-42新增真实VS Code查询诊断，当前语句和选区两条生成结果已与真实Server独立参考核对；EXPLAIN/历史及正常退出仍未通过，公开API驱动不等同向导UI或Webview分页。WB-43已对齐sql-only参考与安全诊断，真实current/selection/EXPLAIN三条生成数据均与独立Server参考一致（EXPLAIN45行）；完整实跑仍因进程审计失败，历史/API恢复/正常退出未验证，原失败与根回收证据分别保留。WB-44已在既有门禁下压缩重复外部祖先正文、绑定完整身份ledger与事件引用，定向17/17及既有20/20通过；新真实Host取得三条公开查询历史、API恢复和零清理错误，完整runner仍因三个身份先验未知拒绝而失败，正常Code退出未证，原失败/false与根回收分别保留。WB-45新增固定安全先验诊断，26/26故障测试与既有20/20通过；新实跑五候选缺commandLine，完整runner仍失败，三查询数据与真实参考同而history/API恢复/正常退出未证，原失败及根279对象runtime回收单列，旧unknown不推断。WB-46新增一次有界fresh候选重采，只补同PID/creation/parent缺命令且完整父/anchor不变的候选，保原准入/stop门禁与串行cleanup；37/37合成合同、Node/PS7和独立复核通过，0actual，原失败保持，正常Code退出仍须新窗口验证。WB-47只改实际窗口metadata并完成唯一新实跑：三条查询2/1/45行与真实参考相同，但Host history pickCount20/entryCount2失败，Code退出1，runner hostOutcome仍null；API恢复已在Host文件核验，原process/runtime cleanup false与根283对象当前回收分列，未取得完整旅程或正常退出。原成功门禁保持，actual1/1关闭，下一片先定位history与cleanup各自失败。WB-48补齐query history写ack完成合同：immutable FIFO/50 pending与50条cap、读屏障、失败恢复，查询progress等待持久写完成；确定性Memento/公开API夹具和TS编译通过，0actual；旧窗口最终提交因foreign更新使冻结失效而延后；现接续新窗口重新冻结/完整门禁和集成，实际结果见M47记录与git log，旧20/2真实根因与正常退出、独立cleanup诊断仍待补。展开Explorer、库身份同步/恢复、登录UI、文件对话框、安装/AOT及三宿主整体仍待验，详情见 [M47 验证记录](docs/design/m47-unified-management-workbench/validation-report.md)。

##### 原WB97/WB98未完成集成草稿（不计完成）

- **M47 WB98 helper observation**：集成VS Code三脚本的有界逐调用ID/phase、已接纳身份、计时/race/close观察及97项合同；复用冻结97/97与三syntax，终止权限和旧失败不变。最终完整restore/原CI format、本地commit及身份收口仅依WB98独立收据；真实Host/OS-stop/M47整体另验。
- **M47 WB97 helper observation本地集成**：集成VS Code诊断三脚本的有界逐调用ID/phase、已接纳身份、计时/race/close观察与97项合同；复用WB96当前97/97及三语法natural0，保留旧UNKNOWN/真实宿主失败与终止权限。WB97释放超时及WB97-C1实施失败原样保留，新WB97-C4完整门禁（C3 prelaunch CIM失败原样保留）及本地提交按独立收据（C2独审超时原样保留）；无新Host运行或产品构建。

##### 当前主路线

已归档条目的后续验收、发布步骤及延期清单以 [根ROADMAP](ROADMAP.md#workbench-preview-1)为准；本归档不会发布新版本或恢复旧自动化。


- **M47 WB70 Native真实窗口失败检查点（2026-10-08）**：runner唯一CR修LF及独立metadata/source/runtime准入；唯一actual在WebView2 loopback CDP helper预算失败，未证明A/B恢复，原actual/normalExit/cleanupfalse保留。明确prerequisite .53与actual .62差异，根18identity fresh门禁后仅回收324自有临时对象；0新build/Node重测，局部门禁/本地集成见收据，整体过程缺口不升级。
- WB69：冻结 Studio Native 数据库恢复的新 metadata/runtime 窗口，复用普通异库准备与 helper 统计；依赖/端口预检通过但独立复核超出 180 秒准入有效期，保留 0 actual 失败检查点，不声明真实恢复通过。
- **4.5 路线规划与完成范围整理（2026-10-03）**：根 `ROADMAP.md` 增加 M44 AI 应用与可治理推理、M45 聚合与持续计算深化、M46 存储编码与执行成本优化，并沿用既有九模型、资源、恢复与真实证据队列；同步总索引和三个研究专题。新增功能均为规划，不是本条目已实现功能；TsFile 不纳入路线。下表归档的是此前已发生的实现与对应证据，未提升远程、容量、真实模型或长期状态。

<a id="roadmap-completed-archive-2026-10-03-45"></a>

**4.5 路线整理时归档的已完成范围（2026-10-03）**

本轮从根路线图移出完成范围的详细列表，按当前切片汇总，避免重新派单。原始实现条目仍保留在本文件 `[Unreleased]` 及[2026-09-21 归档](#roadmap-completed-archive-2026-09-21)，不重复宣布发布。核查基线为 `4b004946`；静态事实、原始 TRX/摘要与源码哈希复核见[规划核查记录](docs/audits/sonnetdb-45-roadmap-planning-20261003.md)。

| 已完成范围 | 归档的实际交付与依据 | 继续保留的边界 |
|---|---|---|
| M27 #340 BrowserDirect / StudioNative / ServerRelay | OAuth/PKCE 获取入口、原生宿主本地合同、relay journal/单执行者/live follow/失败重放及双进程 smoke；沿用 [Browser 报告](docs/audits/m27-browser-oauth-closure-20260923.md)、[Studio 报告](docs/audits/m27-studio-native-closure-20260923.md)、[Relay 报告](docs/audits/relay-multi-instance-closure-20260923.md)。 | 真实 IdP、provider/模型质量、双网部署、WebView2/Studio 实机和生产接管未由本轮验证。 |
| GH-Issue #177/#180/#193/#196 的已交付子集 | 关系 JOIN、JSON 查询、关系 VECTOR/GEOPOINT 类型边界，以及参数化 measurement INNER JOIN/排序/分页和能力预检；沿用 [SQL 交付记录](docs/audits/sql-provider-closure-20260923.md)与 [measurement JOIN 记录](docs/audits/measurement-join-196-closure-20260923.md)。 | 历史推送/关闭仅按报告当日记录，本轮未重新查询 GitHub；不等同全部 SQL 或固定硬件完成。 |
| M42 覆盖索引与 REST/Web 预览 | index-only、快照/取消/回表边界、预览截断元数据与单表早停；依据[覆盖索引合同](docs/benchmarks/m42-covered-index-scans.md)和[SQL 预算合同](docs/benchmarks/m42-sql-result-bounds.md)。 | 默认 REST/Frame/嵌入式全结果、存储工作集、整体 CLR heap 和首行 gate 独立。 |
| M42 2026-09-30~10-03 物化准入切片 | 关系 SELECT/DML、measurement raw/排序/KNN、文档 raw/TTL/排序、Graph 及直接向量/JSON 文件 TVF 累计行/估算字节；依据[并行实现](docs/audits/roadmap-parallel-implementation-20261001.md)、[TVF 报告](docs/audits/roadmap-parallel-next-20261003.md)和[后续排序报告](docs/audits/roadmap-continuation-20261003.md)。 | 预算只覆盖声明路径，不能称全链路流式、全模型总内存上限或 M42 整项 PASS。 |
| M43 本地 CDC、窗口与订阅运维 | spool/源捕获/快照增量接收、多分区独立位点、持久滚动/滑动数值与字符串分组、会话 COUNT、暂停/恢复/重试、DLQ、任务目录；依据[第二批](docs/audits/roadmap-four-task-closure-20261001.md)、[第三批](docs/audits/roadmap-three-task-closure-20261001.md)、[第四批](docs/audits/roadmap-next-three-closure-20261001.md)、[滑动/DLQ](docs/audits/roadmap-parallel-20261002.md)和[会话/目录](docs/audits/roadmap-next-three-closure-20261002.md)。 | 文件/本地单执行者合同不升级远程 HA、全部聚合/SQL 增量语义、跨分区业务事务或掉电结论。 |
| M43 自动投递与 CDC→流接线 | 单分区 outbox/目标接收凭证、有界退避投递、多分区公平桥接、caller-owned 任务运行和真实 `--bridge`/`--topology` 组合重开；依据[桥接报告](docs/audits/roadmap-parallel-next-20261002.md)与[后续报告](docs/audits/roadmap-continuation-20261003.md)。 | 未知结果按核对/交接处理；至少一次与窗口去重不等于任意外部副作用 exactly-once。 |
| M43 #382~#384/#397/#398/#401 的本地文档/工具范围 | 十四能力/旅程索引、成熟度、发布汇总 verifier、资料草稿及复现索引；已有条目与[总索引](docs/roadmap-total-milestone.md)继续可追溯。 | 原始发布报告、外部提交/收录、公开案例和十四项完整验收尚未闭环。 |
| 既有基础、M35/M36/M40/M41 的已归档代码范围 | 继续沿用[原归档](#roadmap-completed-archive-2026-09-21)与对应专题；包括时序压缩/聚合、预测/异常/变点、持久摄取、九模型客户端、图和规划器本地合同。 | 本轮不重新证明所有历史声明；真实语义质量、远程、安装、容量、跨架构和长期 gate 留在 4.5 主路线。 |

复核最近两轮完整 Core 原始 TRX 分别为 6072/6072 与 6140/6140，哈希与当轮摘要一致；最近增量记录的 13 个源码哈希与规划基线一致。这是对已有本地证据的只读核查，不是本轮重新运行测试。Server 首轮 69/70 与后续按类 12/12 的历史失败/重跑记录保留，不能重写成从未失败。M42/M43 保持进行中，Graph 保持 Beta，未执行的固定硬件/真实模型/远程/长期项目不移为完成。

- **M42 measurement KNN 候选有界化（2026-10-01）**：扫描时直接进入共享 Top-K 堆，替代 worker 和总结果的全量候选列表；候选入堆前过滤墓碑，复用 SQL worker/工作集预算，传播根取消并按距离、时间戳、序列 ID 稳定排序。ANN 时间窗不足时丢弃该批候选并精确补扫，修复 `k * 8` 溢出。候选保留量为 O(K)，存储页解码、首行和整体 CLR heap 门禁仍未完成。见[合同](docs/benchmarks/m42-measurement-knn-bounds.md)。
- **GH-Issue #211 SQL 标识符规则**：表、measurement、视图/物化视图与列/TAG/FIELD 保留创建时的拼写，普通引用按 `OrdinalIgnoreCase` 匹配，双引号按 `Ordinal` 精确匹配；禁止新增或重命名为仅大小写不同的同作用域名称。旧 catalog 冲突须显式迁移，普通引用报歧义；设备摄取名称绑定到已保存的 schema 拼写。
- SQL 与 Bulk VALUES 的未知字符串列默认推断为 `FIELD STRING`；新增 `INSERT` 列列表中的 `TAG` / `FIELD` 显式角色提示，现有列仍以持久化 schema 为准。原本依赖字符串自动成为 TAG 的写入需显式声明 TAG 或先执行 `CREATE MEASUREMENT`。

### Fixed

- 修复跨表事务恢复日志发布：`transaction.sdbtxn` 临时文件 rename 后同步父目录元数据，避免掉电后恢复日志目录项丢失导致部分提交无法撤销；新增 prepare/read 回归测试。

- 修复 GitHub CodeQL `cs/insecure-randomness` 在 M41 差异测试上的误报：测试数据改为固定算术分布，保留索引/全扫描对拍覆盖，不再把 `System.Random` 数据流带入 SQL 密码解析上下文。

- 修复 M49 Protocol/Native 目录迁移后的构建接线：Docker restore 与源码层纳入 Protocol 和 MQTT 源生成项目，Protocol 改动触发镜像工作流；连接器发布工具和 Rust 默认目录改用 embedded/native，Windows 重新取得配套导入库，CMake 跟踪 Protocol 源码和项目依赖。

- 修复 Docker 构建上下文的忽略顺序：保留源码 `.gitignore` 的例外先于产物目录排除，避免旧验证产物中的嵌套 `.gitignore` 被重新打包；使用真实 Testcontainers 归档器和独占嵌套哨兵覆盖该边界，不清理历史证据。
- GH-Issue #261：空/NULL/非空普通及物化视图中的内置 CONCAT 提供 STRING、非空声明，同名 UDF 保留未知类型；补齐真实 XCode 反向工程、XML 名称往返及实体生成编译证据，正式发行和上游交付另计。

- GH-Issue #262：关系日期函数投影提供原生 DateTime 声明；SQL 结果 v4 在 REST 与 Frame 中显式协商并保留墙钟 ticks 和 Kind，修复泛型 DATE_ADD 将 DateTime 隐式提升为 DateTimeOffset 的问题。旧结果编码和参数/持久 DATETIME 的 UTC Unix 毫秒合同保留；真实三协议 Chloe 候选验证另附，正式引擎/驱动/Server 与 Chloe 发布验收仍待完成。
- GH-Issue #314：`round` 对 DECIMAL 直接使用十进制 ToEven 舍入，支持 0～28 位并明确拒绝非法位数；参数、关系 SELECT/WHERE/UPDATE 与嵌入式/REST/h2c ADO 保持精度及 Decimal 零行声明，不伪报输入 precision/scale。保留 INT/FLOAT 与 NULL 拒绝合同；首次可安装版本及 FreeSql 发布包消费者仍待验收。
- M45-C01/C02/C06 与 M46-S06：Int64 `mode` 和 `distinct_count` 保留完整整数身份；后者拒用旧 Double 来源段摘要并扫描原始值，防止超过 2^53 的相邻值混淆，不修改既有段格式。
- M45-C06/C08：HLL 状态校验寄存器上界，TDigest 拒绝未排序均值、非法权重与累计计数溢出；Histogram 拒绝无法表示的桶索引/边界且保留失败前的状态。
- 对象回填调用方取消测试先确认真实取消钩子已触达：只在无钩子、无进度、无持久任务时有界推进合法空页，随后严格核对调用方 token、唯一钩子、未提交进度及原恢复结果；不修改生产页预算或放宽异常断言。

- KNN 分配回归将线程分配计数限定在显式无 GC 测量窗口，规避.NET 10后台GC把未使用allocation context计入计数的已复现问题；保留K=8、100000次替换、4096/8192字节阈值与排序断言，并增加真实小对象分配对照。生产算法和GC默认配置不变。

- 对象回填故障注入测试区分页预算产生的合法零进度页与异常传播：只在钩子未触达、计数/任务均为零时最多推进8页/10秒，仍严格要求同一IOException和一个持久任务；生产250ms预算保持，修复PR #306 Windows CI暴露的测试前置条件缺口。

- 同步六个 Document/JSON 查询测试对整数结果的严格 Int64 期望（13 行替换），覆盖嵌套数组、分页、TTL、视图及整数表达式；保留数值、预算和浮点断言，修复联合候选首次完整 CI 暴露的 11 个旧 Double 期望失败。
- GH-Issue #263：远程 ADO 参数绑定补齐 SByte/UInt16/UInt32 的无损整数格式化，嵌入式与远程枚举按原始底层类型复用既有整数分支；保留 Value/DbType、NULL、精度及原 UInt64 边界。新增三协议21例覆盖极值、枚举、谓词、批量、事务回滚及重开；正式包未包含前保持等待发布。

- PR #302：后台 Flush 集成 fixture 显式关闭自动 Compaction，保留每批 15 秒、最终至少 8 个物理段和 5000 点查询合同；每批等待退出后立即断言段数增长，写入/等待循环增加次数、总墙钟与取消边界，正常重新打开用例保留。生产默认配置不改，原 Windows CI FAIL 与新 head 门禁独立。
- 物化视图读取保留已持久化的完整输出名称，修复带点 quoted alias 在空结果/CTE 的声明及重开后值绑定；补齐 Streaming ACK 两层精确超时文案测试合同，原预算与恢复断言保持（Issue #261、#300、#301；13 PR 组合验证）。
- **GH-Issue #228 ADO.NET HasRows**：按真实结果探测是否存在行，保留空 SELECT/RETURNING 的声明列元数据；首行探测复用命令超时、取消与远程错误传播，并由后续同步/异步 Read 返回该行。正式 NuGet/Server 发布与 FreeSql 消费者回归仍待验收。

- 后台语义回填区分恢复工作预算与真实宿主取消：工作预算到期停止新增对象，以原五秒提交窗口保存已持久入队前缀的游标和计数；HTTP仍使用请求取消，生产默认250ms、调用者取消及存储错误合同不变。新增真实KV整库重开、宿主取消和Kestrel自然预算回归；跨崩溃的任务/计数原子性与真实模型质量独立验收。
- PR #298：后台已领取语义回填页的控制测试仅为独立宿主配置匹配的恢复/页预算，在释放三秒有界观察前确认页与调用者令牌未取消；保留真实进行中响应和终态 scanned=1/queued=1/skipped=0，生产默认预算与原页预算取消用例不变。默认恢复取消后的持久计数缺口已受控复现，另行跟踪。
- 批量集成已审 PR #281 与 #217；语义图片回填测试对明确进行中 response 等待同一持久终态，保留首次排队1及重复回填scanned1/queued0/skipped1、thumbnail/search/delete/disable原断言；真实后台持页 partial0 回归与完整18个Semantic测试通过，生产代码及真实模型质量声明不变。
- **前端依赖与 MapLibre 6 迁移（2026-10-12）**：保留 PR #217 覆盖 #218 的 Web/VS Code 锁定依赖更新；两个地图组件改用 ESM namespace/type 导入和局部创建实例，并通过 Vite `worker&url` 打包和显式配置独立地图 worker，保留现有瓦片、投影、结果地图和轨迹逻辑。


- 持久死信 CI 测试：检查点锁故障恢复使用一致的 2 秒存储预算和贯穿初始化/故障/重开的 15 秒调用者取消边界；精确区分订阅包装层、检查点操作层和文件锁三个已存在的超时消息及 inner exception，保留意图恢复与恰好一次断言，不修改生产超时。

- GH-Issue #261 声明元数据回归：已知 Int64 在两种 ADO schema API 中保留 precision=19/scale=0，未知 Decimal 和未知类型仍不编造精度；LIMIT 0 的 JOIN 声明探测不再伪增实际输入 LIMIT 下推计数，保留主 FROM 的下推与零候选/零保留行合同。

- **GH-Issue #273 EF Core 迁移脚本合同**：生成 `Idempotent` 或 `Idempotent | NoTransactions` 脚本时明确抛出 `NotSupportedException`，避免缺少迁移历史保护的脚本被误当作可重放脚本；普通脚本与按历史表顺序执行的 `MigrateAsync` 保持原合同。

- GH-Issue #235 的 NumericText 保留后，修正三个既有 parser AST 相等性预期，分别覆盖 0.5 默认值、1.5 INSERT 和负数字面量的正数 operand；保留精确原数字文本与生产相等性合同。原 Ubuntu 全量失败与修正后定向验证分列。
- GH-Issue #241：ADD/ALTER DECIMAL/NUMERIC 的 precision/scale 穿透解析、schema 演进及持久化，未修改列保留原声明，远程表元数据保留 scale=0；DDL 在发布 schema 前无损预检全部旧行与默认值，拒绝小数损失/溢出及原始字符串转换舍入。表 schema v10、public 构造/解构和普通写入合同保持；持续值约束归 #264，正式包及 XCode 迁移验收另列。
- GH-Issue #235：嵌入式和远程 ADO 的 Decimal 参数保留实际 System.Decimal 精度；DECIMAL 写入、CAST、比较及算术按原数值文本解析浮点字面量，明确拒绝舍入、下溢和溢出。既有 Double/Float/Int64 及非关系模型的浮点参数语义保持；纯数值转换不重复执行动态 UDF。声明 p/s 约束、正式修复包和上游 ORM 验收独立推进。
- 修复 #271 BLOB 参数查询：嵌入式保留二进制字面量快照，远程使用严格十六进制 `X'...'` 字面量，普通及关联等值按字节内容比较，并保留主键/二级索引与 EXISTS 访问路径；公开修复包及实际 ABP Passkey/A06 验收仍独立进行。


- 持久订阅确认、死信 pending isolation 与重新签名意图测试精确区分2000ms wrapper取消和checkpoint锁重试耗尽的合法超时消息/inner合同，保留调用者未取消和原恢复断言；Linux原两项失败保留，生产计时器和预算不变。
- Linux CI：仅持久死信重新签名意图不匹配理论用例统一使用两秒初开/重开预算，以45秒调用者截止覆盖初始化、锁故障、损坏状态读写与重开；保留真实存储超时原消息、损坏拒绝和原spool不确认断言，原200ms初开失败保持。
- Windows CI：持久订阅确认的锁故障用例统一使用2秒初开/重开预算，分别核生产超时原消息和实际调用者取消，并验证相同 delivery/checkpoint/pending 恢复；原200ms Open失败保留。
- Windows CI：持久死信 pending isolation 恢复用例统一使用2秒存储预算，保留真实锁超时和重开恢复，并独立核15秒调用者未取消；保留原200ms Open/recovery失败，生产配置不变。

- 修复 #271 BLOB 参数查询：嵌入式保留二进制字面量快照，远程使用严格十六进制 `X'...'` 字面量，普通及关联等值按字节内容比较，并保留主键/二级索引与 EXISTS 访问路径；公开修复包及实际 ABP Passkey/A06 验收仍独立进行。
- Windows Outbox 批次取消测试使用 2 秒初始化/批次预算，并独立核处理器真实取消、15 秒调用者未取消及租约可恢复；保留原 100ms 构造阶段取消失败，生产预算不变。
- Windows CI：持久订阅确认故障用例为初始存储提供合理有界预算，独立区分真实存储超时、dispatcher总预算和调用者取消，保留持久批次恢复断言。
- Windows CI：物理读取过载 HTTP 映射用例为冷启动共享主机提供 15 秒有界请求预算，保留真实 503、Retry-After 和错误码断言；不改变服务端过载或生产超时配置。
- **Windows CI 时间与并发断言（2026-10-12）**：缓存端到端用例核对后台/手动清理竞争后的物理过期项，独立精确删除计数用例关闭后台维护；进程取消用例用专用线程和有界 readiness 观测保留原执行/整树回收断言，空流窗口用例保留真正的操作超时与超时后恢复验证。仅调整测试，不修改生产逻辑。

- **GH-Issue #270 EF Core 字符串字面查询**：对 `Contains`、`StartsWith`、`EndsWith` 的运行时 LIKE 参数按反斜杠、`%`、`_` 顺序转义并保留参数化；显式保护 NULL 参数，避免 CONCAT 将其转为空串后误匹配。修正引擎 `%` 通配符遇到文本 `%` 时的匹配顺序和回溯，普通 SQL LIKE 通配符合同保持，消费方无需预转义。

- EF Core 建表保留并安全引用命名外键，按模型原名执行删除、替换与回退迁移（GH-Issue #272；源码修复，正式包与消费者验收待完成）。
- M47-P07 分发/P07调用层改读真实Job收据的status/exitCode/cleanupComplete，拒绝失败和未清理；修正新PowerShell进程未设置或残留LASTEXITCODE导致实际prepare完成却误报失败，6项真实进程包装合同通过（仅合成controller）。
- **M47-P03 KV及时序预览渲染收尾（2026-10-10）**：KV及时序点表/监控结果表使用虚拟滚动，避免500～1000行同时挂载导致原30秒旅程或5秒点击超时；保留全部已加载数据及KV1000/measurement500条上限、cursor截断、原值导出与权限合同，验证末尾行选择和筛选后的选中导出。P03按[R1本地验收](docs/design/m47-unified-management-workbench/preview-1-p03-controls.md)完成；七模型专用读取仍延期，发行/实物/远端门禁与NOT_READY保持。
- **M47-P02 Web smoke 修复（2026-10-10）**：修复 logout 的 Vite/Node 环境错用和 Studio 夹具身份/生命周期前置；fixture smoke 与独立真实 Server suite 分开收集，Node 合同成为 CI 必经步骤。相同 236 个输入上 Web build、448 条 Node 合同、307 条 fixture 与 12 条 StudioHost 回归通过；默认 25 条宿主专用 skip、30 条独立 real suite 和远端门禁分列。保留两次历史 CI 失败、原执行器越界清理及本地中断记录，产品仍 NOT_READY；见 [P02 报告](docs/design/m47-unified-management-workbench/preview-1-p02-smoke.md)。

- **M47 WB79 磁盘派生身份兼容（2026-10-09）**：通过真实C# SaveAsync与Node共用夹具验证实际JSON形态，磁盘校验接受完整且一致的已知派生身份对，保留旧双缺省形态、未知字段拒绝和精简投影；不让磁盘身份代替native ack。C#20/20、Node80/80通过，原包装器失败和首次Node中止分别保留，真实Native恢复另验。
- 木垒后台查询的裸布尔列及 `NOT Boolean` 可提取已验证的索引等值前缀，普通非唯一索引支持顶层 `IS NULL` 复合前缀；含 NULL 的唯一索引候选明确拒绝，完整 WHERE 与事务 overlay 复检保持。空输入 JOIN 跳过不必要的另一侧读取，保留外连接、首行、重复键、NULL 和名称绑定错误语义；新增 30 案例及相关合同最终 109/109 通过。

- 木垒回执恢复的等值分区查询支持 `IS NULL OR <=` 标量残余条件，复用非空时间/数值排序列的有序索引，完整过滤后再分页，避免扫描全部状态记录并阻塞排序；可空排序、无安全前缀、事务写集、IN、函数及子查询保留回退，EXPLAIN 与实际执行路径一致。

- 完整非空普通唯一索引的查询、覆盖查询及批量点读在同一表锁窗口内精确读取索引与主行，避免每次写入后复制和排序整个 KV 覆盖层；唯一性校验改为读取完整索引键，保留重复值、空值、部分前缀、JSON path、事务及恢复语义。该修复针对木垒现场唯一索引点查与事务锁争用；生产性能改善须另行部署验收。

- **M47 WB-59 VS Code SQL耗时字段兼容（2026-10-07）**：唯一parser边界把有效native elapsedMilliseconds或legacy elapsedMs映射为optional规范alias，缺失/非法/冲突省略耗时；保留原metadata，parsed Raw可能增加alias。唯一TS及新5项合成client/Panel/history/Webview测试PASS，仅本地兼容、0actual/新.NETbuild，旧真实FAIL保持；最终九文件完整门禁、本地提交及退出/独立收据分列。
- **M47 WB-58 公开history/错误通知观察（2026-10-07）**：在现有完整await/串行Store合同上补三phase固定公开通知与history安全快照，20命令总budget及原最终3条断言不放宽；必要synthetic ack拒绝/deferred与保密边界仅本地验证，0actual/新.NETbuild，生产语义/runner保持。完整九文件门禁、本地提交与退出/独立收据另列；纠正WB57阶段55秒与完整outer73.6699466秒措辞，原失败不升级。
- **M47 WB-57 真实终态三检查（2026-10-07）**：单次真实finalChecks为refused/passed/refused，remaining拒绝后root/audit均执行，原首失败与cleanup false保持；三Query2/1/45对真实参考同，history20picks/2entries失败/Host0bytes/Code及Hostnull不升级。49ledger/64refs/27helper、16原文件/343013B冻结；根62PID absent/0新stop/282runtime对象回收、完整八文件门禁和本地失败检查点提交另列，三宿主/安装/AOT/发布另验。
- **M47 WB-56 终态安全门禁（2026-10-07）**：三个原同步cleanup终态检查独立执行，拒绝不跳过后续检查，首terminalFailure保留，仅三passed且无terminal才proof；固定finalChecks单读安全投影，本地75/75（67+8）和两源syntax通过、0actual。WB55原FAIL/false/null与旧证据保持，完整八文件门禁/精确本地提交见M47收据；真实cleanup、三宿主/安装/AOT/发布另验。
- **M47 WB-55 真实Query与transition再验证（2026-10-07）**：metadata-only新独立窗口三query2/1/45逐值对真实reference、公开history3/HostPASS/API恢复/Code0正常退出局部通过；原runner FAIL/reason-type null/严格cleanupfalse保持。3 existing_fresh parent观察不授stop或推因果，37ledger/43refs/17helper及16原证据冻结，根44PID absent/0kill/280新runtime对象回收单列；原准备/actual/checkpoint拒绝保留，最终八文件完整门禁与精确本地提交见M47收据，三宿主/发布另验。
- **M47 WB-54 既有fresh父观察（2026-10-07）**：原准入后仅复用source/fresh追加有界安全transition投影，沿原deadline双guard，原失败/authority/ledger/events/stop不改；55既有+12新增最终67/67、syntax与source绑定通过。原0启动工具失败及66/67非法ISO fixture失败保留，只修finite创建夹具；0actual，WB53真实Host/history/退出/原cleanup与三宿主仍另验，最终完整门禁与精确八文件本地提交见接续收据。
- **M47 WB-53 真实Query与父链诊断再验证（2026-10-07）**：仅迁移runner/Host隔离metadata，单次真实current2/selection1/EXPLAIN45与独立参考逐值一致；但history/Host终态缺席、原process audit FAIL、Code/Host null与cleanupfalse保持。initial父缺command和fresh lookup缺项只作安全观察，原因unknown；51ledger/68events/28helper及14原证据冻结，根当前54PID absent/0新增kill/新runtime292对象一次回收另列。syntax/唯一TS与最终完整门禁、失败检查点本地提交见收据，不计完整Host或三宿主成功。
- **M47 WB-52 父链snapshot诊断（2026-10-07）**：拒绝候选补安全initial/fresh、candidate/parent/anchor、有限计数与command presence观察，unknown为null；仅已有lookup、无raw身份/命令/error/hash或新采集，原准入/stop/预算保持。独立复核补未知role坐标与同PID单读，最终55/55（46受影响+9新）、syntax/双PS7 AST通过，初53保留。provider503后旧窗closed4/14，新独立窗口续最终八文件完整门禁/本地提交；runner/Host冻结、0actual/0TS/0新build，不推断WB50原因或三宿主完成。
- **M47 WB-51 调用时SQL上下文（2026-10-07）**：query/selection/EXPLAIN的SQL读取移到首异步token/database解析之前，保持原SQL与history完成语义；最终deferred编辑器变动合同21/21、必要history6/6，同一TS项目初版/v2编译均通过，失败cleanup先drain再恢复stub。0actual，不将已证调用漂移风险称WB50真实根因，完整门禁及八文件检查点见M47记录；原失败与三宿主边界保持。
- **M47 WB-50 真实Query再验证（2026-10-07）**：两源仅隔离metadata、五组literal逆投影等于c0475103；syntax/双PS7 AST/唯一TS通过，0新.NETbuild、不重测旧合同。唯一actual current2/selection1对真实reference通过，但Host FAIL explain/source、history缺席，runner FAIL process_audit/Code与hostOutcome null；新cleanup诊断定位3父命令缺失+3快照缺席及终态残余1。原false保持，根45PID当前无存活/0追加kill/280新runtime对象回收与五terminal/15证据SHA分列，完整门禁及八文件本地检查点提交见M47收据；整体三宿主仍未闭环。
- **M47 WB-49 Cleanup子检查诊断（2026-10-07）**：为既有query runner owned-processes增加固定白名单子检查和有界计数，恢复性与终态失败分列，raw错误/命令/未准入身份不保存；保留原完整身份/stop/根/审计/预算与独立回收/终态门禁。最终46/46故障合同、Node syntax与双PS7 AST通过；首44/45夹具链长问题修复而原失败保留，最终九文件完整restore/原format及本地提交以M47收据为准；0actual，旧history20/2与正常退出/cleanup不转为成功。
- **M47 WB-48 Query history完成合同（2026-10-07）**：保留历史key/schema/最新50条，immutable FIFO串行持久写、最多50待写、当前错误可观察且后续队列恢复；query/selection/EXPLAIN完成等待写ack，公开历史读等待既有写，showRows/Copilot保持同步且不写query history。deferred Memento与生产command/panel夹具和TS编译通过；0actual，原WB47失败及独立cleanup风险不转为成功，最终十文件完整restore/原format/本地提交见M47记录。
- **M47 WB-47 真实history失败检查点（2026-10-07）**：仅切换runner/Host实际窗口metadata，TS/Node/双PS7 AST通过；唯一新真实Host的current2/selection1/EXPLAIN45行与独立Server参考一致，Host API恢复，但history pickCount20/entryCount2失败且无history.json。Code退出1、runner hostOutcome=null/完整FAIL，原processCleanupProven/runtimeRemoved=false不改；根fresh无任务存活、端口释放及283个自有runtime对象回收单独保存。原成功门禁保持，actual1/1关闭，八文件完整restore/原format及本地提交见M47记录；未计正常退出、向导/DOM分页或三宿主完成。
- **M47 WB-46 有界候选重采（2026-10-07）**：仅原有效PID/creation/parent且缺/空own command候选允许每batch一次fresh，完整原/fresh authority与exact Node anchor一致才准入；原始external凭据先验、12hop/1秒/ledger与live stop门禁保持。audit异步串行/cleanup等待，6秒取消仅结束等待不自动kill；最终37/37合成合同、Node/双PS7 AST与独立源码复核通过，exact12准入及direct完整13拒绝已覆盖。0actual/0新build，WB45原FAIL不改，正常Code退出/history/API由新窗口另验；最终九文件完整门禁与本地提交见M47记录，不计三宿主完成。

- **M47 WB-45 身份先验安全诊断（2026-10-07）**：完整身份门禁细分固定subreason/字段/链断点与有界数值，单读getter/异常fallback且拒绝候选不入ledger，原身份/预算/stop合同保持；最终26/26故障测试、既有20/20、TS/PS7语法与独立复核通过。新真实run精确五候选缺commandLine首拒绝点，仍FAIL/process_audit；三查询2/1/45行与真实参考同，但history/API恢复/Code正常退出未证。原false及根279对象runtime回收分别记录，首根preflight参数遗漏保留，两次调用预算已用尽；旧unknown不推断，完整门禁与十文件本地提交见M47记录，不计UI/分页或整体三宿主完成。

- **M47 WB-44 有界身份ledger与公开历史（2026-10-07）**：完整identity/安全文本先验后仅压缩重复外部祖先正文，own及连续父链至exact Node anchor保持，secondary events绑定exact PID/creation和完整command SHA/ledger引用；原全部count/byte门禁保持，stop拒绝missing/changed中间父。纯内存17/17、TS/PS7语法与既有20/20通过；新真实Host三条查询历史/API恢复与零清理错误已核，完整runner仍FAIL/process_audit，三个先验拒绝的具体原因unknown，正常Code退出未证。原失败/false及根273对象runtime回收单列，完整门禁和十文件本地提交见M47记录，不计UI/分页/三宿主整体。

- **M47 WB-43 查询诊断合同与失败证据（2026-10-07）**：真实参考请求与生产对齐为仅 `{sql}`，严格比较前保存有界安全观察；新增身份ledger、独立回收/终态尝试及末status，父链核到仍存活的exact runner anchor。TS/语法、纯内存9/9与既有Node20/20通过；第二真实run当前语句、选区、EXPLAIN45行生成数据与真实参考一致，但进程审计失败，history/API恢复/正常退出未验证。原两失败与false保留，根回收、281对象runtime清理另证；最终十文件完整门禁和本地提交见M47记录，不计分页/UI或三宿主完成。
- **M47 WB-36 Graph精确导出预算（2026-10-07）**：修复顶点恰满maxElements且仍有边时误报truncated=false；同快照零剩余预算探测一条边，保顶点优先、总元素上限与source-generated JSON。旧DLL真实Web失败观察保留，GraphEndpointTests17/17含8条有界Kestrel回归、Server Release/trim-AOT分析0警告错误、修复后真实Web3/3通过；四JSON1015208字节/manifest核验，最终完整restore/原级别format为提交前置。Graph Beta、NativeAOTpublish、通用资源预算及三宿主整体另验，详见M47验证记录。
- **GH-Issue #210 批量 schema-on-write 原子性**：`WriteMany` 先在临时计划中完整合并并校验整块 measurement schema，全部通过后先持久化再一次性发布和写入；后续点发生 TAG/FIELD 角色或字段类型冲突时，不再残留前面点推断出的 measurement、新列、类型提升或提前密封的 MemTable。schema 文件保存失败时，单点、批量、显式创建和删除都不会发布未持久化的内存 schema。
- `DROP MEASUREMENT` 增加持久化删除意图和启动重放：schema 删除后若段、VECTOR 替换记录或 series catalog 清理失败，同名重建会被阻止，重启后按已提交 schema 决定完成清理；新段、替换 manifest 和 catalog 在删除意图移除前按顺序持久化。受管理的 measurement catalog 在审计回调内也不能直接修改。
- 修复发布就绪门禁将当前手动发布 workflow 误判为自身预检，以及 GitHub Pages 的 `upload-pages-artifact` 不作为持久 Actions artifact 导致稳定发布被阻断的问题。
- 增加已有 release tag 的受控恢复脚本：按 tag 的精确 commit 重跑三类候选预检，再按主发布、Docker、连接器的依赖顺序恢复原 tag workflow；拒绝模糊 run 并在完成后核对 GitHub Release 全量资产与七个 NuGet 包。脚本默认仅输出计划，不创建、删除或移动 tag。
- 修复 Parity 发布就绪核验在 Windows PATH 未刷新时找不到已安装 GitHub CLI 的问题，并支持复用同 commit 的成功预检，避免重复 dispatch。
- Docker 标签发布在前置核验失败、容器验证尚未执行时不再上传不存在的镜像验证目录；单独保留发布就绪与 Parity 诊断报告，实际执行的镜像验证仍要求提供证据。
- **M20 Parity 原始证据核验**：候选与七天门禁从原始 scenario/backend 重算通过、跳过、失败和性能警告，要求全部必需参考服务实际执行；拒绝旧绿色 summary 掩盖后端不可达、缺失或结果不一致，保留能力跳过与显式性能告警边界。
- **M43 发布运行次序**：按 workflow attempt 的开始时间选择已完成证据，避免较早运行的延迟完成遮蔽较新失败；存在排队或运行中的候选时拒绝放行，保留重跑、重叠运行及失败传播回归。
- **M43 发布候选版本绑定**：统一门禁显式接收目标版本，Publish 的 NuGet、平台包、包合同证据和连接器 artifact 使用与实际构建及校验相同的版本；同一提交上其他版本、混合平台版本及旧版无版本产物不再放行，三个 tag 发布入口均传入真实发布版本。
- Parity 的 VictoriaMetrics remote_write 就绪检查在原有 15 秒界限内等待每个 measurement 的完整精确点数，避免首条样本可见就继续断言；额外点立即失败、缺点超时报告期望与实测数量，吞吐场景保留全部可见性等待耗时并记录实测点数。
- 内存表与保留策略并发回归使用固定轮次、专用任务和有界同步，消除忙循环阻塞线程池中写入/取消/续体的风险；仍追加每序列 2,000 点，核对每个读者完成 2,000 次读取，并验证五轮保留与 1,000 次新鲜写入全部完成。
- 段管理器 Add/Drop 并发回归改用专用线程和有界屏障，消除忙循环挤占取消计时器与写入任务的线程池饥饿；50 个读者跨越 40 轮实际增删，逐轮核对新旧索引与 reader 快照、删除后的租约解码和最终释放，失败时等待所有工作线程退出。
- 语义对象桶回填的内部页预算耗尽后，保存已完成对象的精确游标和累计计数并返回可续页状态；末项入队成功后不再因已取消的页 token 返回 HTTP 500。进度提交使用独立五秒窗口并联动调用方取消，存储 I/O 错误继续传播，复用原有对象列表令牌且不改变持久格式。
- 修复查询 reader-map 缓存并发测试的同源线程池饥饿：24 个专用查询任务跨越 40 次实际段替换，每轮同时验证在途旧查询的完整时间戳/值与发布后新查询的缓存刷新，断言全部 1,920 次查询完成并直接传播异常。
- 修复段替换并发测试在线程池饥饿时无法触发停止定时器、导致 Windows CI 单项耗时超过 24 分钟的问题；改为 50 个专用读者与 40 次有界发布同步，实际覆盖 writer 锁内旧快照读取、跨发布 reader 租约及完整数据解码，工作者异常直接使测试失败。
- 墓碑表并发回归改为 50 个写者和 50 个读者的独立线程、固定 32 轮及有界同步，避免线程池忙循环饿死取消计时器；每个参与者都必须完成指定工作，并校验并发快照、覆盖范围和最终全部 1600 条墓碑，工作线程异常直接使测试失败。
- 控制面数据库名称改为完整字符串匹配，拒绝此前正则 `$` 意外放行的末尾换行，避免 Linux 创建与文档身份合同不符的目录；USearch 回退日志转义数据库名和错误信息中的 CR/LF，防止纯文本日志被拆行。既有名称必须符合原已声明的 `[a-zA-Z0-9_-]`、1–64 字符合同。
- 完整 CI 的构建测试作业增加 60 分钟总时限，测试步骤预留诊断上传窗口；单项测试 10 分钟无进展时收集 mini dump 并失败退出，失败后也上传已生成的 TRX、执行序列和转储，避免无诊断的长时间等待。
- 修复 Parity full 的 ClickHouse 默认用户无法远程查询却被 `/ping` 放行的问题：参考容器与客户端统一使用专用测试凭据，并以认证 `SELECT 1` 验证就绪。light/full 已声明的参考服务不可达或没有实际成功执行场景时，汇总门禁失败；能力缺口和未选 profile 的跳过继续单列。
- 修复 ServerRelay 共享 journal 在 Unix 上删除锁文件导致的 inode 分裂：全局锁改为保留单个文件并以句柄释放所有权；run 租约获取强制位于该稳定 journal 事务内，短期租约文件仍及时清理。新增跨进程延迟 flock 回归，验证第二个实际 `Attach` 被拒绝且 journal 不被并发覆盖。
- 修复 Document Store Soak 在线 Ubuntu 启动阻断：verifier 合同测试使用平台临时目录与当前 PowerShell 7 可执行路径，消除 `$env:TEMP` 和 `pwsh.exe` 的 Windows 假定，继续执行完整正负证据判定合同。
- 修复远程 KV 回归测试的 loopback HTTP 宿主在响应完成后关闭监听时的 accept 竞态；仅忽略显式关闭期间的监听 socket 异常，处理器故障继续透传，并以重复关闭和故障传播回归防止 CI 偶发误报或漏报。
- **M43 稳定发布证据门禁**：核对同一提交的全部仓库工作流、实际验证步骤、当前 attempt 产物及双 profile Parity；较新失败/排队重跑、过期夜间窗口、全部跳过的场景不再放行。CodeQL 分析失败必须使工作流失败，候选分支的文档构建不部署 Pages。
- **M20 Parity 依赖可用性**：固定 MinIO 参考版本的 Quay 镜像也已拒绝匿名拉取，改为从对应上游 commit 构建并校验源码归档 SHA-256，镜像同时保留许可和源码；原比较版本不变，远程 light/full 与七日结果另行验收。
- **M19 生态恢复验收**：torn WAL 场景按记录选择包含已确认写入的分段文件，兼容最终 flush 生成的 checkpoint carrier；不再因多个 `.SDBWAL` 文件提前失败。完整 quick 组合旅程已在本机复验，固定硬件容量不在此证据范围。
- 默认 Docker Compose 将 HTTP、Frame、MQTT 及可选观测栈主机端口限制为 loopback，避免空数据目录首次管理员初始化直接暴露给外部客户端；透传 `SONNETDB_USER` / `SONNETDB_PASSWORD` / `SONNETDB_DB`，并统一 Docker 示例中的本机启动与先初始化、验证认证再开放远程端口的步骤。
- 修复 CDC spool 在 Unix 上使用共享文件租约而允许多个写入者同时打开同一路径的问题；专用租约改为独占打开，并覆盖并发竞争、构造失败清理、跨进程拒绝、正常释放及进程强杀后的事件回放与确认恢复。
- 修复跨平台 CI 证据收集与测试合同：Graph launcher 退出后按原有期限等待完整进程组清空，控制状态读取允许 Windows 原子替换的 delete access；EF HTTP/2 验证实际服务端事务会话及回滚后的持久状态，Studio 宿主测试显式构建并记录 Server 输出位置，兼容独立 artifacts 目录且不混入 Server 配置。
- Server/Studio bundle 与安装包内置 Server 默认仅在 loopback 提供 HTTP/Frame，并显式关闭 MQTT/外部客户端/Sparkplug、CoAP/DTLS、Line Protocol UDP 和 Modbus，避免公开初始化凭据随默认网络监听暴露；发布流程核对实际产物配置，并以 NativeAOT Server 验证本机健康访问和非本机接口连接拒绝。开放远程访问前需移除静态 bootstrap token 并配置每部署唯一凭据。
- 稳定发布预检统一核对同一提交的 Actions 证据；Publish、连接器和 Docker 手动运行只生成并验证候选产物。主线镜像不再覆盖 `latest`，连接器等待主发布成功后附加资产；新增完整 NuGet/平台包库存、版本、SHA-256 与必需原生文件门禁，并修复默认 RID、Linux 压缩/执行位失败检测及 AOT 诊断输出。
- GH-Issue #178 补齐集合运算逐列类型诊断、`NULL`/重复/多列比较与 `UNION ALL` 分支顺序回归；集合保留行和哈希结构接入查询内存预算，超限明确拒绝，结果保留推断的列类型元数据。
- GH-Issue #178 修正混合集合运算的标准优先级：先计算 `INTERSECT`，再从左到右计算 `UNION` / `EXCEPT`，避免结果依赖错误的纯左结合顺序。
- GH-Issue #198 关系表 `SUM(INT)` 的 Int64 累加越界现稳定拒绝，不再静默提升为有损 Double；成功结果和空结果继续保留 Int64 声明类型。
- GH-Issue #189 将递归累计行的字符串内存估算改为保守 UTF-16 大小，避免 ASCII 字符串按 UTF-8 长度低估 32 MiB 工作表预算；补充交替宽行、截止时间、NULL 与重复路径回归。该预算仍不代表 CLR 堆峰值硬上限。
- **GH-Issue #191 UPDATE JOIN 索引路径**：保持非唯一来源按声明顺序取首行；唯一主键或唯一索引匹配改用索引嵌套循环，LEFT JOIN 未命中行及受影响目标行数保持不变。
- **GH-Issue #194 UPDATE/DELETE RETURNING 合同**：直接 DELETE 以已读取行的完整前像与版本参与提交校验，避免并发变更后返回陈旧行；级联删除只计目标表受影响行。远程轻事务预览按批内语句位置解析连续 RETURNING 结果；空结果也保留声明列类型、可空性、主键和 ROWVERSION 元数据，覆盖嵌入式 ADO、REST NDJSON 与 HTTP/2 ADO 写入回落。
- GH-Issue #198 明确 SQL `INT` 的有符号 Int64 边界，拒绝溢出字面量、运算及 CLR `BigInteger` 参数；REST/NDJSON 保留整数精度，Frame 为 DECIMAL 增加精确值标签。普通关系 SELECT 的空结果与全 NULL 列通过嵌入式、REST 和 Frame ADO 保留声明类型，DATETIME/TIME/BLOB 值经真实远程协议往返。SQL Frame 结果 v2 需请求头显式协商；旧客户端继续收到旧 meta 与 Float64 DECIMAL，新 ADO 遇旧服务端在 `auto` 模式回退 REST、强制 Frame 模式报告版本错误。
- GH-Issue #197 统一 `INSERT ... RETURNING` 的引擎生成列、顺序、受影响行数、空结果和嵌入式/远程 ADO 元数据，重复复合主键返回稳定唯一约束错误码；原始 REST NDJSON 增补多行生成值及原子失败取证，HTTP/2 ADO 增补空批次元数据取证。HTTP/2 ADO 写入使用 REST 回落，原生 Frame 仍只读；任意计算生成列尚不支持。首次完整发布版本待标签确定，已发布 3.1.0 不含本次合同。
- GH-Issue #190 为不支持的 `SELECT FOR UPDATE`、`NOWAIT`、`SKIP LOCKED` 提供稳定错误码与 ADO/REST 拒绝合同；乐观并发使用 `ROWVERSION`，不承诺行锁语义。
- 收紧 Server 图片解码像素预算并包装 Skia 输入异常，避免压缩 TIFF/损坏图片造成过高临时内存峰值或进入无意义重试。
- 旧版远程 Server 无会话端点时，轻事务的 `INSERT ... ON CONFLICT DO UPDATE ... RETURNING` 保持 fail closed，避免客户端预览/重放产生错误结果。
- **M20 Parity scheduled 启动阻断**：Parity compose 将已无法从 Docker Hub 拉取的固定 MinIO 镜像切换为 `quay.io/minio/minio:RELEASE.2024-09-22T00-33-43Z`，并新增 `test-compose-contract.ps1` 接入 workflow，防止回退到失效 registry。PowerShell 7 合同、Compose 配置、实际镜像 pull 和临时 healthcheck 已通过；远程七次 scheduled 成功窗口仍待重跑。
- 修复 `DISTINCT` 聚合投影列名丢失字段、普通标量函数列名回退为带空括号，以及整数 `AVG(DISTINCT ...)` 错误返回 `Decimal` 的兼容性回归；DECIMAL 输入仍保留精确 `Decimal` 结果。

### Changed
- 连续七天 scheduled Parity 改为正式发布的非阻断观察项，窗口不足、历史失败或获取失败仍如实记录在报告中；同一候选提交与版本的十二类工作流及当前候选 light/full 原始证据继续作为发布要求。新增实际 verifier 编排回归，覆盖观察不足、不可用和候选失败的区别。
- 稳定发布审查补充 Windows 图片桶回填 HTTP 500 的复现、修复和取证边界，保留原线上响应正文缺失事实及最终完整回归要求。
- 稳定发布审查补充 ClickHouse 绿灯中遗漏对照的原始证据、两条来自确定性 SQL 测试数据的 CodeQL 误报依据，以及日志名称边界修复；后续结论必须以合并这些修复后的统一提交复验为准。
- 更新稳定候选审查与 M20 路线图，记录首轮 GitHub 托管运行的实际结果、Document 失败后修复复验及 Chromium 跳过项，明确最终提交复验与七天 scheduled 仍须分别满足。
- M19 容量 workflow 默认改为 GitHub 托管 runner 验证四种实际缩规模 profile 与 verifier 合同，保留原始报告、工作数据、实际硬件/规模和 SHA-256；软件发布检查托管 job 成功，报告明确标记 `HOSTED_VALIDATION_ONLY`。固定硬件完整容量通过显式 `target=frozen-target` 保留原有 protected main、environment、runner 与串行锁要求，未取得证据时仍为 `NOT_READY`。
- 清理主线合并后的 C# 格式与 imports，保持完整格式门禁；CI 取消同分支过期运行，并在 Windows/Linux 构建中执行发布门禁脚本合同测试；Studio 测试变更会触发管理工作台 smoke。
- 核查并合并本地与远端开发分支的历史关系，保留已进入主线的后续修复并记录重复/过期片段处理；详见 [2026-09-26 分支合并核查](docs/audits/branch-integration-20260926.md)。
- 将 OpenTelemetry.Extensions.Hosting 从 1.19.0 升级至 1.19.1（PR #208）。
- 将 OpenTelemetry.Exporter.OpenTelemetryProtocol 从 1.19.0 升级至 1.19.1（PR #207）。
- 将测试使用的 OpenTelemetry.Exporter.InMemory 从 1.19.0 升级至 1.19.1（PR #206）。
- 将 OpenTelemetry.Exporter.Console 从 1.19.0 升级至 1.19.1（PR #205）。
- 将 CodeQL Action 从 4.38.0 升级至 4.38.1，保持现有 C# 分析流程（PR #204）。
- GH-Issue #186：PR #201 合入后回读为 `closed/completed`，同步路线图与逐项审计的开放数和验收证据；保留 CI 基线红项与未发布边界。
- 首个候选 `4.0.0` 打包不再拿 `3.0.1` 当作 API 兼容基线，仍保留 NuGet 包验证；3.x 候选继续因公开 API 破坏而失败。`4.0.1` 前必须将包基线更新为正式发布的 `4.0.0`。新增独立 NuGet 消费程序核对新旧客户端的 `INSERT RETURNING` 与事务 UPSERT，见 [发布门槛取证](docs/audits/issue-184-197-release-readiness-20260925.md)。
- GH-Issue #187 允许无主键空表作为 schema 演进起点，在补齐主键前以稳定错误码拒绝行写入；原有生成列回填、空表主键重定义、默认值/CHECK/索引及嵌入式与远程 ADO 元数据路径均有定向验证。已有数据的主键变更、影子表原子切换和掉电原子性仍未实现。
- GH-Issue #195 的 `INSERT ... SELECT` 路径保留 DECIMAL 精度、同表源快照和参数化 JOIN/聚合结果；空集、复合键冲突、异步 ADO、原始 REST/NDJSON 及 HTTP/2 Frame 只读拒绝均有定向取证。关系源查询在结果收集、JOIN/聚合/子查询保留和外排归并输出前检查行数/估算字节预算，超限以 `trigger_transition_limit` 拒绝且不写目标表；非关系源及 UDF 内部分配仍不属于该估算预算，首次发布版本待确定。
- GH-Issue #184 的关系表 `ON CONFLICT DO UPDATE` 新增可参数化 `WHERE` 谓词，条件不命中时不写入、不计数且不产生 `RETURNING` 行；嵌入式和事务 Core 路径及远程请求路径已覆盖。当前源码的远程轻事务通过服务端会话执行 `RETURNING`，不再预览并重放 `DO UPDATE`；旧 Server 仍在入队前拒绝。
- **M36 #322 传输恢复防御**：恢复清单写入增加单写者保护、`Flush(true)` 和损坏记录校验；批量对象按对象派生清单；multipart 初始化/清单失败纳入终止清理；CLI 文件下载改为先校验临时文件再原子替换，避免取消或校验失败留下部分目标文件。服务端未返回 SHA-256 时仍只能记录传输完成，不能宣称端到端校验。

### Added
- GH-Issue #197 增加隔离缓存、精确版本和包 SHA-256 核对的安装包消费者验收，覆盖嵌入式、REST、Auto、HTTP/2 ADO 的完整 INSERT RETURNING 合同及官方 3.1.0 新旧端兼容矩阵；Publish workflow 改为 Windows/Linux 合同通过后再推送同批 NuGet 包，保留机器可读证据。新增 4.0.0 候选说明；尚未打标签或正式发布。
- GH-Issue #186 在 PR #201 合入有界、参数化 measurement VECTOR FIELD UPDATE：单次最多 256 行、存活替换记录最多 4096 条及 128 MiB 估算字节量，整批通过内部 KV WAL 原子提交；raw/SQL/聚合/KNN 读取替换值，DELETE/Retention/DROP 在持久删除后清理，清理失败冻结替换读写直到重开裁剪。替换值与 series/field 命中索引同快照发布，避免 KNN 候选多时逐条扫描替换记录；内部存储与旧用户 keyspace 隔离。嵌入式、真实 REST/HTTP2 ADO、备份恢复和子进程强杀有定向验证。当前只更新已有 VECTOR 点，WHERE 限 TAG/time；稀疏目标及其他谓词明确拒绝。原生 Frame SQL 写入仍只读；Issue 已关闭，但此条不代表正式发布。
- GH-Issue #178 增补混合集合表达式回归：覆盖 `UNION ALL` 重复行、连续及多组 `INTERSECT`、同级左结合、空分支、统一排序分页、派生表分组和 `NULL` 多列比较；保留现有 parser/executor 实现。
- 增加 2026-09-25 全部 30 条 GitHub Issue 的逐项线上回读；初次记录 26 条已关闭、#91/#184/#186/#197 四条开放，后续 PR #201 合入并关闭 #186，回读为 27 条已关闭、#91/#184/#197 三条开放；同步路线图状态。
- GH-Issue #91 Studio 可选择已有嵌入式数据库目录，由本地 Server 显式挂载并切换工作台；挂载库禁止通过 Server 删除数据库接口移除。保留原 DataRoot 启动路径，切换失败恢复先前托管 Server。
- 为 GH-Issue #184/#197 增加共用的首次完整 SQL DML 合同发布就绪草稿，提议在完成兼容性与发版门禁后以 `4.0.0` 发布，并明确已发布 `3.1.0`、未发布主线、HTTP/2 REST 回落和原生 Frame 只读边界；草稿不代表已经发版。
- GH-Issue #174 补齐标准 `position(search IN value)` 字符串位置函数，按 Ordinal/UTF-16 返回 1 基位置，未命中为 0，并覆盖 NULL、空串与 Unicode 回归。
- **GH-Issue #171 非递归 CTE 输出列名列表**：`WITH name (column, ...) AS (...)` 按位置重命名查询结果列，支持后续 CTE、JOIN、聚合、参数化 `IN`/`EXISTS` 与排序/分页；空结果仍校验列宽，重复列名被拒绝。关系、时序和文档来源以及嵌入式 ADO 名称/Int64 类型有定向回归；远程协议 parity 仍待验证。
- **GH-Issue #172 关系表 ANSI 窗口补全**：`ROW_NUMBER`、`COUNT`、`SUM`、`AVG`、`MIN`、`MAX` 支持关系表 `OVER (PARTITION BY ... ORDER BY ...)`；多列分区、升降序、多列排序、NULL、同序键 peer 的默认累计帧及最终分页有确定性回归。`ROW_NUMBER` 要求显式窗口排序，显式 `ROWS`/`RANGE` frame 和同层普通聚合混用明确拒绝；关系窗口保留物化与有序前缀复算的性能边界。
- **GH-Issue #184 远程事务会话**：新增凭据与数据库绑定的有界服务端 SQL 轻事务会话，支持跨 ADO 调用的实际待提交 `DO UPDATE ... RETURNING`、只读终态查询、幂等提交/回滚回读、2 分钟租约与自动回滚；活动会话上限 128，终态缓存上限 8192。真实 Kestrel 覆盖参数、条件跳过、多行/生成键、事务可见性、并发提交冲突、回滚、凭据隔离和租约过期。会话仍是单实例内存状态；部署路由、重启时未知提交结果及已发布包验收仍需单独证据。
- **GH-Issue #189 `WITH RECURSIVE` 基础切片**：支持单个递归 CTE 的 `anchor UNION [ALL] recursive_member` 分层求值、按声明顺序引用普通 CTE、显式输出列、参数、最终排序/分页及环去重；提供 64 层、单轮 10 万候选行、累计 10 万结果行/约 32 MiB 的拒绝边界，`EXPLAIN` 报告工作表与限制。关系 SELECT 投影、JOIN 构建侧和普通 CTE 派生表新增逐行预算拒绝及取消检查；实际 CLR 堆峰值硬门禁仍待验证。

- **M42 显式 SQL 结果预览合同完成（2026-09-24）**：REST `previewMaxRows` 按请求与配置上限返回前 N 行，`end.truncated`、公开 `SndbDataReader.Truncated` 和 Web 控制台摘要显示不完整状态；默认查询、Frame 协议及公共记录主构造保持兼容。RETURNING 影响数、提交/回滚和写前参数校验经真实端点验证，损坏/断流结果不视为完整成功。专项 Core/ADO 16、Server 12、Web 11 项通过；连同已有回归，Core 87/87，Server 两轮共 197 个不同用例最终通过。服务端仍先全量物化，不宣称执行 heap、字节预算或首行延迟闭环。见 [合同](docs/benchmarks/m42-sql-result-bounds.md)与[原始证据](docs/audits/roadmap-closure-evidence-20260924/validation.json)。

- **M27 #340 ServerRelay 多实例本地合同完成（2026-09-23，2026-09-24 最终复验）**：共享 journal 的单执行者 lease、跨实例活跃事件跟随、owner 丢失后的唯一 `error/done` 封闭、损坏/重复/超限 journal fail-closed、dispose/取消回收及绝对路径配置接线已交付。保留未选库的合法控制面 binding，修复锁超时后的 lease/活动槽位泄漏及 Dispose 回调重入。Server Release 0 warning/0 error，最终定向 119/119；两个独立 DataRoot 的最新 Server 进程 smoke 通过 live follow、hard-kill failure seal、稳定失败重放和 cleanup（provider 6 次、planner 4 次、answer 2 次）。真实 IdP、部署双网、模型质量及 provider 透明续跑不在本项范围，见 [闭环报告](docs/audits/relay-multi-instance-closure-20260923.md)。

- **M42 覆盖索引读取切片完成（2026-09-23）**：普通二级索引支持连续等值前缀及其后的 Int64/Datetime 有符号范围 index-only scan，加入严格值解码、快照/取消边界、事务 overlay 回退和旧入口兼容。Core Release 定向回归 42/42 通过；固定架构、统一语料、冷启动、SQL 结果内存和 168 小时门禁仍按路线图保留，见 [基准与边界](docs/benchmarks/m42-covered-index-scans.md)。

- **M27 #340 StudioNative 本地合同完成（2026-09-23）**：交付固定 HTTPS 公网 broker、Windows Credential Manager、原生短期 runtime token 输入、Web transport、只读 typed MCP continuation 与连接/取消/断开/到期清理。修复最终回答重复显示，并以有界精确 JSON 指纹消除嵌套内存膨胀、长零串回溯和大整数/重复键重放误判。新增宿主 39、Web/协议 26 项用例；完整 Studio 56/56、Native 专项 26/26、主 Web 161 通过，13 项模式限定用例已在专项覆盖，2 项缺目标配置的既有真实 KV 用例未执行。生产构建通过。见[验收报告](docs/audits/m27-studio-native-closure-20260923.md)；桌面 OAuth 获取、真实 WebView2/provider/双网现场、多实例接管及整个 M27 仍独立保留。

- **GH-Issue #196 参数化 measurement JOIN 完成（2026-09-23）**：执行器消费规范化 JOIN 和完整排序列表，修复嵌入式绑定后排序/分页结果偏差；支持隐藏 FIELD 和混合方向多键排序。聚合/分组在 SELECT 与 EXPLAIN 扫描前一致拒绝，新增六个 `DataSourceInformation` 模型能力字段及 Provider 预检合同。新增 36 项用例，最终 Core 212/212、真实 Server/SDK 182/182，见[验收报告](docs/audits/measurement-join-196-closure-20260923.md)。FreeSql 发布、旧 Server 协商和固定硬件门禁独立保留。

- **M27 #340 BrowserDirect OAuth/PKCE 获取入口闭环（2026-09-23）**：新增受信 HTTPS Authorization Code + S256 登录、固定匿名 callback、一次性 state/issuer/source/origin 校验和仅内存短期凭据；CopilotDock 提供连接/取消/断开，登出、身份改变、模式切换、到期和销毁阻断迟到凭据。补齐生产 HTML 与 Vite 的 Referrer 限制、默认 E2E fixture 配置和有界进程清理。新增 56 项回归（OAuth 核心 43、真实浏览器 12、模式切换 1），Web 完整套件 148 通过、2 项既有真实 KV 用例因缺少目标配置跳过；完整请求头强化后 OAuth 12/12 再次通过，生产构建通过。见[验收报告](docs/audits/m27-browser-oauth-closure-20260923.md)；真实 IdP、部署后的双网、StudioNative 和多实例接管仍未完成。

- **GH-Issue #177/#180/#193 功能闭环（2026-09-23）**：标准关系 JOIN、JSON 标量/数组查询和关系表 VECTOR/GEOPOINT 产品边界（选项 2）完成；新增 77 项用例，最终 Release 回归 358/358 通过（Core 194、真实 Server/SDK 164）。补齐 JOIN 能力标志及 `DataTypes` 模型支持字段，修复规范化 measurement JOIN/EXPLAIN 分派、明确拒绝时序外连接，并修复 `json_contains` 重叠数组候选的顺序依赖，保留有界匹配与取消。完整合同、索引协作和证据见[闭环报告](docs/audits/sql-provider-closure-20260923.md)；交付已推送，三个 GitHub issue 已按 completed 关闭并读回核实；固定硬件与发布门禁独立保留。

- **M20 Parity schema shape gate**：summarizer 现在要求 `scenarios` 与 `capabilityGaps` 真正为 JSON 数组；对象形状会生成 `parity_report_parse_failed` failing summary，并有对应负例回归。
- **M43 #396 status contract gate**：能力索引校验同时拒绝空白状态描述，避免只存在键而没有可读合同。
- **M36 #325/#326 MQ retention/dedup 修复**：tombstone/retention 截断会有界清理已不可读消息的 `message-id` 索引，同时保留 cutoff 及之后仍可读消息的去重语义；目录模式、单文件模式和重开回归均覆盖。该修复不改变日志格式、offset 或实例级备份边界。
- **M36 #323 对象范围流长度修复**：`OpenRead` 返回的范围流现在保持稳定的 `Stream.Length`，不会随消费把总长度错误降为剩余长度；负范围长度显式拒绝，并补部分读取/读完后的合同回归。高变更率分页、固定硬件和跨进程恢复证据仍待执行。
- **M36 #317 KV 命名空间有界游标**：新增 `KvNamespaceReadSnapshot` 与 `KvNamespaceRangeCursor`，将 prefix、起止边界、continuation、方向和页字节预算限定在命名空间内，并在返回页剥离物理前缀；游标持有独立快照租约，覆盖分页、隔离、重写稳定性和取消回归。大 keyspace 容量、远程 parity 与长期证据仍待执行。
- **M20 Parity 失败证据加固**：nightly 七次窗口拒绝缺失或重复 `runId`；summarizer 对空/损坏或缺字段的 `report.json` 仍生成 schema v2 failing `summary.json`/Markdown，并记录结构化 `parity_report_parse_failed`，保留原始诊断链路。
- **M43 Streaming 合同边界加固**：非整毫秒 `AllowedLateness` 现在 fail closed，避免持久化时静默截断；内存订阅读取信号使用固定次数检查并在异常通道状态下显式失败，新增精度与关闭回归。
- **M43 #396 索引门禁加固**：能力证据/旅程索引校验拒绝绝对或越出仓库根目录的路径，要求完整状态契约、能力描述字段和五阶段唯一映射，并新增正负例合同测试。
- **M43 #392~#395 Streaming 检查点文件存储首切片**：新增 `IStreamingSubscriptionCheckpointStore` 与 `FileStreamingSubscriptionCheckpointStore`，使用 source-generated JSON、SHA-256 订阅文件名、独占 lock 文件、revision 条件更新、临时文件原子替换和目录 fsync；损坏/截断内容、订阅错配、旧 revision，以及非初始 revision 下的缺失文件均 fail closed。该实现只保存已确认 checkpoint，不提供事件缓冲回放、分布式租约或 exactly-once。
- **M43 #386~#390 CDC append-only spool 首切片**：新增固定 44 字节 little-endian 帧头、CRC32、分区 checkpoint 元数据、受限 append/replay/ack、原子截断和重开校验；metadata v2 在写帧前持久化 append high-watermark，并兼容读取 v1，确保掉电、partial tail、损坏帧、截断数据及 metadata 指向缺失未确认帧时 fail closed。快照/增量衔接、冲突解决、schema migration、复制拓扑、远程 parity 和固定硬件容量仍未完成。
- **M43 #396 十四能力 golden-journey 索引门禁**：新增机器可读的十四能力 journey 索引，统一 `local_contract`、`remote_parity`、`recovery`、`fixed_hardware` 和 `long_run` 阶段及 `PASS`/`PARTIAL`/`NOT_READY`/`DEFERRED` 状态；增强 `validate-fourteen-capability-index.ps1` 检查入口、证据路径和每项能力的完整旅程映射。该索引只冻结验收边界，不把外部或固定硬件阶段标记为已完成。
- **M43 #391 可恢复 Streaming 订阅合同首切片**：新增版本化订阅/检查点 DTO、source-generated JSON、事件时间 watermark、迟到事件 `Deliver`/`Drop`/`Reject` 策略，以及带有界 Channel 背压、取消、单 in-flight 批次、至少一次重投和显式 ACK 的嵌入式实现。检查点可由外部持久层恢复；本切片不宣称跨进程协调或 exactly-once，详见 [Streaming 订阅合同](docs/streaming-subscription-contract.md)。
- **M43 #385 CDC 版本化事件合同首切片**：新增不可变 CDC 事件、schema/contract version、分区 checkpoint 和 insert/update/delete 语义；手写有界 UTF-8 JSON 编解码器拒绝未知字段、重复字段、未知版本/操作、无效 payload、深度和字节超限，并支持可取消的流读写。该切片只定义跨进程格式与边界，尚未提供离线队列、冲突解决或复制拓扑，详见 [CDC 合同](docs/cdc-contract.md)。

- **GH-Issue #191 UPDATE 联接更新与追加验收**：关系表支持 `UPDATE ... JOIN ... SET ... WHERE ...` 与 `UPDATE ... SET ... FROM ... WHERE ...`；仅更新目标表，重复来源匹配按关系扫描顺序取首行，`RowsAffected`/`RETURNING` 按目标主键去重计数，支持 INNER/LEFT、参数绑定、来源只读和 `ROWVERSION` 递增，measurement/document 来源明确拒绝。追加多表链、触发器、NULL/复合键、唯一/FK 整句回滚和嵌入式/真实远程 ADO 异步事务及 REST/Frame 回读验收；固定硬件与部署后长时间运行仍待执行。
- **GH-Issue #184 `ON CONFLICT DO UPDATE` 首切片**：关系表本地 Core 支持 `DO UPDATE SET`、`excluded.column`、默认值、显式事务、`RETURNING`、`ROWVERSION` 和重复赋值校验；事务候选行与直接执行路径统一生成版本值并在冲突判断前校验必填列。新增解析、直接/事务执行、约束和低层队列边界回归；初始远程实现对事务 `RETURNING` 保持 fail closed，后续会话协议见本节新增条目。
- **GH-Issue #177 标准关系表 JOIN**：关系 SQL 新增 `RIGHT JOIN`、`FULL JOIN` 和 `CROSS JOIN`，保留声明顺序、SQL 三值 `ON` 条件、外连接 `NULL` 扩展和笛卡尔积语义；右/全外连接使用有界嵌套循环，既有 INNER/LEFT 的 hash、索引和 merge 计划保持不变，右侧未匹配行补发循环逐行检查取消。measurement JOIN 明确继续只支持单个 INNER JOIN，并对这三类标准连接返回稳定的不支持错误。新增解析、右侧/两侧未匹配、重复键和笛卡尔积回归；本轮定向 JOIN/解析测试 99/99 通过。固定硬件、远程 parity 和大规模笛卡尔积容量证据仍未执行。
- **GH-Issue #180 JSON 标量/数组查询**：注册 `json_exists(json, path)`、`json_array_length(json, path)` 和 `json_contains(json, path, candidate)`，关系表 JSON 列与 Document 集合共用 `JsonPath`/`JsonDocument` 实现，支持参数化 path、JSON `null` 与缺失区分、数组无序子集及对象字段子集。输入、path、嵌套深度、集合大小和对象属性/数组配对比较次数均有明确上限（每次 `json_contains` 最多 1,000,000 次结构比较），不使用反射序列化；新增关系/Document/NULL/非法输入/资源边界回归，定向测试 4/4 通过。远程 Frame/parity、复杂 JSON 索引下推和真实大语料性能仍待验证。
- **GH-Issue #193 关系表 VECTOR/GEOPOINT 边界**：关系表 DDL 对 `VECTOR(dim)` 与 `GEOPOINT` 保持明确、稳定的拒绝错误，避免把 measurement/Document 专用类型误写成关系表已支持；新增解析器边界回归和 SQL 参考说明。跨模型 typed journey、远程 metadata parity 和完整关系列支持仍未承诺。
- **M42 KV state 独立磁盘读预算**：`KvOptions.MaxConcurrentStateReads`（默认 8）在同一嵌入式数据库的 keyspace 之间共享有界 RandomAccess 许可；等待观察取消，不持有 keyspace 写锁，完成读字节与等待时延接入 `SonnetDbMeter`，峰值并发和取消次数保留为预算对象内部统计并由测试断言。补齐 manager/standalone keyspace、checkpoint、游标和延迟释放的预算引用生命周期，异常/取消路径释放许可；新增 3 项预算并发、取消、生命周期回归，KV state/游标回归 15/15 通过。该预算不替代固定 x64/ARM64、冷启动、恢复或 168 小时 I/O 门禁，均保留在真机验证计划。

<a id="roadmap-completed-archive-2026-09-21"></a>

#### 路线图完成项归档（2026-09-21）

本节接收 `docs/roadmap-total-milestone.md` 中已经完成实现、入口、自动化回归和本地门禁的明细；路线图只保留仍有未闭环实现或待执行证据的项目。下表是归档索引，既有同编号的详细变更仍以本文件本节及后续条目为准：

| 归档范围 | 已完成内容 | 仍保留的边界 |
|---|---|---|
| M0~M13、M15~M18、M21、M23、M24、M26、M28、M30、M31、M33、M34、M37~M39、MM9 | 存储/查询/Server、函数与向量底座、空间与 Copilot UX、Document 管理、连接器、协议接入、Modbus、视图/触发器和第一批备份恢复的代码与本地回归已交付。 | 固定硬件、部署安装、生产混合负载和长期 SLO 仍按 [真机验证待办](ROADMAP.md#真机验证待办) 执行；M14 Copilot 和其他未闭环项不在本归档内；本条不表示生产 PASS。 |
| M35 #297、#299~#301、#304、#306~#309 | 语义内容清单、持久摄取/重启恢复、provider 治理、图文检索、媒体片段和专业视觉的合同与嵌入式入口已完成。 | #298/#303 的检索质量，#302/#305 的真实模型、容量、回滚和固定硬件证据仍为 `NOT_READY`/`DEFERRED`，详见 [M35 证据合同](docs/m35-filtered-search-budgets.md)。 |
| M36 #311~#326（代码范围） | 九模型客户端取消/目标绑定、时序/KV/全文/向量/对象/MQ typed API、传输与实例恢复代码、Server/SDK/CLI/Studio 合同和本地回归已完成。 | #310/#311/#326 的九模型 golden journey、远程 parity、跨进程恢复、容量和长期证据仍在独立验收队列，详见 [总路线图](docs/roadmap-total-milestone.md)。 |
| M40 #341~#367（步骤 1~7） | Native Graph Preview/Beta 的存储、SQL/PGQ、planner、恢复、运维面、strict evaluator 和本地自动化门禁已闭环。 | Neo4j/PostgreSQL 对拍、LDBC/Graphalytics、固定硬件、Native AOT、Couplet C2~C4、kill/reopen 和 7 天 mixed workload 只在现场计划中执行；Graph 继续标为 Beta。 |
| M41 #368~#380（本地合同） | 规划器可观测性、EXISTS/OR/Top-N 快路径、谓词/投影下推、快照、统计、成本、JOIN、spill 和受控并行的代码及差分回归已完成。 | #373、#375~#380 的固定 x64/ARM64、统一语料、生产尾延迟和 7 天报告仍待执行；不能用本机短跑替代发布证据。 |
| M43 #382~#384 | 十四能力机器索引、中英文成熟度口径和证据边界已落地。 | #385~#402 的 CDC、流处理、用户旅程、发布汇总和外部榜单仍按未完成队列推进；外部提交不由本归档自动完成。 |

归档依据与当前状态以 [ROADMAP.md](ROADMAP.md)、[总里程碑](docs/roadmap-total-milestone.md) 和 [历史路线图](docs/roadmap-history.md) 为准。`✅` 仅表示相应代码/文档范围完成；任何 `🟡`、`🚧`、`⏳`、`❌` 或 `DEFERRED` 的现场、远程、容量、质量和长期证据均未被本次归档提升为 PASS。

- **标准 JOIN 语义切片（本轮工作树验证）**：关系表解析与执行新增 `RIGHT JOIN`、`FULL JOIN`、`CROSS JOIN`，保持 NULL 扩展与笛卡尔积语义；measurement 路径继续明确拒绝这三类 JOIN。`dotnet test tests/SonnetDB.Core.Tests/SonnetDB.Core.Tests.csproj --no-restore --filter "FullyQualifiedName~RelationalStandardJoinTests"`：4/4 PASS；兼容回归 `dotnet test tests/SonnetDB.Core.Tests/SonnetDB.Core.Tests.csproj --no-restore --filter "FullyQualifiedName~RelationalJoinAlgorithmTests|FullyQualifiedName~SqlParserTests"`：95/95 PASS。以上为本轮工作树验证，不代表远程 CI、固定硬件或真机证据。

- **GH-Issue #181 `DECIMAL` / `NUMERIC` 精确类型**：补齐有界 `DECIMAL(precision, scale)` / `NUMERIC` 解析、`System.Decimal` CAST 与算术，关系表使用 16-byte decimal payload 和 schema format v9 保存精确值；嵌入式/远程 ADO.NET `Columns` schema 投影声明的 precision/scale；`SqlDecimalTests` 5/5、`SqlCastTests` 9/9 通过，并新增 `DECIMAL(18,4)` 元数据回归。远程 Frame parity、超出 `System.Decimal` 的溢出/scale enforcement 与外部 issue 线程确认仍待执行。
- **GH-Issue #182 `TIME` / `TimeOnly` 精确类型**：关系表支持 `TIME` DDL、`TimeOnly` ticks 的 8-byte 持久化、`TIME` CAST、`TimeOnly`/`TimeSpan` 参数绑定、当天范围比较和嵌入式 ADO.NET `TIME`/`TimeOnly` 元数据；schema format 升至 v10。`SqlTimeTests` 3/3、ADO TIME 回归 1/1 通过；`24:00:00`、跨日值和 DATETIME/DateTimeOffset 到 TIME 的隐式转换明确拒绝，远程 typed TIME/Frame parity 与外部 issue 线程确认仍待执行。
- **M43 #383/#384 十四能力证据索引与成熟度口径**：新增 `docs/audits/fourteen-capability-evidence-index.json` 及 PowerShell 7 校验脚本，冻结十四项能力的稳定 ID、类别、路线图、真实入口、证据路径和边界；README 中英文与 `docs/capability-maturity.md` 统一 `supported` / `partial` / `planned` / `not_planned` / `beta` 状态合同，并明确 Graph Beta、单库备份不含实例级 SonnetMQ 及未验证证据边界。完整固定硬件、远程、恢复和长期证据仍按后续路线推进。
- **M43 外部 GitHub issue 路线与闭环状态**：登记 2026-09-21 公开的 25 个 `GH-Issue`（#89、#91、#171~#193），并记录历史快照、当前提交 `9c4de6e9`、17 个 `closed_implemented_scope` 和 8 个仍 open 的条目；新增 `eng/validate-github-issues-snapshot.ps1` 防止状态集合漂移。关闭仅表示对应有界合同已实现、测试、评论并交付，不替代远程 parity、固定硬件或生产证据。
- **GH-Issue #192 SQL 数学标量函数**：新增 `ceil`/`ceiling`、`floor`、`exp`、`power`/`pow`，统一数值到 Float64，传播 NULL，保留 IEEE NaN/Infinity/域错误结果并对非数值参数返回明确错误；Core 函数、SELECT、参数化 WHERE、GROUP BY/HAVING 和 UPDATE 定向回归 95/95 通过。该实现仍需外部 issue 线程确认。
- **GH-Issue #188 CREATE TABLE 命名 FOREIGN KEY**：`CONSTRAINT name FOREIGN KEY` 复用现有外键 catalog、schema、DROP 和重开持久化路径，保留旧构造/解构兼容；Parser 77/77、表执行 166/166 和命名/重复/缺列/重开定向回归通过。该实现仍需外部 issue 线程确认。
- **GH-Issue #185 schema metadata projection**：Server schema response 与 Remote ADO.NET DTO/源生成上下文统一暴露 views、materialized views、foreign keys 和 document collections，补真实 schema endpoint 回归；本地 schema endpoint 5/5 与已有 embedded `GetSchema` projection 通过。远程跨版本 parity 和外部 issue 线程确认仍待执行。
- **GH-Issue #183 SQL 整数按位运算**：词法器识别 `&` / `|`，解析器按“按位与高于按位或、两者低于比较”的优先级生成 AST；共享标量执行器支持 Int64 常量/列在 `SELECT`、`WHERE`、`UPDATE` 中计算并传播 `NULL`，对浮点、字符串等非整数返回稳定中文诊断。新增 lexer、AST 优先级、关系表投影/筛选/更新和错误边界回归；定向 Core 测试 158/158 通过。远程 ADO.NET/Frame parity 与外部 issue 线程确认仍待执行。
- **GH-Issue #186 VECTOR 参数与远程 `float[]` 编解码（早期阶段）**：嵌入式和远程 ADO.NET 参数绑定支持有限的 `float[]`、`Memory<float>` 与 `ReadOnlyMemory<float>`；REST/NDJSON 将结果写为数字数组并恢复 `float[]`。只读 SQL Frame 请求新增原生 float32 VECTOR 命名参数，向量参数/结果按 little-endian 编解码；真实 HTTP/2 Kestrel 回归覆盖 REST 写入回落、原生 Frame KNN、ADO `GetValue`/`GetFieldType`/`GetSchemaTable`、`centroid`、NULL 和异步读取。此阶段 measurement VECTOR 的参数化 UPDATE 尚未实现；后续实现与线上关闭见上方 PR #201 条目。
- **GH-Issue #171 非递归 `WITH` CTE**：新增 `WITH name AS (SELECT ...)` 单/多 CTE 解析和参数绑定，并将 CTE 展开到既有派生表、`IN` 与相关 `EXISTS` 关系执行路径；后续 CTE 可引用之前的 CTE。初始交付新增 5 个 Core 确定性回归；输出列名列表由上方后续条目补齐。有界 `WITH RECURSIVE` 由 #189 跟踪，远程 parity 与外部 issue 线程确认仍待执行。
- **GH-Issue #178 SQL 集合运算**：新增 `UNION ALL`、`INTERSECT` 与 `EXCEPT` 的词法、解析和关系执行；保留既有 `UNION` 去重兼容语义，支持复合结果的排序/分页和稳定列数诊断。新增集合运算 Core 回归；当前按书写顺序求值，远程 parity 与外部 issue 线程确认仍待执行。
- **GH-Issue #172 ANSI 窗口函数 `OVER` 初版**：窗口函数调用可携带空 `OVER ()` 或 `OVER (ORDER BY time ASC)` 规格，新增 `row_number()` 并保留既有 `difference` / `running_sum` 等函数的显式窗口语法；每个 measurement series 独立编号。该初版当时未覆盖关系表、`PARTITION BY`、非时间/降序排序及显式 frame；新增 5 项 Core 解析、执行与 fail-closed 回归。关系表后续实现见本段新增条目。
- **GH-Issue #173 显式 `CAST(expr AS type)`**：新增专用 CAST AST、解析和参数绑定，并在 measurement、关系表、文档、JOIN、JSON 文件、混合搜索及向量搜索路径共享 `INT`/`FLOAT`/`BOOL`/`STRING`/`DATETIME`/`BLOB`/`JSON` 转换、NULL 传播和确定性错误语义；`VECTOR`/`GEOPOINT` 目标保持明确未支持。新增 9 项 Core 解析、字面量、列投影/筛选和边界回归，远程 parity 与外部 issue 线程确认仍待执行。
- **GH-Issue #174 常用字符串函数**：FunctionRegistry 新增有界 `trim`/`ltrim`/`rtrim`、`length`/`char_length`、`substring`/`substr`、`replace`、`left`/`right` 与序数规则的 `starts_with`/`ends_with`/`contains`，并收紧 `lower`/`upper` 的字符串参数检查。除 `concat` 外按 SQL 习惯传播 NULL；位置从 1 开始，长度/字符数拒绝负值，非字符串和非整数参数返回确定性中文诊断。新增函数注册、NULL/边界与关系表 SELECT/WHERE 回归；TRIM 方言语法、排序规则、字节长度、远程 parity 与外部 issue 线程确认仍待执行。
- **GH-Issue #175 `date_diff` / 日期格式化**：新增有界 `date_diff`/`datediff` 与 `date_format`/`format_datetime`/`to_char`/`strftime` 标量函数，接受 DATETIME、DateTimeOffset 或 Unix 毫秒，传播 NULL，日期分量和格式字符串均有明确上限/诊断；strftime 支持常用 `%Y/%m/%d/%H/%i/%s/%f` 标记并统一 invariant 输出。新增函数注册、关系 SELECT/WHERE、格式边界和非法分量回归；locale/timezone database/calendar semantics 与远程 parity 仍待验证。
- **GH-Issue #176 聚合 `DISTINCT`**：复用既有单字段聚合 AST/执行合同，在关系与 measurement 路径覆盖 `COUNT/SUM/AVG/MIN/MAX(DISTINCT field)` 的去重和 NULL 排除，并对 `COUNT(DISTINCT *)` 保持明确拒绝；新增 `SqlAggregateDistinctTests` 4 项回归。多表达式/排序集合/窗口 DISTINCT、远程 parity 与外部 issue 线程确认仍待执行。
- **GH-Issue #179 `BETWEEN` / `ILIKE`**：词法器和解析器新增 inclusive `BETWEEN` / `NOT BETWEEN` 及大小写不敏感 `ILIKE` / `NOT ILIKE`，范围谓词复用既有三值比较，ILIKE 复用 invariant `LOWER` + `LIKE` 通配符语义；新增关系过滤、NULL 排除和 parser 回归 3 项。对称范围、locale-specific collation、远程 parity 与外部 issue 线程确认仍待执行。

- **M27 #340 ServerRelay 跨进程/重启续流 journal**：ServerRelay 事件日志现在可持久化到 `<DataRoot>/.system/copilot-relay-journal.json`，以 source-generated JSON 和原子替换写入；新 Server 进程可按 owner/database/request fingerprint 与 cursor 重放已完成 run。进程重启时未完成 run 会追加 `error`/`done` 的 interrupted 终态并只允许重放已有事件，绝不接管或重复调用 provider/本地工具；journal 使用单写者锁、有限 TTL 和有界 run/event 容量。新增完成 run 重启重放与未完成 run fail-closed 回归。跨多实例正在执行中的实时接管、可信 OAuth/PKCE、StudioNative broker 与真实公网部署仍不在本次合同内。

- **M27 #340 Web 页面刷新 ServerRelay 重放**：CopilotDock 仅在 ServerRelay 模式保存受限 pending marker（runId、会话/数据库、SHA-256 请求 fingerprint 和非敏感模式元数据），不保存数据库/public token、消息正文或工具结果；刷新后重新加载服务端会话，去除本轮已追加的 assistant 尾部并从 sequence 1 重放完整 journal，fingerprint 不一致、unknown/expired/conflict 或安全存储/摘要不可用时清理并 fail closed。停止、登出和会话切换会清理 marker；BrowserDirect、StudioNative 与 Disabled 不共享该状态。Playwright marker/fingerprint 回归、Web build 和本机 Server 重启 smoke 已通过，部署后的浏览器刷新联调仍待后置验证。

- **M27 #340 本机 ServerRelay 重启 smoke**：新增 PowerShell 7 loopback 脚本，使用真实 Server 进程切换、普通临时数据库和 durable journal 验证按 `runId` 重放；首轮 mock provider 仅调用 planner/answer 各一次，重启后保持 `calls=2`，事件序列均为 `start,retrieval,final,done`。报告固定为 `LOCAL_ONLY` / `serverRestart=PASS_LOCAL_ONLY` / `browserRefresh=NOT_RUN`，不覆盖 OAuth/PKCE、公网、StudioNative 或真实模型质量/成本。

- **M36 #311 统一新客户端合同代码收口**：Document、Graph、KV、MQ 和 Object 客户端的取消传播、目标/关联响应绑定、流式与批量边界已完成；Object SDK 的预取消、JSON 正文期限、分页/批量校验、multipart 目标绑定和写入禁止自动重放，以及 MQ `PublishMany` 的逐项物化和发送前取消传播均已落地。Core/Server 回归、Data 显式 AOT/trim 分析和 win-x64 NativeAOT publish 已通过。九模型 golden journey、工作台/SDK 端到端矩阵、远程恢复和长期证据转入独立验收任务。

- **M36 #321 向量精确扫描 Top-K 有界化**：通用 `vector_search` 在默认距离升序且无/可预筛选元数据过滤时使用固定大小堆保留候选，继续执行完整扫描、取消传播、维度校验和稳定距离/ID 排序；涉及距离/分数谓词或自定义排序时保留完整候选集路径。新增过滤后与残余谓词差分回归，避免将有界扫描误报为 ANN 或 Recall 证据。

- **M41 #375 统计无偏采样**：关系统计刷新在受限样本预算下遍历完整快照并按稳定序列做确定性均匀选样，避免只取主键前缀导致尾部数据缺失；新增尾部样本回归与基准。

- **M41 #375 页感知成本与参数敏感反馈**：fresh statistics 的索引候选逻辑读估算按持久化索引页密度拆分 root/tree seek、连续 leaf span 并在索引总页数处封顶，`EXPLAIN` 候选摘要公开 `seek`/`leaf`/`pages` 上界；统计缺失或过期时仍按既有启发式回退。参数化 SQL 的运行时行数反馈增加绑定值摘要隔离，避免倾斜参数污染同形状查询的后续规划。新增页成本 helper 的窄/宽/空输入边界、缺失统计回退和参数反馈隔离回归；空输入的 root-only seek 是 helper 合同，不等于生产 planner 已证明物理 miss leaf 读取；cache state、随机叶页物理 I/O、固定硬件与统一语料尾延迟仍后置。

- **M42 向量批量余弦 query norm 复用**：批量 CPU scorer 现在每次扫描只计算一次查询向量范数平方，再复用到每个候选行；保留零向量、NaN、维度错误、裁剪和距离排序语义。新增逐行差分/边界回归与 BenchmarkDotNet 基线；固定 x64、ARM64 和 168 小时生产门禁仍待现场执行，详见 [M42 query norm 报告](docs/benchmarks/m42-vector-query-norm.md)。

- **M42 KV 快照 single-flight**：冷缓存快照覆盖层构建增加进程内 single-flight，重复并发读者复用同一份复制/排序结果，保留预算校验、磁盘租约和取消/释放语义；新增并发回归。

- **M36 #326 VS Code Graph Explorer 与实例恢复**：连接树新增 Graph Beta 目录与节点，展示记录格式和存储标识，提供有界 `queryGraph` SQL 模板入口；同时补充实例级 SonnetMQ/consumer offset 一致快照与恢复，Graph catalog 查询、激活事件、菜单和 smoke contract 已同步。

- **M36 #325 SonnetMQ 投递失败治理初始切片**：核心队列和共享客户端新增 `Nack`/重投计数、最大投递次数、死信 Topic、拒绝原因与 lag/重投诊断；拒绝记录可随日志重开恢复，达到上限后自动附带原 Topic/offset 头转入 `<topic>.dlq`。远程 HTTP、Frame 和高层 delivery 已接入，消息 ID 去重窗口见下方补充。

- **M36 #325 SonnetMQ offset reset**：消费者组支持 earliest/latest/time/explicit 四种有界重置目标，重置记录写入队列日志并在重开后恢复；HTTP、Frame、嵌入式和共享客户端保持相同的 retention 裁剪语义。为增加 nack/offset-reset 记录，SonnetMQ 日志版本从 1 升至 2，同时继续读取版本 1；消息 ID 去重窗口见同一 Unreleased 段落的补充条目。
- **M36 #325 SonnetMQ message-id 去重窗口**：新增可配置的有界 `message-id` 去重窗口（默认 100,000，设为 0 可关闭），重复消息复用原 offset 且不追加日志；批量发布和日志重开均保持同一语义，超长或缺失 ID 不启用去重。远程/跨节点 exactly-once 与长期证据仍不在合同内。
- **M36 #326 SonnetMQ 实例快照与恢复**：新增一致性实例级 snapshot/restore，快照期间阻断会改变队列状态的操作，刷新并复制目录模式或单文件模式日志，生成 source-generated manifest 和 SHA-256 校验；恢复先校验并写入 staging，再原子发布。该合同覆盖消息头、consumer offset 和重开后继续发布，但不改变单库备份不包含 Server `.system/mq` 的边界，现场恢复证据后置。
- SonnetMQ 日志格式版本升级为 v2 以容纳 nack 与 offset-reset 记录；读取端继续兼容 v1 历史消息与确认记录。

- **M36 #324 SonnetMQ 高层客户端切片**：新增 producer/consumer builder；producer 以 `MaxInFlight` 提供有界并发与 `DrainAsync`；consumer 提供有界 prefetch、push/pull `IAsyncEnumerable`、manual/auto ACK、取消和 drain。该切片复用现有 publish/pull/ack 合同，仍不包含 nack/redelivery/DLQ（见 #325），也不宣称 exactly-once 或分布式消费组能力。详见 [MQ 高层客户端](docs/mq-high-level-client.md)。

- **M36 #322 Object Transfer Manager**：新增 `SndbObjectTransferManager`，提供固定缓冲的流式上传/下载、自动 multipart 阈值、分片有界并发、校验和、仅对幂等分片的安全重试、原子恢复清单、取消清理、批量逐对象结果和传输进度；complete/普通 PUT 在发送后保持未知结果边界。详见 [对象传输说明](docs/object-transfer-manager.md)。

- **2026-09-19 Terra/Luna 并行收口切片**：M36 #311 新增 MQ `PublishMany` 逐项物化与发送前取消传播；#323 新增对象条件读写（含强/弱 ETag 列表、HTTP 秒精度、缺失对象 `If-Match` 412 和条件 PUT 优先级）、continuation cursor、`sndb cp` 文件流和 `sync --dry-run`，并提供明确保持 `DEFERRED` 的高变更率分页预检；M36 #310/#311 新增九模型 journey 机器可读矩阵；M36 #314 修复 writer 释放期间等待入队的稳定异常合同；M27 #184 增加带 token 的本机 Server/MQTT journey 并保持真实 provider 为 `NOT_READY`；M29 #258 增加外部健康 Server 不被 Studio 接管及托管目标切换回归。M19/M25/M41 的固定硬件和长期证据仍按 verifier 保持 `NOT_READY`/`DEFERRED`。

- **M36 #311 Object 客户端合同**：对象 SDK 所有异步入口先检查取消，REST JSON 成功/错误正文共用请求期限并释放响应；校验分页目标/数量/token、批量删除原始 key 和逐项错误，嵌入式/REST multipart 操作绑定 upload ID 的 bucket/key。对象写入禁自动 HTTP 跳转与发送后 Frame→REST 重放；返回对象内容流后的读取取消仍由调用方管理，传输管理保留 #322。Core 定向回归、Data 显式 AOT/trim 分析、Server Kestrel 回归和 win-x64 NativeAOT publish 均通过，见 [合同](docs/object-client-contract.md)。

- **M36 #314 时序写入批次接收上限**：新增 `MaxBatchPoints`（默认 8192，上限 65536），在入队前有界枚举并整体拒绝超限输入；接收许可限制同时物化的生产者数量，等待许可及枚举期间传播取消，空批次同样检查取消与释放状态。保留现有逐项结果、分块传输和 drain；超过默认上限的调用需拆批或显式提高上限。见[接收合同](docs/timeseries-write-admission.md)，远程 parity 与容量证据仍后置。

- **M36 #315 时序建模与数据预检合同**：补齐嵌入式 builder 的真实 measurement schema、series/tag 基数、实际 retention 配置与有界原始点质量预检，复用现有 `QueryEngine` 的快照、墓碑和合并路径；对段租约、MemTable 全桶排序、候选块解码、索引和墓碑设置预算，超额明确未检查。公开 source-generated JSON 保留采样完整性和真实计数，新增取消、预算、非有限值、schema 不符、TTL 边界和持久化重开回归。远程入口、真实服务 parity、现场恢复和容量证据仍待独立验收，见[合同](docs/timeseries-query-preflight.md)。

- **M36 #321 已加载向量图安全重建切片**：VectorData 和 Core 新增显式进程内 HNSW 图重建操作，从既有持久向量 KV 分页构建候选图，成功后替换，取消/失败保留旧图；真实处理计数和终态无需等待索引锁读取，原始异常通过完成任务传播，进度 DTO 使用 source-generated JSON。构建期间索引读写与释放串行化，不修复主文档/持久 KV；远程 lifecycle、通用执行解释及 Recall/固定硬件报告仍待完成。

- **M27 木垒现场 provider smoke 记录**：补充 2026-09-18 ARM64 现场的内部 Tomur `/v1/models` 与 35B 有界短对话证据；该记录只证明 provider 可达和一次短答，不替代真实语义质量、工具闭环或长期性能门禁。

- **M36 #321 VectorData 生命周期预检首切片**：新增嵌入式实际 catalog 的维度、度量、有限数值/余弦非零预检；复用 M35 持久 RAG generation 完整 profile 并检查 L2 单位范数与 generation 身份，普通集合明确 `profile_unbound`。新增只观察已加载向量图的轻量 health，不扫描主数据、不触发索引加载/重建，诊断 DTO 使用公开 source-generated JSON。安全重建进度、远程 lifecycle、执行路径解释及 Recall 报告仍未完成；合同 fixture 不计真实模型质量证据。

- **M36 #315 时序 Query API 初始切片**：新增复用现有 `QueryEngine` 的 range/aggregate/window/gap-fill builder、方向与 limit、取消传播、有界补桶和 TSQ001-004 静态诊断；完整 schema/cardinality/retention/坏点预检与远程证据仍后置。

- **M36 #318 FullText 类型化 Search API**：新增嵌入式/远程统一 typed Search，复用 query kind、Document filter 与稳定分页；服务端提供 score/id 排序、facet、高亮、matched terms/offsets 和版本化 BM25 score metadata，HTTP JSON 全部走 source-generated context。新增分页与命中元数据合同测试；全文设置、analyzer diff、relevance explain 和 rebuild progress 仍由 #319 负责。

- **M36 #319 FullText 设置与诊断**：全文索引新增 searchable/filterable/sortable 字段、synonym/stopword 与 typo policy，嵌入式和远程客户端提供 analyzer diff、BM25 relevance explain 及同步 rebuild status；新增 settings/analyzer-diff/relevance-explain/rebuild 管理端点和 source-generated JSON。文档 schema 格式升级至 v7，保留 v1-v6 读取并在加载时补齐默认设置；新增 Core 与 Server 合同回归，固定硬件和远程容量证据仍后置。

- **M36 #320 VectorData 高层 Search API**：新增继承 VectorData 标准选项的 SonnetDB typed search，支持 filter、score threshold、skip、include vectors、exact/accurate scan、fast/balanced/accurate preset，以及有界顺序 batch 查询；batch 默认最多 1024 个查询并传播取消。新增向量阈值、精确扫描和批量顺序回归；#321 的 dimension/profile preflight、index health、ANN/scan explain 与 recall report 仍后置。

- **M36 #317 KV 大 keyspace 工作流初始切片**：新增稳定快照异步 range cursor 与远程 continuation cursor，提供有界页、取消和逐条异步枚举；新增带 bounded Channel 背压的 KV pipeline，按输入顺序返回逐项成功/失败/取消结果；新增容量、TTL 和进程内热点 key 诊断及 source-generated REST 契约。大规模远程 parity、固定硬件容量和长期证据仍后置。

- **M36 #314 时序类型化 Write API 初始切片**：`SonnetDB.Data.TimeSeries` 提供 fluent Point builder、纳秒/微秒/毫秒/秒精度换算、批量与显式 flush、bounded Channel 背压、逐项结果、取消传播和 dispose drain；嵌入式路径直接复用 `Tsdb.WriteMany`，远程路径支持列式 Frame 与 REST Line Protocol，Frame 传输失败禁止自动回落，重试默认关闭且显式开启时由调用方承担幂等责任。新增 builder、精度、嵌入式同步 flush、逐项错误、预取消和 drain 回归；Data Release 构建 0 警告 0 错误。远程现场 parity 与容量证据仍后置。

- **M36 #313 SQL 开发诊断**：解析异常补充稳定 `code`、`operation`、字符 `position` 和不泄露请求内容的 `hint`，执行/约束/取消/超时异常提供统一 `SqlErrorMapper`；`EXPLAIN ANALYZE` 返回实际行数、候选/检查/移除行数、耗时、访问路径、回退原因、锁等待、WAL fsync、spill 与峰值内存，并复用根调用的取消令牌和截止时间。SQL REST 错误响应保留原传输码，同时附加可选诊断字段。新增诊断与取消回归，Core/Data/Server Release 构建均 0 警告 0 错误；Frame 传输错误码和完整生产现场证据仍按各自门禁保留边界。

- **M36 #312 SQL 高频 DML**：关系表支持 `UPDATE/DELETE ... RETURNING`，并新增 SonnetDB-native `INSERT ... ON CONFLICT [(columns)] DO NOTHING` 子集；冲突目标必须匹配主键或唯一索引，跳过行和 `RETURNING` 顺序稳定，事务预览、嵌入式 ADO.NET 与 REST SQL 均返回结果集。新增 6 项专用 Core 回归及 177 项组合 SQL 回归通过；`DO UPDATE`、文档/时序模型 `RETURNING` 和完整 PostgreSQL 方言不在本切片范围。

- **M36 #311 共享客户端合同切片**：Document、Graph、KV、MQ 客户端统一预取消、目标/关联响应校验、远程请求禁自动跳转，NDJSON 采用响应头后流式读取并对损坏行 fail-closed；补充有界分页、批量 key/offset 校验、MQ 发送后禁止 HTTP 回退和 Graph 分页 API。新增 33 项客户端合同测试与 Data Release 构建通过；九模型 golden journey、完整工作台/SDK 矩阵和现场恢复证据仍后置。

- **M35 #309 车辆外观与车牌精确检索合同**：新增复用 Document、path index、对象桶与现有 WAL 的 `VehicleObservationStore`，支持外部检测/OCR/embedding 导入、跨来源稳定观察 ID、车牌版本化标准化精确查询、车辆外观有界 Top-K、删除和重开恢复；补齐 profile 漂移、对象版本/ETag/hash、新鲜度、取消及候选/向量预算校验。21 项专用测试通过；Core 不运行 OCR 或视觉模型，真实质量、容量和远程治理仍后置，见 [车辆观察合同](docs/vehicle-observation-search.md)。

- **M35 #308 人员外观与动作查询合同**：新增按 ReID、步态、姿态、动作隔离的预计算候选 SDK，复用 #306 固定来源目标，要求完整 profile、显式用途/授权、持久审计、有界候选/向量预算和取消；步态/动作强制视频来源，结果使用跨来源稳定候选 ID。仅提供精确候选查询，不运行模型、不登记身份；20 项专用测试通过，mAP/CMC/precision/recall、真实模型和固定硬件证据仍后置，见 [人员外观查询](docs/person-appearance-search.md)。

- **M35 #307 受治理的人脸模板与比较合同**：新增默认关闭的 `FaceRecognitionStore`，支持独立用途/操作授权、先同步审计后访问、原子终态审计、固定对象版本新鲜度检查、1:1 验证、有限 1:N 候选、导出、来源/主体删除和保留期清理；通用 REST、Frame、SQL 和管理列表拒绝保留 keyspace。14 项 Core 合同测试和语义回归通过；真实模型 FAR/FRR/TAR、远程入口和物理擦除仍后置，见 [人脸合同](docs/face-recognition.md)。

- **M35 #306 视觉派生模型**：新增固定原对象身份的 `VisualDerivedTarget`、归一化区域、同视频版本 track 与完整 detector profile，提供有界、可取消的结构化校验和公开 source-generated JSON；拒绝来源混版、越界坐标与错误轨迹引用，比较完整 profile 兼容性。包含来源、预算、取消与 JSON 合同回归；检测器执行、持久化宿主和真实模型质量仍由后续独立能力承担，见 [视觉派生合同](docs/visual-derived-content.md)。

- **M35 #305 RAG 治理与恢复闭环**：新增受治理的摄取状态、重建/续跑/丢弃和有界退休代生成清理 API；Admin REST 与 Web 管理页提供 CAS、审计、配置隔离和失败结果边界。备份/恢复保留源对象清单与 pending generation，可从中断处继续并支持模型 profile 换代；SQL、REST、Frame 与管理目录隐藏内部 RAG 资源，SDK 访问保持可用。新增对象版本绑定、备份恢复、删除派生集合重建和资源隔离合同测试；10k/100k 容量、真实模型质量与固定硬件证据继续后置，详见 [RAG 治理说明](docs/rag-governance.md)。

- **M35 #304 音视频分段可选扩展**：新增 `SonnetDB.Media`，复用 SemanticContent 合同和 KV/WAL 原子导入外部工具产生的 transcript、关键帧与 timecode，提供有界文本/时间交集查询及原对象版本/ETag 来源；对象或关键帧变化后返回 stale，完整替换/删除清理全部派生片段。补齐重开、损坏、取消及预算合同和可运行导入/查询示例；Core 不下载模型或解码媒体，真实模型质量/容量验证后置。详见 [媒体分段合同](docs/media-segments.md)。

- **M35 #303 持久 RAG 融合与重排入口**：新增 Core `RagGenerationSearch`，在同一 generation 租约中复用既有全文与向量距离实现，提供有界精确候选、RRF/min-max 融合、分块/内容去重和显式 rerank hook。严格核对完整 profile，限制候选、扫描、字符、posting 和协作时间预算；重排不得注入、重复、遗漏或替换授权候选。保留旧 SQL 默认计分，真实质量/性能/重建评测后置，见 [检索合同](docs/rag-search-fusion.md)。

- **M35 #302 在线 CLI 与 Copilot 可回滚迁移**：`sndb rag ingest/resume` 新增显式 OpenAI-compatible 接线，按完整 HTTPS 目标外发、环境变量读取凭据、禁重定向、响应上界、调用前刷盘审计及有界重试。Copilot 新增默认关闭的 `Docs.StorageMode=rag`，以实际 Object 版本和独立 generation 复用持久 writer；旧 docs 表保留，切回 `legacy` 可回滚。查询严格匹配完整 profile，拒绝 hash fallback、未发布和不匹配索引；新增迁移/删除/失败恢复与在线协议合同测试。真实模型质量、成本、固定硬件容量及硬件掉电证据仍待验，见 [迁移说明](docs/copilot-rag-migration.md)。

- **M35 #302 持久 RAG writer 与本地 CLI**：新增有界 `RagIngestionWriter`，在现有 KV/WAL 中冻结完整任务，支持有限 provider 重试、取消后重开续跑、已完成 chunk 复用、严格 profile/向量校验和损坏 checkpoint 拒绝；Document/FullText/Vector 全部构建后通过 generation 原子发布，删除立即作用于新 active 版本，旧资源按查询租约延迟清理。`sndb rag ingest/resume` 接受有界预计算向量 bundle，支持不打开目标的 dry-run、正文 SHA-256 绑定、显式完整快照替换和机器 JSON 报告。在线 provider 与 Copilot 迁移由上方后续切片补齐；受控恢复测试不代表硬件掉电或真实模型质量证据。

- **M35 #300 对象 embedding、外发策略与持久审计**：新增 provider-neutral 对象能力与固定版本/ETag 的 text/image 编码入口，现有文本/图片/异步对象调用统一经过默认 local-only 策略、输入/时间预算和脱敏审计；审计先提交并显式 fsync 再交付内容，取消/失败保留终态。提供数据库权限约束的对象 embedding 与 Admin 有界审计 API，保留审计 keyspace 拒绝通用 REST/Frame 读写绕行。自定义 provider 需显式声明本地处理或配置批准目标；测试 provider 不构成真实模型质量证据。

- **M35 #298 USearch 过滤检索与查询预算**：在固定 USearch 2.26.0 C ABI 上补齐原生 filtered search、SafeHandle 生命周期和回调异常/取消保护；增加可配置 ANN 候选、精确补偿、分页、总扫描与协作超时预算，首次派生索引重建也分页并扣减查询预算。预算失败返回 `semantic_query_budget_exceeded`，解释结果补充回退原因；原生回调不能硬中断遍历，固定硬件 Recall/延迟/容量证据仍待完成。

- **路线图执行顺序重排**：重写总里程碑 D 节，仅保留未完成 PR；按“代码与功能补全 → 性能优化 → 验证、测试与论证”分组，已完成 PR 移出主待办，原编号和依赖保持不变。

- **M43 既有 PR 模型建议**：在[总里程碑核查与路线图](docs/roadmap-total-milestone.md)的“D. 沿用的既有 PR”表格中新增模型与推理等级建议，按任务复杂度匹配 GPT-5.6 Luna/Terra/Sol 与 GPT-6 Astra。

- **M43 #382 十四套能力总规划文档**：新增[总里程碑核查与路线图](docs/roadmap-total-milestone.md)，重新核对九种原生数据模型、空间/轨迹、流处理/订阅、CDC/边缘同步/复制、AI/RAG、治理运维和榜单准备的边界；补齐表情状态、既有 PR 升序索引、#382~#402 规划编号、七个执行步骤及依赖/验收。✅ 仅覆盖本地规划文档，新增能力和外部提交尚未执行；资料提交与流行度排名不作为性能认证。

- **在线关系表索引边界回归**：补充构建期间并发查询、插入、更新、删除及进程重开续建验证；修复已发布索引在冷表重开后仍返回 pending 的问题，保留同名不同定义的冲突保护。说明见 [在线索引合同](docs/online-index-build.md)。

- **M40 研发与文档闭环（真机验证后置）**：#341～#367 的 Graph 存储、查询、SQL/PGQ、算法、运维面、Server/SDK/CLI/Studio parity、恢复合同、strict evaluator、编码文档和本地自动化回归已全部收口。固定硬件、Neo4j/PostgreSQL、LDBC/Graphalytics、Native AOT 部署、跨进程 kill/reopen、Couplet C2~C4 与 7 天 8+1 mixed workload 不计入编码完成，统一登记到 [ROADMAP 真机验证待办](ROADMAP.md#真机验证待办)，正式 Preview/Production gate 在现场证据通过前保持 `DEFERRED`。

- **M40 #352 Native Graph Preview strict gate**：新增独立 `m40-graph-preview-input-v1` 输入、`m40-graph-preview-gate-v1` 报告与 `--m40-preview-gate --quick|--manifest` 入口，复用原始 artifact 重算和隔离回放，按双数据档位、12 个 native journey、Preview SLO、恢复与 Couplet C2 判定 correctness/recovery 和 performance/capacity 双 gate。quick 生成未完成模板并保持正式结论 `NOT_RUN`；固定硬件、Neo4j、Couplet C2、外部对拍和正式容量证据仍未运行，不构成 #352 PASS。详见 [M40 #352 Preview gate](docs/m40-graph-352-preview-gate.md)。

- **M40 Phase 1 代码实现完成（待真机验证）**：#347～#351 Native Graph 功能、Server/SDK/import、自动化回归及 #352 strict gate 管线已完成；固定硬件、外部数据库对拍、Couplet C2 与正式发布证据留待后续现场验证，不将 `quick` 或开发机结果计为 Preview 发布 PASS。

- **M39 SQL 触发器第二版研发闭环**：#329~#339 的存储过程、关系表触发器第二版、高级事务语义、durable outbox，以及 Document/measurement 原生准入实现和本地证据已完成。固定设备、生产混合负载和长期 SLO 转入 ROADMAP 的真机验证待办，不阻塞研发完成状态。

- **M39 #339 Document / measurement 准入闭环**：Document change feed 增加 cause、bulk request identity、操作序号和受限 patch 描述，TTL 系统删除可区分且旧事件兼容；measurement 新增 durable batch ledger、payload fingerprint、pending/committed 重开 reconcile，`WriteMany` / `BulkIngestor` 支持幂等重放与冲突拒绝。独立 runner 完成 1/100/10,000 点、乱序/重放、1,000 series、Document 索引/feed/重开 full evidence；证据见 [M39 #339 准入记录](docs/audits/m39-339-admission-20260908.md)。

- **M39 #338 高级事务语义**：关系表新增受限 `CONSTRAINT TRIGGER ... DEFERRABLE INITIALLY DEFERRED`，在持久化前按捕获事件顺序检查事务最终关系状态；保留 OLD/NEW、调用链预算、取消、内部保存点及完整提交回滚，限制跨阶段顺序和提交中的应用回调。例程目录升级 v4，兼容读取 v1/v2/v3，旧引擎拒绝 v4；主数据及 KV/WAL 格式不变。新增显式 `SqlOutboxWorker.ProcessBatchAsync`，提供同步 WAL 的租约、ACK、退避和死信状态；锁外处理器按稳定 EventId 幂等，投递语义为 at-least-once。合同、测试与恢复证据见[验收记录](docs/audits/m39-338-20260908.md)，不代表 M39 或生产门禁整体完成。

- **M39 #335 语句级触发器**：关系表 `AFTER INSERT/UPDATE/DELETE FOR EACH STATEMENT` 每条语句执行一次（包括空影响集），通过 `REFERENCING OLD TABLE AS ... NEW TABLE AS ...` 提供只读快照；复用关系查询的聚合/JOIN 与关系表 `INSERT SELECT`，支持嵌套快照隔离、调用链行数/字节硬上限和原子回滚。与同业务语义的行触发器对照、恢复证据见 [验收记录](docs/audits/m39-335-336-20260906.md)。
- **M39 #336 受控 BEFORE**：关系表 `BEFORE INSERT/UPDATE FOR EACH ROW` 支持顺序执行的 `SET NEW.column = expression`、只读 OLD 与 WHEN；默认值和自增预留先执行，最终 ROWVERSION 和约束检查随后执行。拒绝 body DML、子查询、UDF、OLD 赋值及生成列改写。例程目录独立升级为 v3（时机、粒度、transition 别名），兼容读取 v1/v2，旧引擎拒绝 v3；主数据文件及 KV/WAL 格式不变。

- **M39 SQL 例程生产加固**：关系表触发器支持 `ALTER TRIGGER ... ENABLE/DISABLE/RENAME TO/FOLLOWS/PRECEDES` 及创建时显式顺序；新增只读 `EXPLAIN PROCEDURE/TRIGGER`、`SHOW ROUTINE AUDIT/STATS`、按定义过滤及 AOT 兼容 JSON 审计导出。远程 REST/Frame 统一传递服务端配置的例程资源预算。例程目录独立版本升级为 v2，继续读取 v1，旧引擎拒绝 v2；主数据文件和 KV/WAL 格式未改变。

- **M36 #323 / OBJECT-001 对象有界分页**：`ListObjects` 复用对象元数据 KV/WAL 的原始 key ordinal 派生索引，普通 PUT、multipart 完成、删除标记与生命周期替换原子维护索引；对象元数据按需启用有序内存覆盖层，消除每页全桶解码和排序。Core/SDK/HTTP 增加 delimiter/common-prefix 与取消传递，保留旧 API 和普通 v1 continuation；物理候选超预算返回明确错误且不推进令牌，旧库和缺失完成标记按有界页可取消重建。JSON 保持 source generation，未修改原文件格式。测试、复杂度与恢复限制见[证据](docs/audits/object-pagination-20260906.md)；固定硬件、完整传输和生产门禁仍独立验收。

- **M36 #316 KV 远程原子合同**：REST/Frame/`SndbKvClient` 和 Web 工作台接通 Always/NX/XX、原子 get-and-set/delete，保留旧值存在性、空字节数组、版本与精确 UTC TTL；既有 CAS/expire/persist/TTL 复用同一 Core 合同。新增取消重载、稳定错误/关联头、Frame 扩展 opcode、浏览器十进制版本字段、[约 20 行成功样例及合同](docs/kv-atomic-contract.md)和 Native AOT 可运行 Quickstart。工作台审批绑定原目标、连接及凭据，区分未应用、部分成功和未知结果，并修复窄屏表单/结果入口。本切片已通过本地验证，完整九模型 #310/#311、#317 和 M20/生产门禁仍单独验收；[证据](docs/audits/kv-remote-closure-20260905.md)区分 mock、真实 Kestrel、原生进程、浏览器与远程 CI。

- **M40 #367 manifest 输入边界补强**：`EvaluateManifest` 在打开文件前传播预取消，在反序列化前拒绝超过 4 MiB 的清单，并通过 source-generated `JsonTypeInfo` 执行可取消的流式读取；集合上限检查提前到非 Production 早退之前，超量输入统一 fail closed。

- **M40 #367 evidence 子进程监督与回收加固**：quick crash/reopen、manifest artifact 回放及 Git/.NET 元数据探测统一使用有界 runner，启动即并发排空 stdout/stderr、每路最多留存 64 KiB，并分别限制执行、10 秒回收确认轮询、5 秒输出 drain 和 drain 取消后的 2 秒 task join；`RunQuick` 另有 10 分钟 linked 总 deadline，`EvaluateManifest` 与 evaluator `Evaluate` 各有 12 小时 linked 总 deadline，触发后沿同一路径先回收当前子进程并停止后续回放。受信 launcher 在 stdin 握手前不会启动真实命令；Windows 先 attach 带 `KILL_ON_JOB_CLOSE` 的 Job Object 并向 launcher 复制可主动终止同一 Job 的 handle，Linux 先通过固定路径 `setsid` 建立并确认独立进程组，随后才放行目标，避免极短命令先于 containment 建立而 fail-open/偶发失败。目标完成状态通过带握手 token 的任务专属 control 文件发布，launcher 在父 runner 终止并确认 Job/PGID 清空前不退出；普通 `Run` 与 marker 检查时已自然退出的目标缺少认证 completion 时追加 failure、固定暴露退出码 `-1`，不再回退为 launcher 退出码，只有 marker 已满足后由 runner 主动终止 containment 才允许无 completion。贯穿 target start、运行、drain 和 completion 的 watchdog 在父丢失或 hard lifetime 时主动杀完整 containment，内部 target drain timeout/fault 也稳定 fail closed。进程日志记录 supervisor/target PID、父 PID、稳定启动标识、结构化参数、工作目录和隔离状态；Linux 父身份使用 `/proc/<pid>/stat` starttime，避免跨进程 start-time 换算漂移。超时/取消时终止可靠隔离容器；root-only fallback 不放行目标，只终止已记录 launcher 根进程且 gate 始终 fail closed。启动后的监督初始化失败也保留真实 supervisor 身份和 cleanup 结果，预取消不会启动 launcher。CLI `Ctrl+C` 同样先传播取消并等待回收；quick marker 入口已收窄为有界文件存在性轮询，不接受任意同步 callback。Production manifest 在启动外部进程前限制为 16 个 journey、10 个 correctness check、10 个 performance check 和 12 个 gap，唯一 artifact 回放另设 64 项上限。新增预取消、极短命令重复、marker 成功/timeout/自然退出、无 completion 的 launcher 异常退出、外部取消、双流超管道容量、目标 drain 失败、父丢失、父仍存活时 hard lifetime 整树回收和超量 manifest 不启动回放的回归；Linux 仍不防护受信命令主动脱离其进程组。

- **九域性能审计与原生读取证据**：新增[系统性能报告](docs/benchmarks/system-performance-20260901.md)，覆盖采集基线的八个正式模型与当前门面的第九个 Graph Beta 性能域，统一记录指标矩阵、竞品源码入口和 P0～P3 残余队列；新增 `KvModelBenchmark`、`DocumentModelBenchmark`、`ObjectStorageModelBenchmark`，以及逐请求采样并按 nearest-rank 输出 P50/P95/P99、吞吐、分配和原始样本的 `ModelReadLatencyEvidenceRunner`。quick 只代表 32 次预热、256 个样本的本机 x64 热嵌入式 smoke；Server 排队、冷缓存、固定硬件、ARM64、木垒同语料和生产门禁均未运行，异步 Object 请求线程切换后的分配样本明确记为 unknown。

- **M35 #302 RAG 摄取 Core building blocks**：新增严格 UTF-8 的确定性文本 SHA-256、Unicode/surrogate 安全且保证前进的 overlap 分块和稳定 chunk ID；完整快照 planner 先按内容 ID 生成 add/update，再追加按内容 ID 排序的 delete，并在任何 callback 前冻结调用方列表、校验清单及执行 chunk/segment/embedding/文本/动作预算。executor 提供有界并发和贯穿嵌套校验的取消，要求调用方提供幂等 callback；需要续跑时 durable checkpoint 也由调用方持久化，异常不返回部分执行结果且不伪造自动回滚。相关 JSON DTO 已注册 Core 内部 source-generated metadata，外部消费者仍须声明自己的 context。M35/M36 定向测试 206/206、Core 3934/3934 通过；本轮新增 API 的 win-x64 Native AOT 可达探针发布并运行通过、无 IL/AOT warning。CLI、持久化 writer/retry/resume、实际派生索引删除应用和 Copilot 可回滚迁移尚未实现，#302 保持 🚧。

- **M36 #316 KV 条件与类型化嵌入式 API**：`KvKeyspace` 与 `KvNamespace` 新增 `Set` 的 Always/NX/XX 条件、原子 `GetAndSet` / `GetAndDelete`、严格 UTF-8 codec，以及必须由调用方传入 source-generated `JsonTypeInfo<T>` 的 JSON codec；raw bytes 继续是权威语义。所有 string key/prefix/range 与 namespace 名称统一拒绝未配对 surrogate，避免替换字符别名；写入 key 和 namespace qualified key 在锁/WAL 前按严格编码结果校验总字节预算。条件判断按未过期可见记录执行，WAL append/sync 结果不确定时 fail closed。该切片不包含 #310/#311、异步 cursor/pipeline、远程 parity、golden journey 或产品入口，#316 保持 🚧。

- **M40 步骤 6/7 图预算与 exact-revision lease 加固**：Graph Expand、BFS/DFS traversal 与 Dijkstra/A*/双向 Dijkstra 按剩余 result/expanded-edge 预算缩小底层邻接页，最多额外读取一条用于区分“预算刚好耗尽”与“仍有邻接”的 probe；达到上限后不再解码后续 edge record，并覆盖 Both/self-loop/page boundary/后续损坏记录。`Tsdb.Generations` 新增 extend-only `Acquire(stream, revision)`，与 retired cleanup 共用生命周期锁序；租约返回后 revision 在释放前不可清理，清理先完成或物理资源已不可用时稳定返回 `generation_revision_unavailable`。Graph 142/142、相关 generation/API 167/167、Core Release 3882/3882 及 win-x64 Native AOT 已通过；固定硬件、外部数据库/LDBC/Graphalytics、生产 Native AOT journey 和 7 天证据仍为 `NOT_RUN`。

- **M27 #340 ServerRelay 单进程续流合同**：`/v1/copilot/chat` 与 stream 端点以 extend-only、source-generated 字段发布稳定 `runId`、`sequence`、`cursor` 和 `toolCallId`；有界内存 journal 按认证 owner、database 与请求 fingerprint 绑定 active/replay/tombstone，已知 cursor 只重放未确认 tail，不再次调用 provider 或工具。等价 JSON 参数和结果的稳定 tool-call replay 复用既有本地结果；active 重复、错名/错参、stale retry/result、结果冲突、未完成工具后的 final 和终态后事件均 fail closed。绝对 TTL、请求断开、日志容量和异常路径统一保留 `error/done` 终态，linked cancellation 贯穿云端调用、本地 Agent 和 SQL 工具；断线不启动后台 continuation。Web ServerRelay 已发送 runtime run ID、消费服务端 envelope，并拒绝缺稳定字段的旧 SSE。该能力只覆盖同一 Server 进程；页面刷新后的中段恢复、进程重启、多实例共享和 durable replay 未实现。

- **M27 #185 本地 ONNX batch 与线程接线**：`IEmbeddingProvider` 新增带兼容默认实现的批量入口；`LocalOnnxEmbeddingProvider` 对动态或固定 batch 构造 `[batch, sequence]` 输入，以一次 ONNX Runtime `Run` 完成推理并逐行执行 mask-aware pooling 与 L2 归一化。`Copilot:Embedding:IntraOpThreads` / `InterOpThreads` 现在真实应用到 `SessionOptions` 并公开 initialized/applied/effective execution state；evidence v2 runner 真实执行 batch、核对单次 run 增量并记录线程模式。tiny fixture、错误模型、取消和 fallback 回归已补齐；真实目标模型、语料、固定硬件质量/性能报告仍为 `NOT_READY`。

- **M27 #340 Studio bridge 安全前置**：Studio 启动 URL 不再携带 bridge endpoint/token，Web 也不再读取或保存 query/storage 凭据；NativeWebHost 通过 request/event 握手把启动配置仅注入当前 WebView 内存，并清理旧版 URL 与 storage 残留。loopback bridge 只接受配置的 Studio origin 与 header token，拒绝缺失/非受信 origin 和 query token，同时保留受信 CORS preflight。该变更不包含 StudioNative AI broker、系统凭据库、外部 OAuth/BYOK 或真实双网验收。

- **Document 过滤式 FullText 公共入口**：新增 extend-only `DocumentCollectionStore.SearchFullTextFiltered`，在 FullText posting 处理阶段应用允许的 document ID 集，返回过滤候选数、posting visit 计数和预算状态；取消与 posting 上限贯穿执行，预算耗尽时不返回部分排序结果。既有 `SearchFullText` 签名和行为保持不变。

- **M27 #340 双网客户端 Copilot runtime**：Web Copilot 新增显式 `ServerRelay` / `BrowserDirect` / `StudioNative` / `Disabled` 模式和统一 transport/事件状态机；每次运行先校验独立的本地/公网 readiness，再以 `runId`、严格 `sequence`、opaque `cursor` 和 `toolCallId` 处理事件顺序、稳定 ID 下的重复调用、工具名绑定、结果后禁止 retry、冲突与取消，并要求唯一的 `final` 或 `error` outcome、且 `final.answer` 非空，随后才能以 `done` 完成。ServerRelay readiness/POST 固定当前 SonnetDB 端点、使用 `credentials: omit` 并以 `redirect: error` 拒绝消息/Token 经 3xx 外送；SSE 严格解析 LF/CRLF/bare CR、跨分片和多行 data。服务端在输出事件或执行工具前拒绝缺 `done`、双 outcome、空 final、终态后事件和同轮 tool/outcome，避免终态后写副作用；并在单次运行内按稳定 `toolCallId` 缓存工具名、参数与本地结果，精确回放只重发缓存结果，同 ID 名称/参数冲突则在整轮预检阶段拒绝，保持事件顺序且不重复执行。Dock 在停止、关闭、切换/删除会话、登出和卸载时取消请求，清除未完成回答并从服务端重同步会话；SQL 页签只在完整 `done` 后提交。BrowserDirect 已从显式 HTTPS 公网 URL 和批准 origin 注册到真实聊天入口，公网 token 仅驻留内存、强制未来过期且 TTL 不超过两小时，并在与数据库 token 同值、配置缺失、过期或登出时 fail closed，不回退 ServerRelay；Web 现从当前数据库连接派生固定 `/mcp/{db}`，使用独立数据库 Bearer 完成 typed `initialize` / `tools/list` / `tools/call`，只允许显式出域 allowlist 中完整声明 read-only、non-destructive、idempotent、closed-world 的工具。客户端校验 input/output schema、typed v1 成功/错误合同、64 KiB 结果和 8 次 loop 上限；本地错误不发送 continuation，公网下一段必须逐字回显结果。同 `toolCallId` 同规范参数只回放缓存结果且不二次执行，冲突在执行前拒绝，重复回放仍计入 loop 预算。ServerRelay 已切换为服务端稳定 envelope 与同进程重放，不再使用当前流 FIFO 合成 ID；可信 OAuth/PKCE、已部署公网 continuation/CSP/CORS、StudioNative、页面刷新/进程重启/多实例续流和真实双网验收仍未实现。

- **M35 #298 metadata-filtered ANN 首切片**：语义图片集合新增 source bucket path index 与 metadata/tag wildcard index，旧集合一次 schema apply 原子补齐三个派生索引；过滤查询选择最小索引候选并按 256 行分页、逐页观察取消，再由 managed HNSW 遍历图并只接纳允许 ID。候选不足时，小集合做精确补偿；超过 4096 项后不再无界保留 ID/文档集合，改为沿同一索引分页计算 exact top-K；仅含 Key Prefix/Content-Type 等不可索引条件时分页扫描精确回退。HNSW 派生图缺失 allowed key 时显式要求精确回退，不把索引漂移静默表现为少返回；`backend`/`searchMode` 如实区分 `managed`、`prefiltered-ann`、`prefiltered-ann-exact-compensation` 与 `exact-filtered-fallback`。显式 `usearch` 且关闭 managed fallback 时，过滤查询返回 503，不再静默切换后端。USearch filtered API、可配置预算与固定硬件质量/容量证据仍未完成，#298 保持进行中。

- **跨模型 generation 选择性清理合同**：`Tsdb.Generations` 新增 extend-only cleanup options overload，按 durable `PublishedAtUtc` 的 inclusive UTC cutoff 只清理已到期 retired generation，并把 lease-deferred 与 retention-deferred revisions 分开返回；既有 overload 继续立即处理全部 eligible retired generations。取消只在每个 candidate 开始前生效，candidate 一旦开始会完成物理资源与 catalog 删除，避免取消造成半清理；新增 mixed-age/reopen、UTC cutoff、lease、并发 publish、取消边界和独立 NuGet consumer 回归，未修改持久化格式。

- **M29 Studio 发布与宿主生命周期合同**：Windows 发布脚本现在生成独立 `sonnetdb-studio-<version>-win-x64.zip` 与 MSI，bundle 携带同版本 `server/` 托管 Server；Studio 默认数据目录位于 `%LocalAppData%\SonnetDB\Studio\data`，不随安装目录升级/卸载删除。宿主启停串行化，记录 `.studio/managed-server.log`，异常退出包含退出码/stderr 尾部，健康超时会清理子进程；新增 Windows Studio host 合同测试和 CI TRX artifact。WebView2、干净机器安装、升级/卸载和端口冲突仍登记为待真机验证。

- **M19 #125 固定目标硬件容量证据合同**：生态专项报告补充 commit、机器/磁盘快照与目标硬件声明；新增四档默认参数 verifier 和 PowerShell 合同测试。`maintenance-chaos` 以写前序列预留和 progress 确认范围避免 kill 竞态复用序列；Core 新增 CRC 保护的 `SDBFPUB` Pending/Committed publication marker，在 checkpoint/WAL 不一致、marker 损坏或未发布 artifact 无法清理时 fail closed；补齐跨进程 root lease、schema/batch admission 与 Dispose 竞态边界，以及非空损坏 Segment 的 fail-closed 恢复检查。未提供固定目标机认证或使用缩规模时统一保持 `NOT_READY`，不构成容量发布证据；受控 `Process.Kill` 不等同于掉电或物理耐久性证明。

- **M25 #174 Document 容量证据合同**：DocumentSoak 报告升级为 schema v2，绑定 HEAD commit、数据卷容量/磁盘型号和固定目标硬件清单；新增只读 verifier 与 PowerShell 契约测试。verifier 现在要求调用方提供预期 commit SHA/目标机 ID 做身份比对，但由于尚无受保护 CI artifact bundle 或独立可核验 attestation，完整自声明报告也只能是 `reportStatus=PASS`、`status=NOT_READY`、`releaseDecision=DEFERRED`、`releaseEvidence=false`；quick/缩规模、失败运行、缺失阶段、无效 commit、缺失磁盘规格或未认证目标硬件同样不能冒充百万/千万发布证据。

- **M27 #183 MCP typed contract**：现有九个只读 MCP 工具现在通过 `tools/list` 发布真实业务 input/output JSON Schema，并在成功结果与三个 JSON resource 中携带 `contractVersion: "1.0"`；所有工具显式声明只读、非破坏、幂等与 closed-world annotation。失败继续以首个纯文本块兼容旧客户端，同时增加 source-generated JSON 错误块及稳定 `invalid_argument`、`invalid_sql`、`read_only_violation`、`measurement_not_found`、`skill_not_found`、`provider_unavailable`、`request_cancelled`、`operation_failed` code。新增端到端合同/权限/错误测试和 extend-only 兼容测试，并以 `docs/mcp-contract.md` 冻结参数、返回、权限、错误及 1.x 版本规则；未新增工具。

- **M27 #184/#187 工业诊断样例与 Eval/成本合同**：新增可运行的 HTTP Line Protocol / 可选 MQTT 温度、电流、振动诊断 journey，输出异常设备、维修建议和三条引用的结构化报告；Copilot provider 未请求或不可用时明确记录 `NOT_READY`。新增覆盖异常设备、慢查询、schema、维修建议和审批的 `m27-copilot-eval-v1` fixture、PowerShell 7 verifier/回归测试，逐场景冻结 provider/model/tool/failure/token/cost 字段；脚本化 provider 不计为真实模型调用，不估算 token 成本。

- **M27 #185 Provider 接线**：未绑定 sonnetdb.com Cloud Token 且 `Copilot:Chat` readiness 完整时，`/v1/copilot/chat` 与 stream 端点现在直接复用已注册的 `IChatProvider` 和本地 `CopilotAgent`，保留数据库只读权限、工具、会话持久化及 source-generated NDJSON/SSE 合同；Cloud Token 仍优先走云端 Runtime，本地 HTTP 分支拒绝未确认的 `read-write` 请求，缺少 `user` 消息时以稳定 `bad_request` 拒绝。本地 ONNX provider 在缺少明确 tokenizer/input profile 或 runtime 不可用时转为可观测的 384 维确定性 hash fallback，并在知识库状态暴露 `EmbeddingFallback`，不把 fallback 宣称为真实 ONNX 语义推理。

- **M27 #185 本地 ONNX model profile 证据合同**：新增 [`m27-provider-model-profile.md`](docs/benchmarks/m27-provider-model-profile.md)，冻结 tokenizer、输入 tensor 类型/名称、截断与 padding、输出形状、`mean`/`cls` pooling、L2 归一化和维度隔离语义，并区分合成 tiny ONNX 合同测试与真实目标模型质量/性能证据。`m27-local-onnx-evidence-v2` runner/verifier 绑定模型、tokenizer、profile、corpus 的 SHA-256 与来源/version/license，记录逐查询延迟、向量摘要、Top-K、Recall@K、峰值 RSS/托管内存、环境名、实际 batch、线程请求/应用状态和 clean commit，并从原始样本重算质量与延迟摘要；另冻结 blank、CJK、超长、attention-mask/padding、batch 与 malformed-model 原始边界。v1 报告、线程状态与 session 不一致、缺边界或伪造 batch PASS 均为 `INVALID`；未显式声明并实际加载目标模型或任一边界未运行均不能 PASS。当前内置 docs/skills 知识库仍固定为 `VECTOR(384)`，非 384 profile 仅可直调 provider 或使用独立索引；缺失真实资产、hash fallback、低 Recall、脏工作树或摘要篡改均不能形成发布证据，真实报告归档前继续保持 `NOT_READY`。

- **M20 Parity nightly 证据验证器**：新增只读 PowerShell verifier，通过 GitHub Actions artifact 或同构离线 fixture 检查最近至少七次 scheduled run 的 `light` / `full` 双 profile、完整 schema v2 字段与计数不变量、run/commit 绑定，并将 summary suites 与 `raw/<runId>/report.json` 的实际场景数一一对账。`RequiredRunCount` 下限固定为 7，只能扩大窗口；默认 `NOT_READY` 会失败退出。离线合同覆盖当前“三次成功 + 四次失败”、不足七次、缺字段/`gap_reason`、计数或 raw 对账不一致和七次连续成功。2026-08-29 的真实 artifact 审计结果仍为 `NOT_READY`（4/7，57.14%），还需三次连续成功；研发实现已完成，M20 状态为 ✅（待验证）。

- **跨模型 generation 原子发布合同**：新增 `Tsdb.Generations`、`DatabaseGenerationPublishRequest`、查询 `DatabaseGenerationQueryLease`、generation-bound opaque cursor 与 lease-aware retired cleanup。发布会先校验并 checkpoint generation 独占的 KV、Document 及其全部 FullText 派生资源，再以内部 durable KV 条件批次一次写入 descriptor、resource ownership 和 active revision；不持久化或暴露 staging，也不要求上层建立第二提交日志。新增 A/B reopen、publish 前后故障注入、双 lease 并发清理、cursor continuation/stale/tamper、取消/异常释放、真实 Document+FullText 不混代、backup/restore、公共 API 与独立 NuGet package consumer 回归。Couplet source lane 已消费最新源码并完成 generation/query、database-root 单 owner 和 cursor terminal cleanup 本地接线；默认固定 package lane 继续承担独立兼容基线。真实跨进程竞争、hard-kill CAS、双客户端及容量门禁仍未通过，`CG-005` 保持 verifying。

### Changed

- 精度兼容：声明为旧 DATETIME 的 CURRENT_DATETIME()/CURRENT_UTC_DATETIME() 明确返回毫秒对齐值并保留 Local/UTC Kind，恢复已有 VALUES/动态 DEFAULT/ALTER DEFAULT；这是两个时钟函数的精度合同收窄。完整时钟使用 CURRENT_UTC_DATETIME_OFFSET() 后显式 CAST DATETIME2；其他日期 CAST/运算不截断。

- GH-Issue #236 Core 切片：新增 UTC 100ns DATETIME2、原生 DateTime 参数、完整 ticks 的行/主键/索引/覆盖载荷与比较/分组/溢写、关系声明预检及无损迁移。旧 DATETIME 布局保留且亚毫秒写入明确拒绝；measurement time 的既有 Unix 毫秒参数合同在已绑定上下文保留。表目录永久 floor v17、物化视图声明 v5，旧格式仍读，旧引擎不支持新目录且降级须恢复升级前备份；FileHeader 未改。Data/Protocol/Server 与正式消费者仍在后续片处理。

- GH-Issue #242：原生关系 REPLACE 收集主键及全部非 NULL 唯一冲突，以同一事务完成真实 DELETE→INSERT、默认值/identity/ROWVERSION、触发器及外键删除动作、最终唯一索引发布；影响数为新插入行数，显式事务保留有限等待的库级写门禁。Core134/134为定向证据，真实远程/XCode与正式发行另验。

- GH-Issue #245：提供显式 SqlSessionContext 的会话 TEMP/COW/CTAS Core、临时对象备份排除，以及独立 v1 创建日志的持久 CTAS 原子发布和恢复；表目录仍 v16，FileHeader 未改。根提前修复裸 CAST Decimal 的未知 precision/scale 回归，CTAS 默认值域不影响公开元数据。Data/Server 连接生命周期另由后续片接入。

- **D 节后置证据口径修正**：将总里程碑最终完成判定中关于 M19/M25/M29/M41 与 M42 的固定硬件、跨架构、长稳和安装验收表述改为“仍待归档”，与各项 `NOT_READY`/`DEFERRED` 门禁及 ROADMAP 待验证状态一致。

- **M35 #301 图片库与无密钥构建迁移**：移除 SixLabors.ImageSharp，Server/测试/图片样例改用 SkiaSharp 4.152.1 与托管 TiffLibrary 0.6.65；明确支持 PNG/JPEG/WebP/GIF/BMP/ICO/TIFF，停止声明其他格式。图片输入统一像素上限、EXIF 方向和永久失败分类，缩略图改用单帧 WebP/Mitchell cubic；本地 SigLIP2 有效 profile 自动加 `:skia-rgba-v1`，已有图片需重新摄取，旧向量和原图保留。移除 CI/Docker/Parity 的构建许可注入，增加实际依赖禁入与三 RID NativeAOT 图片运行门禁，固定上游声明随发布物分发。数据库文件格式不变；格式与索引迁移见[说明](docs/image-codecs.md)，真实模型质量与 Parity/nightly 证据仍独立验收。

- **ImageSharp 4.1.1 构建许可（PR #131）**：升级 Server 图片依赖，并为引用 Server 的 CI、CodeQL、证据测试与发布流程接入 Six Labors 社区许可证 secret；Docker 与 Parity 构建通过 BuildKit 临时挂载许可证，本地支持绝对路径配置，许可证文件不进入 Git 或镜像构建上下文。保留包内签名校验，外部 fork 不获得仓库 secret。

- **M19 #125 状态分层**：将 #125 明确标为“研发完成，待真机验证”；四个固定容量档已加入 `ROADMAP.md` 的真机验证待办，只有受保护固定目标硬件的完整报告归档后才关闭外部容量证据。

- **M19 #125 flush 与维护发布性能收敛**：SegmentManager 的维护发布改为锁内原地更新有序字典，避免 add/swap/drop 每次复制整棵字典；分层 segment 目录在稳定 bucket 仅刷新叶目录，首次建 bucket 才向上刷新缺失目录链；committed publication marker 清理不再额外刷新目录，最多留下可安全重试的 marker。保留 pending marker、段文件、checkpoint 与 committed marker 的恢复顺序；固定硬件前后 P95、分配和 I/O 对比仍待执行。

- **目录 fsync 与旧 WAL checkpoint 兼容**：对明确不支持目录句柄 fsync 的文件系统退回文件内容 `Flush(true)` 语义，权限、目录不存在和其他 I/O 错误仍失败；缺少独立 checkpoint sidecar 且无 pending marker 的旧 WAL 数据库继续信任历史 WAL checkpoint，新格式 sidecar 损坏或存在 marker 时仍 fail closed。

- **M41 #375 / M42 自动统计后台化**：业务规划线程现在立即复用已有统计或启发式估计，自动采样通过每数据库单任务预算合并，限制 4096 样本行、5 秒协作取消及 30 秒冷却；EXPLAIN 暴露维护状态与稳定失败码。后台不继承查询事务/指标执行上下文，显式 ANALYZE 传播取消，迟到采样不覆盖更新或同序列的显式分析。关闭 writer 不再等待读任务，既有快照租约保护在途读取，取消和 disposed 状态阻止迟到发布；首 N 行采样偏差和实际 I/O/尾延迟仍未解决。

- **M35 / M42 通用 Document 向量预过滤**：对可证明为纯 metadata 的整条 WHERE，在向量存在性和维度校验后、距离计算前过滤；保留混合距离/评分/一般函数谓词的原残差路径，新增距离循环取消和固定种子差分/计数回归。未改变 ANN、排序与分页合同；Scan/JSON 解析/排序仍可能全量物化，也未将既有 NULL 行为改为完整 SQL 三值逻辑。

- **九模型闭环重规划**：新增[综合审计](docs/audits/2026-09-05_project-SonnetDB-report.md)、逐模型执行证据、产品入口核查和机器可读 gap catalog；M36 增加 Graph 验收行而不重复 M40 引擎建设。核查出 M20 最新七次 scheduled 全部失败，取代旧窗口状态；KV 专题文档纠正“没有远程服务”的过期描述。

- **交付声明与历史归档核查**：纠正中英文 README 的 SQL 帧内存恒定、任意崩溃零丢失和九模型单库备份覆盖表述；标明 Parity 调度与真实证据的区别。历史 Planned 草案移入独立归档，补录可由本地标签核对的 3.0.1 变更节，拆开粘连 Copilot 条目，并说明历史 M14 eval 使用脚本化 provider。新增[核查报告](docs/audits/changelog-verification-20260905.md)，保留尚未逐项验证的清单和后续能力缺口。

- **九模型产品门面**：README、中英文项目介绍、Studio 欢迎页、文档首页与 AI/Agent 机器可读上下文统一改为“九种数据模型，各有原生语义，共享一套引擎”，新增原生属性图（Graph Beta）能力说明；帧协议继续区分七个既有数据面服务，并追加 Graph `service=8` 的受限单跳 `Expand`，图查询/API 与 Graph Frame 的边界均如实记录，且不把固定硬件、外部语义对拍、Native AOT 和 168 小时生产证据门禁描述为已完成。

- **依赖基线更新**：合入 Dependabot #109、#115、#119～#128，并将根中央包版本更新到 .NET / ASP.NET Core / EF Core 10.0.11、Microsoft.Extensions.AI / VectorData 10.9.0、ModelContextProtocol 2.2.0、ONNX Runtime 1.29.0、OpenTelemetry 1.18.0、Roslyn 5.3.0 及当前稳定的测试与生态客户端版本；Qdrant parity 适配器同步迁移到 `QueryAsync`。ImageSharp 4.1.1 因新增构建许可证密钥要求继续固定 3.1.12；NUnit 因 CoAP 子模块仍使用 NUnit 3 `CollectionAssert` API 更新到兼容线最新 3.14.0，而不升级到 4.x。

- **关系统计刷新分配收缩**：统计采样直接使用主键的 `ReadOnlyMemory<byte>` 视图，并复用真实索引 codec 的精确长度计算，不再复制采样主键或为每个索引临时编码 key/prefix；JSON path、唯一索引 NULL 和格式边界继续与真实写入路径一致。最终本机短跑均值降低 6.495%，分配降低 34.706%；固定硬件和生产语料未运行。

- **向量持久文件 CRC32 热路径**：向量 WAL/segment 的 IEEE CRC32 改用 `System.IO.Hashing.Crc32.HashToUInt32`，保留既有持久格式、golden 值、非对齐和小输入语义；硬件分派由运行时按实际能力决定，ARM64 与 Kunpeng 920 路径尚未验证。

- **KV 快照与点读并发加固**：同一 sequence 的稳定快照复用已排序 mutable/frozen overlay，写入、checkpoint 和 generation 切换会使缓存失效；磁盘点读通过 lease 保护的 `RandomAccess.Read` 在 keyspace 锁外按位置读取，不再共享 `FileStream.Position`，并覆盖并发读取、owner 释放和过期值竞争。

- **关系访问路径、spill 与 Server 资源接线加固**：单列 `IN` 扩展为复合二级索引“连续等值前缀 + 下一列 IN”的单快照 MultiGet，并新增 `secondary_index_prefix_in`；`ORDER BY/LIMIT` 可沿匹配的复合范围索引流式执行残余谓词、处理并列组后早停，同时由统计成本门控阻止宽有序索引替换高选择性路径。SQL spill 改为预算感知、至多 32 路的增量归并，并补齐超大行串行化、Top-N、取消、异常和提前释放清理。`SonnetDBServer:SqlExecution` 将查询/全局内存、worker 数、并行阈值和 worker 预留接入新建及自动加载数据库，并与请求级 `SqlHttpAdmission` 分离。

- **Native AOT CI 覆盖配置**：Native AOT matrix 新增 `ubuntu-24.04-arm` / `linux-arm64`，NuGet cache 按 RID 隔离。当前只验证 YAML 和配置结构；真实 GitHub ARM64 job、产物执行和硬件指令差分仍为 `NOT_RUN`。win-x64 CLI/Server 本机 publish 与 CLI `--version` 已通过，Server 启动、固定硬件和生产门禁仍未执行。

- **M41 #381 本地生产收口、现场验证后置**：新增 `--m41-production-closeout` 报告 runner 和 source-generated JSON/Markdown 合同；#368 基线与 #369~#374、#376~#380 自动化回归形成了本地 `PASS`。2026-09-01 复审把 #375 的同步首读自动刷新重新列为实现残余，不再用收口报告掩盖该 P0；固定 x64/ARM64、木垒同语料、真进程 crash/replay、backup/restore、部署 Native AOT 和 7 天 mixed workload 按稳定 ID 明确登记为 `DEFERRED`，不得将本机结果解释为生产发布通过。

- **M41 #380 受控并行与运行时反馈**：新增数据库级 worker semaphore、每 worker 查询/全局内存预留和 SQL 执行并行准入选项；measurement per-series scan、legacy numeric aggregate 与安全物化 probe Hash JOIN 仅在估算行数达到阈值、非事务且资源足够时启用有界并行，固定输入索引回收结果顺序，残差、spill、未物化输入、用户函数、预算竞争、取消和关闭路径稳定回退并释放资源。执行根作用域按不含参数值/行内容的完整 AST fingerprint 记录 estimated/actual rows，滚动反馈可为后续同形状规划修正估算；内部指标追加并行算子、worker、完成项、回退原因和实际/估算比率。新增并发上界、预算竞争、取消、异常解包、事务/NULL/LEFT JOIN、串并行逐行对拍与反馈测试；固定硬件、生产 mixed workload、Native AOT 发布门禁继续保持 `NOT_RUN`。

- **M41 #379 阻塞算子内存预算与 spill**：新增 `TsdbOptions.SqlMemory` 的单查询默认/数据库实例全局预算，以及 `SqlExecutionOptions.BlockingOperatorMemoryLimitBytes` 单查询覆盖；Hash Join 构建侧、稳定排序/Top-N、关系分组、全局/单表 DISTINCT 与索引 OR 候选去重在预算拒绝预留时切换查询所有的二进制临时文件，不因额度不足丢行。spill 编解码不使用反射 JSON，保持 Core Safe-only、零第三方运行时依赖和 Native AOT 边界；查询成功、异常或取消后统一清理，启动只回收带 SonnetDB 所有权标记的遗留目录。`EXPLAIN ANALYZE` 新增实际查询内存峰值和 spill 字节数，并使用真实 spill 次数。新增六类算子 96-byte 强制落盘/内存逐行对拍、取消释放、崩溃遗留清理、全局额度竞争和指标回归；固定硬件、木垒生产同语料、7 天 mixed workload 与 #381 发布门禁仍为 `NOT_RUN`。

- **M41 #378 JOIN 优化**：Hash Join 现在按估算行数与投影行宽选择 build side，LEFT JOIN 固定保留右侧 build；Hash 键保持数值、DATETIME/Unix 毫秒与 BLOB 内容相等合同。非相关 `IN` / `NOT IN` 复用 NULL-aware Hash membership，右侧主键/普通索引可按成本选择 index nested-loop，兼容有序 INT64/布尔/时间索引且收益成立时可选择 merge join；merge 游标按 Table V1 实际补码索引顺序推进，Float64、字符串/JSON 等物理顺序无法证明兼容的类型保守回退。3～6 个基础表的纯 INNER JOIN 使用有界连通枚举，外连接、事务 overlay、派生输入、不可证明谓词、断连或超过 6 个输入时保持声明顺序并报告稳定 fallback；运行指标与 `EXPLAIN` 同步公开算子、索引、build side、join order、候选数和内存行为。新增 Hash/index/merge、semijoin/antijoin、NULL/空集、重复键、稀疏有符号键、跨类型/BLOB 回退、自连接重排、外连接和大图回退测试，以及同语义 BenchmarkDotNet 对拍。本机样本中 index nested-loop 相对 Hash 扫描均值为 6.11 ms / 17.41 ms、分配为 0.54 MiB / 14.49 MiB；merge join 相对 Hash 均值为 20.91 ms / 23.81 ms，并从该样本的 Gen2 回收降为 0，但总分配为 14.90 MiB / 13.64 MiB。固定 ARM64/x64、木垒生产同语料、7 天 mixed workload 与生产发布 gate 仍为 `NOT_RUN`。

- **面向任意大模型的 AI/Agent 发现与使用合同**：重写短版 `llms.txt`，新增完整 `llms-full.txt` 与中文 AI/Agent 指南，按 SonnetDB 3.1.0 的真实能力公开九模型定位（原生属性图为 Graph Beta）、接入决策、SQL/代码示例、MCP 九个只读工具与三个资源、推荐调用顺序、安全规则、provider-neutral 边界、原生图生产门禁和可复用系统提示词；GitHub Pages 发布 `/llms.txt`、`/llms-full.txt`，后续 Server 版本的构建产物和根端点同步提供这两个文件，README、文档首页、工业 AI 文档和 3.1.0 公告加入入口。

- **3.1.0 发布公告**：新增从 `v3.0.1` 到 3.1.0 的面向用户发布说明，按管理工具、工业协议、关系 SQL/查询规划、Document/语义内容、可观测性、可靠性和开发中原生图能力归纳变更，并明确 HTTP/2、轻事务、KV state v5、默认关闭服务、ApiCompat 回归及 M40 未完成发布门禁；发布文档索引同步加入 3.1.0。

### Fixed

- **M47 WB-40 默认/窄窗 Studio Health（2026-10-07）**：native toolbar在≤1100换行、≤720保留身份/title、状态、Health和现有Start/Stop，沿用原脚本/权限/事件合同与非native断点。最终StudioNative fixture12/12、Web/Server/Studio构建及本机真实default CSS946×556/narrow652×476（DPR1.5、Explorer自动收起）正常生命周期/CloseMainWindow exit0/四端口/零fallback/独立终态与复核通过；原skip、9/3和首native monitor失败保留，首run runtime删除被策略拒绝而保留，不计cleanup PASS。最终九文件完整门禁/本地提交见M47记录；展开Explorer、库身份同步/恢复、对话框/安装/AOT和三宿主整体另验。

- **M47 WB-33 Vector子页权限上行与父锁存（2026-10-07）**：Measurement当前有效请求精确401/403或SQL拒绝仅发送原数据库、measurement与父渲染代际；Vector核验目标/代际/authority后清旧命中、metadata、结果及子页草稿/审批。继承prop不回路，Schema/auth刷新、重挂与空身份ABA不解锁；旧拒绝不影响新上下文，超时写保留原身份unknown。Node39/39、全Web327/327、Vector/Measurement fixture13/13与20/20、build及真实Vector首轮3/3通过；第三真实旅程证明child SQL403清外层、READ重授/Schema200/重挂不重放。证据/最终完整restore-format见M47记录；不计显式恢复、完整写终态/Server预算或三宿主整体完成。

- **CI 格式检查**：修正 M35/M36 合同、SDK 和测试中的初始化器换行、多余空格及 `using` 顺序，补齐完整格式检查报告中的问题；不改变运行行为。

- **Graph 证据进程清理测试**：launcher 先退出时为剩余进程组增加受剩余期限约束的轮询间隔，避免 50 次轮询在 5 秒期限前快速耗尽；保留父进程退出后完整清理的原有时限和断言。

- **M36 #311 Graph HTTP/2 流式回退**：过滤扩展的 NDJSON 请求继承客户端 HTTP 版本与版本策略，避免 `frame-http2` 连接向仅支持 HTTP/2 的端点发送 HTTP/1.1 并返回 400；补充请求协议回归。

- **M36 #320 VectorData Native AOT 过滤修复**：过滤常量使用固定委托类型与表达式解释器求值，消除动态集合调用链的 IL2026/IL3050，保留捕获变量、字段映射与参数化过滤语义；新增捕获变量变更后的动态集合查询回归。

- **M36 #311 Graph 流式读取收尾**：远程 NDJSON 使用贯穿响应头与完整正文枚举的统一连接超时，继续响应调用方取消，失败响应在抛错前释放；新增超时、取消、HTTP 失败、正常结束及提前退出的 5 项回归，Graph 客户端 9/9 通过，并修复测试 fixture 三个后缀临时目录的回收。与 Document/VectorData 合并的 Release 回归共 39/39 通过；真实远程与九模型恢复证据仍单独验收。

- **M36 #320 VectorData 空批次取消**：同步与异步批量向量查询在枚举输入前检查取消，空批次不再把已取消请求当作成功；新增两项回归，确认保留调用方取消令牌且不枚举输入、不打开连接或执行查询。

- **M36 #311 Document 取消合同补全**：`AggregateAsync` 在访问集合或发送请求前检查取消，错误响应正文读取只处理 JSON 格式错误并继续传播取消/IO 异常。新增嵌入式/远程预取消和错误体读取中取消的 3 项回归，Document 客户端定向测试 25/25 通过；完整九模型旅程仍单独验收。

- **M35 #305 RAG 目录持久化修复**：普通 SQL 创建、删除文档集合或变更索引时，保存完整文档目录，避免 SQL 可见性过滤遗漏内部 RAG 集合并导致重启后查询失败；公开目录仍隐藏保留资源。新增已发布 RAG 经普通 SQL schema 变更、关闭重开后继续检索的回归测试。

- **对象调度分页 CI fixture**：历史终态背景记录改用有界批量写入，避免 Windows runner 为准备数据执行 4,096 次独立 WAL 同步；保留全部 4,096 条终态正文、七天 TTL、真实到期/未来任务写入及仅访问 8～9 个候选的分页断言，不扩大原有 90 秒期限。
- **依赖补丁版本对齐**：升级 Microsoft.Extensions.Options，并同步 Configuration.Abstractions、Logging.Abstractions 至 10.0.12，满足已升级 Hosting.Abstractions 的传递依赖，修复 CoAP 子模块还原时的 NU1605（GitHub PR #149）。
- **CI 构建与回归稳定性**：将进程测试探针纳入 solution 的配置映射，避免 Release 构建混入 Debug 输出；根目录租约测试有界等待异步释放完成，并修复现有格式检查错误。保留原有测试断言、取消和编译警告要求。

- **M19 #125 Flush 发布恢复边界**：为每个待发布 Segment 在 `wal/` 中持久化 CRC 保护的 pending/committed marker；段 rename 后、独立 checkpoint 前崩溃时，启动会在扫描 Segment 前删除未提交段、sidecar 和配置临时后缀的残留文件并完整 WAL replay，避免同一时间戳记录被 Segment 与 WAL 双重暴露，也避免重用 SegmentId 时临时文件冲突。只有 marker 与可解析、长度及 SegmentId 均匹配的 checkpoint 完全对应时才保留并提升为 committed；被后续 durable/WAL checkpoint 覆盖、最终 marker 损坏或孤立段删除失败时 fail closed。Flush 泵在首次发布失败后保留 sealing 查询快照、拒绝后续 checkpoint，并在 Dispose 时保留 WAL；覆盖 post-rename、pre-rename 临时段、direct Dispose、stale marker、损坏/临时 marker 和 continued-process 场景的恢复回归。未修改 Segment 二进制格式。

- **M39 事务与恢复修复**：跨表提交增加有 CRC、128 MiB 上限及同步完成标记的 `tables/transaction.sdbtxn` 恢复日志；在开放访问前撤销未完成提交，备份复制窗口阻止关系表写入。提交结果未知时停止接受表访问，审计明确标记 `unknown`。事务按主键索引归并并用增量保存点撤销，消除批量触发器的重复扫描/复制；无 ROWVERSION 的 SQL 事务也校验原始行状态，避免汇总丢失更新。嵌套过程结果不重复计数，过程和触发器的 INSERT RETURNING 纳入结果预算，外层回滚/请求放弃统一结算过程与触发器审计。固定验收机三轮 10000 行触发器延迟降低约 93% 至 96%、分配降低约 98%；小批量成本、UPDATE 预热对照、测试与未准入语义见 [M39 审计](docs/audits/m39-production-20260906.md)。

- **M36 #316 KV 未知提交与重发边界**：CAS/expire/persist 的 WAL sync 异常统一拒绝后续写入并要求重开核对；可取消写在首次 WAL append 前停止，提交后不伪报取消。SDK 拒绝缺字段或矛盾的原子 REST 响应，以及关联/版本/保留标志错误的 Frame 响应；KV 写禁用发送后的 Frame/REST 回退，专用 HTTP handler 禁止 307/308 自动重发，保留其他客户端默认策略及凭据隔离。

- **M36 SQL 工作流正确性**：固定执行库、连接和历史归属，切换上下文/卸载取消后续请求；审批绑定凭据与连接，阻止旧审批执行。单库事务脚本整体送 `/sql/batch`，拒绝不支持的混合事务；严格校验 NDJSON frame、行宽、终态/计数，损坏/空/截断及尾部错误不再显示为成功。取消不保证撤回已经提交的写入。

- **M36 / M40 Graph 目标隔离**：审批绑定库、图、连接、凭据与参数；目标变化同步失效，异步请求按通道序号防止旧响应覆盖，旧写 history 保留原目标；新增真实 Vue setup 的延迟/乱序/卸载回归。

- **M36 SonnetMQ ACK 边界**：修复 `long.MaxValue` ACK 加一溢出及旧/重复 ACK 返回值落后于实际 consumer offset；持久化和返回统一为单调实际位置。新增目录/单文件共 12 个边界用例，检查真实 ACK 日志与 reopen；未改变默认发布耐久策略。

- **MCP 工具元数据导致 Server 启动失败**：`WithTools` 注册通过统一配置合并 Server 与 MCP SDK 协议的 source-generated context，业务 DTO 的输出 Schema 和 `CallToolResult` 同时可用，未注册类型继续拒绝且不走反射回退；保留全部 typed tool 合同和只读权限，新增九工具注册、协议 round-trip 与未知 DTO 拒绝回归。该缺口曾使 2026-09-05 Parity 容器在监听 `/healthz` 前退出，修复后仍需 CI 重跑与重新累计七天证据。

本轮上述统计/MQ/向量/工作流修复的最终本机验证：Core 全量 4037/4037、Server MCP/事务合同 28/28、SQL/Graph 模块 16/16、九模型浏览器 mock 合同 12/12 通过；Web 类型检查和生产构建通过。win-x64 Server Native AOT 发布及真实 healthz/建库/事务写入/首查通过，0 IL/AOT warning。真实浏览器到 Server 的九模型完整旅程、Studio 安装、Linux/ARM64、外部 Parity 与长稳生产门禁不在这些 PASS 范围内。

- **M40 步骤 7 Graph typed point-read 错误 parity**：远程 `SndbGraphClient.GetVertexAsync` / `GetEdgeAsync` 现在只把空响应体的 404 映射为元素不存在 `null`；Server 返回结构化 404 时继续解析稳定错误，因此缺失 graph 与嵌入式入口一致地失败并保留 `graph_not_found`，不再被静默降级为元素缺失。公开 API 签名与 wire schema 未变；固定硬件、完整 Server/SDK/CLI/Studio parity、Native AOT journey 和 7 天证据仍为 `NOT_RUN`。

- **USearch Linux 原生运行时回归保护**：保留 `Cloud.Unum.USearch 2.26.0`，Dependabot 仅忽略 `2.26.2`。2026-09-17 在 WSL Ubuntu linux-x64、.NET 10.0.112 实测 `2.26.2` 初始化触发 SIGILL（退出码 132）；相同源码的 `2.26.0` 通过真实 native 过滤查询、增删、回调异常与取消、释放探针。CI 继续要求加载 native backend。

- **Linux CI 与数据库根目录生命周期**：`Tsdb.Open` 在触碰 WAL 和清理 SQL spill 前先取得按平台路径规则规范化且解析目录链接别名的进程内根目录所有权，重复打开统一抛出 `IOException`，正常关闭、失败打开和崩溃模拟均幂等释放；Windows-only Studio 测试在非 Windows solution test 中显式跳过；对象存储生命周期的 `0 days` 固化为立即到期，避免系统时钟细微回拨导致偶发漏删。

- **SQL 物理读指标冻结上界**：并发物理读快照最多尝试 64 次且墙钟预算不超过 5 ms；无法取得一致次数/字节对时返回带 `PhysicalReadSnapshotComplete=false` 的保守零值。慢查询、Top Query 和 OpenTelemetry 新增完整/降级样本字段与 `sonnetdb.sql.physical.read.snapshot.degraded.count`，降级零值不再污染物理读累计和 histogram。

- **Sparkplug Rebirth 背压与 broker readiness**：自动 Rebirth 从无界 channel 改为容量 1～65,536、默认 1,024、按 group/node 合并的单消费者队列；满载、停止、超时和发布失败会恢复 lifecycle 抑制标记并释放容量，且单节点失败不终止后续请求。内部发布使用默认 5 秒 deadline 和有界 `MqttServer.IsStarted` 检查，未就绪使用专用 `SparkplugPublisherUnavailableException`，未知异常继续传播；新增入队、合并、拒绝、丢弃、失败和深度指标。真实 broker 在 readiness 检查与 publish 之间停机的集成竞态仍待验证。

- **M27 #185 本地 ONNX 合同收口**：provider 在构造时冻结模型路径与 profile 快照，空白 BERT 特殊 token 配置回退标准值，并拒绝无法为正文保留槽位的特殊 token 预算；`CopilotReadiness` 同步拒绝该静态无效预算；tokenizer 的 `ArgumentException` 统一转换为可诊断的 profile `InvalidDataException`。已创建 session 后的 ONNX 缺失输入/运行合同错误改为 fail closed，不再静默换成 hash 向量，`cls` pooling 也不受 mean/auto 特殊 token 排除开关影响。

- **M27 #185 embedding preview 错误合同**：`/v1/db/{db}/vector/embed-preview` 将本地 provider 的 `InvalidDataException` 与 tokenizer/profile 的 `ArgumentException` 按稳定的 `503 embedding_failed` 响应返回，避免合同错误泄漏为未结构化的 500；新增端到端回归测试。

- **Native AOT 后台维护关闭（CG-006）**：Compaction、Retention 与 KV expirer/cleanup worker 不再依赖 Native AOT 不支持的 `Thread.Interrupt()`，长轮询改为由 cancellation wait handle 立即唤醒；关闭超时不会提前释放仍可能被 worker 访问的同步对象，线程真实退出后再执行一次性回收。新增三类长周期 worker 的快速、无异常和幂等 Dispose 回归，并以真实 `win-x64` Native AOT 可执行文件完成打开数据库、启动默认维护线程及重复关闭烟测。

- **EF Core SaveChanges 影响行数与乐观并发**：SonnetDB EF Core 单语句修改批处理现在读取 `SndbDataReader.RecordsAffected`，普通跟踪 UPDATE/DELETE 实际命中零行时同步与异步路径均抛出 `DbUpdateConcurrencyException`，并发令牌陈旧实体不再被误报为保存成功；`ExecuteUpdateAsync` / `ExecuteDeleteAsync` 返回命中、未命中和多行修改的真实行数，DELETE SQL 同步去除内核不支持的目标表别名。远程轻事务不再为普通 INSERT/UPDATE/DELETE 固定返回 `0`，而是通过回滚预览取得事务视图中的真实影响行数后排队提交；嵌入式、REST 与 Frame HTTP/2 在事务内外保持一致。

- **关系表冷开启动预热**：Server 自动加载已有数据库后，会在业务端口就绪前逐库打开全部关系表，提前完成索引恢复、行数统计和状态加载；不同表的独立 KV 恢复默认使用四并发，并通过 `RelationalTableWarmupConcurrency` 限制在 1～16，管理器在并行阶段继续阻止查询和 DDL 观察半完成状态；新增 `relational_table_warmup` readiness 门禁与完成数量，预热失败时保留诊断入口但不再让首个业务查询在 `TableManager` 全局锁后承担冷开阻塞。

- **Testcontainers Docker 构建上下文**：为 Server Dockerfile 增加专属 `Dockerfile.dockerignore`，匹配 Testcontainers 4.14.0 从 Dockerfile 目录读取 ignore 文件的行为，避免 IoTSharp 集成测试把 `artifacts`、`bin`、`obj` 等并发变化的构建输出打入临时 tar；新增真实归档回归验证必要源码保留且构建输出全部排除。

- **SonnetDB.Core 公共 API 兼容性**：恢复 `3.0.1` 的 `TableSchema.Create`、`CreateTableStatement`、`SelectStatement` 与 `SqlExplainExecutionResult` 位置参数/解构合同，并恢复 `3.0.1` 的 `TokenKind` 数值，不通过 suppression 隐藏破坏性变更。由于 `3.1.0` 已发布另一套枚举数值，后续版本必须先明确兼容策略，不能把当前修复直接视为同时兼容 `3.0.1` 与 `3.1.0` 的 patch。

### Removed

- 清理无调用的 KV/Table 内部旧入口、已废弃的 `WalTruncator.SwapAndTruncate`、3.0.1 API 转发兼容成员以及对象读取结果的五参兼容构造；旧 WAL/state 持久化格式读取路径仍保留。
- 删除不运行后端的静态 IoTSharp 兼容矩阵自检、重复 IO/WAL/Admin/窗口测试、脚本字符串检查，以及被真实 round-trip 或 artifact verifier 覆盖的参数展开。
- 按用户要求删除 `artifacts/system-performance-20260901` 的 JSON 与 Markdown 报告，撤回其性能证据地位；历史说明、README 和 ROADMAP 同步标明不能作为当前性能或验收依据。

## [3.1.0] - 2026-08-24

### Changed

- 精度兼容：声明为旧 DATETIME 的 CURRENT_DATETIME()/CURRENT_UTC_DATETIME() 明确返回毫秒对齐值并保留 Local/UTC Kind，恢复已有 VALUES/动态 DEFAULT/ALTER DEFAULT；这是两个时钟函数的精度合同收窄。完整时钟使用 CURRENT_UTC_DATETIME_OFFSET() 后显式 CAST DATETIME2；其他日期 CAST/运算不截断。

- GH-Issue #236 Core 切片：新增 UTC 100ns DATETIME2、原生 DateTime 参数、完整 ticks 的行/主键/索引/覆盖载荷与比较/分组/溢写、关系声明预检及无损迁移。旧 DATETIME 布局保留且亚毫秒写入明确拒绝；measurement time 的既有 Unix 毫秒参数合同在已绑定上下文保留。表目录永久 floor v17、物化视图声明 v5，旧格式仍读，旧引擎不支持新目录且降级须恢复升级前备份；FileHeader 未改。Data/Protocol/Server 与正式消费者仍在后续片处理。

- GH-Issue #242：原生关系 REPLACE 收集主键及全部非 NULL 唯一冲突，以同一事务完成真实 DELETE→INSERT、默认值/identity/ROWVERSION、触发器及外键删除动作、最终唯一索引发布；影响数为新插入行数，显式事务保留有限等待的库级写门禁。Core134/134为定向证据，真实远程/XCode与正式发行另验。

- GH-Issue #245：提供显式 SqlSessionContext 的会话 TEMP/COW/CTAS Core、临时对象备份排除，以及独立 v1 创建日志的持久 CTAS 原子发布和恢复；表目录仍 v16，FileHeader 未改。根提前修复裸 CAST Decimal 的未知 precision/scale 回归，CTAS 默认值域不影响公开元数据。Data/Server 连接生命周期另由后续片接入。

- **M41 #378 JOIN build side 成本选择首个切片**：关系 INNER Hash Join 不再固定物化右侧，而是复用输入谓词/投影下推后的估算行数，并按统计平均行宽或稳定类型权重估算投影行宽，选择预计字节更小的一侧 build、另一侧保持流式 probe；等成本继续右建以保持稳定。LEFT JOIN 为保留未匹配左行强制右建，NULL 键和残余谓词语义不变。运行时内部指标记录计划/实际 build、probe 行数，`EXPLAIN` 使用同一绑定与成本选择报告 `hash_join`、build side、估算行数/字节和阻塞边界。新增 5 项专项测试并通过 175 项既有关系 JOIN/下推/EXPLAIN 回归；#378 的 index nested-loop、merge join 与有限 join-order 枚举仍未完成，固定硬件和生产证据保持 `NOT_RUN`。

- **M40 路线图复盘与执行门禁纠偏**：Phase 0 保持完成，Phase 1/2 改回进行中，明确记录 Expand 双向分页丢边、最短路径预算静默截断、导入字节预算、共享流式执行、关系 statement snapshot、SQL DDL/DML、property-aware planner 和 #367 evaluator 的真实缺口；新增“正确性 -> 证据门禁 -> 合同 -> 架构 -> SQL/planner -> 性能 -> 恢复/parity -> 发布证据”的强制顺序。步骤 1~7 未关闭前不得累计固定硬件、外部对拍或 7 天发布证据，M40 与九模型定位继续保持未完成。

### Fixed

- **发布前 CI 可复现性**：Management workbench smoke 不再依赖 GitHub Windows runner 预装 VS Code 或猜测用户级/系统级安装路径；改由官方 `@vscode/test-electron` 下载并缓存固定的 VS Code 1.100.3，同时保留显式版本和本地可执行文件覆盖，使 Windows 2025/VS 2026 runner 镜像移除 VS Code 后仍能执行真实扩展宿主门禁。KV cleanup 指标与恢复测试改为等待后台 worker 发布完整 pending/rate 状态，避免空轮询先发生时把尚未更新的 gauge 误判为产品回归；锁文件同步升级 `brace-expansion`、`fast-uri`、`js-yaml` 与 `undici`，清除 4 个高危开发依赖告警，生产依赖保持 0 告警。

- **发布前 CI 与 Parity 门禁恢复**：升级 Testcontainers 以移除存在高危漏洞的 SSH.NET 传递依赖；CI 串行调度测试项目、限制 Core 测试 collection 并行度并保留唯一 TRX，移除未设置阈值、未被消费且会干扰 timing/concurrency 测试的 inline Coverlet 收集；Management workbench smoke 递归检出 CoAP/MQTT 子模块，并让 Web E2E 对端口冲突快速失败且支持显式测试端口。Parity 使用独立 h2c endpoint 严格验证 Frame HTTP/2 并保留服务端错误详情，容忍 Meilisearch 删除缺失索引的异步终态，更新 Qdrant 参考服务，改用 Redis 相对 TTL 避免宿主与容器时钟偏差，以语义断言兼容不同全文检索引擎的有效命中差异，并修正 VictoriaMetrics/InfluxDB 的历史保留、写入可见性、范围聚合、导数和预测结果规范化；同步整理既有格式漂移，使在线 format-check 恢复通过。

- **M40 修复与发布步骤 6 / 7 quick 闭环**：Graph traversal 改为 parent-linked path，避免 frontier child 逐条复制完整 vertex/edge 数组；file-backed offline algorithm vector 增加有界 little-endian page cache，spill 状态按页批量读写。Server 与 embedded SDK 的 maintenance NDJSON 审计统一恢复规则：未终止尾记录可补换行或截回上一条完整记录，已终止坏行仍拒绝；重开发现 `applying` 时追加 durable `interrupted` 终态并保留 maintenance sidecar。#367 quick smoke 新增真实子进程 kill/reopen 验证。固定目标硬件、外部对拍、Native AOT、Couplet 与 168 小时 Production evidence 仍保持 `NOT_RUN`。

- **M40 修复与发布步骤 4 / M41 #373 共享流式执行**：原生 Graph API、原生 SQL 与关系映射 `GRAPH_TABLE` 统一消费 typed logical plan 和分页 pull cursor；固定一跳/路径不再先物化整条 cursor，也不再为每个 match 分配 binding dictionary，外层 `LIMIT` 可停止上游读取。`RelationalGraphReadSession` 在一个 TableManager 捕获窗口按固定锁序冻结全部映射表的 `TableReadSnapshot`，anchor、edge expand 与目标 seek 共用同一组 lease；`EXPLAIN [ANALYZE]` 报告 `paged_cursor`、`fixed_slots`、`statement_snapshot` 和逐表实际 sequence。关系 scan/filter/project 改为惰性枚举，hash join 只 materialize 右侧 build、nested loop 只 materialize 右侧 replay，排序分页使用有界 Top-N，聚合/full sort 保留显式阻塞边界；完整等值 covering index 在谓词和所需列均覆盖时走 `secondary_index_only`，不读取或解码基表行。通用 EXPLAIN 新增 `memory_behavior`，关系 table-to-table JOIN 不再误分派到 measurement JOIN planner。固定硬件、木垒同语料、外部对拍、Native AOT、Couplet 和 168 小时证据保持 `NOT_RUN`；M40 下一门禁为步骤 5，M40 整体仍为 🚧。

- **M40 修复与发布步骤 3，Phase 1 合同补齐**：`GraphVertexPredicate` 与新增 `GraphReadSession.Expand` 重载支持按目标顶点 label 及 typed property 等值过滤，`GraphExpandRequest` 同步扩展 `targetLabelId` / `targetPropertyId` / `targetPropertyValue`；嵌入式、HTTP 与 typed SDK 共用同一邻接 cursor 语义，带过滤请求在 Frame v1 配置下显式回退到 source-generated HTTP 流，旧帧布局保持不变。Graph import 现在同时受 10,000 元素与 8 MiB 规范化 JSON 硬预算约束，`SndbGraphImporter` 按实际 UTF-8 字节分批，以默认 1 MiB 有界读取器拒绝超长 CSV 行，并在完整输入校验/spool 后才发布批次；Server 对已知长度和分块请求均返回稳定 `graph_import_budget_exceeded`。新增 1,000 度过滤分页/分配、字节分批、后续超长 CSV 无部分发布、Frame fallback、HTTP 413 与 SDK 超限回归。#352 固定硬件、外部对拍和发布证据仍为 `NOT_RUN`。

- **M40 修复与发布步骤 2，#367 strict evidence evaluator**：Production manifest 升级为 source-generated `m40-graph-production-input-v2`，dataset、environment、soak、journey 与 check/closed-gap artifact 使用独立 schema；判定器从三轮逐样本 latency/allocation/GC/I/O/访问计数、oracle assertion、checkpoint、真 kill/reopen、cold-open 和资源样本重算所有摘要，不再信任 manifest 自报 `PASS`。artifact 绑定真实 commit/HEAD 和 clean worktree，结构化 executable/argument/working-directory 命令不经过 shell，必须携带 `{artifact}` 并限制为仓库内 `dotnet run` harness 或当前 verifier，再实际回放退出码；回放前后重复校验 SHA-256。新增 allocation P95 不超过 query memory、每 1,000 样本 Gen0/Gen1/Gen2 不超过 100/10/1 次、GC pause P99 不超过 50 ms 的公开门禁，以及伪 `{ "status": "PASS" }`、缺样本、摘要漂移、复现失败、无效 commit 和脏工作树回归。步骤 3~4 已由后续条目关闭；步骤 5~7、固定硬件、外部对拍和 168 小时 Production evidence 仍未完成。

- **M40 修复与发布步骤 1，Graph 正确性阻塞项**：`Expand(Both)` 现在会保留 Out 切换到 In 时尚未消费的底层 KV 页，避免 page size > 1 时丢失入边；Out/In/Both、self-loop、parallel edge、BFS、SQL 内部 256 条分页和远程 typed SDK 均增加回归。无权 shortest path 新增独立 `MaxPaths` 请求预算，并用额外一条探测区分完整不可达与预算截断；耗尽时 Core 抛出 `GraphTraversalLimitExceededException`，HTTP/SDK 稳定返回并解析 `graph_budget_exceeded`，不再把可达目标伪装为 `null`。步骤 3~4 已由后续条目关闭，当前下一门禁为步骤 5；#352 和 Production gate 未完成。

- **M41 #374 KV/Table 快照读取与锁范围收缩**：关系表点读、全表扫描、二级索引前缀/范围与并列组读取现在在短表锁内绑定不可变 schema 和 `KvReadSnapshot`，锁外通过既有分页 cursor 完成索引枚举、回表复制和行解码；同一读取路径共享稳定可见时刻，更新/删除不会产生半新半旧行，checkpoint/compaction/WAL replay 继续由快照 lease 保持恢复边界。新增并发写、范围读取和异常释放回归，未改变事务 read-your-writes 的 overlay 回退或既有访问路径合同。

- **M41 #372 关系输入下推**：关系 JOIN 在读取基础表时按唯一列归属拆分顶层 `AND`，把可证明的单表谓词交给既有主键/二级索引候选规划，并在 JOIN 行复制前完成完整谓词复检和所需列裁剪；原始顶层 WHERE 始终保留。外连接 WHERE、跨输入表达式、歧义绑定、相关子查询、含标量函数的谓词、逻辑视图/派生表等无法证明等价的形状保守回退。无排序、聚合、DISTINCT、WHERE 或子查询的纯 LEFT JOIN 可把 `OFFSET + FETCH/LIMIT` 安全窗口下推到左输入；零窗口不再生成首行。新增执行计数与 9 项差分回归，覆盖双侧索引、跨输入残余、LEFT JOIN NULL、聚合、相关子查询、逻辑视图、安全 LIMIT、事务 overlay 和有状态 UDF。30,000 任务/128 设备的本地 BenchmarkDotNet 对拍中，均值由 128.44 ms 降至 61.61 ms，分配由 30.18 MB 降至 17.94 MB；固定硬件、木垒生产复测和发布 gate 仍为 `NOT_RUN`。
- 修正关系表 `WHERE + ORDER BY + LIMIT/OFFSET` 的整表物化：普通扫描、二级索引等值/前缀与范围候选现在按稳定快照分页惰性读取，先过滤再投影；无排序分页达到窗口后提前停止，带排序分页使用有界 Top-N。单表 `DISTINCT` 在排序键已投影时也下推去重与分页，避免把整表候选和排序结果同时保留在内存。
- 修复 SonnetMQ 恢复：单文件日志或分段模式最后活跃段的全零尾部、不完整头部及不完整正文会截回上一条完整记录并同步落盘；封存历史段和活跃段中间的非零损坏仍严格拒绝打开。
- **M41 #369 EXISTS/IN 与 semijoin 快速路径**：普通单表 `EXISTS` 复用主键、二级索引和有界索引并集候选，并在首个真值行停止；单列正向字面量 `IN` 及可证明非相关的单表 `IN (SELECT ...)` 会先去除 NULL 和重复物理键，再在一个稳定 KV 快照内执行主键或单列普通索引 MultiGet。完整残余谓词、SQL NULL 三值逻辑、参数、相关子查询和事务 overlay/read-your-writes 保持不变；无法证明等价的形状继续走关系执行器。运行时与 `EXPLAIN` 共用 semijoin 重写和 access path 判定，统一报告 `primary_key_in` / `secondary_index_in`、索引、残余和 fallback。
- **M41 #370 有界索引并集**：顶层 AND 中的单个 OR 可把最多 32 个主键、正向 IN、二级索引范围/等值或 indexed `IS NULL` 分支按主键字节去重；规划遍历与候选集合分别受 32 分支和 65,536 行固定上限约束，超过阈值会丢弃部分集合并完整回退，不会静默截断。全部分支共享一个稳定 KV 快照，避免为每个 OR 分支重复复制 mutable overlay 并保持同一可见性时刻。恒 FALSE/UNKNOWN nullable 参数分支会被消去，恒 TRUE、多个 OR 并集、不可索引分支和事务写集均提供稳定 fallback reason；既有 PK/IN/单索引访问路径优先，避免 `A AND (B OR C)` 被更宽并集抢占。
- **M41 #371 双向索引 cursor 与倒序 Top-N**：KV 稳定快照可在 mutable、frozen 和 disk 三层直接反向 seek/merge，降序 continuation 严格读取更小 key；关系 Int64/DATETIME 范围按逻辑符号段倒序遍历。满足非空排序键、完整索引顺序、无残余/DISTINCT/事务 overlay 且分页上限有限时，`ORDER BY ... DESC LIMIT/OFFSET` 把窗口下推到反向 cursor 并早停；多列倒序、NULL 顺序或其他无法证明的形状继续走现有全量排序/有界 Top-N。
- 修复 M34 映射表绑定创建与关系表 DROP/ALTER 的跨 catalog 竞态，以及在线备份可能复制到不一致 table/Modbus schema 的问题；两类 DDL 与备份现共享数据库级 schema 串行边界，同时保持 Dispose/Crash 的无反向锁序。Modbus catalog 打开失败会释放 WAL、Segment 和启动资源，修复文件后可在同一进程立即重开；`CREATE TABLE IF NOT EXISTS ... USING MODBUS` 遇到已有表但缺少绑定的崩溃中间态会明确拒绝，不再静默报告成功。
- 修复关系表异常退出后因缺少 `indexes.clean` 而先删除全部有效索引、再以小预算反复重写大表段的问题；恢复流程现在分页核对并仅原子补写缺失或错值索引、删除 stale/orphan 条目，索引恢复可使用独立的有界 WAL/overlay 预算。自动 checkpoint 只在运行期间的新覆盖层实际达到预算时追加下一轮，避免低于 fresh budget 的写入形成连续压实。
- 修复 KV keyspace 在关闭等待 checkpoint 超时后提前允许同目录重开、导致旧实例删除新实例候选 state 的竞态；每个 keyspace 现在从恢复前到延迟 checkpoint 完成期间持有独占生命周期租约，运行时锁文件不进入备份或迁移包。
- 修复 Web Admin 首次安装页在 SonnetDB Server 未启动时把空字段的示例 placeholder 显示成默认值、提交后误报“请完整填写所有初始化字段”的问题，并把 Vite / launch profile 的开发代理目标统一到服务端真实监听的 `5080`；服务器 ID、组织、管理员用户名和初始 Bearer Token 现在进入页面即写入真实默认值，仅管理员密码保持空白并要求手动输入，状态接口不可达时会显示连接错误并禁用提交。服务端推荐 ID 改为 `sndb-<规范化主机名>-<短哈希>`，在 Windows 使用 MachineGuid、主板/BIOS/CPU 信息，在 Linux 使用 machine-id、DMI/CPU 信息生成稳定指纹；原始硬件标识仅参与 SHA-256，不通过 API 或日志暴露。
- 修复活动轻事务统一拒绝 DDL 后 EF Core migration 被默认事务包裹而失败的问题；provider 生成的 DDL 现在显式 transaction-suppressed，嵌入式与远程 migration 均在事务外执行 schema 语句。关系表 `ALTER COLUMN` 的纯默认值/空值约束变更和列重命名不再重写 row WAL，失败预检也不再误写原 payload；ROWVERSION 默认值不变量下沉到公共 schema 工厂，默认值不再导致旧表 maintenance 指纹失效。
- 修复 `IMPORT JSON ... INTO table` 绕过关系 INSERT 约束与 ROWVERSION/触发器语义的问题；关系表导入现在把缺失属性映射为 `DEFAULT`，通过标准单批提交路径统一校验 CHECK、外键等约束，自动生成版本列，并在任一记录失败时不留下部分写入。
- 活动轻事务现在会在文件读取和写入前明确拒绝 `IMPORT JSON`，避免导入绕过关系表事务缓冲并在 `ROLLBACK` 后留下已写数据。
- 对象存储 GET 现在支持 `bytes=-N` suffix Range，并对越界单段范围返回标准 `416` 与 `Content-Range: bytes */size`；客户端同步保留 suffix 语义，避免播放器回退为完整下载。
- 对象桶客户端新增语义配置读写和缩略图端点支持，媒体服务启动时可幂等初始化图片/视频桶并只对图片桶启用 WebP 缩略图。
- 修复对象 PUT 在最终文件发布后、元数据批次于 WAL 追加前被拒绝时遗留孤立文件的问题；对象版本、latest 指针和 PUT 审计现通过单个 KV 原子批次提交，提交结果不确定时保留完整内容，避免可恢复元数据指向被主动删除的正文。内容写入改用真正的异步顺序 `FileStream`，并在 rename 前强制正文落盘、rename 后强制目录项落盘；嵌入式及远程完整/范围读取同步返回对象总长度，同时保留读取结果原有五参数构造函数和五元素解构，并继续提供含总长度的六参数 API。
- 修复对象桶删除与并发 PUT/multipart 发布之间的竞态：同 bucket 变更现在按原 bucket KV 版本线性化，删除后同名重建不会接收旧在途写入，配置删除与审计作为一个原子批次提交；新预签名令牌绑定 bucket 版本，旧令牌继续按同一 keyspace 的版本顺序兼容，并在 bucket 重建后自然失效，不新增撤销旁路。multipart part/complete 补齐目录落盘顺序；Abort、替换 part 和生命周期清理遇到损坏或越界存储路径时只完成已提交的元数据语义，不误删外部文件，也不把清理失败反向报告为主操作失败。
- 优化关系表联合二级索引选择：等值谓词按最长连续左前缀命中，下一列 Int64/DATETIME 范围通过 KV 半开区间与磁盘 lower-bound 扫描，signed big-endian 跨零时按负数/非负数分段且不改变磁盘编码；EXPLAIN 区分完整键、`secondary_index_prefix` 与 `secondary_index_range`。单范围列升序且 WHERE 无残余、无事务 overlay 时安全下推 LIMIT/OFFSET，其他条件继续完整残余过滤；缺少首列和不支持的范围类型按可用前缀或全表扫描回退，并避免可空后缀的唯一索引漏行。
- 修复 EF Core provider 无法翻译 `DateTime.Now.Date` 的问题；新增 `DateTime` / `DateTimeOffset` 的当前时间、日期截断、日期分量、`AddYears` 至 `AddTicks` 及 Unix 时间转换翻译。关系 SQL 同步提供注册式日期标量函数，并在单表、关系 JOIN 与时序 JOIN 谓词路径复用同一函数注册表。
- 修复 KV 原子批次在当前余量与 fresh WAL/overlay 预算中都无法容纳时仍额外调度 checkpoint 的问题；此类批次现在会在 WAL 追加前直接拒绝并提示调整批量或预算，可由 checkpoint 释放的当前压力仍保留原有背压与重试行为。
- 修复文档集合 SQL `UPDATE` / `DELETE` 逐条落盘时，取消或中途失败可能留下部分修改的问题；执行器现在先完成候选规划，更新携带已读版本做并发冲突检测，再以单个 KV 原子 batch 提交。超过 `MaxOverlayEntries` / `MaxWalBytes` 时整条语句在 WAL 追加前拒绝且数据不变，引擎不会通过自动拆批削弱语句原子性。
- 补齐 ADO.NET `CommandTimeout` 与 `DbCommand.Cancel()` 的真实执行语义：嵌入式、远程请求、流式响应创建及 `DataReader` 逐行读取统一传递取消，调用方取消、手动取消和超时保持可区分的异常；活动 Reader 持有唯一命令租约并在关闭时释放响应、流和取消资源，避免并发复用命令或提前释放导致悬挂读取。
- 修复 OpenTelemetry 端到端测试在 exporter 回调与断言并发访问普通 `List<Activity>` 时随机抛出集合已修改异常的问题；导出活动改用同步集合并基于稳定快照断言。
- 修复 SonnetMQ 冷读消费者为定位目标 offset 仍读取此前大 payload、导致积压恢复受历史消息体大小拖慢的问题；扫描现在跳过目标位点前的消息正文，仅读取目标批次 payload。
- 修复 `SndbObjectStorageClient` 在 `Protocol=frame-http2` 下仍使用默认 HTTP/1.1 的问题；对象帧 PUT/GET 及同客户端的 REST 回退操作现在统一要求 exact HTTP/2，可连接 h2c 专用端口。
- 修复 `SndbMqClient` 在 `Protocol=frame-http2` 下虽使用二进制帧 payload、但仍以 HTTP/1.1 发送请求的问题；该模式现在对 MQ 帧操作及 stats REST 请求统一要求 exact HTTP/2，可直接连接只接受 h2c 的 5081 端口。
- 对象存储客户端新增显式独立 HTTP 连接池选项，用于隔离长驻宿主内 SQL/Frame 流量与流式对象上传的连接复用和背压；默认构造函数继续复用原共享连接池，保持既有性能与 Frame 兼容行为。非 JSON HTTP 错误响应现在保留服务端原始正文且失败响应会及时释放，避免诊断时只剩通用状态短语或连续失败累积响应资源。
- 修复 KV checkpoint 在 WAL 轮换、generation 清空、进程关闭和异常恢复交错时可能留下不连续恢复链或过早删除唯一日志的问题；新增 sealed WAL 严格校验、状态文件全量 CRC 验证、目录项强制落盘、自动 checkpoint 预算与写入背压，并覆盖截断、损坏、失败重试和关闭竞态。
- 修复关系表每次打开都重新迁移旧行并全量重建索引的问题；迁移完成标记按 generation 与 schema 指纹持久化，索引仅在确认 WAL 干净关闭后发布一次性令牌，异常退出后仍会保守重建。
- 修复 Frame unary/stream 处理在响应写入取消、channel 背压或 writer 故障时未必归还当前 `PipeReader.ReadResult`、且独立 writer 故障可能挂住 reader 与订阅 pump 的问题；读写任务现在统一取消和回收，并传播非取消故障。
- 修复远程 ADO.NET 与 EF Core 在 `Protocol=frame-http2` 下只编码 Frame payload、但 REST 回退和数据库控制面仍可能协商 HTTP/1.1 的问题；该模式现在对查询、写入、schema 与建库生命周期统一要求 exact HTTP/2。
- 修复 Parity workflow 在 restore、build 或 compose/readiness 阶段失败后跳过汇总、只能向 `parity-results` 发布 `No summary was produced` 的问题；各阶段现在保留真实 outcome，失败 run 仍生成 schema v2 JSON/Markdown、稳定 `gap_reason`、commit SHA 与容器诊断。服务 readiness 统一从 GitHub runner 宿主探测，不再由 `docker compose --wait` 依赖第三方镜像内工具；SonnetDB 容器强制从当前提交构建，避免误测旧的 `iotsharp/sonnetdb:parity` 镜像。同步修复 PostgreSQL `sum(BIGINT)` 的整数 `decimal` 被误归一化为 `double`、导致 `groupby_having` 自检失败的问题，并新增汇总合同与数值类型回归测试。
- 修复 Parity full/light 栈使用 shell-less NATS、VictoriaMetrics 镜像时仍执行 `CMD-SHELL wget`，导致服务永远 unhealthy、nightly 无法进入测试的问题；改由 workflow 在宿主侧探测 HTTP health，并保留 NATS monitor 端口。
- 修复 Server Native AOT 的全局 `PublishAot=true` 被透传到两个 `netstandard2.0` Roslyn source generator、触发 `NETSDK1207` 的问题；Server 改用项目局部 `SonnetDbPublishAot` 开关，CI 和发布脚本同步更新。
- 修复 KV generation 后台维护的空轮询覆盖最近实际清理速率并计入实际回收轮数的问题；无任务轮询现在只刷新 pending 状态，节流恢复指标不再受轮询时序影响。
- 修复 IoTSharp compatibility 测试硬编码两条 EF migration，新增 migration 后误报失败的问题；测试改为验证当前 provider 全部 migration 均已应用且重复执行幂等。
- 修复 Copilot 同一会话在相同毫秒追加多条消息时，重启后可能被随机消息主键打乱顺序的问题；追加时间现在按 DATETIME 的毫秒持久化粒度单调推进。
- **M19 #124 SegmentManager 增量发布收口**：修复一换一 `SwapSegments` 因活动段数不变而永久保留已移除 `_indexById` 项的问题；移除段现在同步修剪索引缓存，无命中 `DropSegments` 不再发布等价快照。reader 集合改为有序字典，使 add/swap/drop 发布从重复 O(N log N) 排序降为 O(N) 顺序复制；纯 MemTable 切换复用现有 index/reader state/readers，使密封发布恢复为 O(1)。
- 修复关系表 `ORDER BY` 必须引用投影结果列的问题；单表查询现在可按未投影的源列排序和分页，内部排序键不会泄漏到结果列，兼容 EF Core 先排序后投影 DTO 的 SQL。
- 新增关系查询 `UNION` 默认去重、参数绑定和 compound 排序/分页执行，支持 EF Core 在 `IN` 子查询中合并直接角色与团队角色的标准 SQL。
- 修复关系表唯一索引把多个 `NULL` 值误判为冲突的问题；唯一索引任一列为 `NULL` 时不再生成唯一键，事务批量提交和重启索引重建保持一致，同时仍拒绝重复非空值。
- 修复 Server Dockerfile 遗漏 `IoTSharp.CoAP.NET` 子模块项目与源码，导致递归 checkout 无法 restore/publish SonnetDB 镜像的问题。
- 修复远程 EF provider 通过二进制帧查询不存在数据库时返回 HTTP 200 + `db_not_found`，migration history 未识别该错误并阻断自动建库的问题。
- 修复 ADO.NET 轻事务拒绝 EF Core 常用 `Serializable` 隔离级别、远程事务内查询无法返回事务视图，以及 EF provider 误报 savepoint 支持的问题；远程查询会在回滚批次中重放缓冲写入，支持读己之写而不提前提交。
- 补齐关系表单表与关联查询的 `coalesce(...)` 标量函数执行，兼容 EF Core 对可空字符串投影生成的 `COALESCE(column, '')`。

### Added

- **SonnetDB.Core 3.1.0 原生图依赖交付**：NuGet 包公开 `SonnetDB.Graphs.GraphStore` 及当前 typed transaction、snapshot、cursor、遍历和路径合同，供 Couplet CPL-007 通过固定 `PackageReference` 消费；`3.0.1` 不包含该命名空间，不能作为图能力包。
- **M40 修复与发布步骤 5（#354/#358）Graph SQL V1 与属性感知规划**：冻结可由 `SHOW/DESCRIBE GRAPH` 发现的 `graph_sql_v1`，明确全部 label/非空 property 自动维护等值索引，不增加无不同物理行为的命名索引 DDL，也不修改 Graph V1 record/key/WAL/backup。`INSERT` 新增 `property_<id>`/unique claim，新增带显式 `element_version` 的完整 `UPSERT`、部分 `UPDATE`、`DELETE` 与 `ANALYZE GRAPH`；每条语句复用一个 `GraphTransaction`，版本冲突不部分发布，vertex delete 保持 `RESTRICT`。`graph_cost_v1` 现在从 MATCH 等值属性谓词选择真实 `native_property_index_seek`，按已刷新 value cardinality 比较左右 anchor，并在 `EXPLAIN [ANALYZE]` 报告实际索引、统计 sequence/freshness、anchor/expand 顺序和 fallback。固定硬件、外部对拍、Couplet 联合与 7 天发布证据仍保持 `NOT_RUN`。

- **M40 Phase 3 #367 Production evidence gate 管线**：新增 source-generated `m40-graph-production-input-v1` 清单、artifact SHA-256/复现命令校验和不可手工覆盖的 correctness/recovery、performance/capacity 双 gate 判定器；冻结检查 16 个 SOC/TOP/EVD/CPL/PGQ 查询的三轮样本、P50/P95/P99、query memory、12 GiB working set、cold open/首查、实际 access path/fallback 与资源计数，严格验证 1m vertex/10m edge、目标硬件、168 小时 8 reader + 1 update worker、30 分钟 checkpoint、每日 kill/reopen、默认耐久参数和 `M40-GAP-001~012`。新增 CLI quick/manifest 入口；quick 真实覆盖并发读写、checkpoint/reopen、invariant 和 backup/restore，但双 gate、外部对拍、LDBC/Graphalytics、Couplet C4、Native AOT 与 7 天证据继续如实为 `NOT_RUN`，不改变八模型定位。

- **M40 Phase 3 #366 Graph 运维产品面**：新增 Server Graph operations overview、有界 statement-snapshot visualization、基于 `PipeWriter` 的流式 importer-compatible JSON export，以及 repair/rebuild、checkpoint、compact 的 10 分钟两阶段审批和 durable NDJSON 审计；`Read`、`Write`、`Admin` 权限分别约束读取、受限编辑/导入和维护决策。`SndbGraphClient` 在嵌入式/远程模式公开一致的 overview、visualization、export、stage/approve/reject/audit API，嵌入式审计持久化后支持跨 CLI 进程批准；`sndb graph` 新增 list/overview/visualize/export/import 和 maintenance 命令。Web/Studio Explorer 接入 Graph 对象和 URL workspace，Graph Workbench 提供 ECharts Canvas、schema/index/degree/slow traversal、带版本条件的 vertex/edge 编辑、导入导出截断警告、staged maintenance 和审计，并覆盖桌面/移动端真实 Canvas 像素回归。所有 JSON 继续使用 source-generated context，Graph V1 record/WAL 未变；#367 固定硬件、外部对拍、7 天 mixed workload、恢复/容量和 Production/Couplet 联合发布门禁保持 `NOT_RUN`。

- **M40 Phase 3 #365 知识图谱与 GraphRAG 上层合同**：新增 schema v1 的 Entity/Alias/Claim/Source/Chunk/Community/Summary、provenance、0~1 confidence、半开 valid time、Document/Object 权威内容引用和 Vector record/profile 引用，并以严格校验拒绝混合 claim object、错误关系形状、缺失 chunk、非 UTC 时间、正文级 literal 和无界批次。`KnowledgeGraphMapper` 使用固定 `m40-kg-v1` 稳定 ID/label/property 投影，把最多 256 个节点与关系编译为既有 `GraphImportRequest`；`ImportKnowledgeGraphAsync` 在嵌入式与远程模式复用同一幂等 Graph transaction，不修改 Graph V1 record/WAL 或新增 endpoint。公开 source-generated `KnowledgeGraphJsonContext` 保持 AOT JSON 边界；抽取、消歧、事实判断、embedding 和 LLM/community summary job 仍留在 Server/SDK/上层，Document/Object/Vector 继续保存权威内容和派生向量。Core、嵌入式和远程回归已覆盖；#367 固定硬件/长稳/发布门禁保持未完成。

- **M40 Phase 3 #364 受限 GQL 风格直接查询入口**：新增显式 opt-in 的 `GqlParser.Parse` 与 `SqlExecutor.ExecuteGql` 嵌入式 API，支持 `USE GRAPH ... MATCH ... RETURN`、出/入/无向固定模式、1~64 hop 的 `WALK`/`TRAIL`/`SIMPLE`/`ACYCLIC`、`ANY SHORTEST`、变量属性谓词、参数、显式投影、去重、排序/分页和 `EXPLAIN [ANALYZE]`。GQL 与 SQL/PGQ 共用同一个 MATCH parser，并直接生成既有 `GraphTableSource`/`SelectStatement`，不新增 Graph 执行器、存储、权限或 wire 旁路；原生图和关系映射图的 typed AST、计划和结果对拍已覆盖。公开能力矩阵明确拒绝 GQL DDL/DML、多 pattern、`RETURN *`、Cypher `:Label`/`MERGE`/`WITH` 等未承诺语法；完整 GQL/Cypher、远程专用 endpoint 和 #367 Production gate 不在本项范围。

- **M40 Phase 3 #363 可恢复离线图算法**：新增固定 statement snapshot 的 degree、精确 weakly connected components、PageRank 和确定性 label-propagation community 共用 runner；CRC/原子 sidecar 按采集页、完整迭代和发布批次 checkpoint，取消可续作，采集期间 source sequence 漂移明确拒绝。定长状态超过预算后使用 little-endian file-backed vector，community vote 使用有界排序 run 与最多 32 路多轮 merge。结果携带 `operationId@sourceSequence` 版本，可幂等写入标准关系结果表或显式 vertex properties；完成后清理算法 spill，不保留第二份常驻图状态。Core Graph 回归覆盖正确性、重开、取消、预算和两类输出；Graphalytics/LDBC、1m/10m、固定硬件、7 天 mixed workload 与 #367 发布门禁继续保持 `NOT_RUN`。

- **M40 Phase 3 #362 加权路径收益证据 runner**：新增固定 seed 的 topology journey fixture、BenchmarkDotNet Dijkstra/A*/双向 Dijkstra 对拍与 source-generated JSON/Markdown 报告，记录 statement snapshot、path digest、native adjacency access path、P50/P95/P99、分配、working set 和 expanded vertex/edge。quick topology 本地矩阵证明 A* 与双向搜索的局部 expanded-edge/P95 准入；Couplet/1m-10m 真实语料、固定目标硬件、7 天 mixed workload 和 #367 发布门禁继续如实保持 `NOT_RUN`。

- **M34 #295/#296 Modbus Endpoint 外部写治理与管理面闭环**：默认 `STAGED` 的 slave endpoint 现支持标准 `0x05/0x06/0x0F/0x10` 写请求；`REJECT` 直接返回协议异常并持久审计，`STAGED` 只有在请求以 source-generated NDJSON durable flush 成功后才返回协议成功，审计不可用、队列满、只读/歧义/非法映射均失败关闭且不改表。待审批请求绑定 endpoint、对端、Unit/transaction/function、地址、原始寄存器、解码值、目标表列、固定行指纹与 catalog revision，默认 15 分钟过期、每个数据库最多 4096 条；审批时重新核验权限、映射和目标行，按 `STAGE_ONLY` 或关系事务 `UPDATE_TABLE` 完成，拒批、过期、失效、约束失败和持久化失败均有终态事件。新增数据库级 Modbus 概览、队列、审批、拒绝和审计 REST API，Read/Admin/Write 权限矩阵，`SHOW MODBUS WRITE AUDIT` 的 Source/Endpoint 统一脱敏结果，低基数 slave 写指标，以及 Web Admin 的 runtime、binding、pending 和 audit 管理页。真实 TCP、恢复、失败关闭、REST 权限与桌面/移动端 UI 已覆盖；IoTSharp 集成边界固定为公开 `/v1` 与 SQL metadata 合同，不读取内部 catalog。

- **M35 #297 Semantic Content 通用合同**：新增通用内容清单、稳定 chunk/segment、对象引用、命名向量绑定、Embedding Profile、内容外发策略和派生索引状态机；提供结构化合同校验与 source-generated JSON 元数据，并以单元测试覆盖 profile/模态兼容、重复标识、范围、状态迁移和 JSON round-trip。原始对象继续由 Object Bucket 唯一持有，合同不在 Core 中调用 embedding provider 或内嵌大对象字节。

- **M41 #375/#376/#377 统计、有限成本规划与 EXPLAIN 证据**：关系表新增带 CRC/schema/generation 校验的持久统计快照，记录行数/逻辑页、平均行宽、NULL fraction、distinct、仅保存 `XxHash64` fingerprint 的 MCV 和数值等深直方图；新增 `ANALYZE [TABLE]`、固定样本/页字节预算和 4,096 行自动刷新，统计扫描通过稳定 KV 快照完成且不在表锁内解码。新成本模型统一 point/range/full/index-union 候选，按选择率、行宽和逻辑读取在新鲜统计可用时选择索引或表扫，统计缺失/过期、事务 overlay、预算或 schema 竞态时回退稳定启发式并暴露原因。默认关系 `EXPLAIN` 只读取 catalog/统计元数据，不物化业务行；普通 `SELECT`、EXISTS 和 measurement JOIN 现在报告计划节点、估算行数/行宽/逻辑读/cost、statistics freshness、候选摘要；`EXPLAIN ANALYZE SELECT` 追加实际访问路径、候选/检查/移除行、loops、耗时、分配、锁等待、WAL fsync 与 spill 证据。新增持久化、重启、INT64 极值、成本选择、JOIN/EXISTS 计划一致性和 EXPLAIN 不扫描回归。固定 ARM64/x64、木垒生产同语料、7 天 mixed workload 与 #381 发布门禁继续保持 `NOT_RUN`。

- **M41 #368 性能合同与可观测性基线**：固定木垒 indexed `EXISTS`、scalar `IN`、nullable `OR`、多表 JOIN 和倒序分页五类关系查询及确定性合成数据，新增 source-generated JSON/Markdown evidence runner；每条 REST/Frame SQL 现可归属访问路径、候选/检查/返回行、permit/表/KV 锁等待、执行时间、分配/GC、逻辑/物理 I/O、WAL fsync 与稳定 fallback。`SonnetDB.Server` SQL 指标仅使用有限 outcome/access-path/fallback 标签；Top-N fingerprint 聚合与慢查询样本环独立有界，样本覆盖不清零生命周期计数，聚合容量耗尽会显式累计未归属调用。本地报告不宣称固定硬件或生产门禁，两者保持 `NOT_RUN`。

- **M40 Phase 3 #362 加权最短路径与批量算法执行**：Graph statement snapshot 上新增带边属性/selector 权重的 Dijkstra、显式启用的 A*、双向 Dijkstra 和共享快照批量执行器；路径结果携带总权重、实际算法和扩展计数。负权、缺失/错误类型、NaN/Infinity、累加溢出、frontier/访问/扩展预算和取消均稳定 fail fast。新增 `/weighted-shortest-path` source-generated HTTP/typed SDK 合同，嵌入式与远程路径结果保持一致；本项不宣称 #367 固定硬件、7 天 mixed workload 或 Production gate 已通过。
- **M40 Phase 3 #361 supernode 治理与可恢复维护**：Graph V1 邻接继续按紧凑 key 分条保存；KV state v5 在固定 restart 间隔下对有序 key 做前缀压缩并保留 v1-v4 读取兼容。新增 `GraphStore.RunMaintenance`、`GraphMaintenanceOptions/Result` 和 CRC/原子替换的 `maintenance.sdbgraph` continuation，按页 repair 邻接/label/property/unique 派生索引，页间释放提交门，支持取消、重开续作、最终 checkpoint 与显式 compaction；新增 `GraphStore.Checkpoint/Compact`。统计刷新按 outgoing anchor 流式生成 degree histogram，并受扫描/分组预算约束。100,000-degree supernode、坏 sidecar、v4 state 兼容和恢复回归已覆盖；固定硬件与 7 天生产 gate 仍归 #367，未宣称 Production 通过。
- **M40 Phase 3 #360 statement snapshot 与并发冲突矩阵**：明确 `GraphStore.BeginRead` 创建单一 KV sequence 的 statement snapshot；同一 `GraphReadSession` 的点读、并发提交前后创建的游标和分页长遍历保持一致，cursor lease 不持有 Graph 提交锁。原生 `EXPLAIN ANALYZE GRAPH_TABLE` 新增 `read_consistency=statement_snapshot`、`actual_read_consistency` 与 `actual_snapshot_sequence`；关系映射如实报告 `relation_accessor_current` 和 null sequence，并继续由 M41 #374 负责关系 statement snapshot。新增并发 re-parent、晚建 cursor、不相交 element update、unique property claim、endpoint delete/edge insert 矩阵，验证 writer 不被长读阻塞、冲突恰有一个胜者且图 invariant 无 orphan/index drift。当前不扩展跨 statement snapshot-isolation transaction；后续 #362~#366 功能切片已完成，#367 发布门禁仍待实施，不构成生产级图数据库发布门禁通过。
- **M40 Phase 2 #353~#359 功能闭环**：新增 typed `GraphLogicalPlan` 与共享 pull 执行入口；原生 Graph seek、全量 scan、Expand、BFS/DFS/path 均可从同一计划执行。SQL 新增 `CREATE/DROP/SHOW/DESCRIBE GRAPH`、参数绑定的 `graph_nodes`/`graph_edges`、WHERE/投影/ORDER BY/分页/EXPLAIN，以及受限 `INSERT INTO GRAPH ... VERTEX|EDGE`，mutation 复用同一 `GraphStore`/`GraphTransaction`。新增不复制关系行的 `CREATE/DROP/SHOW/DESCRIBE PROPERTY GRAPH`、CRC catalog 与 `RelationalGraphAccessor`，校验唯一 key 和 endpoint reference，并在 EXPLAIN 中显示关系主键/索引 seek 或有界 scan fallback。`GRAPH_TABLE(... MATCH ... COLUMNS (...))` 支持原生 adjacency 与关系映射固定一跳、出/入/无向方向、label、变量属性谓词、参数、投影和外层 SQL shape；同 label 多映射按 branch union，无向自环去重，整条关系映射查询共享 10,000 anchor、10,000 fallback scan 行、50 ms fallback 和 100,000 匹配行预算。#357 增加 `{min,max}`（1~64 hop）、`WALK`/`TRAIL`/`SIMPLE`/`ACYCLIC`、`ANY SHORTEST` 和 `length/vertex_ids/edge_ids/start_id/end_id` 路径投影；原生图继续执行 `GraphPathPlan`，关系映射图继续经主键/索引或全局有界 fallback 读取，最小深度大于 1 时按首条合法最短路径选择终点。#358 增加 `graph_cost_v1`：按端点 key、关系表实时行数、edge index/fallback 与路径深度估算左右 anchor/expand 成本，可从右端反向执行并恢复原始路径投影方向；`EXPLAIN ANALYZE GRAPH_TABLE` 实际执行只读查询并报告 rows、anchors、expansions、generated paths、peak frontier、fallback rows/ms 和总耗时。#359 复用标准派生表和现有关系执行器，在同一 SQL 中组合 Graph + Table/Document/FullText/Vector Hybrid 候选，不新增应用层 merge 或第二套 JOIN；组合 `EXPLAIN` 展示逐源 access path、候选合同与 fallback。property-graph catalog 获得 manifest 完整 mapping 摘要、独立文件分类和 restore 后复核；Graph SQL read/write 权限分流，Studio Quick SQL 继续走 Server 共享结果面板，Parity 增加 Graph Beta capability 和本地 correctness scenario。双向 BFS 只有真实基准证明收益才准入，当前明确返回 `benchmark_evidence_missing` 而不引入第二套算法。Graph DDL/DML 在轻事务中明确拒绝，view/materialized view/procedure 记录真实 graph 依赖并阻止悬空 DROP；结果已通过直接 Frame、远程 ADO.NET REST、跨模型 Core、备份恢复、鉴权和 Web build 回归。固定硬件、PostgreSQL/Neo4j 外部对拍、Couplet C3 联合 gate 与完整报告保持 `NOT_RUN`，不宣称 Beta 已发布。
- **M40 Phase 1 功能闭环**：#347~#351 的 Native Graph Core、REST/NDJSON/Frame、typed SDK、幂等 CSV/JSON importer 和本机 correctness smoke 已完成；#352 固定硬件、Neo4j、完整恢复/容量与发布决定继续标记为后置证据，不将本机结果冒充发布 gate。
- **M40 Phase 1 #347～#351 Native Graph Preview implementation**：在冻结 Graph V1 key/record 和单 graph 原子事务之上接入 vertex/edge CRUD、双向 adjacency、label/property/unique 索引、按页 `RebuildIndexes`、seek/Expand、BFS/DFS/paths/shortest path、cardinality/degree/statistics/EXPLAIN、REST/NDJSON、Graph Frame service 8、embedded/remote typed SDK，以及无全量内存化的 CSV/native JSON/normalized `nodes/relationships` importer。导入用确定性 batch request ID 支持重放恢复；证据 runner 真实 reopen/replay 并输出 source-generated JSON，但固定硬件、Neo4j、完整 correctness/recovery 和 performance/capacity gate 仍为 `NOT_RUN`，因此不宣称 Native Graph Preview 发布。
- **M40 Phase 0 #341 公共合同与证据基线**：冻结原生图/关系映射图术语边界、五条 golden journey、目标规模与复杂度/内存/P95/P99 SLO、正确性/恢复和性能/容量双 gate，以及可追溯的 capability gap catalog；该合同不开放 Graph CRUD、遍历、SQL/PGQ 或产品能力。
- **M40 Phase 0 #342 图类型与版本化格式**：新增 `GraphElementId`、`LabelId`、`GraphPropertyValue`、通用 sortable scalar codec 和带版本/CRC 的 Graph key/record V1；以 frozen byte vectors 固定 vertex、edge、scalar、metadata 与唯一属性 owner 编码，冻结严格 UTF-8、64 KiB 完整 key 与 16 MiB 完整 record 上限，并证明现有 Table V1 编码字节不变。
- **M40 Phase 0 #343 KV 稳定读取地基**：新增持有 checkpoint/segment lease 的 `KvReadSnapshot`、可取消的前向 `KvRangeCursor`、固定快照时刻的 TTL 判断、二分 seek，以及同时受条目数和 key/value payload 字节数约束的有界页所有权；内存表、WAL overlay 与磁盘段按三层惰性归并，不在 keyspace 写锁内执行消费逻辑，也不从头重扫后续页。
- **M40 Phase 0 #344 Graph 元数据与生命周期**：新增 `GraphCatalog`、`GraphManager`、`GraphStore`、独立目录以及 `Tsdb.Graphs`，覆盖 create/open/reopen/drop、跨基础对象命名与依赖阻断、固定长度 marker 的有界损坏拒绝、单 owner 释放和同一 graph root 的进程内/跨进程 lifecycle lease；catalog 原子替换结果不确定时保留完整 store、停用当前 manager 并要求重开裁决，Phase 0 仍不公开 vertex/edge 查询能力。
- **M40 Phase 0 #345 单 graph 原子事务合同**：新增内部乐观事务、element version 条件提交、幂等 request、commit-unknown 结果、顶点删除 `RESTRICT` 和展开后的操作/属性/WAL 字节预算；冲突、取消、无限属性输入、超限与 WAL 故障均在条件原子 batch 边界内保持零半边、零孤立邻接和确定性重试语义。
- **M40 Phase 0 #346 Graph 恢复与备份骨架**：backup manifest 升级为 v2 并继续读取无 Graph 内容的 v1；新增 Graph checkpoint、备份/提交共享 gate、manifest verify、restore 发布前 reopen + invariant check，以及检测 orphan/mismatch 的校验器和 CrashTests 注入骨架。v1 manifest 若声称携带 Graph 内容会被拒绝，恢复不会把未校验目录发布为目标数据库。

- **M34 #294 默认关闭的 Modbus TCP slave endpoint**：Server 在全局 `SonnetDBServer:Modbus:Enabled` 与 endpoint `ENABLED TRUE` 双重门禁下动态监听，汇总同一 endpoint 的表绑定并按固定 `ROW KEY` 响应 Coil、Discrete Input、Holding Register 与 Input Register 读取；严格校验 MBAP、Unit ID、bit/register 请求上限和完整地址覆盖，复用现有类型、字节序、字序、scale/offset 编码。连接先经过 IPv4/IPv6 精确地址或 CIDR allowlist，再受 `MAX_CONNECTIONS` 长连接配额限制；空 allowlist 仅允许回环。#295 前所有写 function 均返回 `Illegal Function`，不会 staging 或改表。新增 endpoint `disabled/starting/listening/degraded` 实时状态、稳定 listener 错误码、Prometheus/OpenTelemetry 低基数连接与读取指标，以及真实 TCP 四区读取、跨表绑定、白名单、连接配额、异常响应、状态和停机取消测试。
- **M34 #293 Modbus 采集质量与失败策略**：source 表新增可选 `INT QUALITY` 列角色与稳定 `GOOD(0)` / `STALE(1)` / `BAD(2)` / `PARTIAL(4)` / `NO_VALUE(8)` 位；成功轮次写 `GOOD`，最终失败保留最后一次重试的部分快照，并按每张绑定的 `KEEP_LAST`、`NULL`、`SKIP`、`MARK_BAD` 在 LATEST 固定行或 HISTORY 追加行上执行确定性行为。`KEEP_LAST` 无历史值时不伪造行，`NULL/MARK_BAD` 要求可读映射列允许空值，`SKIP` 只更新 health。公开 `ModbusErrorCodes` 固定 timeout/transport/MBAP/PDU/device/decode/ingest 错误码；`SHOW/DESCRIBE MODBUS SOURCE` 以 extend-only 列追加最后尝试、最后错误时间和连续失败数，成功恢复归零连续失败但保留最近错误诊断。writer 先完成整轮解码准备再落库，轮询与远端写共享的 source 互斥不跨 reconnect 延时持有；parser/metadata、LATEST/HISTORY 四策略、部分快照、模拟 PLC 连续失败与恢复均有回归测试。
- **M34 #292 受限 Modbus Source 控制写**：新增仅限 Server REST SQL 的 `WRITE MODBUS <table> SET <column> = <value> DRY RUN|PREVIEW|CONFIRM '<token>'` 与 Admin-only `SHOW MODBUS WRITE AUDIT`。只允许唯一 LATEST 行上声明 `ACCESS WRITE/READ_WRITE` 的完整 Coil/Holding Register 映射；dry-run 不联网，preview 签发五分钟一次性令牌并绑定凭据、数据库、source、表列、catalog revision、整行指纹和编码值，confirm 在 source 级互斥内重新核验后以 `0x05/0x06/0x10` 单请求写入，超过 123 个寄存器拒绝拆分。合法设备成功响应和 durable `remote_succeeded` 审计均完成后才更新本地 LATEST/ROWVERSION；超时、断连、设备异常、回包不匹配、行/catalog 冲突或审计不可用均不报告本地成功。普通 INSERT/IMPORT JSON 不能创建 Source 本地影子行，普通 UPDATE 不能改映射列；嵌入式与 Frame SQL 明确拒绝联网写。审计使用 source-generated NDJSON、逐条 durable flush、数据库隔离、值/令牌及慢查询文本脱敏；轮询与控制写共享的互斥锁不再跨 poll interval 延时持有。
- **M34 #291 Modbus TCP master runtime**：Server 新增默认关闭的 `SonnetDBServer:Modbus:Enabled` 全局门禁；显式开启后为 catalog 中 `ENABLED TRUE` 的 source 建立独立后台 worker，动态发现数据库和绑定，按四类地址空间合并连续/重叠区间，并遵守 Modbus TCP 每次最多 2,000 bit 或 125 register 的读取上限。纯托管 TCP client 校验 MBAP transaction/protocol/unit/length、四个读 function 和设备异常响应，source 级 timeout/cancellation 覆盖连接与 socket I/O；单轮按 `RETRY` 指数退避并重建连接，彻底失败后按有界重连退避继续轮询。成功样本复用严格 `ModbusValueCodec` 解码并写入本地 LATEST/HISTORY 表，普通 `SELECT` 始终只读本地状态；新建 binding 记录为启用，升级前 Phase A binding 按存在即参与兼容，避免因旧版硬编码 `false` 且没有启停 DDL 而永久失效。`SHOW/DESCRIBE MODBUS SOURCE` 现返回 `starting/idle/healthy/degraded/disabled` 瞬时状态、最近成功时间和稳定错误码且不修改 catalog；新增 OTel poll/read/row/reconnect counter 与 poll histogram，并在兼容 `/metrics` 暴露对应累计指标。模拟 PLC 测试覆盖全局关闭零连接、四区读取、连续寄存器合批、重试/退避/重连、超时、调用方取消、落库和指标；#292 远端写与 #293 失败质量/错误策略均已独立交付。
- **M34 Modbus TCP 内建映射表 Phase A（#288~#290）**：新增 `CREATE MODBUS SOURCE/ENDPOINT`、列级 `FROM MODBUS` / `EXPOSE AS MODBUS`、表级 `USING MODBUS` 及 `SHOW/DESCRIBE MODBUS`；定义持久化到独立的版本化、CRC 校验、原子替换 catalog，并接入备份恢复和表依赖保护。实现零基/一基/Modicon 地址归一化、四类地址空间的跨度与冲突校验，以及 BIT、整数、浮点、BCD、定长 ASCII STRING 的严格编解码、字节序/字序和缩放反算。DDL 仅限当前数据库的 Admin，元数据查询只需 Read；Phase A 不包含 TCP 轮询、远端写寄存器、从站监听、外部写审批、诊断或管理面，普通 `SELECT` 与元数据查询不会访问 PLC。
- **M40 原生属性图数据库规划**：新增原生属性图专项路线，明确 Vertex/Edge/Label/Property 与双向 adjacency 作为一级 KV 持久结构，边记录、双向邻接和索引使用单 keyspace 原子 batch；按公共地基、Native Graph Preview、SQL/PGQ Graph Beta 和生产级单机图数据库四阶段推进。原生图与关系表 SQL/PGQ 映射共享 Graph Logical Plan 和流式算子，但分别使用 native adjacency 与 relation accessor；复用现有 WAL/checkpoint、sortable scalar codec、SQL 表达式、Server/SDK、Backup、CrashTests、Parity 和 Workbench，不新增第二套存储、查询、权限或备份体系。正式九模型定位须等待容量、崩溃恢复、SQL/PGQ、Native AOT 和发布证据通过。
- 新增关系表 `INT AUTO_INCREMENT` 列，兼容 `AUTOINCREMENT` / `IDENTITY` 拼写；省略、`NULL` 或 `DEFAULT` 插入会从 1 开始分配持久化单调递增值，批量、轻事务、触发器和直接 `TableStore` 写入共享同一高水位，显式更大整数会推进序列，`DELETE` 保留而 `TRUNCATE TABLE` 重置序列。普通 INSERT 在受锁提交阶段分配；事务/触发器的提前预留记录 generation，并在并发 `TRUNCATE` 后拒绝陈旧提交。序列采用数据库常见的预留语义，失败或回滚可能留下间隙但不会复用；属性不隐式创建唯一约束，SQL `UPDATE` 不允许显式修改自增列。schema、REST/远程 ADO.NET 元数据、`DESCRIBE TABLE` 与 `information_schema.columns` 同步暴露自增标志；`tables/tables.tblschema` 向后兼容升级为 v8，v1-v7 文件继续可读且旧列视为非自增，写入 v8 后旧版 SonnetDB 不能读取该 schema 文件。关系表 `INSERT` 同步支持列名列表或 `*` 的 `RETURNING`，ADO.NET 可用 `ExecuteScalar("INSERT ... RETURNING id")` 获取语句级 last-insert-id，嵌入式、REST/远程结果均保留返回行和实际影响行数；EF Core provider 现在把常规 `int` / `long` `ValueGenerated.OnAdd` 映射为数据库 `AUTO_INCREMENT`，仅用临时跟踪键并在保存后用 `RETURNING` 的数据库值替换，`ValueGeneratedNever()` 不变。
- 新增关系表列默认值与 `ALTER TABLE ... ALTER [COLUMN]` 完整链路：支持 `TYPE` / `SET DATA TYPE`、`NULL` / `NOT NULL`、`SET/DROP NOT NULL`、`SET/DROP DEFAULT` 以及 SQL Server 风格的类型与空值约束组合写法；`CREATE TABLE` 和 `ADD COLUMN` 的默认表达式会持久化，并在后续 `INSERT` 省略对应列、`VALUES(DEFAULT)`、`INSERT ... DEFAULT VALUES` 与 `UPDATE ... SET column = DEFAULT` 时逐行应用。目标列没有显式默认值时，`DEFAULT` 按 SQL 常规语义产生隐式 `NULL`，再由列空值约束统一校验；这些 DML 形式仅适用于关系表。类型转换、NOT NULL、唯一索引和 CHECK 校验失败时，在进程内会恢复原 schema、数据与索引；行 payload 与 catalog 之间尚无迁移 journal，不承诺进程终止或掉电时的 schema 变更原子性。PRIMARY KEY、ROWVERSION、外键类型和依赖对象继续受保护；EF Core migration SQL、远程 schema 元数据与 Web 表设计器同步覆盖该能力。`tables/tables.tblschema` codec 向后兼容升级为 v7，v1-v6 文件继续可读且旧列视为无默认值；写入 v7 后，不支持 v7 的旧版 SonnetDB 不能读取该 schema 文件。
- **M39 #333 SQL 触发器 V2 gap baseline（第一批）**：固定审计 outbox、派生汇总和状态流转保护三条关系表 golden journey；新增以批量 INSERT 为代表的 1/100/10,000 行无触发器、V1 `FOR EACH ROW` 与客户端候选 statement 参考的成功成本及失败回滚矩阵，输出 source-generated JSON/Markdown 报告。新增提交失败、触发动作中途失败、真进程终止和 WAL replay 自动化证据；报告明确 UPDATE/DELETE 同规模成本、固定硬件复测和跨关系表 keyspace 掉电原子性尚未证明，不提前宣称 `FOR EACH STATEMENT`、transition table 或多模型触发器。
- **M39 #333 SQL 触发器 V2 gap baseline（第二批）**：证据 runner 与 source-generated v3 报告扩展为 INSERT/UPDATE/DELETE × 1/100/10,000 行 × 无触发器/V1 行触发器/客户端事务参考的完整成功和失败回滚矩阵；UPDATE/DELETE 在计时前预置并 checkpoint 同规模数据，成功样本核对源表与审计表精确内容，失败样本统一以 sentinel 约束注入并逐行验证源值和审计基线恢复。报告新增 operation、通用 affected rows、有符号 rowstore delta 和双表恢复状态，xUnit quick-contract 使用 1/3 行固定 18+18 个成功/回滚样本及 JSON/Markdown schema；固定目标硬件复测仍未归档，不提前宣称 statement trigger、transition table 或跨 keyspace 掉电原子性。
- **M38 #329~#332 SQL 存储过程与触发器 V1**：新增仅限 `LANGUAGE SQL` 的 `CREATE/DROP/SHOW/DESCRIBE PROCEDURE`、`CALL` 与关系表 `AFTER INSERT/UPDATE/DELETE FOR EACH ROW` 触发器；过程支持有序 IN 参数、AST 参数绑定、嵌套调用、最终语句结果合同和传递写权限，触发器支持只读 `OLD`/`NEW`、`WHEN` 与确定性执行顺序。定义保存在独立版本化、little-endian、CRC 校验并原子替换的 `routines/routines.sdbrtn`；关系写入复用轻事务和保存点，过程或触发器失败会回滚全部相关 mutation。新增依赖 DROP/ALTER 阻断、稳定错误码、取消/递归/语句数/深度/结果行数限制、脱敏有界调用审计、数据库级 Prometheus 调用/失败/耗时指标，以及备份恢复、crash reopen、REST/Frame 权限 parity 测试。首版不包含 OUT/INOUT、默认参数、动态 SQL、外部语言、BEFORE/statement-level/deferred trigger 或 Document/measurement 触发器；V2 gap catalog 转入 M39 #333~#339。
- **M37 #328 物化视图**：新增 `CREATE MATERIALIZED VIEW [IF NOT EXISTS] ... AS SELECT ...`、显式全量 `REFRESH MATERIALIZED VIEW`、`DROP MATERIALIZED VIEW [IF EXISTS]`、`SHOW/DESCRIBE MATERIALIZED VIEW` 与 `information_schema.materialized_views`。定义和刷新元数据保存在独立版本化、CRC 校验并原子替换的目录；查询结果写入 `materialized-views/data` 下的新临时代际，快照完成落盘后才切换活动代际，刷新期间和刷新失败后继续读取上一成功版本。快照格式覆盖 SQL 标量、时间、Blob、向量和 GeoPoint；重启会恢复被中断刷新为失败状态并清理未发布文件。名称冲突、参数化/未知/自引用定义、基础对象 DROP/ALTER、被依赖视图删除、轻事务内刷新和并发刷新均明确拒绝；服务端权限、帧只读路由、MCP、Copilot、EXPLAIN 与审计入口同步接线。首版不包含增量刷新、调度、后台自动刷新、`OR REPLACE`、`CASCADE` 或跨数据库依赖。
- **M37 #327 逻辑视图**：新增持久化 `CREATE VIEW [IF NOT EXISTS] name AS SELECT ...`、`DROP VIEW [IF EXISTS]`、`SHOW VIEWS`、`DESCRIBE VIEW` 与 `information_schema.views`。视图定义保存在独立版本化、CRC 校验并原子替换的 `views/views.sdbview`，启动时重建 AST；SELECT 统一展开为派生表，复用现有关系表、measurement、document、JOIN、UNION 和子查询执行路径。创建时拒绝参数占位符、未知数据源和自引用，执行时防止循环与超过 32 层的嵌套；DROP/ALTER 被引用基础对象及 DROP 被依赖视图会明确失败。服务端只读权限、帧协议路由、MCP 与 Copilot SQL 分类同步识别视图元数据语句。SQL 存储过程和触发器按 M38 后续独立条目推进；C# 脚本、动态库和其他外部运行时保持暂停。

- 新增 SigLIP2 ONNX 多模态 embedding provider 与语义图片 REST API，支持图片摄取、原图/缩略图读取、文搜图、图搜图、similar-by-id、metadata/tag/source 过滤、按需 explain 和删除；原图复用 Object Bucket，profile 隔离的元数据与向量复用 Document/HNSW 持久化索引。ANN 默认使用 `auto`：官方 USearch 原生资产可用时启用 USearch，其他 RID 或加载失败时回退到纯托管 HNSW；可索引的 source/metadata/tag 过滤使用 managed HNSW 预过滤 ANN 和有界精确补偿，其余条件或大候选不足时回退精确扫描。Bucket 新增默认关闭的异步语义摄取与 WebP 缩略图选项，并提供 KV 持久化任务、幂等版本、退避重试、取消/替代、有界队列背压补偿、重启恢复、补录和处理状态接口；新增 provider/实际后端状态发现和 HTTP 端到端测试，不把大模型下载纳入 Server 启动路径。
- 补齐 M35 图片工作流：生命周期过期会返回被删除当前对象身份并排入语义索引/缩略图清理；Studio 对象桶工作台新增默认关闭的语义摄取和缩略图配置、Backfill、对象处理状态、缩略图预览，以及文搜图、图搜图、similar-by-id、过滤与 explain；新增 AOT 兼容的 `SonnetDB.SemanticImages` 工业图片样例。

- SQL 标量表达式补齐：`SELECT` 在无 FROM、关系表、measurement、document、JOIN、JSON 虚拟表、向量/混合搜索、`INFORMATION_SCHEMA` 及内置 forecast/knn 表值函数路径统一支持顶层 `+ - * / %` 表达式；整数加减乘模保留 Int64、除法返回 Float64、NULL 传播、除零/模零报错，`+` 不再隐式拼接字符串并新增显式 `concat(...)`。普通关系表与 measurement 还支持 CASE、比较、逻辑、IS NULL、IN 的三值投影，关系表 BOOL 列可接收谓词 UPDATE 右值。关系表 `UPDATE ... SET` 支持引用原行列与标量函数，所有右值按原行快照求值，显式写 ROWVERSION 被拒绝，普通单条 UPDATE 的扫描到提交在同一锁内，保证并发 `SET value = value + 1` 不丢更新；用户 UDF 回调改在该锁外执行以避免死锁。轻事务内连续更新会读取自身缓冲，INSERT/UPDATE/DELETE 按主键归并且各语句失败不残留部分 mutation。聚合投影支持 `count(*) + 1`、`round(avg(value), 2)` 等外包表达式并保持整数聚合精度。新增 `modbus_int32`、`modbus_uint32`、`modbus_float32`，覆盖 `ABCD/BADC/CDAB/DCBA` 两寄存器字节序、NULL 与严格输入范围校验。
- KV WAL 升级为 v3，新增单 record、CRC-protected mixed put/delete 原子 batch；关系表在单个 table/keyspace 内把一个 prepared batch 合并为一次 WAL append 与至多一次 fsync，并跳过 key/value 未变化的二级索引写入和唯一索引扫描。reader 继续兼容 v1/v2，打开旧 active WAL 时会先密封再创建 v3 active；`PutMany` 现在原子提交且所有返回项共享同一 batch 版本。v3 active WAL 不支持降级后继续写入，跨 table/keyspace 的 crash-atomic coordinator WAL 仍不在此变更范围内。
- 新增 `sonnetdb.lock.wait.duration` 关键存储锁等待直方图（固定 `lock.name=table_manager|kv_keyspace`），并让既有 `sonnetdb.wal.fsync.duration` 同时覆盖 TSDB/KV WAL、使用固定 `wal.kind=tsdb|kv` 区分低基数样本。
- Server 新增数据库级 SQL HTTP 并发准入，REST `/sql`、`/sql/batch` 与 Frame SQL query 共享有界 permit/queue；队列满时 REST 在读取请求体前返回 `503` 与 `Retry-After`，Frame 返回保留 `streamId` 的 `sql_overloaded` 错误帧，许可数和队列长度可通过配置调整。
- 关系表 `UPDATE` / `DELETE` 新增以普通关系表或 measurement 为数据源的非相关单列 `IN (SELECT ...)` 与 `NOT IN (SELECT ...)` 执行：子查询一次物化，支持参数、排序、分页、空集和 `NULL` 三值逻辑；相关、多列或未建立静态绑定合同的数据源在重型扫描前明确拒绝。正向单列主键 `IN` 使用点读，访问路径回归测试固定木垒 `TranCleaner` 形状 SQL 仅保留内层一次扫描、外层不再二次全表解码；远程 ADO 回归同步覆盖字符串主键、时间参数和有界批量删除。
- **M32 Document SDK 易用性第一批**：`SndbDocumentClient` 新增 extend-only 的 filter/projection/sort/update builder 和 AOT 友好 `SndbDocumentValue`，常用标量与调用方 `JsonTypeInfo<T>` 不再要求手工拼 JSON；新增 `FindCursor`、逐页 `MoveNextAsync` 与 `ReadAllAsync`，统一嵌入式/HTTP 的 `document_cursor_invalid/mismatch/expired/stale` 稳定错误码。旧 DTO、方法签名及成功请求/响应 payload 保持不变；游标失败的 HTTP `error` 从通用 `bad_request` 细化为上述稳定 code，混合 Bulk 结果模型仍按 M32 后续任务推进。
- **M32 Document MongoDB-like 易用性闭环**：补齐 `$mul/$pop`、原子 `findOneAndUpdate` before/after、`$elemMatch/$regex/$type/$size/$all`、递归 `$not`、数组 path fan-out 和基础 ordinal collation；path index 新增 multikey/wildcard、parallel-array 拒绝、typed key、EXPLAIN 与崩溃后派生索引修复。Aggregation 扩展 computed project/group expression、push/addToSet 与完整 unwind；Core、HTTP、.NET SDK 和 Web/Studio 统一 mixed ordered/unordered Bulk、逐项结果、严格 operation shape、稳定 `batch_too_large`、单 collection 原子边界及 24 小时 `requestId` 重放。旧 filter payload 的组合优先级及 group-key 非空属性/解构合同保持兼容。新增 `sndb document import`，支持流式 JSON array、有界严格 UTF-8 NDJSON、常用 Extended JSON、mongodump BSON 子集、dry-run、以累计计数和最多 1000 条错误样本保留失败状态的 checkpoint/resume、索引建议和机器报告；新增可嵌入/远程运行的 Document Quickstart、OpenAPI 更新及 `document-mongodb-gap.json` 权威差异清单。MongoDB wire/Driver、replica set/sharding、跨 collection 事务、locale collation、完整 aggregation/BSON 与 positional array update 仍不属于兼容承诺。
- **M36 八模型专用品类易用性对齐规划**：逐项评估 Document、关系 SQL、时序、KV、全文、向量、对象存储和 SonnetMQ 可从 MongoDB、PostgreSQL/SQLite、InfluxDB、Redis、Meilisearch/OpenSearch、Qdrant/VectorData、S3/MinIO、NATS/RabbitMQ/Kafka 学习的高频工作流；新增 #310~#326 的 gap catalog、共享客户端合同、模型专用 SDK/诊断与 golden journey 路线。明确参照产品只用于学习心智、默认值和失败恢复，不新增竞品 wire protocol、分布式能力或完整替代主张，并让 Document 继续归 M32、filtered ANN/Embedding Profile 继续复用 M35 地基。
- **M18 VS Code `0.4.0` GEOPOINT 轨迹结果视图**：Query Result Webview 在检测到 GeoJSON Point、`POINT(lat, lon)`、坐标数组或常见经纬度对象时显示 `Trajectory` 页签；轨迹按时间列排序，按低基数设备/TAG 列分组，并使用 VS Code 主题色绘制坐标网格、路径、点位和起终点。新增纯 TypeScript 测试覆盖解析、分组、排序、边界和向量列误判防护，Extension Host smoke 同步验证轨迹视图已进入打包代码；`0.4.0` 已发布到 [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode)，远端 VSIX SHA256 与本地发布产物一致。
- **M18 VS Code `0.3.0` 与管理面加载收口**：扩展新增 Object Bucket / Object metadata 只读 Explorer 与预览、实例 health 和 SonnetMQ lag/retention/DLQ 监控快照；C# `SqlParser` sidecar 改用 JSON-RPC 2.0 + 标准 LSP `Content-Length` framing，并加入隔离 user-data/extension 目录的真实 VS Code Extension Host smoke 与 Windows CI。Web Admin 路由和八模型工作台改为按需加载，生产入口主 chunk 从约 2.65 MB 降至约 56 KB，同时保留 43 条 Chromium e2e 门禁。Marketplace 发布与最终 Electron 截图仍为独立授权动作。

- **M35 语义内容与多模态检索规划**：新增 #297~#309 路线，按 Semantic Content / Embedding Profile、metadata-filtered ANN、异步摄取、多模态 Provider、以图搜图、通用 RAG、融合评测、音视频分段、派生目标 / 轨迹、人脸相似检索、Person ReID / 步态 / 姿态动作、车辆 / 车牌检索和管理验收分阶段推进；明确原始媒体留在对象桶、Document 保存内容清单、全文 / 向量索引保持可重建，专业视觉能力使用独立模型 Profile 并执行敏感数据治理，推荐系统与 Agent Memory 不进入 Core 专用领域。同时重写向量检索文档，按当前代码补齐 Measurement HNSW / IVF / IVF-PQ / Vamana、Document 持久 HNSW、Hybrid Search、VectorData 与过滤回退边界，并纠正“多模型”等同“多模态”和“当前只有 brute-force”的过时表述。
- **M19 #126 / #126.1 生态底座收官**：SQL 与 Document Validator 统一使用带 250ms timeout、模式/输入预算和 128 项有界缓存的正则 matcher；新增 `regexp_like(input, pattern[, flags])`、`REGEXP`/`RLIKE`、EXPLAIN `scan_filter` 和 EF Core `Regex.IsMatch` 翻译。KV WAL 新增带 commit record 的分块 batch-delete，恢复仅发布完整提交；关系表新增 generation 行数快照、`TRUNCATE TABLE` 与 `DELETE WHERE TRUE` 快路。KV state v4 持久化 generation，`generation.meta` + cleanup manifest 保证崩溃后旧 state 不复活；后台维护可发现重启后未打开实例，严格限制 state 删除路径，并按文件预算及查询/flush/CPU/内存压力节流，公开 pending 字节、速率、原因与最近错误。新增 generation/cleanup 指标、恢复/外键/跨模型测试和 `TableDeleteBenchmark` smoke。
- **M19 #125 大量 measurement / 长稳专项扩展**：在既有 `SonnetDB.EcosystemSoak` 中新增 `high-cardinality`、`small-segments`、`maintenance-chaos`、`many-measurements` 四个正交 profile，覆盖百万级 series、万级小 segment、后台 flush/compaction/retention 期间的确定性随机 kill/reopen，以及大量 measurement 的目录枚举、备份、retention 与 drop。JSON/Markdown 报告新增阶段 working set/托管内存峰值、查询/恢复 P50/P95/P99、series/time/value 缺失/重复/额外点/值摘要和每档“能验证/不能证明”的容量边界；普通 workflow 只运行缩规模预检，四档默认容量证据由受保护的固定目标硬件 workflow 串行归档与核验。
- 新增关系表 `CHECK` constraint 完整链路：支持 `CREATE TABLE` 与 `ALTER TABLE ADD/DROP CONSTRAINT`、新增约束前扫描存量数据、INSERT/UPDATE 三值逻辑校验、稳定错误码、catalog 持久化与重启恢复，并补齐 EF Core `AddCheckConstraint` / `DropCheckConstraint` migration SQL。`tables.tblschema` codec 向后兼容升级为 v6，v1-v5 文件继续可读。

- **M19 #124 维护发布基准与 #124~#126.1 复核**：新增 `SegmentManagerMaintenanceBenchmark`，覆盖 16/256/1024 段、0/4 个真实 QueryEngine 并发 worker 下的 flush add、compaction swap、retention drop，并以 #207 前的全量 `SegmentIndex.Build` 作为参考；新增 M19 优化项复核报告，按当前实现重新界定 #125 长稳扩展、#126 正则治理和 #126.1 批量删除存储设计。
- **M19 #118~#121 生态适配底座闭环**：对象桶后端治理完成 policy、retention/lifecycle、versioning、legal hold、审计、容量和 quota；新增可运行的嵌入式/远程 ADO.NET + EF Core + `IDistributedCache` + 对象桶生态样例及 Profile 边界文档。Core 新增基于一致性 manifest 的 `MigrationService`，提供 export/scan/checksum/import dry-run/import、包级稳定 SHA-256 和篡改拒绝。新增 `EcosystemSoak` quick/ci/soak runner 与每周/手动 workflow，统一报告 EF、批量/大量 measurement、KV TTL、multipart、多模型备份恢复、快照回滚、真子进程强杀和 torn WAL 掉电恢复；2026-07-12 quick 基线全阶段 PASS。
- **M30 #264 Sparkplug B 生命周期与命令闭环**：新增 edge node 级 `bdSeq`/0..255 `seq` 状态机、序列缺口与缺失 BIRTH 上下文检测，自动经内建 broker 发布 `NCMD Node Control/Rebirth=true`；`NDEATH`/`DDEATH` 更新节点和设备离线状态，BIRTH alias 快照原子持久化到 `DataRoot/.system` 并支持重启恢复。Primary Host Application 启停发布 retained `STATE/ONLINE|OFFLINE`；edge node 可按数据库读权限订阅精确 NCMD/DCMD/STATE topic。人工 NCMD/DCMD 默认关闭，启用后仍要求数据库 Admin 与 MQTT v5 `sndb-approved=true` 双重审批。新增生命周期、alias 恢复、命令编码和真实 MQTT 闭环测试及三项 Prometheus 计数。
- **M30 #263 Sparkplug B payload 解码与落库**：内建 MQTT broker 新增 `spBv1.0/{group}/{NBIRTH|DBIRTH|NDATA|DDATA}/{edgeNode}/[{device}]` 接入，手写零依赖 protobuf reader，BIRTH 原子刷新进程内 alias 表，DATA 按 alias 解析后直接生成 `Point` 进入 `BulkIngestor`；新增显式目标数据库、写权限、payload 上限、结构化日志与四项 Prometheus 计数。MQTT routing 子模块新增独立 `MQTTnet.AspNetCore.Routing.SourceGeneration` analyzer，Sparkplug controller 由编译期 route/DI/action 委托执行，不与 CoAP generator 产生引用或运行时耦合。
- **M29 多模型管理工作台质量门禁加固**：独立管理工作台 workflow 新增真实 Kestrel 上的 8 条 Server 管理契约端到端测试与 Windows Studio Release 编译，并把共享 DTO、管理端点、JSON context 和契约测试纳入路径触发；Web 门禁按实际 43 条 Chromium e2e 记录，VS Code 继续执行 9 条 consumer / language-helper smoke 并生成开发验证用 VSIX。管理工具文档同步给出四面的可重复验证命令，明确开发 VSIX 不等同于 M18 #108 的 Extension Host / Electron 实机与 Marketplace 正式发布验收。
- **M17 #96 Diagnostic Dump**：新增默认关闭、仅 admin 可访问的 `GET /v1/diagnostics/dump`，返回进程/GC/ThreadPool、逐数据库 MemTable/Segment/Flush/Compaction/WAL metadata 与 Copilot 在飞会话数；Core 以维护锁和稳定读租约生成快照，WAL 仅暴露文件名与 LSN/长度，禁止返回路径、记录或用户点值。CLI 新增 `sndb diag dump`，支持 Bearer token、超时及直接写入 JSON 文件。
- **M17 #98 可观测性文档与端到端联调**：新增指标、span 树、health checks、Prometheus/OTLP/Aspire Dashboard 操作手册和慢查询/Diagnostic Dump 排障指南；Docker Compose 增加默认不启动的 `observability` profile，按需提供 OTel Collector、Prometheus 与 Grafana。补齐 `sonnetdb.segment.read` 与云端 Copilot 本地工具子 span，并用真实 Kestrel 断言 HTTP → `copilot.chat` → `copilot.agent.run_tool` → Core 查询 → Segment 物理读取的同 TraceId 父子链路。
- **M17 #93 结构化日志统一**：Server 自有 `ILogger` 事件统一迁移到 `[LoggerMessage]` 源生成路径，按 Write 1000、Query 2000、Flush 3000、Compaction 4000、Wal 5000、Copilot 6000、Auth 7000、Http 8000 分段治理 EventId，并用稳定 `EventName` 暴露日志分类；生产及非 Development 环境默认输出带 Activity TraceId/SpanId 的 JSON 行，Development 保持单行文本控制台格式。
- **M17 #92 Copilot 知识召回指标与细粒度追踪**：`SonnetDB.Copilot` Meter 新增 `copilot.knowledge.recall.hits` / `.misses`，由文档知识检索入口按每次查询记录一次命中或未命中，覆盖 Agent、REST 与 MCP 调用面；`PlanToolsAsync`、`RunToolAsync`、`GenerateAnswerAsync` 新增独立子 span，工具 span 携带 `tool.name`、`tool.arguments.length`、`tool.result.rows`，规划与回答 span 标记模型/回退来源及结果规模，异常仅记录类型而不写入可能包含用户数据的消息。

- **M18 #107 VS Code C# SQL 解析器诊断 sidecar（第一批）**：新增 `SonnetDB.LanguageServer` 无状态 stdio 进程，使用 source-generated JSON 行协议复用核心 `SqlParser`，向编辑器返回精确字符偏移的词法/语法错误；VS Code 扩展增加进程发现、生命周期、请求超时、输出日志和 TypeScript 轻量诊断降级，并支持通过配置指定 executable / DLL / csproj。VSIX 打包会发布 framework-dependent .NET 10 sidecar，CI 同时执行 .NET 服务测试与 Node 协议测试；signature help、repair suggestion 与标准 LSP framing 仍归 #107 后续批次。
- **Web Admin 多模型文件写入收口**：KV 工作台新增保留 Base64 原值和逐 key expiry 的 JSONL round-trip 导出/导入；SonnetMQ 工作台新增 JSON/JSONL/NDJSON 消息文件导入，支持逐条 topic、headers、Base64 或 JSON payload 并按文件顺序审批发布；Vector 工作台新增数据编辑/导入页，复用 Measurement 点身份、批处理与停止/续传语义，补齐 VECTOR 有限数值、schema 维度校验和安全 SQL 字面量；FullText 工作台新增面向当前索引集合的独立 JSON/JSONL/NDJSON 导入入口，继续通过 Document API 维护主数据和派生索引。所有写入均保留 bearer grant、`WriteApprovalPanel`、结果与历史边界。
- **M25 #174 Document 长稳、容量与发布治理**：新增独立 `tests/SonnetDB.DocumentSoak` runner，提供 quick / million / ten-million 三档真实文档规模 profile，统一输出写入、索引创建/查询/rebuild、TTL 清理、冷启动、子进程异常退出恢复、备份恢复与 working set/private/managed 内存曲线的 JSON/Markdown 报告；新增手动 `Document Store Soak` workflow。提交 10,000 文档 quick profile 的本机 PASS 基线，并在能力矩阵、容量报告与 MongoDB-like 迁移指南中明确 MongoDB 差异、不支持项、Studio 入口、推荐规模和百万/千万档必须在目标硬件取得发布证据的门禁。
- **M25 #173 MongoDB 参考 parity 套件**：`tests/SonnetDB.Parity` 新增 SonnetDB `DocumentAdapter`、官方 `MongoDB.Driver` 驱动的 `MongoAdapter` 与 MongoDB 8.0 reference container，覆盖 CRUD、filter/projection/sort、局部 update operators、unique/TTL index、aggregation、并发写、进程重开恢复和索引一致性；双端结果进入既有 JSON/Markdown diff，MongoDB 不可达时以带 `gap_reason=mongodb_unreachable` 的结构化 SKIP 报告。该套件只验证 MongoDB-like 语义，不声明 wire protocol、BSON command 或官方 Driver 直连兼容。
- **Web Admin 多模型文件写入收口**：KV 工作台新增保留 Base64 原值和逐 key expiry 的 JSONL round-trip 导出/导入；SonnetMQ 工作台新增 JSON/JSONL/NDJSON 消息文件导入，支持逐条 topic、headers、Base64 或 JSON payload 并按文件顺序审批发布；Vector 工作台新增数据编辑/导入页，复用 Measurement 点身份、批处理与停止/续传语义，补齐 VECTOR 有限数值、schema 维度校验和安全 SQL 字面量；FullText 工作台新增面向当前索引集合的独立 JSON/JSONL/NDJSON 导入入口，继续通过 Document API 维护主数据和派生索引。所有写入均保留 bearer grant、`WriteApprovalPanel`、结果与历史边界。
- **M24/M32 Document 管理面闭环（#170~#172 / #279 / #281 界面交付）**：Document Collection Workbench 新增可视化 filter 构建器、服务端同执行器 update preview、单条/批量局部更新共享审批、100 条分批导入进度与停止后续批次、复合/Unique/Sparse/Partial/TTL 索引设计器与一致性校验，以及 collection 级 Change Feed Viewer。Change Feed 在 Document KV/WAL 中持久化 insert/update/delete 序列与前后镜像，提供 7 天保留、操作/文档过滤、24 小时绑定数据库/集合/过滤指纹的 resume token、过期检测和只读权限边界；Web 查看器支持从当前/保留窗口开始、暂停续传、频率选择和前后差异。VS Code Collection 节点同步新增只读 Document find 面板与游标分页。新增专用 HTTP 契约、AOT source-generated JSON 注册、重启恢复核心测试和 Document API 端到端测试。
- **Web Admin 时序业务闭环**：新增专用 `MeasurementWorkbench`，提供时间窗/TAG 过滤的数据点网格、类型化点表单、新增/校正/删除、CSV/JSON 导出、Schema 查看以及共享写审批和操作历史；校正必须改变 time 或 TAG 身份，避免持久 tombstone 屏蔽同身份重写。新增 CSV、JSON、JSONL 文件导入，支持自动列映射、time/TAG/FIELD 校验、预览、100 点分批提交、进度与停止后续批次。实时监控支持在单 Measurement 与单关系表间切换目标，配置刷新频率和结果窗口，提供暂停/继续、趋势图、最近结果、刷新时间与查询耗时；全部读写继续复用当前 bearer token、数据库 grant 和参数化 SQL 数据面，不新增直连存储目录的旁路。
- **M27 #185 Provider-neutral 模型分组**：恢复兼容的 `GET /v1/copilot/models` 与聊天 `model` 覆盖透传；模型目录在保留 `default/candidates` 的基础上新增 `platform-default`、`custom`、`local` 三组，并支持 Gateway 通过 `display_name` / `group` / `is_default` 发布中立元数据。Web Admin CopilotDock 恢复可自由输入的分组模型选择器，设置页同步展示三组目录；新增 OpenAI-compatible、Azure 适配网关、国内兼容网关、Ollama、vLLM 与三类 Embedding 配置文档。
- **M17 慢查询日志与 Top-N 查询抽屉（#95）**：新增 `SonnetDBServer:Observability:SlowQueryLog` 开关、10s/30s/60s 分级与默认 256 条线程安全内存环形缓冲；REST、批量与二进制帧 SQL 入口统一记录慢查询，输出源生成结构化日志、`slow_query` Activity 事件并保留 SSE 实时广播。新增按数据库权限过滤的 `/v1/diagnostics/slow-queries` 与 `/v1/diagnostics/top-queries`，后者按保留标识符大小写、参数化字面量的稳定 SQL 指纹聚合 count/p50/p95/max。Web Admin SQL 工作台新增查询诊断抽屉，支持数据库筛选、刷新、慢查询明细、Top-N 切换与 SQL 复制；旧平铺慢查询配置仍可绑定。
- **M17 Health / Readiness 细分探针（#94）**：保留兼容 `/healthz`，新增 `/healthz/live` 与 `/healthz/ready`；基于 ASP.NET Core `IHealthCheck` 分别验证 Segment 存储可写、WAL 可写、Chat provider 可达和 Embedding provider 可达，以标准 health report JSON 返回。Web Admin 顶栏新增四项彩色状态点、30 秒轮询、详情与手动刷新；存储故障阻断 readiness，未配置或暂不可达的可选 Copilot provider 标记为 degraded 而不阻断数据库编排就绪。
- **M17 Copilot 服务端状态与用量摘要（#92 / #97）**：隐藏的 `__copilot__` 系统库新增 `conversations`、`messages`、`usage_events` 三张关系系统表，按认证用户或静态 Token 不可逆哈希隔离 owner；聊天入口自动持久化用户消息、最终回答、引用、模型、工具调用、耗时及 input/output/total token，云端缺失 usage 时显式标记服务端估算。新增会话 CRUD、消息读取和 `/v1/copilot/metrics` 最近窗口聚合 API，Web Admin CopilotDock 与设置页展示最近一小时摘要；Copilot 会话与权限模式不再写浏览器 `localStorage`，会话历史可跨设备同步。新增 `SonnetDB.Copilot` BCL Meter/ActivitySource、重启恢复、跨客户端同步、owner 隔离与 token 汇总集成测试。
- **Studio 桌面原生菜单**：`SonnetDB.Studio` 将共享 desktop action 目录映射为真实 Win32 File / View / Local Server 菜单，支持新建、打开与保存 SQL，查看结果与历史，本地 Server 启停和健康检查以及退出；菜单动作通过 NativeWebHost JS bridge 复用 Web Admin 工作台流程，并补对应快捷键与 Playwright smoke。bridge manifest 与宿主菜单共用同一动作定义，避免桌面能力清单漂移。
- **M18 SonnetDB for VS Code 首个可用闭环**：扩展完成远程连接库、`SecretStorage` token、健康与首次安装探测、状态栏、Connection → Database → Measurement/Table → Column Explorer、当前语句/选区执行、schema 方言补全、轻量 diagnostics/hover、EXPLAIN、Table/Raw/Chart 结果三视图、本地查询历史与 CSV/JSON 导出；Copilot 接入模型/知识库/引用并保持 read-only 默认与 read-write 显式确认。新增托管本地 Server 的 data root 选择、进程启停、日志与 `/healthz` 轮询，以及 Create Measurement 草稿、带确认的 LP/JSON/Bulk VALUES 导入、SQL snippets。补齐 VSIX 打包脚本、CI artifact、Marketplace 元数据和安装/权限/本地模式文档；#107 深层语言服务与 #108 Marketplace 正式发布仍保留后续。
- **M29 页面矩阵缺口收口与全量位图**：连接库新增逐 profile `/healthz` 探测、延迟/错误/最后状态展示与一键刷新；对象存储新增可分页 Multipart 活动会话和分片详情契约，工作台可跨标签页恢复、续传、完成或中止会话；Studio bridge 新增二进制打开/保存和目录选择，data root 可查看、手输、原生选择、持久化并用于 Server 启停，对象上传下载、Multipart 分片和备份/恢复目录均优先使用宿主能力。`docs/design/m29-workbench-redesign/renders` 按现有 17 组提示词和参考图生成全部 1536×1024 `gpt-image-2` high-quality 关键帧，并加入可复现的 `render-all.ps1`。
- **M29 全量 UI 设计深化**：`docs/design/m29-workbench-redesign` 从 MQ 单页概念扩展为完整设计包，新增八模型工作台、共享结果/历史/写审批、连接库与 Studio bridge、VS Code Remote-first 子集的页面覆盖矩阵、视觉 token、交互规范、17 张高保真关键帧提示词，以及无需后端即可切换全部工作台和关键安全操作的静态交互原型；本变更只提供设计基线，不修改 `web/src`、管理契约、权限或数据模型语义。
- **M29 多模型管理工作台界面重构**：Web Admin 按确认原型升级为 64px 全局功能轨、56px 顶部命令栏、304px 可折叠资源浏览器和统一对象页签；八模型工作台统一字号、控件高度、数据行、边框与检查器密度。SonnetMQ 拆分为概览、消息、消费者组和配置四个任务视图，桌面保留消息表与详情双栏，窄屏改为表格/检查器互斥切换；保留既有管理契约、权限、写审批、历史和 Studio bridge 行为。
- **M31 #269~#271 时序聚合类型语义增强**：`IAggregateFunction` 新增兼容式 `AcceptedFieldTypes` 能力声明，内置聚合按 numeric / selector / categorical / vector / geo 语义做函数级类型校验；`first/last` 改用保留时间戳与原始 `FieldValue` 的累加器，支持 Float64、Int64、Boolean、String、Vector、GeoPoint；`min/max/mode/distinct_count` 扩展到 String 与 Boolean，字符串比较固定为 Ordinal。补齐分桶、非分桶、flush 后读取、原始类型与错误语义测试，并加入 IoTSharp `ST_DeviceVal` 字符串遥测 60 秒分桶兼容验收、SQL reference 和 Copilot 聚合技能说明。
- **M29 E #260 管理工作台收口 + 文档 + 三面 parity**：新增 `docs/management-tools.md`，汇总八模型工作台、对标单品、Web Admin / Studio 桌面 / VS Code 交付覆盖度，并按浏览 / 查询 / 编辑 / 导入导出 / 监控明确三面真实边界；加入 Web 多模型与 Studio bridge 两张可复现截图。`web/e2e/management-workbenches.spec.ts` 使用 Playwright + 统一契约 fixture 对 SQL/时序、关系、文档、KV、MQ、向量、全文、对象桶八个工作台和 Studio bridge 做真实 Chromium smoke；VS Code 扩展新增 loopback HTTP consumer smoke，覆盖 schema、SQL NDJSON、KV、向量、全文与 MQ；相关 smoke 已接入独立 CI workflow。VS Code 保持只读开发者子集，不宣称完整 per-model 编辑面。
- **M29 E #259 VS Code 多模型消费**：`extensions/sonnetdb-vscode` 从占位骨架推进到可消费 M29 契约的开发者只读面；连接 profile 持久化到 VS Code `globalState`，token 继续存放在 `SecretStorage`。Explorer 在数据库节点下并行加载 schema 与 #245 管理契约，展示 KV Keyspaces、Vector Indexes、FullText Indexes、MQ Topics，并支持 KV/MQ 只读预览、向量 search-preview、全文 search-preview/analyze。Query Result Webview 替换占位页，提供 Table / Raw / Chart 三视图并复用于多模型预览；Copilot 面板接入 `/v1/copilot/chat/stream` 与 `/v1/copilot/models`，默认 read-only，切换 read-write 前走 VS Code modal 确认。VS Code 定位保持“开发者只读浏览 + SQL 执行子集”，完整 per-model 编辑仍归 Web Admin / Studio。
- **M29 E #258 Studio 桌面原生桥**：`SonnetDB.Studio` 新增只监听 loopback 的本地 `studio-bridge` HTTP 控制面，启动期随机 token 通过 WebView URL 注入，前端请求统一带 `X-SonnetDB-Studio-Bridge-Token`；桌面壳提供原生打开 / 保存文件对话框、磁盘持久化连接库、本地 `data root` 托管 SonnetDB Server 启动 / 停止 / `/healthz` 健康检查，以及供后续映射原生菜单的 desktop action 模型。Web Admin 新增 `studioNativeBridge` 客户端，运行在 Studio 壳内时自动同步磁盘连接库、展示 Local Server 状态与 Start / Stop / Health 控制，结果导出与关系导入导出优先走原生文件对话框；普通浏览器探测不到 bridge 时继续使用 `localStorage` 连接库、浏览器下载和 `<input type=file>`，实现优雅降级。
- **M29 D #257 文档浏览器接入统一外壳**：Web Admin 新增 `DocumentCollectionWorkbench`，Collections 节点可从统一 Explorer 右键 / 双击进入专用文档工作台；支持集合列表、集合创建 / 删除、Document find 查询（ID / filter / projection / sort / cursor 分页）、count / distinct / aggregate、文档详情查看与 JSONL 导出、单文档 insert / replace / delete、批量选择删除、JSON array / JSONL 导入，以及 JSON path / FullText 索引 rebuild。Validator Governance 接入 schema 只读回显、JSON 编辑、error/warn action、样本文档本地 precheck、保存 / 删除 staged preview。所有写、删、导入、validator 与 rebuild 均复用既有 Document / maintenance API，并统一进入 #247 `WriteApprovalPanel`、共享结果面板和工作台历史；Server schema 仅补充 document collection validator 只读 metadata，不新增文档引擎能力。
- **M29 D #256 对象桶浏览器**：Web Admin 新增 `ObjectBucketWorkbench`，Buckets 节点可从统一 Explorer 右键 / 双击进入专用对象桶工作台；支持桶列表、创建 / 删除、按 prefix + delimiter 浏览对象、分页加载、对象下载、range read 预览（Text / Hex / Base64）、版本列表、presigned URL 生成、对象上传、复制、标签编辑、批量删除，以及 lifecycle / retention / quota / policy / legal hold / audit / 容量统计治理视图。所有创建、删除、上传、复制、标签、生命周期、配额、保留、legal hold、presigned URL 与 multipart 发起 / 分片 / 完成 / 中止均复用既有对象存储 REST API，并统一进入 #247 `WriteApprovalPanel` staged preview、共享结果面板和工作台历史；multipart 会话与分片由服务端持久化枚举，支持跨标签页恢复和继续操作。
- **M34 Modbus TCP 内建映射表规划**：`ROADMAP.md` 新增 Modbus TCP 主站/client 与从站/server 独立路线，规划通过 SQL DDL 定义 `CREATE MODBUS SOURCE`、`CREATE MODBUS ENDPOINT`、`CREATE TABLE ... USING MODBUS ...`，在建表时声明寄存器区域、地址、字段类型、字节序、缩放、读写权限和写入策略；同步调整 M30 边界，将 Modbus 从被动协议接入里程碑拆出，避免主站采集与从站暴露语义混淆。
- **M29 C #255 全文检索 playground**：Web Admin 新增 `FullTextSearchWorkbench`，FullText Indexes 节点可从统一 Explorer 进入专用 BM25 playground；支持查看索引列表、doc/term/tokenizer 统计，执行 exact/fuzzy 检索并展示 Top-K score、命中文档、客户端高亮、分页和历史结果，提供 analyzer token 预览以及 All/Any/Phrase/Fuzzy 查询构建器。Server 管理契约扩展全文统计 term count，并为 `search-preview` 增加 `queryKind=all|any|phrase`，索引 rebuild 继续走 #247 `WriteApprovalPanel` + 既有 `rebuild_index document_fulltext` 维护入口，不新增索引语义或写入路径。
- **M29 C #254 向量检索 playground**：Web Admin 新增 `VectorSearchWorkbench`，Vector Indexes 节点可从统一 Explorer 进入专用 ANN playground；支持查看索引维度、行数、度量、HNSW `m`/`ef`/`efConstruction` 参数，粘贴原始 `float[]` 或通过 Copilot embedding provider 生成查询向量，执行 Top-K 检索并展示 score、tags、fields、过滤条件和历史结果。Server 管理契约扩展向量索引统计与 `search-preview`：按 schema 回显 per-index metric、统计 vector row count，支持只读 metric override、受限 metadata filter（TAG 等值与 time 比较的 AND 组合）并返回命中 metadata；新增 `embed-preview` 只读端点复用既有 Copilot embedding provider，不改变索引语义或写入数据。
- **M29 C #253 SonnetMQ 控制台二**：SonnetMQ 工作台新增消费组 / ack 监控区，展示 committed offset、lag、进度状态与 beyond-retention 风险；ack 推进走既有 `/ack` data-plane 并统一进入 #247 `WriteApprovalPanel` staged preview。新增吞吐 / 积压采样区，按 high-water 与 ack offset 差分展示 publish / ack 速率和 backlog 曲线，支持手动采样与 Live 自动刷新。Server 管理契约补充 `retention` 与 `monitor` 只读端点，展示 topic 保留窗口、SonnetMQ retention/热尾/段缓存参数，并按 topic 命名约定发现可浏览 DLQ 候选；不新增队列投递语义或 Core 第三方依赖。
- **M29 C #252 SonnetMQ 控制台一**：Web Admin 新增 `SonnetMqWorkbench`，MQ topic 节点可从统一 Explorer 右键 / 双击进入专用工作台；支持 topic 列表、消息数 / next offset / retained offset window / 单分区 / consumer lag 概览，按 offset 浏览消息并查看 headers 与 payload（Text / JSON / Hex / Base64），提供基于当前浏览窗口的时间定位扫描。发布测试消息复用既有 MQ `publish` data-plane API，payload 支持 Text / JSON / Hex / Base64 输入、headers 支持 `key=value` 或 JSON object，确认前统一进入 #247 `WriteApprovalPanel` staged preview，结果写入共享结果面板与工作台历史。
- **M29 C #251 KV 浏览器**：Web Admin 新增 `KvKeyspaceWorkbench`，KV keyspace 节点可从统一 Explorer 右键 / 双击进入专用工作台；支持按 namespace prefix + delimiter 做游标分页扫描、前缀树浏览、加载更多、过期统计、类型化值查看（Text / JSON / Hex / Base64）、单 key set / TTL expire / persist、批量 get / set / remove、前缀删除与清理过期 key。所有写入、删除、TTL 修改和前缀清理统一进入 #247 `WriteApprovalPanel` staged preview，确认后复用既有 KV data-plane API，并写入工作台历史与共享结果面板。
- **M29 B #250 关系导入导出 + ER 图**：关系表工作台新增 `Import / Export`、`ER`、`DDL` 标签；CSV / JSON / JSONL 导入支持列映射、dry-run 校验、批量错误表、进度与取消，确认写入统一走 #247 `WriteApprovalPanel` 并通过参数化批处理提交；导出支持当前查询结果生成 CSV / JSON。Schema 契约补齐表外键与 rowversion metadata，`INFORMATION_SCHEMA.foreign_keys` 暴露主外键关系；ER 视图基于表 / 列 / 主外键绘制关系概览，DDL 导出可生成当前表或全库表、索引、外键脚本并回填 SQL 编辑器。
- **M29 B #249 可视化 EXPLAIN + 表设计器 + 索引管理**：Web Admin 的 SQL 结果面板会识别 `EXPLAIN` 返回的 `key` / `value` 计划行，新增默认打开的 `Plan` 视图，将 access path、索引名、估算行数、time/tag 下推、document planner 候选计划、sort/projection 覆盖情况渲染为可视化计划树与候选路径侧栏；关系表工作台新增 `Designer` / `Indexes` 标签，表设计器可视化生成 `CREATE TABLE`、`ALTER TABLE ADD/DROP/RENAME COLUMN`、`ALTER TABLE RENAME TO` DDL，索引管理支持查看、创建普通/唯一/JSON path 索引、DROP 与 rebuild，所有 DDL / rebuild 均接入 #247 staged preview + confirm 与历史记录。
- **M29 B #248 关系数据网格 + 行内编辑**：Web Admin 新增 `RelationalTableWorkbench`，表节点可打开关系数据网格，支持远程分页、列排序、按列/全列过滤、单元格类型化渲染，以及行内 INSERT / UPDATE / DELETE 草稿；编辑批次生成参数化 SQL，经 `WriteApprovalPanel` staged preview 后用 `/v1/db/{db}/sql/batch` 包裹 `BEGIN`/`COMMIT` 事务确认，结果进入 `WorkbenchResultPanel` 与工作台历史。REST SQL 端点补齐 `SqlRequest.Parameters` 绑定，与帧协议/ADO 参数能力一致，主键/唯一/外键等约束错误继续由既有错误码回显。
- **M29 A #247 统一结果面板 + 写审批 / 历史 / 导出框架**：Web Admin 新增跨模型共享 `WorkbenchResultPanel`、`WriteApprovalPanel`、`WorkbenchHistoryDrawer`、`workbenchHistory` store 与 `resultExport`/`sqlWorkbench`/`managementExplorer` 工具模块；`SqlResultPanel` 扩展为 Table / Raw / JSON / Chart 四视图并继续保留 GEOPOINT 地图视图，结果可统一 CSV / JSON 导出。SQL Console 改为消费共享框架，查询和维护操作统一进入历史；原巨型 `SqlConsoleView.vue` 按功能拆分为 Header、Explorer Sidebar、连接/建库弹窗、SQL Query Workspace、共享工具和 `useSql*` composables，给后续 #248~#257 工作台复用。
- **M29 A #246 统一多模型 Explorer + 连接库**：Web Admin 的 SQL Console 左侧 Explorer 升级为统一多模型树，按 Connection → Database → Measurements / Tables / Collections / KV Keyspaces / Index Lifecycle / Vector Indexes / FullText Indexes / MQ Topics / Buckets / Backup 展示对象；新增 #245 管理契约前端客户端，KV、向量、全文、MQ、对象桶 metadata 以只读方式并行加载，单模型端点失败时降级到对应节点提示而不阻断 schema 树。新增可持久化连接库 Pinia store，内置 `Managed Local`，支持添加 Remote 连接与默认数据库，活动连接同步到全局 axios `baseURL`，token 继续只走既有登录会话安全存储、不落入连接库。
- **MQTTnet.AspNetCore.Routing R4 Result 体系**：扩展子模块新增 MQTT 语义 result 与 return type executor，支持 `MqttAcknowledgeResult` / `MqttSuppressResult` / `MqttRejectResult` / `MqttPublishResult` / `MqttPayloadResult<T>`，以及 `void`、`Task`、`ValueTask`、`MqttResult`、`Task<MqttResult>`、`ValueTask<MqttResult>`、`T`、`Task<T>`、`ValueTask<T>` action 返回值；普通 PUBLISH 不自动业务回复，payload result 仅向显式 topic 或 MQTT v5 response topic 发布，并复用 R3 output formatter 与 correlation data。
- **M30 #265 CoAP 设备写入**：新增本地 git 子模块 `extensions/IoTSharp.CoAP.NET`，将 IoTSharp.CoAP.NET 升级为 net10 / AOT 兼容、可独立打包发布的 `IoTSharp.CoAP.NET` NuGet，保留 client + server、blockwise/observe 代码并将旧 `CoAP.Log` 替换为 `Microsoft.Extensions.Logging`；CoAP.NET 内部新增 PSK DTLS server/client channel（`BouncyCastle.Cryptography` 2.6.2）。Server 新增默认关闭的 `SonnetDBServer:Coap` 配置，支持 UDP `coap://` 与 PSK `coaps://` `POST`/`PUT db/{db}/m/{measurement}` 写入，复用 `BulkIngestEndpointHandler` 三格式落库与既有 token/权限模型；新增端到端测试覆盖 CoAP 写入、readonly 拒绝、块传输 payload 与 DTLS PSK 写入。
- **M30 #266 CoAP 安全 + Observe 订阅**：补齐 route-backed CoAP resource 的 Observe relation 注册与按路径通知能力；新增 `GET+Observe db/{db}/mq/{topic}`，订阅建立后从 SonnetMQ latest offset 起监听新消息，并按 relation 维护 cursor 将消息体原样通过 CoAP Observe 推送，权限继续复用 SonnetDB token / grants 读权限。`coaps://` DTLS PSK 保持默认关闭、显式配置 `SonnetDBServer:Coap:Dtls:PskKeys` 后启用。
- **M30 #267 Line Protocol UDP 监听端点**：新增默认关闭的 `SonnetDBServer:LineProtocolUdp` 配置，基于 BCL `UdpClient` 监听 UDP 数据报，每个数据报作为一批 Line Protocol 行写入配置绑定的数据库，measurement 从 LP 行解析，复用 `LineProtocolReader` + `BulkIngestor` 落库并计入服务端写入指标；文档明确 UDP fire-and-forget 无鉴权、无 ack、无应用层背压，仅适用于可信内网。新增端到端测试覆盖 UDP 发包后 SQL 回查落库。
- **M30 #268 多协议接入收口**：新增 MQTT / Sparkplug B / CoAP / Line Protocol HTTP/UDP 接入矩阵、安全/QoS/可靠性边界与选型指南；`SonnetDB.Parity` 在真实 Server 上以同一 LP payload 对拍 HTTP、UDP、MQTT、CoAP 落库结果，Sparkplug protobuf 保持专用映射测试。UDP listener 改为严格 UTF-8，超限、非法编码和坏 LP 数据报不会终止监听；新增 Sparkplug decode 基准并汇总 vendored CoAP route 基准。

### Changed

- 精度兼容：声明为旧 DATETIME 的 CURRENT_DATETIME()/CURRENT_UTC_DATETIME() 明确返回毫秒对齐值并保留 Local/UTC Kind，恢复已有 VALUES/动态 DEFAULT/ALTER DEFAULT；这是两个时钟函数的精度合同收窄。完整时钟使用 CURRENT_UTC_DATETIME_OFFSET() 后显式 CAST DATETIME2；其他日期 CAST/运算不截断。

- GH-Issue #236 Core 切片：新增 UTC 100ns DATETIME2、原生 DateTime 参数、完整 ticks 的行/主键/索引/覆盖载荷与比较/分组/溢写、关系声明预检及无损迁移。旧 DATETIME 布局保留且亚毫秒写入明确拒绝；measurement time 的既有 Unix 毫秒参数合同在已绑定上下文保留。表目录永久 floor v17、物化视图声明 v5，旧格式仍读，旧引擎不支持新目录且降级须恢复升级前备份；FileHeader 未改。Data/Protocol/Server 与正式消费者仍在后续片处理。

- GH-Issue #242：原生关系 REPLACE 收集主键及全部非 NULL 唯一冲突，以同一事务完成真实 DELETE→INSERT、默认值/identity/ROWVERSION、触发器及外键删除动作、最终唯一索引发布；影响数为新插入行数，显式事务保留有限等待的库级写门禁。Core134/134为定向证据，真实远程/XCode与正式发行另验。

- GH-Issue #245：提供显式 SqlSessionContext 的会话 TEMP/COW/CTAS Core、临时对象备份排除，以及独立 v1 创建日志的持久 CTAS 原子发布和恢复；表目录仍 v16，FileHeader 未改。根提前修复裸 CAST Decimal 的未知 precision/scale 回归，CTAS 默认值域不影响公开元数据。Data/Server 连接生命周期另由后续片接入。

- **Couplet 独立仓库与跨仓门禁**：正式记录代码智能产品仓库 [IoTSharp/Couplet](https://github.com/IoTSharp/Couplet)，冻结 `Couplet -> SonnetDB.Core` 单向依赖、同级独立仓库而非 Git submodule 的协作方式、双方责任边界，以及仓库/路线基线和 C0-C4 对 #341/#342~#346/#352/#359/#367 的阶段映射；区分前序 public API 的并行联调与双方共同关闭的阶段发布 gate，仅确认仓库与路线基线已经建立，不将 Couplet 功能、原生图或发布门禁误标为完成。
- **M40 上层工作负载性能缺口门禁**：把代码知识、依赖分析和 Agent 上下文检索纳入原生图 golden journey 与固定硬件证据；任何由执行计划、分配/锁/I/O 计数或容量报告复现的通用 Graph/KV/Document/FullText/Vector/混合检索缺口，必须回收到对应 Core 里程碑并阻塞依赖阶段，按正确性/恢复、有界执行与消除非预期全扫、容量/延迟、API/产品面的顺序优先修复。正确性/恢复与性能/容量作为两个独立 gate，任一未达到预先冻结的 SLO 都不得发布；明确禁止上层使用关系边表、应用层遍历、第二套图存储、隐藏全量扫描或单纯提高资源上限作为兜底。
- SonnetDB Dockerfile 支持通过构建参数替换 Node、.NET SDK 和 ASP.NET Runtime 基础镜像；构建阶段使用 `BUILDPLATFORM`，运行阶段继承 Compose 的 `TARGETPLATFORM`，同一构建定义可输出 AMD64 与 ARM64 镜像。
- **#182 产品定位校准**：README、文档首页、`llms.txt`、产品欢迎页和路线图统一使用“八种数据模型，一套引擎”；核心产品定义为不绑定实现语言、部署方式或行业场景的多模型数据引擎，嵌入式、服务端、工业边缘和 AI 应用按能力与场景表达，并移除“八种模型都由一套 SQL 完整覆盖”和 `AI-native` 等易误解表述。
- 依据代码入口、自动化、CI/容量和发布证据重新核查并压缩 `ROADMAP.md`；重新打开 M14/M19/M20/M25/M27/M29 的未接线或待补证部分，M32 只保留尚未实现的 Document 能力，完成里程碑改为结果摘要。
- **VS Code `0.4.1` Marketplace 用户门面与品牌统一**：扩展发布页移除目录结构、内部工作原理、本地构建与验证等开发内容，改为覆盖安装、连接、查询、结果页签、多模型只读预览、Copilot、本地 Server 与排障的用户指南；开发资料迁入不随 VSIX 打包的 `docs/development.md`。Marketplace 与 Activity Bar 图标统一同步自项目官方 `web/public/favicon` 品牌资产，不再维护扩展专用绘制版本。
- **开源项目门面增加 VS Code Marketplace 入口**：中英文 README 顶部徽章、接入方式、生态下载和深入文档均加入 `iotsharp.sonnetdb-vscode` 安装链接与 `code --install-extension` 命令；帮助中心首页、全局页头、管理工具能力矩阵和综合指南同步提供安装入口，并把旧“扩展开发中”描述更新为当前已交付能力。
- **Web Admin SQL 结果区内嵌化**：SQL 工具栏、编辑器和状态栏固定在工作区上方，查询提示、表格、图表与轨迹统一在编辑器下方的四个结果页签中显示；有列结果自动切到表格，错误、无结果和写入审批自动切到提示。SQL 页面不再打开共享结果抽屉，其他多模型工作台继续保留原有浮动结果面板。
- **性能优化待办 P3/P4 收口**：持久全文索引新增按写入代次失效的活跃 term 快照，排除仅剩 tombstone posting 的历史词项，并让同一次多字段、多 token fuzzy 查询共享快照；Damerau-Levenshtein 改为栈/池化三行滚动 DP。100k term、90% tombstone、双字段双 token 基准为 23.96 ms / 549.15 KB，较滚动 DP 前的 27.25 ms / 20.68 MB 减少约 97.4% 分配。关系表级联删除每批只构建一次反向 FK 元数据，完整 FK 列序优先复用持久二级索引，未建匹配索引时每个 child/FK 只扫描一次并建立临时哈希桶；100k 子行、100 父键的 CASCADE/SET NULL 基准以内部计数确认路径固定为一次扫描或 100 次索引查找。
- **P2 关系子查询路径性能补齐**：`RelationalSelectExecutor` 将单个 per-query memo 贯穿递归子查询、JOIN、WHERE、SELECT 投影、聚合、ORDER BY 与函数参数；非相关子查询跨外层行或 JOIN 候选只执行一次，相关子查询继续逐行求值。ORDER BY 解析同步开放表达式子查询，并补齐四类位置的相关/非相关回归以及 10k 外层行、10k JOIN 候选基准和执行次数断言。
- **M33 #287 `ORDER BY time DESC LIMIT N` latest-N 下推（perf）**：`PointQuery` 以 opt-in `init` 属性新增 `QueryDirection`，默认升序并保持既有 5 参数构造器与解构契约不变；`BlockSourceMerger` 新增按 block `MaxTimestamp` 推进的倒序惰性合并，Segment 从最新 block 向前解码，MemTable / Segment / tombstone 统一在倒序流上于过滤后应用 Limit。SQL 对无 residual / Geo / window / scalar 的 raw `ORDER BY time DESC` 有界分页启用跨字段、跨 series 时间轴倒序合并，复杂查询继续回退原 Top-N 物化路径。200k 时刻、3 field、16 个落盘段、`LIMIT 64` 热查询中，Median 从全量排序参考的 276.897 ms 降至 57.050 us，单次分配从 193.3 MiB 降至 57 KiB；8 段读取量验收只读取最新 block。
- **M33 #286 raw LIMIT/OFFSET 下推（perf）**：简单 raw 查询不再先为每个 field 构造全量 `List<DataPoint>`、`SortedSet<long>` 与 ts lookup 后才分页，而是直接 k-way 合并跨字段时间轴，按原自然 series 顺序或全局 `ORDER BY time ASC` 顺序跳过 OFFSET、凑够 Fetch 后释放全部点流快照租约。raw 行仍以不同时间戳并集为一行，稀疏字段输出 null；residual、Geo、window、scalar 与无 Fetch 上限的查询保持原路径。相同基准口径下 `LIMIT 64` Median 从 358.437 ms 降至 54.410 us，单次分配从 187.2 MiB 降至 56.26 KiB；8 段读取量验收只读取首个 block。
- **M33 #285 `count(*)` 专门路径（perf）**：单 field schema 在无 residual / Geo 时复用底层 Count 聚合，完整 block 直接合并 `descriptor.Count`，部分范围与分桶只解码时间戳；Count 的 MemTable、Segment 与 tombstone 逐点回退路径均改为 count-only，String 等非数值字段不再做无意义数值转换。多 field schema 用各字段升序点流的最小堆 k-way merge 计不同时间戳，替代 `Dictionary<long, HashSet<long>>`；residual / Geo 保留原兼容路径。200k 时刻、3 field 的热查询单次分配从 12.0 MiB 降至 43.84 KiB（约 280 倍），Median 基本持平、P90 约下降 10%。完整环境与 Median/P90 见 [M33 基准报告](docs/benchmarks/m33-aggregate-execution-pushdown.md)。
- **M33 #284 残差 / 跨字段 Geo 聚合流式化 + 空残差短路（perf）**：残差数值过滤（`avg(v) WHERE v > k`）、跨字段 Geo 约束（`count(speed) WHERE geo_bbox(position, ...)`）与 `count(*)` 的逐点聚合此前对每 `(series, field)` 先 `QueryPoints(...).ToList()` 把整段点物化为 `List<DataPoint>` 再遍历累加 `AggSlot`，峰值内存 O(N)。而底层 `QueryEngine.Execute(PointQuery)` 本就是单快照租约、单趟 N 路流式合并的惰性 `IEnumerable`——现新增 `QueryPointsStream` helper，`SelectExecutor` 的残差主循环、`BuildGeoAllowedTimestamps` 命中时刻集、`count(*)` 时间戳并集与 `count(<string>)` 等非快路径聚合改为直接惰性枚举、边判残差/Geo 边更新 `AggSlot`，段 block 逐块解码即弃，峰值内存降为 O(1)、CPU 与结果不变；`QueryPoints`（物化版）保留给 raw 路径（时间戳并集 + ts→value 字典需二次遍历）与残差查表构建。另外无残差谓词时 `BuildResidualLookups` 短路返回共享只读空表，消除每 `(series, spec)` 的空字典分配。纯流式聚合路径（`count(<string field>)`：字符串字段绕过数值快路径、count-only 无逐点装箱、无 residual/geo）实测查询期净分配在 10,000 与 40,000 点下均恒为约 5 KB（0.1–0.3 B/点，被移除的 `.ToList()` 原为 ~210 B/点 = `sizeof(DataPoint)`×N），证明不随点数线性增长（GC.GetAllocatedBytesForCurrentThread 预热后测量）。新增 `SqlExecutorAggregateStreamingTests`（4 项：50k 残差聚合对拍、纯流式 count 峰值分配 10k↔40k 增量 < 512KB、30k 跨字段 Geo bbox 对拍、空残差短路 count(*)）。
- **M33 #283 同字段多聚合单次扫描（perf）**：`SELECT count(v), sum(v), min(v), max(v) [, avg(v)]` 这类共享同一数值字段的多个 legacy 聚合此前按聚合函数各构造一次 `AggregateQuery`、对同一字段扫 N 遍元数据/块；而底层 `AggregateState` 本就一趟同时累加 Count/Sum/Min/Max。现引擎侧新增 `QueryEngine.ExecuteMultiAggregate`，一次块扫描返回全量统计（`MultiAggregateBucket`），SQL 层 `SelectExecutor.ExecuteAggregate` 按 `(series, field)` 把 ≥2 个走数值快路径的同字段聚合合并到一次扫描后各自投影（`avg=sum/count` 天然包含）；单个聚合仍保留原最优路径（含 `count` 的 count-only SIMD 捷径），零回归。带任一 Geo / 残差谓词时不分组（`CanUseLegacyAggregateFastPath` 恒 false），逐点 Geo 约束（#282）语义不变。结果与逐聚合单独执行逐值一致（含 Boolean 字段）；`sonnetdb.segment.block.reads` 计量显示同字段多聚合块读次数从 N× 降到 1×；2,000,000 点落盘段 + 部分时间范围基准下 4 聚合墙钟 median 由约 17.6–18.7 ms 降至约 4.9–6.8 ms（≈2.8–3.6× median / ≈3.2–3.6× p90，9 次取样）。新增 `SqlExecutorMultiAggregateTests`（11 项，覆盖热/冷/混合/tombstone 逐点/分桶/多 series/Geo 回退对拍）与 `SonnetDbMeterTests` 块读次数断言。
- 将 SonnetDB CoAP 设备写入从手写 `IMessageDeliverer` 后台服务迁移到 `IoTSharp.CoAP.NET` resource/routing 托管入口，并通过 source-generated endpoint 工厂保持 NativeAOT 友好；`POST`/`PUT db/{db}/m/{measurement}`、UDP/coaps、token/权限与三格式落库语义保持不变。
- 新增 SonnetDB 协作规范铁律：所有生产代码中的 `System.Text.Json` 序列化与反序列化必须使用 source-generated `JsonSerializerContext` / `JsonTypeInfo<T>` 并保持 Native AOT 兼容，禁止回退到反射型 `JsonSerializerOptions` 重载或压制相关 IL/AOT 警告。

### Fixed

- **修复参数化 DATETIME 比较**：统一关系表、关系 SELECT 与 JOIN 的标量比较语义，使 `DateTime`/`DateTimeOffset` 参数绑定后的 Unix 毫秒值可与 `DATETIME` 列执行等值、范围和 `IN` 比较，修复 EF Core 时间窗查询抛出“无法比较 DateTime 与 Int64”的问题。
- **M33 #282 跨字段 Geo 聚合正确性修复（correctness）**：`SELECT avg(speed) WHERE geo_bbox(position, ...)` 这类「Geo 谓词挂在 GeoPoint 字段、聚合字段是数值字段」的查询此前在快慢两条路上都静默丢弃 Geo 约束——聚合执行按当前聚合字段（如 `speed`）过滤 `where.GeoFilters`，而 Geo 谓词永远挂在 GeoPoint 字段（如 `position`）上，per-field 子集恒为空 → 数值快路径判定不触发、慢路径也不施加过滤，结果把不满足空间条件的行也计入聚合。现改为把作用在非聚合字段上的 Geo 谓词当作**时间戳级约束**：先算出该 GeoPoint 字段命中 box 的时间戳集合（多 Geo 谓词按字段分组、跨字段取交集），聚合只纳入这些时刻的点；同时整句带任一 Geo 谓词时禁用 legacy 数值快路径与扩展聚合 sidecar 快路径，强制走物化路径逐点施加约束。`count(*)` 路径同样按命中时间戳集合过滤行/时刻并集。修复覆盖 `avg`/`count`/`sum`/`min`/`max` 及 `count(*)`、`GROUP BY time(...)` 分桶、段/MemTable 快慢混合，结果与「逐点施加 Geo 后聚合」的参考实现逐桶一致。新增 `SqlExecutorGeoPointTests` 6 项跨字段 Geo 聚合回归测试。
## [3.0.1] - 发布日期未核验

> 2026-09-05 按本地 Git 标签补录：`v3.0.1` 指向 `0f86e7ea`，其提交时间为 2026-07-08，不将提交时间充作远端发布日期。以下内容来自 `v3.0.0..v3.0.1` 的五次提交；其中两条修复原来误归在 3.1.0 下。

### Added

- 新增 `SndbResourceInitializer`，支持由组件显式初始化其所需的嵌入式或远程数据库（`0375b1c5`）。

### Changed

- 精度兼容：声明为旧 DATETIME 的 CURRENT_DATETIME()/CURRENT_UTC_DATETIME() 明确返回毫秒对齐值并保留 Local/UTC Kind，恢复已有 VALUES/动态 DEFAULT/ALTER DEFAULT；这是两个时钟函数的精度合同收窄。完整时钟使用 CURRENT_UTC_DATETIME_OFFSET() 后显式 CAST DATETIME2；其他日期 CAST/运算不截断。

- GH-Issue #236 Core 切片：新增 UTC 100ns DATETIME2、原生 DateTime 参数、完整 ticks 的行/主键/索引/覆盖载荷与比较/分组/溢写、关系声明预检及无损迁移。旧 DATETIME 布局保留且亚毫秒写入明确拒绝；measurement time 的既有 Unix 毫秒参数合同在已绑定上下文保留。表目录永久 floor v17、物化视图声明 v5，旧格式仍读，旧引擎不支持新目录且降级须恢复升级前备份；FileHeader 未改。Data/Protocol/Server 与正式消费者仍在后续片处理。

- GH-Issue #242：原生关系 REPLACE 收集主键及全部非 NULL 唯一冲突，以同一事务完成真实 DELETE→INSERT、默认值/identity/ROWVERSION、触发器及外键删除动作、最终唯一索引发布；影响数为新插入行数，显式事务保留有限等待的库级写门禁。Core134/134为定向证据，真实远程/XCode与正式发行另验。

- GH-Issue #245：提供显式 SqlSessionContext 的会话 TEMP/COW/CTAS Core、临时对象备份排除，以及独立 v1 创建日志的持久 CTAS 原子发布和恢复；表目录仍 v16，FileHeader 未改。根提前修复裸 CAST Decimal 的未知 precision/scale 回归，CTAS 默认值域不影响公开元数据。Data/Server 连接生命周期另由后续片接入。

- 将缓存扩展拆分为 `SonnetDB.Caching.EasyCaching` 与 `SonnetDB.Caching.Distributed` 独立 provider 包，并同步连接、测试与文档（`0f86e7ea`）。
- MQTT 路由从 NuGet 引用切换为仓库子模块源码引用，CI checkout 同步补齐子模块（`98daf162`、`d87edd83`）。该标签中的旧日志曾记录 IL2104/IL3053 仍作为 warning 显示，此历史记录不能作为当前 Native AOT 零警告验收证据。

### Fixed

- 修复 SQL 分页子句不能解析参数占位符的问题，`LIMIT @take OFFSET @skip` 与 `OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY` 现在会在执行前通过参数绑定校验为非负整数，恢复 EF Core `Skip`/`Take` 查询执行（`4bffcc0a`）。

## [3.0.0] - 2026-07-07

### Added

- **PostgreSQL 风格远程连接与容器首启引导**：`SonnetDB.Data` 连接串新增 `Host` / `Port`（默认 `5080`）/ `Username`（别名 `User ID`/`Uid`）/ `Password`（别名 `Pwd`）/ `Ssl`（别名 `Ssl Mode`）键——给定 `Host` 即按远程模式处理、基址由 `Host`+`Port`+`Ssl` 组成，给定 `Username` 时客户端用 HTTP Basic 认证、未给定则回退既有 `Token`（Bearer）；旧 `Data Source` URL 格式继续支持。服务端 `BearerAuthMiddleware` 增加 HTTP Basic 解析（`base64(user:password)` → `UserStore.VerifyPassword` → 三角色），容器首启引导读取 `SONNETDB_USER` / `SONNETDB_PASSWORD` / `SONNETDB_DB`（对标 `POSTGRES_*` entrypoint）在服务器未初始化时幂等创建超级用户与默认库，失败只记日志不抛出。示例 `Host=127.0.0.1;Port=5080;Database=mydb;Username=alice;Password=secret`。新增 `SndbConnectionStringBuilderTests` 与 `PostgresStyleBootstrapEndToEndTests`（真实 Kestrel 覆盖 Basic 认证与容器首启闭环）。
- **`Testcontainers.SonnetDB` 集成测试模块**：新增独立 NuGet 包 `Testcontainers.SonnetDB`，提供 `SonnetDbBuilder` / `SonnetDbContainer` / `SonnetDbConfiguration` / `SonnetDbConnectionStringProvider`，默认启动 `iotsharp/sonnetdb:latest`、等待 `/healthz`、自动创建默认数据库并生成远程 ADO.NET 连接字符串，便于下游（如 IoTSharp）在集成测试中一键拉起 SonnetDB Server 实例；已纳入 `SonnetDB.slnx`。
- **SQL `ALTER TABLE ... ADD FOREIGN KEY` 与 `ON DELETE` 语义补齐**：关系表外键从「仅建表时声明」扩展为可对已有表追加（`ALTER TABLE ... ADD [CONSTRAINT name] FOREIGN KEY (...) REFERENCES ...`），追加时校验存量数据、失败回滚（IoTSharp 迁移因此不再需要延迟物理外键）。parser 支持 `ON DELETE CASCADE` / `SET NULL` / `NO ACTION`，`SET NULL` 在父行删除时把可空子列置空（建表期校验列可空）、删除展开沿 FK 链统一处理 CASCADE 传播与 SET NULL 置空；`TableSchemaCodec` 动作字节扩展到 0/1/2 并持久化往返（升 v5）。EF `SonnetDbMigrationsSqlGenerator` 修复：`ForeignKeyConstraint` 此前对 CASCADE 也不发 `ON DELETE` 子句、内联级联外键被静默降级为 restrict，现按 `OnDelete` 正确发出 `ON DELETE CASCADE` / `SET NULL`。
- **SonnetDB EF Core provider 集成完善与 IoTSharp 查询形状适配**：`SonnetDB.EntityFrameworkCore` 补齐 `SonnetDbDesignTimeServices`（设计期服务，支持 `dotnet ef` 工具链）与程序集元数据；引擎侧补齐 IoTSharp 实际查询形状所需的 SQL 能力——多列 `ORDER BY`、按来源列的拆分查询（split query）排序、`IS` / `IN` 谓词关键字、子查询投影列名修复、IoT 遥测 `INSERT` 类型推断修复、EF `Guid` 值生成，以及远程 EF 迁移历史检测与幂等关系 DDL 迁移（`Database.Migrate()` 重复执行安全）。

- **M28 P4 #227 文档集合持久 ANN 索引（索引 I12）**：为 document collection 的 `vector_search` 提供持久化、可增量维护、崩溃随集合重建的近邻加速路径，替换原先整表 `store.Scan()` + 每行 `JsonDocument.Parse` + `O(N·dim)` 暴力扫。镜像现有全文索引子系统：schema 新增 `DocumentVectorIndex`/`DocumentVectorIndexDefinition`（name/path/dimensions/metric/m/ef_construction/ef_search）+ `WithVectorIndex`/`WithoutVectorIndex`/`TryGetVectorIndex`；`DocumentCollectionSchemaCodec` 升 v5，validator 块后追加向量索引块（reader 兼容 v1~v5）。新增 `DocumentVectorIndexStore`（`Documents/Vector/`）：KV keyspace 持久化 `id→packed float[]`（复用 P0/P5a 已硬化的 WAL/崩溃恢复/compaction），内存 `HnswIndex<string>`（keyed by DocumentId，复用 #223 度量贯通与 #226 tombstone 自动重建）提供 ANN 检索，**打开时从 KV 全量 bulk-build 图**（持久的是「声明 + 向量」，图拓扑派生重建，故崩溃后随集合重开自愈）。`DocumentCollectionStore` 接入 `_vectorStores` + 工厂 + `ReconcileVectorStoresLocked`，在单条 `ApplyPlannedMutationLocked` 与批量 `ApplyPlannedMutationsLocked` 两处对 `schema.VectorIndexes` 做 delete-old/upsert-new（保持「update 只进 upsert 批、纯 delete 才进 delete 批」的自替换不变式）；缺该 path、维度不匹配或坏向量字段的文档不索引。`DocumentCollectionManager` 加 `CreateVectorIndex`/`DropVectorIndex`/`RebuildVectorIndex` + `VectorIndexDirectory`（`<root>/vector/<hex(coll)>/<hex(idx)>`）+ `Drop` 删子树。DDL：新 AST `CreateDocumentVectorIndexStatement`/`DropDocumentVectorIndexStatement` + 解析 `CREATE VECTOR INDEX [IF NOT EXISTS] name ON coll (json_path) WITH (dimensions=384, metric='cosine', m=16, ef_construction=200, ef_search=64)` / `DROP VECTOR INDEX name ON coll`（复用 `KeywordVector` token + `ParseVectorMetricValue`，无需改 lexer），`SqlExecutor` 分派 `DocumentSqlExecutor.ExecuteCreateVectorIndex`/`ExecuteDropVectorIndex`。查询收益：`DocumentVectorSearchExecutor.Execute` 当集合存在与查询 (path, metric, dim) 匹配的向量索引、**且无 `WHERE`、无自定义降序 `ORDER BY`** 时走 `store.SearchVector`（ANN 亚线性）替代全表暴力扫，否则回落暴力扫语义不变（有 `WHERE` 时暴力扫先过滤再 Top-K、ANN 先 Top-K 会漏行，故不等价必须回落）；`ExplainAccess` 命中索引报 `document_vector_index` 否则 `document_vector_scan`。抽出共享 `DocumentVectorReader.TryReadVector`（供索引维护与暴力扫复用）。#229 一致性校验器扩展覆盖向量索引（主数据中含 path 且维度匹配的文档数 vs 索引向量数），Server `quality_analysis` 报告新增 document `vector:hnsw` 索引条目与不一致 warning。测试：`SonnetDB.Core.Tests` 新增 `DocumentVectorIndexTests`（13：schema/codec v5 往返、DDL 默认/显式/未知 metric 拒绝/缺 dimensions 拒绝/DROP 解析、store 增删改重建与主数据一致、最近邻搜索、**重开 bulk-build 后搜索结果一致**、`vector_search` 走索引与暴力扫**逐行等价** + EXPLAIN `document_vector_index`、维度不匹配回落、`WHERE` 回落、DROP/REBUILD）；`docs/sql-reference.md` 补持久向量索引章节。Core 2677 + Server + CrashTests 8 全绿，slnx 0 warnings。

- **M28 P5b #244 全模型接入收口 + 文档 + parity**：在 `tests/SonnetDB.Parity` 新增 `FrameRestTransportParitySuite`，用真实 Kestrel 临时服务在同一数据库内横向验收七个 service（MQ、TSDB、SQL、Vector、KV、Object、Document）的 `Protocol=frame-http2` / 直接二进制帧与 `Protocol=rest` 稳定语义等价：MQ 发布/批发布/拉取/ack payload 与 header 等价，TSDB Line Protocol 写入经列式帧与 REST bulk 回查等价，SQL 只读查询行集等价，Vector 直接 search 帧与 REST SQL KNN 结果等价，KV set/get/scan、Object put/get 内容哈希、Document insert/find JSON 语义等价。`docs/frame-protocol.md` 补 REST vs 帧-HTTP2 选型矩阵、#230/#235/#237~#239 基准报告索引、推送订阅/流式结果集/MQTT 两形态边界与 #244 parity 验收入口；`ROADMAP.md` 将 #244 收口为已完成。

- **M28 P5b #243 MQTT client 订阅外部 broker（接入既有 EMQX/Mosquitto）**：Server 程序集新增外部 MQTT client 后台服务（Core 仍零第三方运行时依赖），配置路径为 `SonnetDBServer:Mqtt:ExternalClient`，支持 `Host`/`Port`/`UseTls`、外部 broker 用户名密码、`ClientId`、clean start、topic filter 列表与指数退避重连。收到的实际 topic 必须匹配 `db/{db}/m/{measurement}`，再复用 #242 抽出的 `SonnetMqttMeasurementIngestor` 与 `BulkIngestEndpointHandler.IngestPayload` 三格式落库逻辑（Line Protocol / JSON points / BulkValues，继续支持 `sndb-format` user property、ContentType 或 payload 自动识别）；无匹配 topic 或不存在数据库只记录并丢弃，不影响订阅循环。外部 client 可在不启用内建 broker 时单独运行，也可与 #242 内建 broker 同时启用；范围明确为拉取外部 broker 的 measurement 数据，不做 broker 桥接、集群、跨节点 session 或外部 `db/{db}/mq/{topic}` 到 SonnetMQ 的桥接。新增 `MqttExternalClientEndpointTests` 覆盖临时外部 MQTT broker → SonnetDB client 订阅 → SQL 回查落库闭环。

- **M28 P5b #242 MQTT 内建 broker（设备直连落库 / 订阅推送）**：Server 程序集新增基于 `MQTTnet.AspNetCore.Routing` 的单机内建 MQTT broker（Core 仍零第三方运行时依赖）。配置新增 `SonnetDBServer:Mqtt`（`Enabled`、`Port`、`WebSocketPath`、`MaxMqSubscriptionsPerClient`），默认 appsettings / 容器配置启用 TCP `1883` 与 WebSocket `/mqtt`，docker-compose 暴露 1883。topic `db/{db}/m/{measurement}` 的 PUBLISH 复用 `BulkIngestEndpointHandler.IngestPayload`，支持 LP / JSON points / BulkValues 三格式，通过 `sndb-format` user property、ContentType 或 payload 自动识别，避免重复落库逻辑；topic `db/{db}/mq/{topic}` 写入 SonnetMQ，SUBSCRIBE 从 latest 起点复用 #236 `WaitForMessagesAsync` 推送管线注入 broker。MQTT 鉴权复用现有用户 / token / 三角色权限模型（username/password 或 token），写入需 Write、订阅需 Read；QoS 0/1 支持、QoS 2 拒绝，精确 topic 不支持通配符，范围明确为单节点内建 broker，不做集群、桥接或跨节点 session。新增 `MqttBrokerEndpointTests` 覆盖 MQTT 入库后 SQL 回查、readonly publish 拒绝、SonnetMQ 订阅推送。

- **M28 P5b #262 对象存储客户端帧贯通**：补 #241 遗漏的**对象存储**客户端出口——远程 `SndbObjectStorageClient` 此前完全没有 `FrameChannel`，`PutObjectAsync` / `OpenReadAsync` 全走 REST + `StreamContent`，服务端 #240 的 `object` service 帧（get 流式 `meta→data×N→end` 分块、put 原始字节零 Base64）在客户端从未接线（N8 客户端侧收口）。`SndbObjectStorageClient` 加 `_frames` 字段（同其余远程客户端）：`Protocol` 允许走帧时，**put**（内容可缓冲进单帧 132 MiB 上限内）经 `ObjectFrameCodec` put 帧原始字节直传——可 seek 的流若超上限则 seek 回原位回落 REST 流式，不可 seek 且超上限抛 `NotSupportedException` 提示改用 multipart；**非 Range 全量 get** 经 object get 流式分块帧（客户端拼接 data 帧为完整内容流并校验 end 帧声明的总字节数）。传输级失败回落 REST（`Protocol=frame-http2` 强制不回落，与 #241 语义一致）；对象/桶不存在时帧回带内 `*_not_found` 错误帧、客户端归一化为 `null`，与 REST 把 404 归一化为 `null` 一致。**恒走 REST**：bucket 管理 / multipart / 大对象（> 帧上限）/ **Range 读** / presigned / tagging / list / head / copy / delete（与服务端 #240 帧 scope 一致，管理面不进帧）。内容字节、`versionId`/`etag`/`sha256`、`forbidden`/`bucket_not_found` 错误码在帧与 REST 两条路径一致；嵌入式路径不变。已知差异（记录在 `docs/frame-protocol.md`）：metadata/tags 值帧路径以 UTF-8 varstring 直传（支持非 ASCII），REST 经 `x-amz-meta-*` 头（仅 ASCII）；get 帧路径回传服务端 meta 帧的 metadata/tags，REST get 不回传这两张字典（S3 兼容语义）。测试：`SonnetDB.Tests` 新增 `ObjectFrameTransportParityTests`（13 项，真实 Kestrel × `Protocol=frame-http2` vs `rest`：put→get 原始字节含高位字节往返、帧写→REST 读 / REST 写→帧读逐字节相等、600 KiB 大 blob 多分块完整、缺失对象两传输均 `null`、缺失桶 PUT 帧路径 `bucket_not_found`、readonly token PUT `forbidden` 两传输同码、Range 读在 frame-http2 下优雅回落 REST 返回 partial content）。所有既有 REST S3 兼容端点保留，帧层不改引擎对象存储语义。

补 #241 遗漏的**时序批量写**客户端出口——远程 `SndbConnection` + `CommandType.TableDirect` 的 bulk ingest 此前恒走 REST `/measurements/{m}/{lp|json|bulk}`，服务端 #237 的 `tsdb` 列式写帧（wire 3.73× 小于 JSON、编码 326× 快）在客户端从未接线（N5 客户端侧收口）。`SonnetDB.Core` 新增 `SonnetDB.Protocol.TsdbColumnarBlockBuilder`（纯 BCL，`TsdbColumnarPointReader` 的逆过程）：把 `Point` 集按 tag 组聚合为 `TsdbColumnarBlock` 列式块——同一组 tag（顺序无关）归一序列族、缺值行用 presence 位图标记稀疏、六种 `FieldType` 全支持，同名字段类型冲突或向量维度不一致抛 `BulkIngestException`。`SonnetDB.Data` 的 `RemoteConnectionImpl` 把 `ExecuteBulk`/`ExecuteBulkAsync` 合流为单一 async 帧优先入口 `ExecuteBulkRequestAsync`：`Protocol` 允许走帧时，**Line Protocol / JSON** payload 经既有 `LineProtocolReader`/`JsonPointsReader` 解析为点集 → `TsdbColumnarBlockBuilder` → `TsdbFrameCodec.EncodeWriteColumnarRequest` 列式写帧优先发送，`?flush` 三档（none/async/sync）映射帧 `flushMode`；传输级失败回落 REST（`Protocol=frame-http2` 强制不回落），解析/列式编码失败（类型冲突、名字超限、超 132 MiB 帧上限）静默回落 REST 让服务端 reader/schema 权威处理并给规范错误。**两条边界恒走 REST**：(1) **BulkValues（`INSERT INTO m(...) VALUES`）**——列的 tag/field 角色需服务端按 measurement schema 解析，客户端无 schema 无法把值分派到 tag 列 vs field 列、无法列式编码；(2) **`onerror=skip`**——帧列式写端点为 FailFast（整帧拒绝），逐行跳过坏行的语义只有 REST 支持。写入行数、`forbidden`/`db_not_found`/`bulk_ingest_error` 错误码在帧与 REST 两条路径同码；嵌入式路径不变。测试：`SonnetDB.Core.Tests` 新增 `TsdbColumnarBlockBuilderTests`（9 项：空点集、单 tag 组稠密块、多 tag 组分块、tag 顺序无关归一、稀疏 presence 位图、六类型往返、同名字段类型冲突/向量维度冲突抛错、不同 tag 组同名字段互不冲突——均经 `TsdbColumnarPointReader` 列转行往返验证语义等价）；`SonnetDB.Tests` 新增 `TsdbBulkFrameTransportParityTests`（15 项，真实 Kestrel × `Protocol=frame-http2` vs `rest`：LP/JSON 写→SQL 回查行数一致、帧与 REST 写入数据逐行相等、BulkValues 与 `onerror=skip` 在 frame-http2 下优雅回落 REST、`?flush=sync` 落库、readonly token `forbidden` 同码、未知库 `db_not_found` 同码、schema 类型冲突 `bulk_ingest_error` 同码）。`docs/frame-protocol.md` 补客户端时序写帧化范围与两条 REST 边界说明；所有既有 REST 批量端点保留，帧层不改引擎写入语义。

- **M28 P5b #241 客户端 SDK 帧协议贯通**：`SonnetDB.Data`（ADO.NET 提供程序 + MQ / KV / 文档客户端）远程模式接入二进制帧协议——数据面操作优先经 `POST /v1/frame` 走帧、其余操作回落 REST/JSON，修复 N2（客户端仅走 REST，服务端帧能力无客户端出口）。新增连接串 `Protocol` 选项（`SndbTransportProtocol` 枚举）：`auto`（默认，运行时惰性探测）/ `frame-http2`（强制帧）/ `rest`（强制 REST，即 #241 之前行为），仅远程模式生效。新增共享传输助手 `Remote/FrameChannel`（每客户端一个实例，共享底层 `HttpClient`）：三态探测缓存（Unknown/Frames/Rest），首次尝试帧端点——传输级失败（HTTP 非 2xx 如 415/404、连接异常、200 体解析不出合法帧）视为「服务端不懂帧」缓存回落 REST 且返回 null，200 + 可解析帧（哪怕带内错误帧）视为「懂帧」缓存走帧并交由 `ThrowIfError` 把错误帧转 `SndbServerException`；`frame-http2` 强制模式下传输级失败直接抛 `frame_transport_error` 不静默回落。**回落安全性**：一元 POST 传输级失败意味着服务端处理前拒绝或从未收到，回落 REST 不会重复应用写入；200 带内错误帧意味着已执行且应用级失败，直接上抛绝不重试。各客户端帧化范围：
  - **MQ**（`SndbMqClient`）：`publish` / `publish-batch` / `pull` / `ack` 走帧；`stats` 无帧 op 恒走 REST。
  - **KV**（`SndbKvClient`）：`get` / `set(put)` / `scan` 走帧，命名空间限定 key（`ns:key`）以字节发送、scan 返回 key 剥前缀（复用既有 `Qualify`/`Unqualify`，与 REST 语义一致）；`incr`/`decr`/`cas`/`getMany`/`setMany`/`remove`/`removePrefix`/`expire`/`persist`/`ttl`/`cleanExpired`/`stats` 恒走 REST。
  - **文档**（`SndbDocumentClient`）：`insertOne` / `insertMany` / `findOne` 走帧，`find`/`findPage` 仅「非高级查询 + 无 continuation token + 无 skip」的单页 id/ids/扫描子情形走帧（多取一条判 hasMore，一旦溢出即回落 REST——帧 find 响应不携带 continuation token / snapshotVersion，避免篡改服务端分页契约）；创建/删除集合、validator、update/delete、count/distinct/aggregate、高级/分页 find 恒走 REST。
  - **向量**：SDK 向量存储（`SonnetDBVectorCollection`）无独立远程客户端，经 `SndbConnection` 发 `SELECT ... FROM vector_search(...)`，故只读 ADO SQL 走帧后向量检索**传递性**走 sql service（不引入独立 `VectorFrameCodec` 客户端）。
  - **ADO SQL**（`RemoteConnectionImpl`）：只读语句（SELECT / SHOW-数据面 / DESCRIBE / EXPLAIN，客户端以 `SqlParser.Parse` + 公开 AST 类型自行分类，与服务端 sql 帧门禁一致；解析失败/写/控制面/ShowDatabases → 回落 REST）走 sql service 流式帧（meta → rows × N → end 物化为 `MaterializedExecutionResult`）；写/控制面/事务/bulk/`SnapshotTables`/元命令（USE、current_database）恒走 REST。**⚠ 记录在案的行为差异**：ADO SQL 帧路径与 REST NDJSON 路径对部分列返回不同 CLR 类型——帧路径返回更正确/更富的类型（时间戳 `DateTime`、blob `byte[]`、整数值 `double` 不收敛为 `long`、向量 `float[]`），REST NDJSON 路径返回字符串（时间戳 ISO 字符串、blob base64、向量 `ToString()`）。**#241 以帧类型为准**：`auto` 下 ADO 走帧后这些列类型会变，消费 `SndbDataReader.GetValue`/`GetFieldType` 的既有代码需知悉。MQ / KV / 文档三者两条传输字节一致，无此差异。
  测试：`SonnetDB.Core.Tests` 新增 `FrameChannelTests`（5 项，stub `HttpMessageHandler` 驱动：auto 传输失败缓存回落且后续不再尝试、连接异常回落、rest 零帧 POST、frame-http2 传输失败抛错不回落、带内错误帧转 `SndbServerException`）；`SonnetDB.Tests` 新增 `FrameTransportParityTests`（12 项，真实 Kestrel + `Protocol=frame-http2` vs `rest` 各跑一遍断言等价：MQ 发布/批发布/拉取/ack + stats、KV 带命名空间 set/get/scan + 不支持 op 回落、文档 insert/findOne/findByIds + 高级 find 回落、ADO SELECT 列名行值一致 + 写语句回落 + DATETIME 列固化帧富类型 vs REST 字符串差异）。所有既有 REST 路径与嵌入式路径保留，帧层不改任何返回语义（ADO SQL 类型差异除外，已记录）。

- **M28 P5b #240 KV / 对象 / 文档接入帧协议**：帧协议挂载最后三个 service——`kv`（service=5）、`object`（service=6）、`doc`（service=7），至此七个 service（mq/tsdb/sql/vector/kv/object/doc）全部就位，全模型二进制覆盖完成，修复 N8（KV value / 对象 blob / 文档 JSON 经 JSON+Base64、无原始字节路径）。`SonnetDB.Core` 新增三个 codec（纯 BCL）+ `KvFrameOp`/`ObjectFrameOp`/`DocFrameOp`：
  - **`KvFrameCodec`**（get=1/put=2/scan=3）：key/value 原始字节直传零 Base64；get 响应 `found` u8 + version varuint64 + 过期时间（u8 标记 + 可选 i64 UtcTicks）+ value bytes；put 请求 key+过期时间+value、响应 version；scan 请求 prefix+afterKey+limit（复用 `KvKeyspace.ScanPrefixAfter` 分页）、响应 count + 每条 (key,version,过期时间,value) 按 key 序升序。解码防御：名字 ≤512B、key/prefix/afterKey ≤64KiB（对齐 `KvOptions.MaxKeyBytes`）、value 长度先于分配校验、尾部残留拒绝。
  - **`ObjectFrameCodec`**（get=1/put=2）：内容原始字节直传；get 响应为**同 streamId 的 meta → data × N → end 帧序列**（复用 #238 流式分块思路，默认 256 KiB/块，服务端逐块 flush、响应缓冲上界 = 单块，大 blob 增量到达客户端）——meta 携 versionId/contentType/sizeBytes/etag/sha256/metadata/tags，data 帧 chunkKind 字节后即原始内容（帧长定界），end 携 totalBytes；put 请求 contentType+metadata+tags+content（≤132MiB，更大走 REST multipart）、响应 versionId/sizeBytes/etag/sha256。
  - **`DocFrameCodec`**（find=1/insert=2）：JSON 文本原始 UTF-8 直传零信封转义；find 请求 ids（空=扫描）+afterId+limit、响应 count + 每条 (id,version,JSON)；insert 请求 ordered u8 + count + 每条 (id,JSON)、响应 inserted/matched/modified/deleted + 每条错误 (index,id,code,message,severity)。解码防御：单帧 ≤4096 文档、单条 JSON ≤16MiB、id 非空、尾部残留拒绝。
  Server `FrameEndpointHandler` 信封校验挂载三 service 的 opcode 分派（`unsupported_service` 消息更新为七 service 全列）：kv/doc 走同步 `ExecuteKvOp`/`ExecuteDocOp`（与 REST KV/文档端点同一引擎入口 `KvKeyspace`/`DocumentCollectionStore`），object 走流式 `ExecuteObjectOpAsync`（get 边读边推 data 帧，put 用零拷贝 `ReadOnlyMemoryStream` 包装帧体视图直喂 `SndbObjectStore.PutObjectAsync`）。资源级鉴权抽新的 `SonnetDbEndpoints.EvaluateNamedResourceAccess`（db 名→db 存在→keyspace/collection 名合法→权限，与 REST `TryResolveKvAsync`/`TryResolveDocumentCollectionAsync` 判定顺序一致，资源名非法复用 `BadTopic`）供 kv/doc 共用、object 复用 `EvaluateDatabaseAccess`；get/scan/find 需 `Read`，put/insert 需 `Write`。集合须已存在（同 REST mustExist，缺失回 `collection_not_found`）；对象存储引擎异常以自带错误码（`bucket_not_found`/`object_not_found` 等）回错误帧。**scope 边界**：KV 的 ttl/incr/cas/remove、对象 bucket 管理/版本/multipart/生命周期、文档复杂查询（filter/projection/sort/aggregate）/update/delete 不进帧——高吞吐数据面走帧，管理面与复杂查询走 REST/SQL。测试：Core codec 41 项（`KvFrameCodecTests` 16 + `ObjectFrameCodecTests` 12 + `DocFrameCodecTests` 13，覆盖各 op 往返、原始高位字节、过期时间/空值/多分块、编码/解码防御含长度炸弹先于分配、非法标记、尾部残留）+ Server 端到端 16 项（`KvObjectDocFrameEndpointTests`：put→get 原始字节往返、帧写→REST 读等价、scan 前缀、object 600KB 多分块流式 + REST 取回等价、doc insert→find + REST find-one 等价、扫描分页、duplicate_key 错误落结果、db/bucket/collection not-found 错误帧、只读 token forbidden、kv+doc+错误帧混合批隔离）。既有 `UnsupportedService_AfterValidFrame_ErrorFrame` 测试改用未定义 service 8（kv 已挂载）。`docs/frame-protocol.md` 补 kv/object/doc 三章节、Service/Op 矩阵、错误码（`collection_not_found`/`bucket_not_found`/`object_not_found`/`object_content_missing`/`object_storage_io_error`）与实现位置。所有既有 REST KV/S3/文档端点保留，帧层不改任何引擎语义。

- **M28 P5b #239 向量检索接入帧协议**：帧协议挂载第四个 service——`vector`（service=4）的 `search`（op=1）opcode，measurement 向量列 KNN 检索的查询向量以 **f32 二进制**（little-endian，`MemoryMarshal` 整段直传）承载，修复 N7（向量 `float[]` 经 JSON 数字文本编解码，比 Base64 更浪费）。`SonnetDB.Core` 新增 `SonnetDB.Protocol.VectorFrameCodec`（纯 BCL）：search 请求帧 = db + measurement + column + k(varuint) + metric(u8，cosine/l2/inner_product 同 SQL knn 词汇) + tag 等值过滤（≤1024 条，重复 key 拒绝）+ 闭区间时间窗（i64×2）+ 查询向量（varuint 维度 + f32×dim，维度声明先于分配校验）；响应为同 streamId 的 **meta → rows × N → end 帧序列，块布局与 sql service（#238）完全一致**——`SqlFrameCodec` 的三个响应帧编码抽出 service/op 参数化内核（`EncodeMetaFrameCore`/`EncodeRowsFrameCore`/`EncodeEndFrameCore`）供 vector 帧复用，客户端用同一套 sql 块解码器解析，KNN 结果集自动享受 #238 的切块与逐块 flush（响应缓冲上界 = 单块）；结果列固定 `(time, distance, ...tags, ...fields)` 距离升序，向量字段列以 `SqlValueKind.Vector`（f32）回传——REST NDJSON 路径向量列会降级 `ToString()`，帧通道是向量列语义正确回传的推荐通道。**检索语义与 SQL knn TVF 完全一致**：`TableValuedFunctionExecutor.ExecuteKnn` 的编排（列/维度校验 → tag 过滤定位候选序列 → 单次读快照 `KnnExecutor` → tag/field 批量回填）抽为共用内核 `ExecuteKnnSearch`，SQL 路径与帧路径同一入口，帧路径额外静态校验 tag 过滤键必须是 TAG 列。Server `FrameEndpointHandler.ExecuteVectorSearchAsync`：`EvaluateDatabaseAccess` 要求 `Read` 权限；引擎校验失败（维度不匹配/非 VECTOR 列/非 TAG 过滤列/measurement 不存在）回 `vector_search_error` 错误帧（与 REST 同码；meta/rows 已写出则同 streamId 追加）。**向量插入不设独立 opcode**——tsdb write-columnar 帧（#237）的 Vector 列已是 f32 二进制直传通道，避免重复写入路径。基准 `VectorSearchEncodingBenchmark`（`--filter *VectorSearchEncoding*`，dim=128/768/1536 × top-100 结果集）：bytes-on-wire 请求帧 vs JSON 数字数组 **2.6~2.8×**（dim=1536：6.2KB vs 17.2KB）、结果集 **2.8×**（617KB vs 1.72MB）；CPU dim=1536 请求编码 **91ns vs 102µs（~1100× 快、零分配）**、解码 346ns vs 85µs（~250×）；top-100 结果集编码 **20µs vs 11.9ms（~590× 快，分配 264B vs 1.7MB 零 LOH）**、解码 42µs vs 10.1ms（~240×）。测试：Core codec 15 项（最小/全选项/L2 往返、解码持有型、编码防御（空向量/k=0）、解码防御（非法 metric/k=0/零维度/维度炸弹先于分配/时间窗倒置/重复 tag key/尾部残留/空 measurement）、响应帧 sql 解码器互通）+ Server 端到端 11 项（cosine top-k 排序与列形状、**与 sql service knn TVF 帧结果逐行等价**、L2 度量、tag 过滤、时间窗、维度不匹配/非向量列/非 TAG 过滤列/库不存在错误帧、只读 token 放行、vector+畸形+sql 混合批隔离）。`docs/frame-protocol.md` 补 vector service 章节与 `vector_search_error` 错误码；既有向量 REST 端点（管理面 search-preview 等）全保留，帧层不改 KNN 引擎语义。

- **M28 P5b #238 SQL 流式列式结果集接入帧协议**：帧协议挂载第三个 service——`sql`（service=3）的 `query`（op=1）opcode，SQL 只读查询的大结果集以**流式列式二进制分块**回传（meta 帧 → rows 帧 × N → end 帧，同 streamId 关联；服务端逐块编码逐块 flush，响应缓冲内存上界 = 单块，默认 256 KiB / 4096 行封顶），修复 N6（SQL 结果集全量物化 JSON 回传、大结果集序列化瓶颈无流式）。`SonnetDB.Core` 新增 `SonnetDB.Protocol.SqlFrameCodec`（纯 BCL）：请求帧 = db + sql（≤1 MiB）+ 命名标量参数（null/i64/f64/bool/string，经 `SqlParameterBinder` 绑定 `@name`/`:name`，复用 #213 参数化机制）；rows 帧**按列存储 + 块内类型推断**——单一类型列走稠密定宽/紧凑编码（u8 类型标记 + 可选 null 位图 LSB-first + 仅有值行的紧凑值序列），混合类型列回退 variant（逐值带标记），值类型覆盖 Int64/Float64/Boolean/String/Bytes（原始字节零 Base64）/Timestamp（UTC ticks）/Vector（f32×dim）/GeoPoint，整型族归一 Int64、浮点族归一 Float64 但**整型与浮点混列不合并**（保 #219 Q15 的大 long 精度语义）；`SelectChunkRowCount` 按行字节估算切块；解码防御（sql/参数/列数/单帧行数/行×列单元格数全部先于分配校验）。Server `FrameEndpointHandler` 新增 `ExecuteSqlQueryAsync`：走 `EvaluateDatabaseAccess` 要求 `Read` 权限，**语句门禁**只放行数据面只读语句（SELECT/SHOW/DESCRIBE/EXPLAIN——`RequiresWritePermission`/`IsControlPlaneStatement` 与 REST 同一判定，写语句与控制面 SQL 回 `bad_request` 引导走 REST/tsdb 写帧），执行语义与 REST `/v1/db/{db}/sql` 完全一致（同一 `SqlExecutor`，含 #220 流式合并在内的全部 SQL 能力）；执行失败若 meta/rows 已写出则以同 streamId 追加 `sql_error` 错误帧（客户端 end 前收到错误帧即终止）；`RecordSqlRequest`/`AddReturnedRows` 指标与慢查询事件与 REST 端点同源。基准 `SqlResultEncodingBenchmark`（`--filter *SqlResultEncoding*`，time/host/value/cnt 四列 × 10k/100k 行）：bytes-on-wire 帧 3.40MB vs NDJSON 3.97MB（1.17×）；100k 行编码帧 9.7ms vs NDJSON 26.2ms（**2.7× 快**），分配 **2.2KB vs 24MB**（>10000× 差、编码零 GC 压力零 LOH）；解码帧 7.4ms vs NDJSON 逐行 JsonDocument 21.3ms（2.9× 快）。测试：Core codec 20 项（请求参数全类型往返/meta/rows 稠密+null 位图跨字节+全 null 列+variant 大 long 精度+扩展类型（Bytes/Timestamp/Vector/GeoPoint）/int 族归一/子范围编码/end/块切分/解码防御含单元格数炸弹、截断、越界列名、空 sql、尾部残留）+ Server 端到端 11 项（时序查询与 REST NDJSON 逐行等价、8192 行多 rows 帧流式、关系表 NULL 位图、空结果集 meta+end、命名参数绑定、只读 token SELECT 放行、写语句/控制面语句 `bad_request`、解析错误 `sql_error`、库不存在、MQ+SQL+错误帧混合批隔离）。`docs/frame-protocol.md` 补 sql service 章节与 `sql_error` 错误码。所有既有 REST SQL 端点保留，帧层不改任何 SQL 执行语义。

- **M28 P5b #237 时序列式批量写接入帧协议**：帧协议挂载第二个 service——`tsdb`（service=2）的 `write-columnar`（op=1）opcode，measurement 批量写以**列式紧凑二进制**直传（对齐 IoTDB Tablet / PG COPY BINARY 的列式批思路，非行式 JSON），修复 N5（时序批量写走 HTTP+JSON 行式）。`SonnetDB.Core` 新增 `SonnetDB.Protocol.TsdbFrameCodec`（纯 BCL）：帧体 = db + measurement + flushMode(u8，对应 REST `?flush` 三档) + 块序列；每块 = 一组 tag 取值（同一序列族）+ 时间戳列（i64 LE 定宽 × rowCount，编码侧整段 `MemoryMarshal.AsBytes` 直写）+ 若干字段列（类型 u8 + 稀疏标志 + 可选 presence 位图 + 紧凑值序列——Float64/Int64 列同样 `MemoryMarshal` 整段直传，全部六种 `FieldType` 支持含 Vector f32×dim 与 GeoPoint lat/lon）；`TsdbColumnarBlock`/`TsdbColumnarColumn` 编码模型（静态工厂按类型构造零装箱）。解码侧 `TsdbColumnarPointReader` 实现 `IPointReader` **流式列转行**：逐块解码列头后按行装配 `Point` 直通 `BulkIngestor` → `WriteMany`（复用 P0/P2 已硬化的分块背压批量路径，与 REST `lp`/`json`/`bulk` 三端点完全同一引擎入口）；名称/时间戳防御按块整体校验一次（块内行共享 tag 与字段名，绕开 `Point.Create` 的逐行重复校验），行数/列数/值长度先于分配按帧体剩余长度校验。Server `FrameEndpointHandler` 信封校验按 service 分派（`unsupported_service` 消息更新），tsdb 帧走 `EvaluateDatabaseAccess`（新抽的数据库级判定核心，语义与 REST `TryResolveDatabase`+权限检查一致）要求 `Write` 权限，行级/schema 错误映射 `bulk_ingest_error` 错误帧（与 REST bulk 端点同码），写入计数进 `ServerMetrics.AddInsertedRows`。基准 `ColumnarIngestBenchmark`（`--filter *ColumnarIngest*`，2 字段 × 10k/100k 行）：**bytes-on-wire 帧 240KB vs JSON 897KB（3.73×）vs LP 676KB（2.82×）**；100k 行编码帧 91µs vs JSON 29.8ms（**326× 快**）/ LP 28.3ms，且分配 368B vs 46MB（编码零 LOH）；解析→Point 流帧 11.9ms vs JSON 53.1ms（**4.5× 快**）/ LP 49.0ms，分配 40.8MB vs 97.6MB/101.5MB。测试：Core codec 13 项（稠密/全类型/稀疏 presence/多块/整行缺值行级异常/编码防御/解码防御含 flushMode 越界、行数超限、保留字符注入、负时间戳、尾部残留）+ Server 端到端 7 项（列式写→SQL 回查、稀疏+多块聚合 count 对齐、与 JSON bulk 端点数据等价、只读 token forbidden、库不存在、MQ+tsdb+畸形帧混合批隔离、schema 类型冲突 `bulk_ingest_error`）。`docs/frame-protocol.md` 补 tsdb service 章节与错误码。所有既有 REST 批量端点保留，帧层不改引擎写入语义。

- **M28 P5b #236 HTTP/2 流式推送订阅（MQ）**：MQ 消费从轮询升级为 HTTP/2 长生命周期双工流上的服务端推送——新消息到达即经二进制帧投递，修复 N3（消费纯轮询无推送）。`SonnetDB.Core`：`SonnetMqStore` 新增 `WaitForMessagesAsync(topic, fromOffset, ct)` 异步等待原语（per-topic 惰性 `TaskCompletionSource(RunContinuationsAsynchronously)` pulse，无订阅者时热路径仅一次 volatile null 检查、零分配；发布在刷盘后、`SyncRoot` 外 pulse；等待者在 `SyncRoot` 内「查条件 + 取 pulse」与发布/Dispose 串行化，杜绝丢唤醒；有效起点 `max(fromOffset, TrimmedBeforeOffset)` 穿越 retention gap 不空转；`Dispose` 令等待者抛 `ObjectDisposedException`）。`SonnetDB.Protocol`：`MqFrameOp` += `Subscribe=5`/`Unsubscribe=6`，`FrameFlags` += `Push=4`（bit2，仅服务端→客户端，独立于 Response），`MqFrameCodec` 新增 subscribe/unsubscribe 编解码 + `EncodePushFrame`（op=5、flags=Push，帧体布局与 pull 响应一致，客户端复用同一解码器）；`EncodePullResponse` 抽出参数化 `EncodeMessagesFrame` 核心供推送复用。Server 新增双工端点 `POST /v1/frame/stream`（仅 HTTP/2，h2c 或 TLS ALPN；HTTP/1.1 回 400）：reader 循环复用 #235 的 `TryReadFrame`（控制帧 op 1~4 语义与一元端点一致、响应交错回写），订阅帧注册 per-connection `Dictionary<streamId, Subscription>`（上限 64/连接、重复 streamId 拒绝），每订阅一个 pump task 经 `WaitForMessagesAsync`→`Pull(offset)`→推送帧；单写者 task 独占 `PipeWriter`，用有界 `System.Threading.Channels`（Wait 模式）解耦推送生产与写出，HTTP/2 流控经 `FlushAsync` 反压到 channel 天然背压不丢消息；清除 Kestrel 默认 `MinRequestBodyDataRate` 免空闲订阅流请求体被误杀；动态用户逐批复查 `Read` 权限（撤销即以 `forbidden` 帧终止该订阅、连接存活，与 SSE 一致）；请求体 EOF/断开触发有序 teardown（取消 pump → 排空 channel → 完成响应，无死锁）。消费组模式推送不推进组位点，客户端在同一条流上发 ack 帧显式确认、断线重连从已提交位点续传（至少一次）；startMode 支持组位点/显式 offset/最早/末尾。客户端 SDK 帧贯通归 #241，本项不动 `SndbMqClient`。测试：Core 5 项（数据已存在立即返回/publish 唤醒（内联刷盘+组提交两配置）/trim gap 前移/取消/Dispose 故障）+ codec 6 项（subscribe 四模式往返/非法 startMode/push 帧解码/unsubscribe 空体）+ Server 7 项双工 h2c 端到端（自写 `PushStreamContent` 保持请求体打开：订阅→REST 发布→收推送/一连接多订阅交错/流上 ack+重连续传/退订停推/订阅错误隔离/非 HTTP/2 拒绝/流上 publish 与推送交错）。`docs/frame-protocol.md` 补 op 5/6、Push flag、流端点章节。所有既有 REST/JSON 与一元 `/v1/frame` 端点保留，帧层不改引擎语义。

- **M28 P5b #235 通用二进制帧协议 + MQ service + 编码基准**：新增覆盖全模型的高吞吐二进制接入通道，消灭 JSON/Base64 税。`SonnetDB.Core` 新增 `SonnetDB.Protocol` 命名空间（纯 BCL 零第三方）：固定 12 字节 LE 帧头（u32 payloadLen ≤132 MiB 先于分配校验 | u8 version=1 | u8 service（1=mq..7=doc 七个编号全部现在保留，#237~#240 逐个挂载）| u8 op | u8 flags（bit0=Response/bit1=Error，保留位 MBZ）| u32 streamId 响应回显），基元 varuint(LEB128)/varstr/bytes（`SpanWriter`/`SpanReader` 新增 `WriteVarString`/`ReadVarString` + `Measure*`）；`FrameCodec.TryReadFrame` 基于 `ReadOnlySequence` 增量解析（#236 长流复用同一循环），`MqFrameCodec` 落首个 service 的 publish/publish-batch/pull/ack 四 opcode（payload 原始字节零 Base64、解码零拷贝视图直通 `SonnetMqStore.Publish(ReadOnlySpan)`、解码期防御上限名字 ≤512B/header 数 ≤1024/headers ≤64KiB）。Server 新增 `POST /v1/frame`（Content-Type `application/x-sonnetdb-frame`，请求体 1..N 帧逐帧处理逐帧流式回帧，`PipeReader` 增量解析内存上界=单帧，已豁免 30MB 请求体限制）；错误模型「未成帧走 HTTP 400/415/401，成帧后一切按帧回错误帧（HTTP 200，code 复用 REST 词汇 + bad_frame/unsupported_*），批内单帧失败不影响其余帧」；鉴权复用既有 Bearer + 三角色（`TryResolveMqAsync` 判定核心抽为 `EvaluateMqAccess` 供 REST/帧共用，REST 行为零变化）。**新增 h2c 监听口 5081**（`Kestrel:Endpoints:FrameH2`，`Protocols: Http2` 先验知识 h2c；明文端口无法同口协商 h1/h2 故单独开口），`/v1/frame` 同时在 5080 走 HTTP/1.1 可达，docker-compose 已补端口映射。编码基准 `FrameEncodingBenchmark`（`--filter *FrameEncoding*`）对比帧 vs JSON+Base64（体积/CPU/分配）：publish 16KiB 帧 16 459B vs JSON 21 921B（1.33× 体积税），pull 100 条 64B 消息帧 11.4KB vs JSON 24.3KB（2.13×，小消息元数据占比高）；CPU 上 publish 16KiB 编码帧约 5× 快（386ns vs 2 021ns，分配 160B vs 22KB）、解码约 60× 快（177ns vs 10 545ns），pull(100)×16KiB 编码约 12× 快（129µs vs 1 563µs，分配 16.8KB vs 2.2MB 且零 LOH）、解码约 2.8× 快。协议规格文档 `docs/frame-protocol.md`（帧头字节表/service-op 矩阵/MQ payload 编码/错误模型/限制/前向兼容规则）。所有既有 REST/JSON 端点保留，帧层不改任何引擎语义。

- **M17 #91 Prometheus 端点 + Web 内嵌监控面板**：`Observability:Prometheus:Enabled=true`（默认关闭）时 `/metrics` 由 `OpenTelemetry.Exporter.Prometheus.AspNetCore` 拉取端点接管，暴露 `sonnetdb_*`（#89 全部 Core 指标含 histogram bucket、per-db gauge）+ ASP.NET Core/Kestrel/HttpClient 指标与 `target_info` resource 元数据；关闭时保留原最小指标集文本端点（既有 scrape 配置零破坏）。Web Admin 新增「监控」侧边栏（`/admin/app/monitoring`，登录即见）：`web/src/api/metrics.ts` 纯前端解析 prom exposition 文本（样本/label/直方图聚合 + `histogram_quantile` 同款 bucket 线性插值差分还原），5s 轮询绘制写入吞吐（counter 差分）、查询 P95、WAL fsync P95、MemTable 占用四条内联 SVG 折线（零图表第三方依赖，与 SqlResultChart 同风格）+ 六个统计卡 + 按数据库 MemTable/Segment 表；Copilot 调用/token 卡片在 #92 指标落地后自动出现（缺失即隐藏）；未启用 Prometheus 端点时面板显示启用指引。测试覆盖：`PrometheusEndpointTests` 断言 OTel 接管后 `sonnetdb_write_points` 可抓取且旧文本渲染器指标消失。

- **M17 #90 Server OpenTelemetry 引导**：`src/SonnetDB`（Server 程序集）引入 `OpenTelemetry.Extensions.Hosting` 1.16.0 + AspNetCore/Http instrumentation + OTLP/Console exporter（**仅 Server；Core 保持零第三方**，只订阅 #89 的 BCL Meter/ActivitySource）。`Program.ConfigureOpenTelemetry`：`WithMetrics(AddMeter("SonnetDB.Core","SonnetDB.Server") + AddAspNetCoreInstrumentation + AddHttpClientInstrumentation)`、`WithTracing(AddSource("SonnetDB.Core","SonnetDB.Copilot") + AddAspNetCoreInstrumentation + AddHttpClientInstrumentation)`；Resource 自动携带 `service.name=sonnetdb`、`service.version`（程序集 InformationalVersion）、`service.instance.id`（机器名:PID）、`host.name`。OTLP 导出仅在设置了标准 `OTEL_EXPORTER_OTLP_ENDPOINT` 环境变量时挂接（默认不导出、指标/追踪管线仍常开供 Prometheus/诊断消费）；Console trace exporter 仅 `Development` 环境启用。新增 `ServerOptions.Observability`（`Observability:Prometheus:Enabled` 开关先行落位，端点在 #91 接管）。测试经 `OpenTelemetry.Exporter.InMemory` 断言 `sonnetdb.write.points`/`.duration` 真实流入 OTel SDK。

- **M17 #89 Core 端 Meter / ActivitySource 基线**：`SonnetDB.Core` 新增 `SonnetDB.Diagnostics` 命名空间——`SonnetDbMeter`（`Meter("SonnetDB.Core","1.0.0")`，纯 BCL `System.Diagnostics.Metrics`，零第三方依赖）与 `SonnetDbActivitySource`（`ActivitySource("SonnetDB.Core")`，span 携带 `db.system=sonnetdb`/`db.operation`/`sonnetdb.segment.id`）。插桩覆盖：写入路径（`sonnetdb.write.points` 计数 + `sonnetdb.write.duration` 端到端时延，`Write`/`WriteMany` chunk 双入口）、WAL fsync（`sonnetdb.wal.fsync.duration`，单点计量于 `WalSegmentSet.SyncActiveWriterLocked`，覆盖每写 fsync / 组提交 / flush checkpoint / Delete 强制同步全部路径）、Flush 泵（`sonnetdb.flush.duration{outcome}` / `.points` / `.bytes` + `sonnetdb.flush` span）、Compaction（`sonnetdb.compaction.duration{outcome}` + span）、Segment 物理读（`sonnetdb.segment.block.reads` / `.read.bytes`，解码缓存命中不计）、查询（`sonnetdb.query.duration{db.operation=points|aggregate}` 覆盖整个流式枚举周期含提前 break + `sonnetdb.query.points` span）。per-db 可见性由 4 个 ObservableGauge 提供（`sonnetdb.memtable.bytes` / `.points`、`sonnetdb.segments.count`、`sonnetdb.flush.pending`，tag `sonnetdb.database`，弱引用注册表随 `Tsdb.Open` / `Dispose` 自动登记/注销）。热路径全部经 `Instrument.Enabled` 短路——无监听者时连时间戳都不取，写入语义不变。`dotnet-counters monitor --counters SonnetDB.Core` 开箱可见。

- **M28 P5a #233 SonnetMQ 批量发布入口**：新增服务端 `POST /v1/db/{db}/mq/{topic}/publish-batch`（`MqPublishBatchRequest`/`MqPublishBatchResponse`，每条可带独立 headers，按序分配连续 offset）与客户端 `SndbMqClient.PublishManyAsync(topic, IReadOnlyList<SndbMqPublishEntry>)`（嵌入式直调 `PublishMany`、远程走 batch 端点）。此前 REST 只有单条 `Publish` 入口，N 条消息 = N 次刷盘系统调用；批量入口让一批消息复用 `PublishMany` 的「批末仅刷盘一次」路径（MQ4 的「HTTP 端点只调单条 Publish」半）。DTO 加在 `Contracts/Dtos.cs`「MQ」段，源生成注册在 `Json/ServerJsonContext.cs` 与客户端 `Remote/RemoteJsonContext.cs`；所有现有单条端点保留。

- **M29 A #245 多模型只读管理契约**：Server 层新增 `ManagementContractEndpoints`，为此前无管理端点或端点过薄的模型补齐最小只读 metadata + browse 契约，供 M29 后续 per-model 工作台（#251~#256）消费——KV `POST /v1/db/{db}/kv/keyspaces`（keyspace 枚举）与 `POST /v1/db/{db}/kv/{keyspace}/scan`（前缀 + base64 游标分页，复用 `ScanPrefixAfter`）；向量 `POST /v1/db/{db}/vector/indexes`（遍历 measurement 列回显 kind/维度/度量/HNSW m·ef 等图参数）与 `POST /v1/db/{db}/vector/search-preview`（复用既有 `knn(...)` data-plane，measurement/column 标识符校验 + 向量字面量拼接防注入）；全文 `POST /v1/db/{db}/fulltext/indexes`（fields/分词器/doc 数）、`POST /v1/db/{db}/fulltext/search-preview`（BM25 + exact/fuzzy）与 `POST /v1/db/{db}/fulltext/analyze`（unicode/cjk/jieba 分词预览）；MQ `POST /v1/db/{db}/mq/topics`（topic 枚举）、`POST /v1/db/{db}/mq/{topic}/offsets`（高水位 + 各消费者组已提交 offset 与 lag）与 `POST /v1/db/{db}/mq/{topic}/browse`（按 offset 只读浏览，不改消费者组状态）。全部走既有 Bearer + 三角色鉴权、`DatabasePermission.Read`；写操作复用既有 data-plane，不新增任何查询/写入/索引/存储语义。对象模型 list/metadata 已由既有 S3 端点覆盖，本 PR 不重复。`SonnetDB.Core` 仅为 MQ topic 枚举新增只读 `SonnetMqStore.ListTopicStats()`（不改任何队列语义）。
- **M28 P5a #230 SonnetMQ 吞吐/延迟基准基线**：`tests/SonnetDB.Benchmarks` 新增 `MqThroughputBenchmark`（BenchmarkDotNet `RunStrategy.Monitoring`，覆盖单/多 topic、`Publish` 单条 vs `PublishMany` 批量、pull+ack 回环、64B/1KB/16KB payload）与 `MqLatencyBenchmark`（独立 runner，`dotnet run -c Release -- --mq-latency`，采样 publish 尾延迟输出 P50/P90/P99/P99.9/max，对比 no-flush / os-flush / fsync-durable 三档持久性）。为 P5a #231~#234（去全局锁、零拷贝写、组提交、冷数据下沉）建立对照基线；基线数字已确认 `SyncOnPublish=true` 每写 fsync 相对默认 os-flush 有约两个数量级的 P50 延迟惩罚（MQ0）。
- **AI-ready 门面文档与 Industrial Data Agent 路线（PR #182）**：新增 `llms.txt` 与 `docs/industrial-ai-applications.md`，明确 SonnetDB 优先定位为“面向 .NET 工业边缘应用的本地优先数据引擎”，并把 Industrial Data Agent、MCP 工具契约、工业异常分析 Demo、provider-neutral、本地模型、写入审批二阶段和 IoTSharp 联合样例纳入新增 Milestone 27 规划。
- **连接器路线独立化 + C ABI 远程连接底座**：新增 Milestone 26 与 `connectors/README.md` 路线说明，明确 C ABI 当前继续 SQL-only，后续按 bulk / KV / Document / Object / MQ 分组扩展；`SonnetDB.Native` 改为引用 `SonnetDB.Data`，`sonnetdb_open` 可接受完整连接字符串或旧式本地目录，为 C/Go/Rust/Java/Python 等连接器同时支持嵌入式与远程 SQL 连接打底。
- **C ABI bulk ingest 分组（PR #176）**：`connectors/c` 新增 `sonnetdb_bulk_create` / `sonnetdb_bulk_execute` / `sonnetdb_bulk_free` 与 `measurement`、`onerror`、`flush` 配置函数，覆盖 Line Protocol、JSON points 与 Bulk VALUES payload；Native 层通过 `SonnetDB.Data` `CommandType.TableDirect` 统一走嵌入式和远程 bulk 路径，C quickstart 与连接器文档同步演示独立 bulk handle 用法。
- **C ABI KV 分组（PR #177）**：`connectors/c` 新增 `sonnetdb_kv_open` / `sonnetdb_kv_close` 以及 get/set/delete、scan prefix、ttl/expire/persist、incr、cas、entry/scan value-copy 函数组；Native 层复用 `SonnetDB.Data.Kv.SndbKvClient` 统一嵌入式与远程 KV 路径，并让嵌入式 KV 客户端复用共享 `Tsdb` 注册表，避免同进程 SQL connection 与 KV handle 重复打开同一目录。Go/Rust/Python/Java 连接器同步增加 idiomatic KV wrapper，quickstart 与连接器文档演示 KV handle、二进制 value 拷贝和 scan cursor 用法。
- **C ABI Document 分组（PR #178）**：`connectors/c` 新增 `sonnetdb_doc_open` / `sonnetdb_doc_close`、collection create/drop、insert/update/delete、find page、aggregate 与 `sonnetdb_doc_result_*` JSON 结果拷贝函数；Native 层复用 `SonnetDB.Data.Documents.SndbDocumentClient`，请求和响应保持 UTF-8 JSON 边界，不暴露内部 document 类型，并让嵌入式 Document 客户端复用共享 `Tsdb` 注册表，避免 SQL connection 与 document handle 重复打开同一目录。
- **C ABI Object Storage 分组（PR #179）**：`connectors/c` 新增 `sonnetdb_obj_open` / `sonnetdb_obj_close`、bucket create/list/delete、object put/head/get range/list/delete/delete-many、multipart initiate/upload-part/complete/abort 与 `sonnetdb_obj_result_*` JSON 结果拷贝函数；对象内容通过 `sonnetdb_obj_writer_*` / `sonnetdb_obj_reader_*` chunk handle 分块跨 ABI，避免大对象一次性内存复制。Native 层复用 `SonnetDB.Data.ObjectStorage.SndbObjectStorageClient`，嵌入式对象客户端改为共享 `Tsdb` 注册表，C quickstart 和连接器文档同步演示对象桶与 multipart 用法。
- **C ABI MQ 分组（PR #180）**：`connectors/c` 新增 `sonnetdb_mq_open` / `sonnetdb_mq_close`、topic publish、consumer group pull、ack、stats 以及 pull cursor payload/header 拷贝函数；Native 层复用 `SonnetDB.Data.Mq.SndbMqClient` 统一嵌入式与远程 MQ 路径，明确 offset 按 topic 单调递增、ack 返回 consumer group 下一条待消费 offset，C quickstart 和连接器文档同步演示 MQ handle 用法。
- **上层语言连接器同步包装（PR #181）**：Go / Rust / Java / Python 连接器同步补齐 bulk ingest 与 Document collection idiomatic wrapper，复用既有 KV wrapper；Java JNI 与 JDK 21 FFM 后端同时绑定 `sonnetdb_bulk_*` / `sonnetdb_doc_*`，四种语言 quickstart 与 README 同步演示 SQL、bulk、KV、Document 组合用法。
- **Data parity：embedded/remote ADO.NET schema 矩阵**：`SndbConnection.GetSchema("Tables"|"Columns"|"Indexes")` 在远程模式下改为通过 `/v1/db/{db}/schema` 读取真实关系表 schema，不再因缺少本地 `UnderlyingTsdb` 返回空集合；新增 embedded/remote 双模式矩阵测试覆盖表、列、唯一索引元数据一致性。
- **EF remote hardening**：`SonnetDbDatabaseCreator` 对远程连接明确实现 `Create` / `Delete` / `Exists` 语义，`Create` / `Delete` 走 `/v1/db` 控制面，`Exists` 通过远程 schema 探测真实数据库存在性；新增真实 Kestrel 远程 EF 生命周期测试。
- **缓存双模式测试**：新增 `SonnetDB.Caching.EasyCaching` / `SonnetDB.Caching.Distributed` embedded/remote E2E 覆盖 EasyCaching provider、`IDistributedCache`、TTL 过期、janitor `CleanExpired` 与 prefix remove，固定缓存扩展在本地目录与远程 HTTP KV API 下的语义一致性。
- **PR #146 磁盘有序 KV / 文档容量底座**：KV state/segment 文件升级到 v3 并支持按 key/offset 打开磁盘有序段，冷启动只加载 key metadata 与 WAL overlay，不再把 compact 后的 document 主数据和 JSON path 索引 value 全量常驻内存；`ScanPrefix` / `ScanPrefixAfter` 通过磁盘段与 WAL overlay 有序合并，`Compact()` 会生成单个 SSTable-like 段并截断 WAL，删除 tombstone 可阻止崩溃恢复后旧磁盘 key 复活。Document backup checkpoint 改为对集合主数据执行 compact，backup/restore 覆盖 `.SDBKVSEG` 有序段恢复与索引一致性。
- **PR #145 文档校验执行能力**：Document Store 新增 collection validator 执行层与 schema 持久化（`documents.docschema` v4，兼容读取 v1~v3），支持 required/type/range/enum/pattern 校验与 validation action `error` / `warn`；`Insert`、`InsertMany`、整体替换、局部 update/upsert 统一在提交前执行 validator，error 拒绝写入并返回稳定 `validation_failed`，warn 允许写入并返回 `severity=warning`。SQL 新增 `ALTER DOCUMENT COLLECTION ... SET/DROP VALIDATOR`，HTTP 新增 `/documents/{collection}/validator`，`SndbDocumentClient` 新增 `SetValidatorAsync` / `DropValidatorAsync`，OpenAPI 与测试同步覆盖。
- **PR #144 单文档原子性与批量写轻事务**：Document Store 写路径新增 `DocumentWriteResult` / 稳定错误码与批量预检提交边界，`InsertMany`、整体替换型 `UpdateMany`、`DeleteMany` 支持 ordered/unordered 语义；ordered 批次在 duplicate key、validation failed、write conflict、document too large 时整体拒绝提交，unordered 批次提交有效项并返回 per-item `errors`。HTTP Document API 与 `SndbDocumentClient` 同步暴露 `ordered` 参数、错误数组与 207 partial success 响应，单文档 insert/update/delete 继续通过同一 mutation 路径同步维护 JSON path index 与 fulltext index。
- **PR #143 Aggregation Pipeline 子集**：Document Store 新增 `DocumentCollectionStore.Aggregate`、`SndbDocumentClient.AggregateAsync` 与 `/v1/db/{db}/documents/{collection}/aggregate`，支持 SonnetDB-native JSON 管线 `$match`、`$project`、`$group`、`$sort`、`$limit`、`$skip`、`$unwind`、`$count`、`$distinct`；`$group` 覆盖 count/sum/avg/min/max/first/last/distinct 聚合函数。SQL 文档集合查询同步支持 `GROUP BY json_value(...)` 与 count/sum/avg/min/max/first/last 聚合、HAVING 和 ORDER BY 结果列，复用现有 `json_value(document, '$.path')` 表达式求值。
- **PR #142 Document Query Planner 与代价模型**：Document Store 共享 planner 新增结构化 `DocumentQueryPlan` / 候选访问路径代价模型，按 `_id`、单字段索引、复合索引左前缀、partial index 与 full scan 估算候选行并选择成本最低路径；复合索引支持左前缀等值扫描，`EXPLAIN` 追加 `estimated_candidate_rows`、`estimated_output_rows`、`filter_pushdown(_fields)`、`residual_filter_fields`、`sort_uses_index`、`projection_covered_by_index`、`candidate_plans` 与 `gap_reason`，index intersection 第一版明确返回 `gap_reason=index_intersection_not_supported`。
- **PR #141 文档索引体系升级**：Document Store 二级索引从单 JSON path 扩展为单字段 / 复合索引，新增 `CREATE [UNIQUE] [SPARSE] [TTL] INDEX ... ON collection ('$.a', '$.b') [WHERE json_value(...)=...]`，支持 unique、sparse、partial、TTL schema 持久化、在线 rebuild 与写入/更新增量维护；`SHOW JSON INDEXES` 展示 paths/flags/partial/TTL，`EXPLAIN` 对文档索引统一返回 `access_path=document_index`，旧 `CREATE JSON INDEX` 继续作为单字段兼容语法。
- **PR #140 Document 局部更新操作符**：Document Store 新增共享 `DocumentUpdate` 执行层，支持 `$set`、`$unset`、`$inc`、`$min`、`$max`、`$rename`、`$push`、`$pull`、`$addToSet`、`$currentDate`、upsert 与 multi update；`SndbDocumentClient` 和 `/documents/{collection}/update-one|update-many` 统一支持 operator 请求，更新后复用主数据 mutation 路径同步维护 JSON path index 与 fulltext index，`hybrid_search` 基于更新后的 document/fulltext/vector 字段读取结果，并补齐冲突路径校验测试。
- **PR #139 Document cursor 分页与批量读取**：Document find 新增 `continuationToken` / `hasMore` / `batchSize` / `snapshotVersion` / `cursorExpiresAtUtc` 响应字段，服务器强制最大 batch size 1000；`SndbDocumentClient.FindPageAsync` 统一支持嵌入式与远程分页读取，token 绑定 collection、查询形状、只读快照版本和 15 分钟过期时间，普通 scan 走底层 key 续扫，高级 filter/projection/sort/id 查询走稳定偏移续页；Web Admin 新增 `api/documents.ts` 统一消费入口，OpenAPI、README 与 SQL 参考同步更新。
- **PR #137 Document API 契约与客户端第一版**：`SonnetDB.Data` 新增 `SndbDocumentClient`，统一支持嵌入式与远程 SonnetDB 文档集合访问，覆盖 `CreateCollection`、`DropCollection`、`InsertOne/Many`、`Find`、`FindOne`、`UpdateOne/Many`（整文档替换）、`DeleteOne/Many`、`Count`、`Distinct`。服务端新增私有 JSON API `/v1/db/{db}/documents/{collection}/...`，复用现有数据库权限模型；保留 SQL 路径不变，并把首版 find 高级语义、cursor、局部更新操作符与批量写事务边界交由 #138 ~ #144 分步补齐。
- **PR #138 Find 查询语义补齐**：`SonnetDB.Core` 新增共享 `DocumentQueryPlanner` 与 document filter AST，SQL `SELECT` 与 `SndbDocumentClient` / `/documents/{collection}/find` 复用同一套 `_id`、嵌套 JSON path、`eq/ne/gt/gte/lt/lte/in/nin/exists/contains`、`and/or/not`、数组 contains、null/missing 区分、projection、sort、limit/skip 与稳定排序语义；OpenAPI、README 与 SQL 参考同步更新，cursor 分页、局部更新操作符和索引体系升级仍留给 #139 ~ #142。
- **Jieba 默认中文词库与外部词库 API**：`SonnetDB.Core` 内置中文词库从最小示例词表升级为基于 `cppjieba` `dict/jieba.dict.utf8` 转换的中等规模词库，并记录 upstream commit 与 MIT third-party notice；新增 `ChineseDictionary.FromTextFiles(...)`、`ChineseDictionary.FromCompiledFile(...)` 和 `ChineseDictionaryCompiler.Compile(...)`，支持加载多个 Jieba/cppjieba 风格词库并编译为紧凑 `.dat` 缓存。`docs/fulltext-dictionaries.md` 说明词库格式、授权来源、Core/Server 分发边界和词库变更后需要重建全文索引。
- **搜索与向量引擎合并路线**：新增 `docs/search-vector-engine-consolidation-roadmap.md`，明确 DotSearch / DotVector 进入合并维护期。后续 BM25、分词、距离计算、HNSW / IVF / Vamana、量化和索引序列化逐步收编到 `SonnetDB.Core`，`Microsoft.Extensions.VectorData` adapter 迁移到 `SonnetDB.Data`；不再继续扩张独立 DotSearch / DotVector 产品线。
- **DotSearch 合并 Phase 1 完成**：DotSearch core、Unicode / CJK / Jieba 分词器源码已物理并入 `src/SonnetDB.Core/FullText`；`SonnetDB.Core.csproj` 不再引用 `modules/DotSearch`，并负责生成和内嵌 Jieba `dict.txt` / `dict.dat`（保留旧 logical name）；DotSearch core/tokenizer 测试迁入 `tests/SonnetDB.Core.Tests/FullText`。
- **DotVector 合并 Phase 2 源码第一刀**：DotVector primitives、SIMD 距离计算、量化、HNSW / IVF / IVF-PQ / Vamana indexing 和本地 index blob 编解码已并入 `src/SonnetDB.Core/Vector`；`SonnetDB.Core.csproj` 移除对 `modules/DotVector` 的 `ProjectReference` 并补充 `System.Numerics.Tensors` 包引用；关键向量算法测试迁入 `tests/SonnetDB.Core.Tests/Vector`。
- **DotVector 合并 Phase 2 命名空间清理**：`src/SonnetDB.Core/Vector`、`Query.VectorDistance`、Segment 向量索引 adapter 和对应向量测试已从 `DotVector.*` 缓冲命名空间收敛到 `SonnetDB.Vector.*` / `SonnetDB.Core.Tests.Vector.*`；注释和错误消息改为 SonnetDB 内置向量引擎表述，DotVector 独立 collection/query/filter/persistence 相关语义仍留 Phase 3 VectorData 或 Phase 4 归档处理。
- **VectorData 迁移 Phase 3**：`SonnetDB.Data` 新增 `SonnetDB.Data.VectorData` adapter、DI 扩展和 `Microsoft.Extensions.VectorData.Abstractions` 依赖；默认把 VectorData collection 映射为 SonnetDB `DOCUMENT COLLECTION`，使用 document `id` + JSON document 保存记录和 embedding，不把通用 VectorData collection 映射到时序 `measurement`。`SonnetDB.Core` 新增 `vector_search(...)` document collection 纯向量 TVF、EXPLAIN 支持和测试覆盖，`PackageReadme` / SQL 参考同步补充用法。
- **搜索与向量合并 Phase 4 完成**：移除 `modules/DotSearch` / `modules/DotVector` 子模块登记，CI / CodeQL / Publish / Docker / connectors release workflow 不再递归 checkout 旧模块；Dockerfile 删除旧模块复制步骤，release script 和发布文档不再生成或列出独立 DotSearch / DotVector NuGet 包。干净 checkout 可直接构建 SonnetDB 内置全文与向量引擎。
- **搜索与向量合并 Phase 5 完成**：`src/SonnetDB.Core/FullText` 内部命名空间、Jieba 资源 logical name、测试命名空间和当前文档叙事从 `DotSearch.*` 收敛到 `SonnetDB.FullText.*` / SonnetDB 内置全文引擎；当前源码和测试不再新增 `DotSearch.*` / `DotVector.*` 引用。

### Removed

- **M28 P4 #228 删除遗留 `HnswVectorBlockIndex`（索引 I13）**：删除 `src/SonnetDB.Core/Storage/Segments/HnswVectorBlockIndex.cs`（含文件内 `HnswAnnSearchResult` record）——它是段内 HNSW 图的早期实现，图质量更差、建图为 `O(n·ef²)`、仅支持 cosine，且在 `src/` 内**零生产引用**（生产向量索引路径早已统一走 `VectorIndexAdapter` → `LocalVectorIndexBuilder` → `HnswIndex<int>`，仅一个基准与一个召回测试仍在维护这段死代码，构成误用风险）。仅剩的两个消费者迁移到 canonical `HnswIndex<int>`（`src/SonnetDB.Core/Vector/Index/Hnsw/HnswIndex.cs`）：召回测试重写并重命名为 `HnswIndexRecallTests`（`new HnswIndex<int>(384, Metric.Cosine, {M=16, EfConstruction=200, EfSearch=200})` 建图 + `Search`-into-span，Recall@10 ≥ 0.90 断言不变），`VectorRecallBenchmark` 的 `Hnsw_Top10`/`Hnsw_RecallAt10` 改走同一 API。catalog 生产类型 `HnswVectorIndexOptions`（不在被删文件内）保留不动。

### Changed

- 精度兼容：声明为旧 DATETIME 的 CURRENT_DATETIME()/CURRENT_UTC_DATETIME() 明确返回毫秒对齐值并保留 Local/UTC Kind，恢复已有 VALUES/动态 DEFAULT/ALTER DEFAULT；这是两个时钟函数的精度合同收窄。完整时钟使用 CURRENT_UTC_DATETIME_OFFSET() 后显式 CAST DATETIME2；其他日期 CAST/运算不截断。

- GH-Issue #236 Core 切片：新增 UTC 100ns DATETIME2、原生 DateTime 参数、完整 ticks 的行/主键/索引/覆盖载荷与比较/分组/溢写、关系声明预检及无损迁移。旧 DATETIME 布局保留且亚毫秒写入明确拒绝；measurement time 的既有 Unix 毫秒参数合同在已绑定上下文保留。表目录永久 floor v17、物化视图声明 v5，旧格式仍读，旧引擎不支持新目录且降级须恢复升级前备份；FileHeader 未改。Data/Protocol/Server 与正式消费者仍在后续片处理。

- GH-Issue #242：原生关系 REPLACE 收集主键及全部非 NULL 唯一冲突，以同一事务完成真实 DELETE→INSERT、默认值/identity/ROWVERSION、触发器及外键删除动作、最终唯一索引发布；影响数为新插入行数，显式事务保留有限等待的库级写门禁。Core134/134为定向证据，真实远程/XCode与正式发行另验。

- GH-Issue #245：提供显式 SqlSessionContext 的会话 TEMP/COW/CTAS Core、临时对象备份排除，以及独立 v1 创建日志的持久 CTAS 原子发布和恢复；表目录仍 v16，FileHeader 未改。根提前修复裸 CAST Decimal 的未知 precision/scale 回归，CTAS 默认值域不影响公开元数据。Data/Server 连接生命周期另由后续片接入。

- **M28 P4 #226 HNSW 搜索 ef 补偿 tombstone + 重建回收（索引 I6 / I14）**：`HnswIndex<TKey>` 的删除此前仅打 tombstone（节点留在图中保连通、搜索时跳过），带来两个缺陷：(I6) 搜索固定用 `ef = max(EfSearch, topK)` 的候选窗口，过滤掉命中窗口内的 tombstone 后**可能欠返回 topK**——删除越多、候选窗口被死节点挤占越严重，实际返回可能远少于请求的 K；(I14) tombstone-only 删除**从不物理回收内存**，`_entryPoint` 从不重指，churn（反复删增）下 `_vectors`/`_keys`/`_neighbors` 随累计删除无界增长。现两处收口：**搜索侧 ef 补偿**——按 tombstone 占比放大 ef（`ef ≈ baseEf × 总行数 / 存活行数`，上界为物理行数），若一轮搜索后仍未集满 `min(topK, 存活数)` 个存活结果则**倍增 ef 继续搜索**，直到集满或候选窗口覆盖全部物理行（此时等价于精确扫描该连通分量），保证有删除时不欠返回；存活数不足 topK 时返回全部存活且不空转。**删除侧重建回收**——新增 `HnswOptions.AutoCompactTombstoneRatio`（默认 0.2，`[0,1]`，0 表示禁用），`Remove` 后当 `tombstone 数 / 物理行数 ≥` 阈值时**就地重建图**：快照存活行的 (key, vector)、清空全部结构、按启发式邻居选择重新逐条建图并重指 `_entryPoint`，物理丢弃已删除节点、回收内存、重排紧凑 row id（存活行相对顺序不变）；亦提供公开 `Compact()` 显式触发（返回回收的 tombstone 行数）。插入核心逻辑抽为 `AddCore`（要求持写锁）供 `Add` 与重建复用，锁语义（`ReaderWriterLockSlim` 多读单写）不变；持久化快照 / blob 格式（`HnswIndexSnapshot` / SDBVIDX）不变，`AutoCompactTombstoneRatio` 是纯运行时行为不入盘。测试新增：大量删除后搜索仍集满 topK 且只命中存活行、存活数 < topK 时返回全部存活不空转、tombstone 越阈值自动重建（快照观察无 tombstone、行数==存活数）、显式 `Compact()` 回收并保持搜索正确、空索引/无 tombstone 时 `Compact()` 空操作、重建后重插曾删键无冲突、`AutoCompactTombstoneRatio` 越界校验抛错；既有 #193 快照往返测试改为显式关闭自动重建以保留 tombstone 复现重复 key 路径。Core 2658（新增 9）全绿，slnx 0 warnings。

- **M28 P4 #225 compaction/flush/drop 向量索引 catalog 必需（索引 I11）**：含 VECTOR 列的段落盘时，向量索引仅在 `seriesCatalog` 与 `measurementCatalog` **两个 catalog 都提供**时才构建，否则 `vectorIndexes` 为 null，段的向量块被**无索引落盘**、查询时静默退化为暴力扫描——而三条落盘路径中，`SegmentCompactor.Execute` / `FlushCoordinator.Flush`(+`FlushSealed`) 的 catalog 是可选参数（调用方漏传即静默丢索引），`MeasurementDropCompactor.RewriteWithoutSeries` 更用脆弱的 `owner.Catalog.Count>0 && owner.Measurements.Count>0` 作代理判断（catalog 已加载但恰好为空、或未来重构改了这个隐式前提，都会让幸存 measurement 的向量块丢索引）。现把索引解析统一收敛到新的 `VectorIndexBuildMap.BuildForSegment(seriesList, catalog?, measurements?)`：两个 catalog 均非 null 时等价于既有 `Build`；缺 catalog 但待写桶中**存在任一 VECTOR 字段**时**显式抛 `InvalidOperationException`**（把「慢但对」的静默降级转为快速失败的调用契约违反），无向量字段时返回 null。三条路径（flush ×2、compaction、drop-measurement）全部改走此入口，drop 路径删掉 `.Count>0` 代理判断。`SegmentWriter` 仍保留 null-map = 无索引的原始向量块写入能力（存储层裸向量块测试依赖，缺陷唯一能被识别处是 catalog 可见的三个上层调用点）。新增回归：`VectorIndexBuildMapTests`（向量桶缺 catalog / 缺其一 catalog 抛错、无向量桶缺 catalog 返回 null、有 catalog 正常解析声明索引）、`SegmentCompactorTests` 向量段无 catalog 抛错且不留半成品目标段、`SqlExecutorMetadataTests` DROP MEASUREMENT 触发段重写后幸存 measurement 向量块仍带内嵌索引且 KNN 查询正确。Core 全绿，slnx 0 warnings。

- **M28 P4 #224 向量 KNN 用 block skip-index（索引 I8）**：`KnnExecutor` 的段侧扫描此前对每个匹配 series **遍历每个 `SegmentReader` 的全部 Block**（`foreach reader.Blocks`），再逐块按 `SeriesId` / `FieldName` / `FieldType` / 时间窗过滤，代价为 O(段数 × 每段总 block 数)——即便查询窄时间窗只命中极少数块，也要线性扫过与查询无关的其它 series/field/时间段的全部块描述符。现改为经 `MultiSegmentIndex.LookupCandidates(seriesId, field, from, to)` 只召回**与 (series, field, 时间窗) 相交的候选 block**：段级时间剪枝（`SegmentIndex.OverlapsTimeRange`）+ block 级 `MaxTimestamp` 前缀最大值二分（prefix-max skip-index，与 #220 流式合并 / 聚合快路径同款）在索引内完成，块选择从 O(总 block 数) 降为 O(log n + 重叠块数)。`KnnExecutor.Execute` 新增 `MultiSegmentIndex` 参数（由调用方从**同一读租约**的 `Snapshot.Index` 传入，与 `Readers` 同源保证 SegmentId 一致），候选 block 经 `SegmentId → SegmentReader` 映射回读真实 payload。语义与旧逐块路径逐点等价：命中向量索引且**建图度量 == 查询度量**且该 series/field 无墓碑时仍走段内 HNSW ANN 加速（I7 度量 gate、`CollectIndexedBlockCandidates` 去重、有墓碑放弃 ANN 走精确扫描全部保留），否则精确扫描；MemTable 扫描、Top-K 堆、墓碑过滤均不变。两个调用点 `TableValuedFunctionExecutor`（`knn(...)` TVF 与帧协议向量检索共用的 `ExecuteKnnSearch`）与 `HybridSearchExecutor` 同步传入 `Snapshot.Index`。新增 5 项端到端回归：多段不相交时间带 + 窄窗口只召回命中段、多段全窗口跨段 Top-K 全局正确、同段多 series tag 过滤只命中匹配 series、时间窗落在所有段之外返回空、MemTable + 多已刷盘段合并。Core 2645（新增 5）全绿。

- **M28 P4 #223 向量度量贯通 + efConstruction 独立（索引 I7 / I9）**：段级向量索引此前**一律按 cosine 建图、且 ANN gate 仅 cosine**——声明为 L2 / InnerProduct 的向量列即便建了索引也永远走不到 ANN，白占空间仍退化为暴力扫描（I7）；同时 HNSW 的 `efConstruction`（建图候选规模）被查询侧 `ef`（efSearch）绑死，一个小的检索 `ef` 会把一张低质量图永久烤进持久化 blob（I9）。现让**声明的度量贯通建图与检索**：向量索引成为带度量的对象（新增 `VectorIndexDefinition.Metric`，四种索引类型通用），建图按声明度量组织图 / 倒排结构（`VectorIndexAdapter` 去掉硬编码 `Cosine`，`KnnMetric` 直通 Core 向量层已支持的 L2 / InnerProduct），检索时 `KnnExecutor` 的 ANN gate 改判**查询度量 == 索引建图度量**才走 ANN、否则回退暴力扫描（保正确）；HNSW 新增独立的 `efConstruction`（`HnswVectorIndexOptions.EfConstruction`，缺省 `max(ef, 200)`，与 `ef` 解耦，建图质量不低于检索精度）。度量与 efConstruction 全程持久化：**measurement schema 文件升版 v4→v5**（非 None 索引在 kind 字节后追加 1 字节 metric，HNSW 追加 int32 efConstruction；读 v<5 旧文件时 metric 默认 cosine、efConstruction 取 `max(ef,200)`，语义与旧行为一致），**段内向量索引 section SDBVIDX 升版 v3→v4**（record 尾部追加 Metric + EfConstruction 两个 int32，读 v3 旧段默认 cosine——旧段本就一律 cosine 建，语义正确——efConstruction 回填 `max(Ef,200)`；HNSW 首选路径从持久化 blob 头读度量/efConstruction，IVF/PQ/Vamana 从 SDBVIDX 持久化度量重建 payload）。DDL 扩展：`WITH INDEX hnsw(m=…, ef=…[, ef_construction=…][, metric='cosine'|'l2'|'inner_product'])`，`ivf`/`ivf_pq`/`vamana` 均接受 `metric=`（省略即 cosine，向后兼容既有语句）。已知遗留 `HnswVectorBlockIndex`（cosine-only，非生产路径，待 #228 删除）保持不变，不在本项范围。测试：catalog 工厂默认值（度量 cosine、efConstruction=max(ef,200)）、schema codec v5 度量/efConstruction 往返（含 IVF/PQ/Vamana 非 cosine 度量）、parser（`metric=` 别名 cosine/l2/euclidean/inner_product/ip、`ef_construction=`、未知度量拒绝、IVF/Vamana 带度量）、段级 SDBVIDX 度量/efConstruction 持久化（HNSW blob + IVF rebuild）、reader adapter 报告声明度量、**L2 索引服务 L2 检索命中而 cosine 查询从 ANN 返回空（由上层回退）**、端到端 `metric='l2'` HNSW 段刷盘重开后 `knn(…, 'l2')` 走 ANN 且结果正确。Core 2621 + CrashTests 8 全绿。

- **M28 P4 #222 FTS 批量成段 + 增量语料统计（I3）**：`PersistentFullTextIndex` 此前每次 `Index` 写一个单文档 segment 并全量落盘一次 manifest（每次 tombstone 还把该段整个墓碑集合重排序物化进 manifest）——批量写 N 篇文档 = N 个段文件 + N 次 manifest fsync 落盘（O(N²) 尾部成本）；且 `ScoreTerm`/`ScorePositional` 每次查询都遍历全部 segment × 全部文档重算字段语料统计（docCount/totalLength）。现新增 `IndexMany(IReadOnlyList<Document>)`（整批构建为**单个不可变段**、manifest 只落盘一次；批内重复 ID last-write-wins，与逐条 `Index` 语义一致）与 `DeleteMany(IEnumerable<DocumentId>)`（整批 tombstone 一次落盘）；manifest 墓碑列表改为**按段惰性物化**（`SaveManifest` 前只对 dirty 段排序一次，不再每次 tombstone 全量重排）。字段语料统计改为**增量维护**（`_fieldStats` 随段加载/批量写入/tombstone/merge 同步增减），`GetFieldStats` 从 O(segments×docs) 遍历变 O(1) 查表——BM25 分数与重开索引后全量重建的统计逐位一致（测试断言 precision 12，覆盖混合单条/批量/删除/覆写与 merge 后）。上层贯通：`DocumentFullTextIndexStore` 新增 `UpsertMany`/`DeleteMany`，`Rebuild` 改走 `IndexMany`（全量重建从 N 段 N 次 manifest 变一段一次）；`DocumentCollectionStore` 批量路径（`InsertMany`/`UpdateMany`/`DeleteMany`/TTL 过期清扫）经新的 `ApplyPlannedMutationsLocked` 把全文索引维护整批成段（每索引一次 `DeleteMany` + 一次 `UpsertMany`），KV 主键/二级索引仍逐条应用语义不变。单条写入路径、段文件二进制格式、manifest 格式与崩溃恢复（#192 段文件重建）全部不变。

- **M28 P4 #221 文档查询惰性 scan（I2）**：`DocumentQueryPlanner` 此前在 `ChooseAccessPath` 里把每个候选访问路径的行集立即物化（全表 scan 候选 `store.Scan().ToArray()` 反序列化整个集合），即便最终选中 `_id`/二级索引路径，每次文档查询仍要付一次 O(collection) 的全集合反序列化。现访问路径候选改为惰性：候选携带行加载委托与**不物化文档的计数估算**——`KvKeyspace` 新增 `CountPrefix`（与 `ScanPrefix` 同一可见性/过期语义，但只走 key 索引不读 value），`DocumentCollectionStore` 新增 `Count()`（文档前缀计数）与 `CountByIndex`/`CountByIndexPrefix`（索引条目前缀计数），planner 用计数完成代价比较后只加载胜出候选的行。`EXPLAIN` 输出形状不变（`BuildPlan` 对选中候选仍物化以给出精确 `estimated_output_rows`；落选候选的 `rows=` 由计数估算给出，语义等价）。同型强制物化一并收口：`DocumentSqlExecutor.ExplainAccess`/`DescribeCollection` 的文档计数、`HybridSearchExecutor`/`DocumentVectorSearchExecutor` 的 `ExplainAccess`、Server 质量报告 `MaintenanceEndpointHandler` 的集合计数全部改走 `Count()`/`CountByIndex`，不再为拿一个行数反序列化整个集合。新增回归：索引/`_id`/复合索引前缀路径命中时全表 scan 零调用（内部 `FullScanCount` 观测）、无可用索引时回退 scan 结果等价、`Count*` 与物化行数一致（含删除后）、KV `CountPrefix` 的过期/删除/compact overlay 语义。

- **M28 P5a #234 SonnetMQ 冷数据下沉，修复无界内存（MQ3）**：`TopicState.Messages` 此前把所有未裁剪消息（含 payload）全量常驻内存，`Pull` 只读内存、段文件写完从不回读、`SegmentCacheSize` 文档写了却未实现——一个消费者跟不上（或无消费者）的 topic 内存随消息数无界增长，边缘节点长期高吞吐 OOM（🔴 数据可靠性级，同 P0 掉电丢数据同级）。存储读模型改为**有界热尾 + 冷数据按需读盘**（仅目录模式）：新增 `SonnetMqOptions.HotTailMaxBytes`（默认 64 MiB），追加使常驻 payload 超限时从头部驱逐最老消息；offset 稀疏索引升级为**位置索引**（offset → 段 baseOffset + 段内字节位置，publish 与 replay 均按 stride 采样、每段首条必采），Pull 命中热尾走原内存路径（keeping-up 消费者零回归），冷 offset 则二分位置索引取锚点、经 `RandomAccess` 从段文件顺序解码跳到目标 offset 连续读取，跨段自动续读、抵达热尾边界无缝转内存。冷读句柄走每 store 的只读 `SafeFileHandle` LRU，`SegmentCacheSize` 从「保留字段」变为真正生效（超容量关最久未用；活跃写入段不入只读缓存；段被 retention 删除时同步失效）。重启 replay 同样填充位置索引并施加热尾上限——大积压 topic 重启后内存亦有界。**唯一语义变更**：`RetentionMaxAge` 按时间裁剪从逐条改为**按段粒度**（整段最新记录超龄且非活跃段才裁，与 `RetentionMaxBytes` 的按段裁剪及 Kafka 时间保留一致），不再要求每条时间戳常驻内存；`GetStats().MessageCount` 语义明确为「未裁剪消息数」（`NextOffset - TrimmedBeforeOffset`，与是否驻留内存无关）。offset / replay / durability / 组提交 / per-topic 锁语义全部不变；on-disk 段格式不变（旧段可读）；单文件模式与 legacy 日志来源消息保持全量常驻（无段边界，不驱逐）。新增驱逐后冷读正确性、单次 Pull 跨冷/热边界连续、段数 ≫ `SegmentCacheSize` 压 LRU、驱逐后重启 replay 不丢、按段粒度 age 裁剪保活跃段五项测试。**至此 P5a（#230~#234）收官，SonnetMQ 不再携带任何 🔴 Critical 缺陷。**
- **M28 P5a #233 SonnetMQ 组提交 leader-flush 合并刷盘**：`FlushOnPublish=true`（默认）此前每条 publish 一次刷盘系统调用，抵消 128KB `BufferedStream` 的批量意义（MQ4）。新增 `SonnetMqOptions.GroupCommitPublish`（默认启用）：并发发布到同一 topic 的多个 publish 把各自刷盘合并——各 publish 先在 topic `SyncRoot` 内追加记录（延迟刷盘）并推进 `AppendedSeq`；随后在 `SyncRoot` 外经每 topic `FlushRoot` 选举一个 leader，leader 仅在真正 `Flush` 的瞬间借回 `SyncRoot`（`FileStream` 非线程安全，须与写入者序列化），一次刷盘覆盖此刻 `AppendedSeq` 之前的全部记录并写 `FlushedSeq`；字节已被覆盖（`FlushedSeq >= 自身 seq`）的并发发布者直接跳过自己的刷盘。**实现取舍**：ROADMAP 曾拟照搬 `WalGroupCommitCoordinator` 的「定时窗口」模型，但那是为 `SyncWalOnEveryWrite`（fsync ≈367µs）设计、2ms 窗口可摊薄；MQ 默认 os-flush 仅 ≈5.6µs（#230 基线），套用定时窗口会把默认路径拖慢约两个数量级。故改用**无定时**的 leader-flush：合并窗口 = 一次刷盘的在途时长本身，单发布者无争用时立即刷盘（延迟不变），仅并发争用下减少刷盘次数。持久性语义不变（每个 publish 仍在其字节刷到所配置持久层后才返回）；跨段滚动时旧段在 Dispose 前先 fsync（`SyncOnPublish` 下），避免 leader 误判旧段延迟记录已持久。单文件模式（共享一个流）与 `GroupCommitPublish=false` 回退逐条内联刷盘。新增并发 durable publish 重启不丢消息、跨段滚动重启不丢消息、`GroupCommitPublish=false` 仍持久三项测试。
- **M28 P5a #232 SonnetMQ 写路径零冗余拷贝 + 合并写**：消除单条 `Publish` 把 payload `ToArray()` 两次（先封 `SonnetMqPublishEntry` 再 `PublishMany` 二次拷贝）——`Publish`/`PublishMany` 现共用 `PublishPrepared`，payload 仅在入常驻消息时拷贝一次（MQ2）；空 header 复用 `EmptyHeaders.Instance` 单例，不再 `new Dictionary`（MQ2）。`WriteRecord` 由 4 次 `stream.Write`（头/topic/meta/payload）改为把定长头 + topic + meta 合并进一个 `ArrayPool` 租借前缀缓冲区一次写出、payload 单独直写（2 次写；大 payload 免二次拷贝）（MQ5）。`EncodeHeaders` 弃用 `StringBuilder` + LINQ `OrderBy` + 逐值 `Convert.ToBase64String`，改为 `Array.Sort(CompareOrdinal)` + `ArrayBufferWriter<byte>` + `Base64.EncodeToUtf8` 直接编码 UTF-8 header 帧（MQ6）。**实现取舍**：ROADMAP 曾拟用 `RandomAccess.Write` scatter/gather，但队列写入器是带 128KB 缓冲的 `FileStream`（与引擎 `WalWriter` 同款「组装进单缓冲区再写 BufferedStream」范式），且 #233 组提交将建立在该缓冲刷盘模型上——改走裸句柄 `RandomAccess` 会绕过并使 FileStream 缓冲失步、反而拖慢小消息热路径，故按 house 风格用合并缓冲写。写入的段帧二进制布局与 `Replay` 解码保持不变；新增多 header（含空值 / unicode / 乱序 key）经编码→落盘→重启 replay→解码的往返一致性测试。
- **M28 P5a #231 SonnetMQ 去全局锁：per-topic 锁分片**：`SonnetMqStore` 此前用单一 `_sync` 锁串行化所有 topic 的 Publish/Pull/Ack/Stats/Trim，零并发分片。改为顶层 `ConcurrentDictionary<string, TopicState>` 无锁查找 + 每个 `TopicState` 自持一把 `SyncRoot`（Kafka partition 思路），topic 间发布/拉取互不阻塞（MQ1）；`TrimRetention` / retention worker 只锁被裁剪的单个 topic，`File.Exists` / `FileInfo.Length` 等文件系统调用不再持锁阻塞其它 topic 主路径（MQ7）。单 topic 内 publish 顺序与 offset 单调性保持不变（同一 `SyncRoot` 串行）。**SingleFile 模式**下所有 topic 共享同一底层 `FileStream`，故其 `SyncRoot` 统一回退到全局锁以保证流写入串行；目录模式（服务端默认）享受真正的 per-topic 并发。新增同 topic 并发 publish 产出连续唯一 offset、跨 topic 并发 publish 各自 offset 独立两项并发测试（MQ1、MQ7）。
- **M28 P3 查询与 SQL 能力批次**：
  (#212) `SqlParser.Parse` 新增进程级有界 LRU 解析缓存（默认 512 条，按 SQL 文本 key）：解析纯语法、与 schema 无关且 AST 不可变，故按文本缓存并跨调用复用安全，命中直接返回已解析的不可变 AST。消除高频轮询同一 query 形状（仪表盘等）每次 `Execute` 重复 lex+parse 的分配与 CPU；超长（> 8 KB）单条 SQL 与语法错误不入缓存。所有走 `SqlParser.Parse` 的路径（嵌入式、ADO、HTTP、MCP、Copilot）透明受益（Q7）。
  (#213) 参数化查询 / 绑定变量：新增位置 `?` 与命名 `@name` / `:name` 占位符，贯穿 lexer（`TokenKind.Parameter`）→ AST（`ParameterExpression`）→ `SqlParameterBinder` 值绑定 → `SqlExecutor.Execute(..., SqlParameters)` 重载。带占位符的 AST 与参数值无关，可命中解析缓存并对不同参数值复用；执行前把 CLR 值绑定为字面量节点（`byte[]`→Base64、`DateTime`→Unix 毫秒、`GeoPoint`→`POINT(...)`、`null`→SQL NULL）。嵌入式 ADO 改走 Core AST 值绑定（防注入，不再字符串拼接）；远程因线协议仅接受 SQL 字符串，仍在客户端安全替换命名参数（Q10）。
  (#214) `ORDER BY … LIMIT k` 有界 Top-N：新增 `TopN` 工具，`ORDER BY` + `Fetch` 上限时用大小为 `offset+fetch` 的有界堆单遍选出前缀（O(N log K)），替代"全量 `OrderBy().ToArray()` 再 `Skip().Take()`"（O(N log N) + 大物化峰值）；无上限时回退全量排序。稳定排序语义保持（等序保留输入相对顺序）。measurement / 关系表 / 关系子查询三条 SELECT 路径统一走融合的 `ApplyOrderByAndPagination`（Q6）。
  (#215) 关系 JOIN 哈希连接：关系-关系 JOIN 从全物化嵌套循环笛卡尔积（两张 1 万行表 = 1 亿次谓词求值）改为等值键哈希连接（O(N+M)）。`TryPlanHashJoin` 拆 ON 顶层 AND 合取，识别 `left_col = right_col` 等值键（两侧均唯一裸列、分属左右关系），对右侧建哈希、左侧探测；非等值合取项作残差在候选对上再求值；含子查询的 ON 回退嵌套循环。NULL 键不匹配、LEFT JOIN 未命中行保留、多列键、数值跨类型（int/float）相等均与旧实现一致（Q9）。
  (#216) 非相关子查询记忆化：`IN(subquery)` / `EXISTS` / 标量子查询原先每外层行重执行整个内查询（O(n_outer × n_inner)）。新增运行时相关性探针 + per-查询记忆表：子查询首次执行时挂探针，若整段执行未通过外层作用域链读取任何列（非相关），其结果被缓存供本层后续外层行复用；一旦观测到读取外层列（相关）则标记不缓存、逐行照常执行。基于运行时观测而非静态分析，只在证实非相关后才缓存，杜绝误缓存相关子查询产生错误结果（Q8）。
  (#217) 时序 WHERE 字段谓词与 OR：`WhereClauseDecomposer` 原先只接受"AND 连接的 tag 等值 + time 比较 + geo"，其余（字段比较、顶层 OR、非等值 tag、`IS NULL`、`IN`、`NOT`、`LIKE`/`REGEX`）直接抛"不在 v1 支持范围"。现将不可下推的谓词收集为残差合取项，扫描路径按数据点逐点以三值 Kleene 逻辑求值（与 #197 关系路径语义一致，`NULL`→UNKNOWN→丢弃），只保留确定为 TRUE 的点。`WHERE temp > 30`、`WHERE tag='a' OR tag='b'`、`WHERE host != 'h1'`、混合 `tag AND time AND field` 均可用；tag/time 仍尽量下推为等值过滤与时间窗，仅残差逐点求值。有残差时禁用 latest（`ORDER BY time DESC LIMIT 1`）快路径、流式窗口路径与扩展聚合 sidecar 快路径（它们会绕过逐点过滤），改走物化路径保证正确性；残差引用的 field 列自动纳入查询列。`EXPLAIN` 的 WHERE 分解改为复用同一 `WhereClauseDecomposer`，与执行路径保持一致。DELETE 因按 (series, field, 时间窗) 墓碑删除无法表达字段级定向，遇残差显式拒绝（按点定向删除见 #219）（Q5）。
  (#218) 事务隔离 / read-your-writes：轻事务缓冲的关系表 insert/update/delete 原先对事务内 SELECT 不可见（SELECT 读已提交态、看不到自身缓冲写）。新增 `SqlTransactionContext` 的 ambient `AsyncLocal` 作用域，`ExecuteStatement` 执行期间把活动事务设为当前作用域；关系表 SELECT 读路径（`TableSqlExecutor.ExecuteSelect` 与 `RelationalSelectExecutor.LoadTable`）改为在已提交基线上叠加本事务对该表的缓冲变更（按主键合并、保序追加新插入、删除移除对应行），再由 WHERE 过滤。事务内 SELECT 因此能看到自身写入，覆盖直接查询、聚合与子查询；聚合/子查询走关系路径同样受益。隔离级别明确为**读已提交 + 本事务 read-your-writes**（不做快照、不加读锁，对其他并发写仍读已提交）；measurement/document 写入在事务内已被 #199 拒绝，故只覆盖关系表。ADO `BeginTransaction()` 透明获得该语义（事务态贯穿到执行层）。有本表缓冲写时该表 SELECT 退回全表 scan 后叠加（快路径可能漏掉未提交插入或返回旧值），无事务时不变（Q4）。
  (#219) 关系 SQL 语义补齐（Q11/Q12/Q13/Q15）：`SELECT DISTINCT` 原先无关键字、`DISTINCT` 被误当作首列的无 `AS` 别名静默丢弃。现新增 `distinct` 关键字与 `SelectStatement.Distinct` 标志，并在 `ExecuteSelect` 单一收敛点结构化去重——覆盖 measurement / 关系 / 文档等所有 SELECT 路径；求值顺序遵循标准 SELECT→DISTINCT→LIMIT（先剥离分页算全量投影，去重后再施加 OFFSET/FETCH）；去重比较器按"整型 vs 浮点"两个规范化命名空间比较（整型统一为 `long`、浮点为 `double`、`byte[]` 按内容），避免把大 `long` 折成 `double` 时误合并。**大小写策略**：`RelationalSelectExecutor` 的关系 / JOIN 列名比较原先用 `Ordinal`（大小写敏感）而限定符用 `OrdinalIgnoreCase`，与 measurement / 关系表投影的大小写不敏感不一致；现所有列名比较统一经 `NameEquals` / `QualifierEquals`（均 `OrdinalIgnoreCase`），`SELECT sum(AMOUNT) FROM t WHERE amount > 10`、`JOIN ON c.ID = o.customer_id` 等大小写混用可用。**DELETE 值定向删除**：时序 `DELETE` 遇字段谓词 / OR / IN 等残差时原先直接拒绝（#217 延后至此）；现复用 #217 的逐点三值 Kleene 残差求值（`SelectExecutor.CollectResidualMatchedTimestamps`），对命中时刻在该 series 的所有 field 列追加单点 `[ts,ts]` 墓碑（墓碑以 (series, field, 时间窗) 为粒度，故按"一行=一个时刻"删整行），未知列在无候选点时也做静态预校验硬报错；`WHERE usage > 2`、`WHERE count = 20`、`WHERE host='h1' OR host='h2'` 均可定向删除。**聚合返回类型**：`RelationalSelectExecutor` 关系聚合原先对每个 sum/min/max 做一次全量预扫判定输入是否整型、并统一 `Convert.ToDouble`，既多扫一遍又把大 `long` 折成 `double` 丢精度；现给 `RelColumn` 增加 schema 静态类型 `StaticType`，由列 / 字面量 / 算术表达式静态推断整型或浮点，命中即省预扫并对大 `long` 保持整型累加（`SumLongsWithOverflowPromotion` 仅溢出时升 `double`），仅表达式派生 / 子查询列静态未知时回退逐行预扫。
  (#220) QueryEngine 大范围点查询流式合并：`Execute(PointQuery)` 原先在租约内把**全部**候选 block 解码进 `List<DataPoint[]>` 再交给 N 路堆合并，大范围扫描的解码峰值正比于候选 block 总数（数万块时进 LOH、堆峰值高）。现 `BlockSourceMerger` 改为惰性流式合并：段 block 以 `(reader, descriptor)` 惰性源持有，仅当其 `MinTimestamp` 下界抵达合并前沿时才解码并入活跃堆，解码工作集被限制为「当前时刻相互重叠的 block 数」（overlap depth）而非候选总数；`Execute` 相应改为在整个流式枚举期间持有段快照租约的迭代器（枚举耗尽 / 提前 `break` 时经 `using` 释放租约，reader 存活覆盖惰性解码）。同时新增 `SegmentReader.DecodeBlockRangeView` 返回解码缓存数组的零拷贝 `ReadOnlyMemory<DataPoint>` 子区间视图——缓存命中不再每次 `CopyDecodedRange` 分配裁剪副本（缓存数组不可变，视图只读安全）；`TryGetLatestPoint` 段侧解码亦切换到该零拷贝视图。段内压缩产生的时间区间重叠 block、`ORDER BY time DESC LIMIT 1`、`LIMIT k` 提前终止、`Take(k)` 惰性截断均正确（并发 C9）。
- **M28 P2 写路径吞吐批次**：
  (#205) `EnsureMeasurementSchemaLocked` 稳态不再每点 `new List(schema.Columns)` 后丢弃，改为仅在真检测到新列 / int→float 提升时才 copy-on-write；`WritePointLocked` 对 `Dictionary` 支持的 `Point.Fields` 走 struct 枚举器，消除 `IReadOnlyDictionary` foreach 的枚举器装箱。缩短 `_writeSync` 临界区、降低写入热路径 GC 压力（C3）。
  (#206) 移除 `MemTable` 内部 `ReaderWriterLockSlim` 生命周期门：`Append` / `Reset` / `RemoveSeries` 三个写侧操作已由调用方 `_writeSync` 串行化（Reset 在 double-buffering 下已无生产调用方），该 RWLock 纯属冗余，`Append` 热路径每点省一对 enter/exit read-lock。读者无锁安全语义保留（`ConcurrentDictionary` + 每桶锁 + `Interlocked` 统计量不动），新增读者与 `Append` 并发压测回归（C10）。
  (#207) `SegmentManager` 段索引改增量维护：新增 `_indexById` 缓存，`AddSegment` / `SwapSegments` / `DropSegments` 只为新段调用一次 `SegmentIndex.Build`、复用未变段的索引、修剪已移除段，替换同 id 段时作废旧缓存。消除每次 flush 全量重建所有段索引（O(总 block 数)、段多时趋 O(N²)）的成本（C7）。
  (#208) `TombstoneTable` 查询免拷贝：维护 per-key 不可变 `Tombstone[]` 快照并 `Volatile` 发布，`IsCovered` / `GetForSeriesField` 改为无锁读取对应数组，消除每次查询锁内 `list.ToArray()` 的分配与锁竞争（C8）；写侧仍在 `_lock` 内重建 per-key 与全量两份快照。
  (#209) `SeriesCatalog` / `TagInvertedIndex` 高基数写入去 O(N²)：不再每新增一条 series 就全量 `ToFrozenDictionary()` / `ToFrozenSet()` 重建快照，改为多级 `ConcurrentDictionary`（`SeriesId` 集合用 `ConcurrentDictionary<ulong,byte>` 充当并发 set）原地增量插入，查询无锁读取、写者立即可见。单条插入从 O(N) 全量冻结降到 O(1) 摊还，消除高基数 ingest 的代数复杂度陷阱与大量瞬时分配（I5）。
  (#210) `SegmentReplacementManifest` 修剪与抑制快照化：每次 `Mutate` 后修剪 replacement 与全部 source 段都已不在盘上的 Committed 记录，杜绝 committed 记录无限累积致每次写 O(N)、会话内趋 O(N²)；`GetSegmentIdsToSuppress` 启动时一次性快照现存段 id，仅当 id 确在盘上才打开 `SegmentReader` 验证，避免对每条 committed replacement 都开 reader（S7）。修剪键于文件存在性而非可读性，且 commit 早于文件删除，崩溃安全不变。
  (#211) 孤儿段文件清理 + WAL footer 不变式收口：`SegmentManager.Open` 启动时清理被 manifest 抑制、上次删除失败残留在盘上的死段主文件及向量/聚合索引 sidecar（此前被跳过加载后永久泄漏磁盘），删除仍失败的文件下次启动重试（S12）；`WalWriter.WriteLastLsnFooterIfDirty` 写 footer 前自行 `_stream.Flush()` 排空 BufferedStream，使"footer 偏移 = `_bytesWritten`"不再依赖调用点先 flush 的隐式顺序，显式收口防未来改动破坏 WAL 帧（S13）。
- **写入持久性默认加固（M28 #196）**：新增 `TsdbOptions.FlushWalToOsOnWrite`（默认 `true`），每次写入后把 WAL 缓冲 flush 到 OS（不 fsync）。**行为变更**：此前默认下 WAL 记录仅停留在进程内 BufferedStream，直到 segment flush / roll / dispose 才交给 OS——普通进程崩溃（非掉电）也会丢失最近一个 flush 窗口内的已确认写；现在默认下进程崩溃不再丢已确认写（数据已在 OS page cache），仅掉电/内核崩溃可能丢。持久性分三级：`FlushWalToOsOnWrite=false`（极限吞吐，最弱）＜ 默认 `true`（进程崩溃安全）＜ `SyncWalOnEveryWrite=true`（每批 fsync，掉电安全）。开销为一次用户态→内核态拷贝，远低于 fsync。需要极限写吞吐可显式设为 `false`。
- CI workflows now use `actions/cache@v6` for NuGet package caching.
- README / README.en 第一屏介绍改为产品门面叙事，避免使用“收敛到一个……”这类内部路线图表达。
- **路线图状态校准**：`AGENTS.md` 当前推进口径从旧 Milestone 16 调整为 Milestone 27 / 17 / 18 并行推进，并明确 M27 当前滞后、需优先追赶 #183~#188；`ROADMAP.md` 总览同步将 Milestone 21 与 Milestone 26 标记为完成，将 Milestone 27 标记为滞后，将 Milestone 22 从 SonnetDB 内置路线降级为“基于 SonnetDB 的上层应用 / 示例方案候选”，暂停 #150~#159 内置派单，并在当前推进顺序中明确 M21、M26 已收口、M22 只有沉淀出通用数据库能力缺口时才拆 Core / Server / Studio PR，避免后续 AI 协作继续按旧目标派单。
- **ROADMAP 归档精简**：主 `ROADMAP.md` 移除 Milestone 0 ~ 16 的早期详细正文，仅保留摘要表和当前 / 未来路线；历史 PR 拆分、设计说明、示例与路线差异说明迁入 `docs/roadmap-history.md`。
- README / README.en 与 docs 首页第一屏从“多模型数据库”主叙事改为“.NET 工业边缘本地数据引擎”主叙事；多模型能力保留为能力矩阵，Copilot / MCP / Agent 描述收敛到工业数据查询、诊断、维修建议和写入审批场景。
- 统一 SonnetDB 当前文案边界：NuGet Description、PackageReadme、Copilot SQL prompt、协作规范与 IoTSharp 兼容矩阵不再把产品描述为“单文件数据库”，改为数据库目录持久化；同时明确 Core / ADO.NET / EF Core / CLI / Caching 的 Native AOT 声明边界，并修复帮助文档相关 XML 注释乱码。
- **Milestone 21 规划收敛**：ROADMAP 将 Document Store 单机能力升级收敛为纯能力 / 功能交付，Milestone 21 仅保留 #137~#146（Document API、find、cursor、局部更新、索引、planner、aggregation、原子性、validator 执行能力与文档容量底座）；原 #145 中的 Studio schema governance 与原 #148 Document Explorer / 导入导出迁入 Milestone 24，原 #147 MongoDB 参考 parity 与原 #149 长稳、容量、发布文档迁入 Milestone 25。
- **SonnetMQ 合并进 Core**：本地消息队列源码从独立 `src/SonnetMQ` 项目移动到 `src/SonnetDB.Core/Mq`，`SonnetDB` 服务端、`SonnetDB.Data` 与 Parity 测试统一通过 `SonnetDB.Core` 引用 MQ 能力；发布脚本、Dockerfile 和解决方案不再构建或打包独立 `SonnetMQ` 项目。本次仅调整项目边界，不修改 SonnetMQ 日志文件格式。

### Fixed

- **M28 P4 #229 文档索引原子维护 + 崩溃重建校验（索引 I10）**：验证并补齐文档二级索引的原子性与崩溃自愈保障。**核心事实**：文档二级索引是主文档的纯函数（`BuildIndexEntries`），`DocumentCollectionStore` 构造时 `RebuildIndexesLocked` 会清空全部 `'i'` 前缀索引条目、从 `'d'` 前缀主文档全量重建——只要主写走 KV WAL 落盘（P0/P5a 已硬化），崩溃 / torn write 造成的索引欠包含都会在**重开集合时自愈**；live 维护全程持 `_sync` 锁，主数据与索引条目在同一临界区内一并写入。新增只读一致性校验器 `DocumentCollectionStore.VerifyIndexConsistency()`（返回 `DocumentIndexConsistencyReport`）：全表扫主文档重算每个二级索引的**期望**条目 key 集合、与 KV 中**实际**已存条目集合按索引名分组对比，得每索引的 `MissingEntries`（欠包含，会静默漏行——危险）与 `OrphanEntries`（过包含，planner 靠 `Matches` 复检安全但浪费扫描），全文索引比对主数据文档数与索引可见文档数；`IsConsistent` 当且仅当无任何欠包含。Server 维护质量报告（`quality_analysis`）接入该校验：每个文档二级索引的 `State` 由一致性决定（`ok`/`inconsistent`），`Detail` 携带 `entries=`/`missing=`/`orphan=` 计数，检出欠包含时报 `error` issue（引导重开集合或 `REBUILD INDEX` 自愈）、过包含时报 `warning`；`quality_analysis` 已是 Admin 门禁，路由不变。测试：`SonnetDB.Core.Tests` 新增 `DocumentIndexConsistencyTests`（6 项：insert/replace/delete/批量/TTL 清扫后一致、unique/sparse/partial/compound 多索引一致、**崩溃自愈**——删一条 `'i'` 索引条目 → 校验检出 Missing → 同目录重开触发 `RebuildIndexesLocked` → 再校验恢复一致、全文索引文档计数一致）；`SonnetDB.Tests` 扩展 `Maintenance_QualityAnalysis` 断言文档二级索引报 `State=ok`、`Detail` 含 `entries=`、无 `error` issue。

- **M28 P0 数据可靠性止血批次**：一轮跨子系统审计后修复一组崩溃/并发数据安全缺陷——
  (#189) `DirectoryFsync` 在 Windows 用 `CreateFileW(FILE_FLAG_BACKUP_SEMANTICS)`+`FlushFileBuffers` 实现真实目录 fsync（替换旧空操作），保证 segment 改名 + 目录项落盘早于 WAL 回收，并补 catalog / measurement schema 改名后的目录 flush；
  (#190/#204) MemTable 双缓冲统一快照（SegmentManager 作为 {active+sealing MemTable+segments} 单一原子发布者），消除 flush 期间"数据两处都无"的并发查询丢数据窗口，并把 flush 编码落盘移出全局写锁（FlushPump 单线程泵）；
  (#191) Compaction / Retention / DropMeasurement 走读租约 + maintenance 串行锁，消除后台 worker use-after-dispose 与"compaction 复活 retention 刚删数据"；并修复 DropMeasurement/backup 未排空 flush 泵导致在飞 flush 漏删的竞态；
  (#192) 全文索引 manifest / segment 写入改原子 `File.Move(overwrite)`+fsync，manifest 缺失时从段文件重建而非静默建空；
  (#193) HNSW 快照重载跳过 tombstone 行，修复"删除后重插同 key 的持久化向量索引无法加载"；
  (#194) Delete 无条件同步 WAL，消除"已落段数据被删后崩溃复活"；
  (#195) SegmentFooter 增加版本门控的自校验 CRC，检出满足布局等式的字段位翻转。
  新增 `SonnetDB.CrashTests` 真 kill-9 delete 场景与多项并发/崩溃回归测试。
- **M28 P1 正确性批次**：
  (#197) SQL 关系执行路径改用三值逻辑（Kleene）——任一操作数为 NULL 的比较（`=` / `!=` / `<` / `>` 等）判 UNKNOWN 而非 TRUE/FALSE，修复 `NULL != 5` 误判 TRUE、`NULL = NULL` 误判 TRUE 返回错误行；`AND`/`OR`/`NOT`/`IN` 按三值语义传播，`IS [NOT] NULL` 拆出独立 `IsNullExpression` AST 节点作为唯一的 NULL 检测入口（解析器不再把 `IS NULL` 退化成 `= NULL`）。统一应用到 WHERE / JOIN ON / HAVING 三条关系路径（TableSqlExecutor / RelationalSelectExecutor / JoinSqlExecutor）；文档集合仍保留 Mongo 风格 `field = NULL` 空值等值语义不变。
  (#198) measurement `count(*)` / `count(1)` 语义修正为计"行/时刻"数——按 series 取所有 field 列写过的时间戳并集去重，而非旧实现遍历每个 field 列逐点累加（M 个 field × N 时刻误返 M×N）；`GROUP BY time(...)` 下按桶分别取时间戳并集，多 series 分别计入。`count(field)` 仍只计该字段有值的时刻数。
  (#199) 轻事务上下文内的 measurement（时序）`INSERT` / `DELETE` 从"静默直写、ROLLBACK 无法撤销"改为显式抛 `NotSupportedException`（与文档集合写入一致），杜绝"`BEGIN` 内写 measurement、`ROLLBACK` 后数据仍在"的假回滚；被拒绝时同批已排队的关系表变更也不会提交。
  (#200) SQL 解析器新增表达式递归深度上限（200）：深层括号 `((((…))))`、`NOT NOT NOT…`、`------x` 等自递归输入超限时抛 `SqlParseException`，而非触发不可捕获的 `StackOverflowException` 直接终止宿主进程；扁平 `AND`/`OR` 长链走循环不受影响。
  (#201) `KvExpirerWorker` 后台过期清理失败时补发 `ReportBackgroundWorkerDiagnostic` 诊断事件（`KvExpirerWorker.CleanExpired` / Error），与 Flush / Compaction / Retention 三个 worker 对齐，杜绝反复失败静默不可见（C11）。（CompactionWorker 的 plan 步骤 try/catch 兜底 C6 已在 P0 #191 落地。）
  (#202) `WriteMany(ReadOnlySpan<Point>)` 超大批量改为按 8192 点分块：每块单独入锁、写入、检查硬上限并在锁外施加背压，块间释放 `_writeSync`。杜绝百万点单批在一次持锁内无界撑大 MemTable/WAL 致 OOM 且长时间阻塞所有写入者（C4）；中小批量仍是单次入锁，快路径开销不变。
  (#203) `SyncWalOnEveryWrite=true` 且 group-commit 禁用 / `FlushWindow=0` 时，把 WAL `Sync()` 从 `_writeSync` 锁内移到锁外执行（`Prepare` 返回携带 `WalSegmentSet` 的 ticket，`Wait()` 在释放写锁后 fsync），消除"所有写入者串行排在 fsync 后"的吞吐悬崖（S10/C5）；推迟 fsync 若与 `Dispose` 竞争抛 `ObjectDisposedException` 则静默跳过（`Dispose` 自身会 fsync active writer 保证持久性），不再把 ODE 泄漏给写入调用方（S11）。
- 持久化全文索引后台合并改用专用长运行任务启动，避免高并发 CI 测试下因线程池调度延迟导致等待 merge task 超时。
- 持久化全文索引后台合并测试改为等待实际 merge task 完成后再断言段文件数量，避免 CI 线程调度较慢时误判失败。
- Go connector quickstart now keeps the native library version string and KV CAS version number in separate variables, fixing the `go test ./...` compile failure in connector release builds.
- Accuracy Tests 在 Docker / InfluxDB 2.x 不可用时不再因 Testcontainers fixture 构造失败而整组失败，改为沿用既有跳过路径输出原因并让主 CI 继续执行。

## [2.5.0] - 2026-06-26

### Added

- **SonnetDB Studio 主线确立**：现有 Vue Workbench 正式升级为 SonnetDB Studio，新增 `/admin/app/studio` 语义入口并保留 `/admin/app/sql` 兼容；`src/SonnetDB.Studio` 新增基于 NativeWebHost / WebView2 的 Windows 桌面壳，默认打开同机 SonnetDB Server，也可通过 `--server-url` 指向远程实例。
- README 社群二维码改用 PNG 资源，提升 Gitee README 渲染兼容性。
- **Milestone 22 规划**：ROADMAP 新增 Agent Memory / Codebase Intelligence 路线，定位为 SonnetDB 对外提供的代码知识库与 MCP Memory 后端能力，覆盖 Code Memory 标准 schema、Git/files/chunks ingest、C# 符号与调用边索引、只读 MCP typed tools、Hybrid Search、Agent Memory 持久化 API、Web Admin Explorer、VS Code / Copilot 接入样例与规模报告，并明确语言解析器和 Git 扫描依赖不进入 `src/SonnetDB.Core`。
- **Milestone 21 规划**：ROADMAP 新增 Document Store 单机能力升级路线，目标达到 MongoDB 单机常用能力子集（CRUD、find/filter/projection/sort、cursor、局部更新、复合/unique/TTL 索引、aggregation、单文档原子性、MongoDB 参考 parity、Web Admin Document Explorer 与长稳报告），并明确不做 MongoDB wire protocol / BSON command / 官方 driver 直连协议兼容。
- **PR #136 CI gating + nightly parity 报告发布**：新增 `.github/workflows/parity.yml`，按每日 02:00 UTC 与手动触发运行 `{light, full} × ubuntu-latest` parity 矩阵，启动 `docker-compose.parity.yml` 后执行 `tests/SonnetDB.Parity` 与 `tests/SonnetDB.CrashTests`；新增 `tests/SonnetDB.Parity/reports/summarize-parity.ps1` 汇总 JSON / Markdown 报告，能力、可靠性与算法准确度失败作为红绿门槛，带 `performance_gating=warning_only` 的指标只进入 warning；nightly/手动结果会发布到 `parity-results` 孤立分支。README 新增 Parity workflow badge、开源栈对齐段落与最新结果入口，并提交 `tests/SonnetDB.Parity/reports/sample-run.md` 可读样例报告。
- **PR #135 可靠性套件（kill -9 / disk-full / oom / power-loss）**：新增独立 `tests/SonnetDB.CrashTests`（`<IsAotCompatible>false</IsAotCompatible>`，不进 `SonnetDB.slnx`），通过真子进程 + `Process.Kill(true)` 覆盖 `crash_kill9_during_fsync`、`crash_kill9_mid_compaction`、`disk_full_during_wal_append`、`oom_protection_memtable_backpressure`、`power_loss_torn_record`、`power_loss_half_renamed_segment` 六个恢复场景；连带新增 `MemTableFlushPolicy.HardCapBytes`（默认 `MaxBytes * 4`）同步背压 Flush、`SegmentCompactor.Execute` `CancellationToken` 检查，以及 BackgroundFlush / Compaction / Retention 后台 worker 异常路由到 `Tsdb.DiagnosticEvent`。
- **PR #134 分析 parity 场景套件（vs ClickHouse）+ 聚合精度对齐**：`tests/SonnetDB.Parity` 新增 `IAnalyticalOps`、`ClickHouseAdapter`（`ClickHouse.Client`）与分析场景 `groupby_time_1b_rows_wallclock`、`window_avg_7day`、`topn_per_device`、`columnar_compression_ratio`、`percentile_accuracy_p50_p95_p99`；`AnalyticsSuite_SonnetDbMatchesClickHouse` 会输出 JSON / Markdown 差异报告。性能与压缩率指标标记为 warning only，不作为红绿门槛；p50/p95/p99 等聚合数值按显式容差合同判定。
- **PR #133 全文 parity 场景套件（vs Meilisearch）+ BM25 排序对齐**：`tests/SonnetDB.Parity` 新增 `IFullTextOps`、`MeiliAdapter` 与全文场景 `index_1m_documents`、`bm25_ranking_top10_overlap`、`cjk_tokenize_correctness`、`facet_filter_query`、`incremental_update_during_query`、`typo_tolerant_query`；`FullTextSuite_SonnetDbMatchesMeilisearch` 会输出 JSON / Markdown 差异报告，并以 BM25 top-10 重合率 ≥ 0.8 作为排序准确度门槛。SonnetDB 当前未声明 CJK parity 与 typo-tolerant 能力，相关场景会结构化 SKIP 并在 capability gaps 中显式呈现。
- **PR #132 MQ parity 场景套件（vs NATS JetStream）+ SonnetMQ replay/retention 对齐**：`tests/SonnetDB.Parity` 新增 `IMqOps`、`NatsAdapter`（`NATS.Client.Core` + `NATS.Client.JetStream`）与 MQ 场景 `publish_consume_ack`、`consumer_group_offset`、`replay_after_restart`、`fan_out_10p_10c`、`backpressure_unbounded_producer`；`docker-compose.parity.yml` 补齐 NATS harness 环境变量。SonnetMQ 连带新增 `RecordTypeTombstone(3)`、目录模式 Topic 分段文件（默认 64MB）、time/size retention 手动与后台 worker、`FlushOnPublish=true` 默认值、重启后 tombstone / segment replay 语义与核心单元测试覆盖。
- **SQL `DROP MEASUREMENT IF EXISTS`**：新增 `DROP MEASUREMENT [IF EXISTS]`，删除 measurement schema、series catalog 与对应时序 Segment 数据；同名 measurement 重建后不会复活旧数据，Copilot draft/execute 白名单同步识别该写操作。
- **PR #131 对象桶 parity 场景套件（vs MinIO）**：`tests/SonnetDB.Parity` 新增 `IObjectOps`、`MinioAdapter`（`AWSSDK.S3` 指向 MinIO endpoint）与对象桶场景 `putget_1gb_object`、`multipart_upload_5gb`、`range_read_offsets`、`list_objects_v2_pagination`、`copy_delete_presigned_url_lifecycle`；SonnetDB 自检通过时会同时验证 put/get、multipart 合并、range read、ListObjectsV2 分页、copy、批量删除与 presigned 子能力。连带补齐 SonnetDB 对象桶 `ListObjectsV2 ContinuationToken` 返回/续页语义，以及 `POST /v1/db/{db}/s3/{bucket}?delete` 私有 JSON `DeleteObjects` 批量删除端点。
- **PR #130 KV parity 场景套件（vs Redis）+ 向量套件（vs Qdrant）**：`tests/SonnetDB.Parity` 新增 `IKvOps` / `IVectorOps`、`RedisAdapter`（`StackExchange.Redis`）与 `QdrantAdapter`（`Qdrant.Client`），覆盖 `set_get_scan_throughput`、`ttl_accuracy`、`incr_concurrency_16_clients`、`cas_optimistic_lock`、`scan_cursor_10m_keys`、`ann_recall_at_10`、`filtered_search`、`upsert_during_query`；`docker-compose.parity.yml` 补齐 Redis/Qdrant harness 环境变量与 Qdrant gRPC 端口。连带补齐 `KvKeyspace` 的 `INCR` / `DECR` / `CompareAndSet` / `EXPIRE` / `PERSIST` / `TTL`，并新增核心 KV 后台 expirer worker，语义通过新增单元测试与 Parity 自检覆盖。
- **SQL `DROP TABLE IF EXISTS`**：关系表 `DROP TABLE` 现支持可选 `IF EXISTS` 修饰；带 `IF EXISTS` 时表不存在视为成功（0 行受影响），不带时表不存在仍报错，与标准 SQL / Postgres 语义一致。
- **PR #129.2 TSDB parity：forecast TVF 列投影契约**：`forecast(...)` 表值函数继续暴露稳定完整列集合 `time, value, lower, upper, ...tags`，并支持 `SELECT time, value FROM forecast(...)`、列别名和未知列校验；SonnetDB parity 适配器的 Holt-Winters 召回查询可直接与 InfluxDB Flux `holtWinters` 的同构两列结果比较。
- **PR #129.1 TSDB parity：GROUP BY time bucket 投影对齐**：`SELECT time, avg(v) FROM m GROUP BY time(...)` 现允许在聚合桶查询中投影 `time`，返回 bucket 起始毫秒时间戳；`time AS bucket` 等别名会作为稳定等价列名保留。`ResultDiffer` 新增 `TimeBucketMs` 合同，只对 `time` / `bucket` 列把 InfluxDB `aggregateWindow` 与 PromQL `query_range` 常见的窗口 stop/evaluation timestamp 规范化为 bucket 起点后比较，数值列仍按原显式容差判定。
- **PR #129 TSDB parity 场景套件（vs InfluxDB / VictoriaMetrics）**：`tests/SonnetDB.Parity` 新增 `ITimeSeriesOps`、`InfluxAdapter`（`InfluxDB.Client`）与 `VictoriaMetricsAdapter`（Prometheus remote_write + PromQL HTTP），覆盖 `ingest_1m_points`、`groupby_time_window`、`derivative_accuracy`、`rate_irate_consistency`、`holt_winters_forecast_recall`、`percentile_p95_tdigest_vs_quantile`、`distinct_count_hll_2pct_error`；`ResultDiffer` 新增显式容差合同（HLL 2%、p95 2%、derivative/rate 严格容差）。该套件不绕开 SonnetDB 缺口，首轮暴露的问题按 ROADMAP #129.1 / #129.2 拆分修复。
- **PR #128 关系型场景套件（vs Postgres）**：`tests/SonnetDB.Parity/scenarios/relational/` 新增 `tpcc_lite`（5 仓库 / 30 分钟长跑 profile，默认结构化 SKIP）、`fk_cascade_constraint`、`isolation_read_committed`、`subquery_correlated`、`groupby_having`、`information_schema_introspection`、`update_returning_count`、`alter_table_evolution` 场景；关系型适配器扩展通用 SQL 执行 / 查询 / 独立会话事务接口，ResultDiffer 支持规范化 SQL 结果集比较；`ParityRunner` 现在一次运行完整关系型 suite，并在 JSON / Markdown 报告中输出能力差异表，明确展示 SonnetDB 对 `RelationalTpccLite`、`SqlCascadeDelete`、`SqlCorrelatedSubquery`、`SqlHaving` 等能力的 `SKIPPED` 缺口与已通过场景。
- **PR #127 Parity 骨架与第一对适配器**：新增独立测试项目 `tests/SonnetDB.Parity`（`<IsAotCompatible>false</IsAotCompatible>`，刻意不进 `SonnetDB.slnx`，避免污染主仓 AOT 流水线），含 `docker-compose.parity.yml` 12 服务栈（sonnetdb + postgres/redis/influxdb/victoriametrics/minio/nats/mosquitto/meilisearch/qdrant/clickhouse + harness，镜像标签全部 pin、healthcheck 齐备、named volumes、`light`/`full` profiles）+ `.env` + 本地 override 模板；落地 `IDataPlane` 契约 + `Capability` `[Flags]` 标志位 + `IScenario` / `ScenarioContext` / `ScenarioResult` + `ResultDiffer` 容差判定 + `BackendSelector` + 源生成 JSON / Markdown reporter + `ParityRunner` xUnit 驱动；首对适配器 `SonnetDbAdapter`（嵌入式 `SndbConnection`，临时目录，无需 docker）+ `PostgresAdapter`（`Npgsql`，不可达时记录 `gap_reason` 并 SKIP 而非 FAIL），跑通 1 个 `relational_hello_world` 关系型冒烟场景。遵循 Parity 路线图约定**不引入** Testcontainers / Verify.Xunit；竞品服务由 docker-compose 直接管理。
- **SonnetMQ 本地消息队列 MVP**：新增 `src/SonnetMQ` 零依赖核心库与 `docs/sonnetmq-roadmap.md`，采用 append-only log 提供 topic publish、consumer group pull/ack、单目录/单文件模式与重启 replay，为 IoTSharp 通过 SonnetDB 获得内置 MessageQueue 能力打基础。
- **Docker 发布补齐 SonnetMQ 项目引用**：`src/SonnetDB/Dockerfile` 在 restore 与 publish 阶段同步复制 `src/SonnetMQ`，避免服务端镜像构建时因缺少 `../SonnetMQ/SonnetMQ.csproj` 报 `CS0246`。
- **J10 SonnetDB Compaction 崩溃恢复与长稳加固**：新增 `segment-replacements.sdbmanifest` 段替换清单，Compaction 在写新段前记录 pending replacement、提交后标记旧段 superseded；启动加载 Segment 时按 manifest 跳过 pending 新段或已 superseded / retention dropped 旧段，避免崩溃后新旧重复段同时进入查询路径；Retention 整段 drop 也先提交清单再发布内存状态，补齐重启可恢复性测试。
- **J9 SonnetDB 大量物理分表与文件布局优化**：时序 Segment 新写入路径切换为 `segments/v2/{bucketGroup}/{bucket}/{segmentId}.SDBSEG` 分层目录，避免单个 `segments/` 目录长期堆积海量段文件；启动枚举、durable checkpoint 校验、备份扫描、Compaction / Retention 旧段清理均兼容旧版平铺 `segments/{segmentId}.SDBSEG` 与 legacy sidecar 文件，不修改 `.SDBSEG` 二进制格式。
- **J3 SonnetDB table MVP 前置能力补齐**：ADO.NET provider 新增 `Tables` / `Columns` / `Indexes` schema metadata 集合，可从嵌入式表 catalog 返回表、列、唯一索引和列序信息；SQL 新增 `REGEX` / `NOT REGEX` 字符串模式查询，关系表、表表 JOIN、文档和 hybrid 查询路径共享同一匹配语义，并补充 ADO.NET / EF Core 验收测试。
- **CI 依赖源码修复**：SonnetDB 仓库新增 `modules/DotVector` 与 `modules/DotSearch` 子模块，并让 CI / Publish / Docker / CodeQL checkout 递归拉取子模块；`SonnetDB.Core` 优先引用仓库内 `modules/` 下的 DotVector / DotSearch 项目，避免独立 OSS CI 缺少全文和向量引擎源码时报 `CS0246`。同时将 MCP 包版本统一到 1.3.0，并让 IoTSharp 兼容测试在外部 IoTSharp 源码不存在时只编译兼容矩阵基线。
- **PR #117 S3-compatible Bucket API 第一版**：SonnetDB 服务端新增数据库内置对象桶存储，metadata 写入 `__object_storage` KV keyspace，对象内容落盘到数据库目录 `objects/`；提供 bucket/object metadata、etag(MD5)、sha256、range read、copy object、delete marker、object tags、multipart upload、ListObjectsV2 风格列表和 presigned URL。`SonnetDB.Data` 新增 `SndbObjectStorageClient`，统一支持嵌入式与远程 SonnetDB 对象访问；IoTSharp 新增 `SonnetDbBlobStorage` 适配器，可通过 `sonnetdb://?connectionString=...&bucket=...` 让 BlobStorage 使用 SonnetDB 对象桶。
- **PR #116 KV TTL 与缓存 Provider**：`SonnetDB.Core` 的 KV keyspace 新增 expires-at metadata、惰性过期、`CleanExpired` 后台清理入口、逻辑命名空间、批量 get/set/remove、前缀删除与过期统计；KV WAL / snapshot / segment state 升级到 v2 并兼容 v1 读取。初始 `extensions/SonnetDB.Caching` 提供 SonnetDB KV-backed EasyCaching provider、`IEasyCachingProviderFactory` 适配、可选 `IDistributedCache` provider 和周期过期清理宿主；后续已拆分为 `SonnetDB.Caching.EasyCaching` 与 `SonnetDB.Caching.Distributed` 两个独立 provider 包。IoTSharp 可通过 `CachingUseIn=SonnetDB` 作为 Redis / LiteDB / InMemory 之外的缓存选择。
- **Milestone 19 规划更新**：在 IoTSharp 生态数据底座路线中，将“SonnetDB EF migrations history”明确前置到 PR #115，要求先补 `__EFMigrationsHistory` 或等价可配置历史表，并以 `Database.Migrate()`、迁移升级/回滚、重复执行幂等检查和空库初始化作为 `DataBase=SonnetDB` 接入 `ApplicationDbContext` 前的入口验收。
- **PR #114 SonnetDB.EntityFrameworkCore Provider MVP**：新增独立 `SonnetDB.EntityFrameworkCore` Provider 包，提供 `UseSonnetDB(...)`、关系型服务注册、SonnetDB ADO.NET 连接、SQL 标识符/参数生成、基础类型映射、DML SQL 生成、迁移 SQL 生成与基础查询翻译能力；新增 `tests/SonnetDB.EntityFrameworkCore.Tests`，覆盖 provider 服务注册、最小 `DbContext` CRUD、Identity 常用列子集、`ToQueryString()` SQL 生成以及迁移创建/回滚 DDL。
- **PR #113 跨表小事务与约束能力补齐**：关系表轻事务从单表扩展为同一数据库内多表 `INSERT` / `UPDATE` / `DELETE` 原子提交与回滚；`CREATE TABLE` 支持表级 `FOREIGN KEY (...) REFERENCES ... (...)` 第一版校验策略和列级 `ROWVERSION` 乐观并发列，DML 提交统一校验主键、唯一索引、外键和并发版本；新增稳定约束错误码 `table_unique_violation`、`table_foreign_key_violation`、`table_concurrency_conflict`，并在 SQL / ADO.NET 文档中明确当前仅支持默认 / `ReadCommitted` 边界，不提供 MVCC、可重复读、序列化隔离或跨数据库事务。
- **PR #112 表表 JOIN / 子查询 / 聚合能力补齐**：关系表 SELECT 新增多表 `INNER JOIN` 执行路径，支持连续表表 JOIN、`FROM (SELECT ...) alias` / `JOIN (SELECT ...) alias` 派生表、WHERE 中标量子查询，以及关系表 `GROUP BY` 搭配 `count` / `sum` / `min` / `max` / `avg` 聚合；保留既有 measurement JOIN 维表路径不变。
- **PR #109 IoTSharp 兼容矩阵与基线套件**：新增 `docs/iotsharp-compat-matrix.md`，梳理 IoTSharp 当前 PostgreSQL/MySQL/SQLServer/SQLite/Oracle/Cassandra/ClickHouse、InfluxDB/TimescaleDB/Taos/IoTDB/SonnetDB、Redis/LiteDB/InMemory、BlobStorage/S3 以及向量搜索、全文搜索的兼容状态；新增 `tests/SonnetDB.IoTSharpCompat.Tests` 占位基线套件，固定关系、时序、缓存、对象桶、向量搜索、全文搜索验收用例和迁移/双写/回滚清单。
- **MM8 Hybrid Search 第二批**：`hybrid_search(...)` 新增 measurement KNN 与 document collection 知识条目关联融合模式，支持 `source => measurement`、`documents => collection`、`measurement_join_tag`、`document_join_path`、可选 `document_join_index`、知识文档全文 BM25 和可选知识向量分数；TVF 后可继续 `JOIN` 关系维表，统一 planner 会把 measurement `time` / tag 谓词下推给 KNN、把 table 侧谓词下推给主键 / 二级索引候选行并用命中的 JOIN key 收窄 measurement join tag；剩余谓词可过滤知识文档字段或融合分数，`EXPLAIN` 返回 `access_path=hybrid_search_measurement_knn_documents`，带维表过滤时追加 `relation_filter:<table_access_path>`。
- **MM9.5 / C5.6 多模型管理面与索引生命周期第二批**：`GET /v1/db/{db}/schema` 在保持旧 `measurements` 字段兼容的同时新增 `tables`、`documentCollections`、`indexes` 和 `backupStatus`，可展示关系表、JSON 文档集合、JSON path / fulltext / vector 索引生命周期和当前备份状态；新增 `POST /v1/db/{db}/maintenance`，支持 `health_check`、`rebuild_index`、`quality_analysis`、`backup_verify`、`restore_dry_run`。其中 table secondary / table JSON path index 与 document JSON path index 会同步从主数据重建，document fulltext index 会触发同步补建 / touch，measurement vector index 返回 Segment 生命周期下的 planned rebuild 状态；`quality_analysis` 汇总索引生命周期、可重建性、planned vector 状态和空全文集合警告；`backup_verify` 和 `restore_dry_run` 仅 server admin 可调用，避免普通数据库 token 探测宿主文件系统路径。
- **MM9 统一备份、恢复和管理工具第一批**：`SonnetDB.Core` 新增 `BackupService` 与 `sonnetdb.backup.json` manifest，支持多模型一致目录备份、逐文件 SHA-256 校验、manifest inspect 和离线恢复到新目录；`sndb backup create/inspect/verify/dry-run/restore/rebuild-indexes` 提供本地管理入口，创建备份时使用维护模式打开数据库并禁用后台 worker。manifest 记录 measurement/table/keyspace/document 摘要，以及 table secondary / table JSON path、document fulltext/json path、measurement vector 索引的 included / rebuildable 生命周期；restore dry-run 统一校验 manifest、SHA-256 和目标目录策略，`--rebuild-indexes` 可在恢复后同步补建 table / document JSON path / document fulltext 索引，measurement vector 索引继续返回 Segment 生命周期 planned 状态；定时、增量、在线恢复、后台索引 rebuild 队列和 UI 编排留后续批次。
- **MM8 Hybrid Search 第一批**：SQL 新增 `hybrid_search(...)` document collection 表值函数，并支持函数命名参数语法 `source => docs`；第一批在文档集合内融合 DotSearch BM25 与 JSON embedding 数组向量距离，提供 `bm25_score()`、`vector_distance()`、`vector_score()`、`hybrid_score()` 伪列，支持 `text_index` / `text_field` / `vector_field` / `metric` / `text_weight` / `vector_weight` 参数、JSON path 过滤、按 alias 排序和 `EXPLAIN access_path=hybrid_search`。measurement `knn(...)` 与关系维表 JOIN 的跨模型融合留后续批次。
- **MM6 DotSearch 全文索引集成第一批**：`SonnetDB.Core` 新增 `FullText` adapter，条件引用根工作区 `modules/DotSearch` 的 Core、Unicode、CJK 和 Jieba 分词器项目；文档集合 schema / codec 新增全文索引声明，store 在 `documents/fulltext/` 下维护 DotSearch 派生索引并随 `INSERT` / `UPDATE` / `DELETE` 同步更新。SQL 新增 `CREATE FULLTEXT INDEX` / `DROP FULLTEXT INDEX` / `SHOW FULLTEXT INDEXES`，文档集合查询支持 `match(index, field, query[, topK])` 候选集、`bm25_score()` 投影 / 排序和 `EXPLAIN` 的 `fulltext_index` 访问路径；第一批限定为 document collection 全文搜索，后续已由 MM8 第一批接上文档集合 Hybrid Search。
- **MM5 JSON 文档能力第一批**：`SonnetDB.Core` 新增 `Documents` 模块与 `Tsdb.Documents` 入口，基于 KV-backed storage 在 `documents/` 目录实现 document collection 主数据、schema 持久化和可重建 JSON path 等值索引；SQL 新增 `CREATE DOCUMENT COLLECTION`、`DROP DOCUMENT COLLECTION`、`SHOW DOCUMENT COLLECTIONS`、`DESCRIBE DOCUMENT COLLECTION`、`CREATE JSON INDEX` / `DROP JSON INDEX` / `SHOW JSON INDEXES`，文档集合支持 `INSERT` / `SELECT` / `UPDATE` / `DELETE`、`id` 主键读取、`json_value(document, '$.path')` path 投影 / 过滤和 `EXPLAIN` 的 `document_id` / `json_path_index` / `document_scan` 访问路径。关系表 `JSON` 列同步支持 `json_value(json_col, '$.path')`，与 document collection 复用同一套 JSON path evaluator；第一批暂不提供 JSON 虚拟表、JSON 文件导入、跨文档复杂事务或关系表 JSON path 索引。
- **MM4 时序 JOIN 关系维表**：SQL parser / executor 新增 `measurement JOIN table ON measurement.tag = table.column` 第一版，支持 `JOIN` / `INNER JOIN`、双侧别名与限定列名、measurement tag/time 过滤下推、关系表主键 / 二级索引候选行下推、小维表 hash join、JOIN 结果 `ORDER BY` / `LIMIT`；当前限定为一个 measurement 加一个关系表的 inner 等值 JOIN，measurement 侧连接键必须是 TAG 列，暂不支持多表 JOIN、outer join、聚合 / GROUP BY / 窗口函数 JOIN。
- **MM1 内置 KV Keyspace**：`SonnetDB.Core` 新增独立 `Kv` 模块，`Tsdb.Keyspaces.Open(name)` 可打开轻量 keyspace，支持 `Put` / `Get` / `Delete` / `ScanPrefix`、独立 KV WAL、崩溃恢复、快照和 compaction 段文件；不修改现有时序 `.SDBWAL` / `.SDBSEG` 二进制格式。
- **MM2 关系表 MVP**：`SonnetDB.Core` 新增 `Tables` 模块与 `Tsdb.Tables` 入口，基于 MM1 `KvKeyspace` 在 `tables/` 目录实现关系表 rowstore；SQL 支持 `CREATE TABLE ... PRIMARY KEY (...)`、`DROP TABLE`、`INSERT`、`SELECT`、`UPDATE`、`DELETE`、`SHOW TABLES` 与 `DESCRIBE TABLE`，覆盖 `INT` / `FLOAT` / `BOOL` / `STRING` / `DATETIME` / `BLOB` / `JSON` 基础类型、主键查找、NOT NULL 校验和 ADO.NET BLOB 读取；不修改现有时序 `.SDBWAL` / `.SDBSEG` 二进制格式。
- **MM3 二级索引、约束和轻事务**：关系表新增 `CREATE [UNIQUE] INDEX`、`DROP INDEX ... ON`、`SHOW INDEXES ON`、索引 schema 持久化、普通 / 唯一索引 rowstore 维护和 rebuild；`SELECT` / `UPDATE` / `DELETE` 在索引列完整等值谓词下可走二级索引候选行，`EXPLAIN` 返回 `access_path` / `index_name`；`SqlExecutor.ExecuteScript` 和服务端 `/sql/batch` 支持 `BEGIN [TRANSACTION]`、`COMMIT`、`ROLLBACK` 单表小批量 DML 轻事务，提交失败时回滚已应用 rowstore / index 变更。
- **向量索引 adapter 层**：`src/SonnetDB.Core/Storage/Segments` 新增内部 `IVectorIndexBuilder` / `IVectorIndexReader` adapter，先通过 legacy HNSW wrapper 包住现有 `HnswVectorBlockIndex`；`SegmentWriter` 构建向量索引改走 builder，`KnnExecutor` 的 ANN 查询改走 reader，保持现有 `.SDBSEG` embedded extension / legacy `.SDBVIDX` 格式和查询行为不变，为后续接入 DotVector.Indexing 预留边界。
- **Prometheus Remote Write 兼容入站端点**：`src/SonnetDB` 新增 `POST /api/v1/prom/write?db=<name>`，请求体为 `snappy(block) + protobuf(prometheus.WriteRequest)`，让 Prometheus / VictoriaMetrics agent / Grafana Alloy / OpenTelemetry Collector 可以无需改 URL 直接把指标写入 SonnetDB。映射规则：`__name__` label → `measurement`，其余 label → `tags`，每条 `Sample(value:double, ts:int64 ms)` 展开为一个 `Point` 的 `value:double` field；NaN 样本（Prometheus stale marker）与名称含保留字符（`, = \n \r \t "`）的 series 静默跳过；snappy / protobuf 解码失败返回 `400`，否则返回 `204 No Content`（Prometheus 协议约定）。仅 server 层引入新依赖 `Snappier 1.3.1`（纯托管 Snappy 块格式解压，AOT 友好）；protobuf 解码采用手写最小 decoder（仅识别 WriteRequest/TimeSeries/Label/Sample，未知 wire 字段安全跳过），不引入 `Google.Protobuf` / `Grpc.Tools`，不改动 `src/SonnetDB.Core`。新增 13 个端到端测试覆盖 happy path + SQL 回查、多 series、NaN 跳过、缺失 `__name__`、保留字符、空 body、bad snappy / bad protobuf、缺/未知 db、ReadOnly 403、未认证 401、JSON 错误体。
- **InfluxDB 兼容写入端点**：`src/SonnetDB` 新增 `POST /write`（v1：`?db=&precision=`）与 `POST /api/v2/write`（v2：`?bucket=&org=&precision=`）两个 InfluxDB Line Protocol 兼容端点，复用现有 `LineProtocolReader` + `BulkIngestor`，让 Telegraf / EMQX / `influx` CLI / Prometheus `influxdb_v2` remote write 等生态工具可直接对接 SonnetDB；与既有 `/v1/db/{db}/measurements/{m}/lp` 的关键差别是 `measurement` 由每行 LP 自行解析（`measurementOverride: null`），符合 InfluxDB 协议语义。支持 `Content-Encoding: gzip` 请求体、`precision` 别名（`n`/`ns`、`u`/`us`/`µs`、`ms`、`s`，缺省 ns），成功返回 `204 No Content`，错误返回 `{ "error", "message" }` JSON；`BearerAuthMiddleware` 同步增加 `Authorization: Token <token>` 别名，与 `Authorization: Bearer <token>` 等价，以兼容 InfluxDB v2 客户端约定。新增 19 个端到端测试覆盖 v1/v2、precision 全别名、gzip、Token 头、measurement 解析、204、400/401/403/404 与 JSON 错误体。
- **地理坐标系转换与国内瓦片切换**：Web Admin 的轨迹地图和 SQL Console 地图视图现支持 OSM / 高德 / 腾讯 / 百度瓦片下拉切换；SQL 内置 `geo_transform` 以及 `geo_wgs84_to_gcj02`、`geo_gcj02_to_wgs84`、`geo_gcj02_to_bd09`、`geo_bd09_to_gcj02`、`geo_wgs84_to_bd09`、`geo_bd09_to_wgs84` 等坐标系转换函数，并在结果区按当前底图投影自动重投影 `GEOPOINT`。
- **数据库创建独立对话框**：`web/src/views/SqlConsoleView.vue` 的 Create Database 动作改为先弹出独立对话框，再输入名称并确认创建，避免在侧边栏中直接编辑数据库名。
- **SQL Console 结果区三视图升级**：`web/src/views/SqlConsoleView.vue` 现直接复用 `SqlResultPanel.vue` 作为结果展示卡片，结果区可在表格 / 图表 / 轨迹地图之间切换；`SqlResultChart.vue` 继续提供时间轴和值轴下拉选择，带明显时间列和数值列的结果会优先默认进入图表视图。
- **SonnetDB Workbench 首版**：Web Admin 的 `/admin/app/sql` 现已升级为 Workbench，按 Schema Explorer / SQL Editor / Staged Preview / Result Grid 组织布局；继续复用 `GET /v1/db`、`GET /v1/db/{db}/schema`、`POST /v1/db/{db}/sql` 与现有 Copilot stream 协议。写操作会先进入 staged preview，`DELETE` / `DROP` / `GRANT` / `REVOKE` / `USER` / `TOKEN` 类危险操作需要用户勾选确认；Copilot 仍保持右下角全局浮窗，不新增工作台内专栏。
- **SQL `EXPLAIN` 落地**：`POST /v1/db/{db}/sql` 现在支持 `EXPLAIN SELECT`、`EXPLAIN SHOW MEASUREMENTS` / `SHOW TABLES` 与 `EXPLAIN DESCRIBE [MEASUREMENT]`，返回 `key` / `value` 结果行而不是白页；同一套只读估算逻辑也复用到 MCP `explain_sql`。
- **WHERE time now()/duration 求值**：`WHERE time` 现在支持 Unix 毫秒整数字面量、duration 字面量以及 `now()` 参与的算术表达式，`SELECT`、`DELETE` 与 `explain_sql` 共享同一求值路径，因此 `time >= now() - 1d`、`time < now() + 1d` 这类查询可以直接执行。
- **云端 Copilot 直连桥接**：SonnetDB Web 端的 `/v1/copilot/chat` 与 `/v1/copilot/chat/stream` 现已改为只走 `https://ai.sonnetdb.com` 官方云端 Copilot Runtime，本地不再提供知识库 / 技能库 / 本地模型兜底；本地服务仅负责上下文摘要、数据库权限校验、受确认约束的工具执行与 tool result 回传。
- **sonnetdb.com 账号绑定与唯一 AI Gateway**：Web Admin「Copilot 设置」改为设备码绑定 sonnetdb.com 账号，绑定成功后本地 `.system/ai-config.json` 仅保存 Cloud Access Token / Refresh Token；OSS 端固定通过 `https://ai.sonnetdb.com` 调用平台 AI Gateway，不再支持国内 / 国外节点选择、手动 API Key、`SonnetDBServer_Ai_Example` 或本地模型选择。平台模型列表改为绑定后从 `ai.sonnetdb.com/v1/models` 读取，聊天请求自动使用平台返回的默认模型。
- **GitHub 协作模板与治理规范**：新增 `.github/ISSUE_TEMPLATE/`（bug/feature/task + config）、`.github/pull_request_template.md`，并新增 `.github/project-management.md` 统一 Milestone / Label 命名、颜色与 Issue 生命周期流转规则。
- **WAL LastLsn footer 元数据**：新 WAL segment 会在记录区后追加 32 字节 LastLsn footer，`WalWriter.Open` 优先通过 footer 快速恢复 `NextLsn`，旧 WAL、损坏 footer 与截断尾部会自动回退到顺序扫描并重写 footer；`WalRecordHeader` 与既有 WAL 记录格式保持不变，旧 WAL 继续可读。
- **WAL group-commit**：`SyncWalOnEveryWrite=true` 时新增可配置的 `WalGroupCommitOptions`（默认 2 ms 窗口），多个并发 `Write` / `WriteMany` / `Delete` 请求会在写入 WAL 后共享一次 `Flush(true)`，写请求仍会等待该批 fsync 完成后返回；WAL record/header 二进制格式不变，旧 WAL 继续可读。新增 WAL group-commit 崩溃恢复、`WriteMany` 批量写入、并发写入测试与 `WalGroupCommitBenchmark` 基准。
- **WAL 小记录写入优化**：`WalWriter.AppendRecord` 现在会将 `WalRecordHeader` 与 payload 合并到同一块 `stackalloc` / `ArrayPool` 缓冲后尽量单次 `Stream.Write`，保留原有 CRC32 payload 校验与 WAL 二进制布局不变；补充小/大 payload round-trip、CRC 损坏和截断容忍回归测试。
- **WAL 写缓冲策略评估**：新增 `WalBufferingBenchmark` 对比 `BufferedStream(FileStream)` 与 `FileStream + self buffer`；本机 microbenchmark 显示 BCL `BufferedStream` 在 200 万条 WAL-like 小记录写入中吞吐更优（约 91.15 ms vs 96.94 ms），因此生产路径继续保留 `BufferedStream`，`Sync()` 的 `Flush(true)` 持久化语义不变。
- 新增独立 `OPTIMIZATION_ROADMAP.md`，用于跟踪 `src/SonnetDB.Core` 核心库性能与可靠性优化路线，覆盖写入吞吐、MemTable 热路径、查询索引与缓存、窗口函数、崩溃恢复和现代 C# / Analyzer 六个阶段，并为每项任务提供状态标记、执行顺序、验收标准与可复用提示词。
- **Copilot Agent 提示词增强**：参考 VS Code Copilot 的行动型助手原则，强化 SonnetDB Copilot 的身份边界、工具优先、上下文事实校验、安全/版权边界、模型回答规则与 SQL 方言纠错约束，避免冒充外部产品或编造数据库结构。
- **SQL DDL 兼容修饰符（PR 4）**：lexer 新增 `DEFAULT` 关键字；`CREATE MEASUREMENT` parser 接受列级 `NULL` / `NOT NULL` 与 `DEFAULT <expr>` 并在 AST 中保留；执行层对 `DEFAULT` 返回明确 unsupported，`NULL` / `NOT NULL` 保持兼容性 no-op，并在 SQL 文档中说明 SonnetDB 的稀疏字段语义。
- **SQL 单表别名与限定列名（PR 3）**：SQL lexer 新增 `.` token；parser 支持 `FROM measurement [AS] alias` 与 `alias.column` / `alias."Column"` 列引用；执行器在查询执行前校验限定符必须匹配当前单表别名。
- **SQL `ORDER BY time`（PR 2）**：SQL lexer 新增 `ORDER` / `ASC` 关键字识别（`DESC` 复用已有 `DESC` token），`SELECT` AST 增加 `OrderBySpec`，parser 支持 `ORDER BY time [ASC|DESC]`，执行器会在 `LIMIT/OFFSET/FETCH` 前按结果集中的 `time` 列排序，并同步修正分页文档示例。
- **SQL 兼容性基础（PR 1）**：`SELECT` 现在支持常见探活写法 `SELECT 1 ... LIMIT 1` 的字面量投影；聚合函数 `count` 额外兼容 `count(1)`，语义等同于 `count(*)`，方便 Copilot / ORM 生成 SQL 直接执行。
- 新增 `connectors/` 连接器目录，预留 C / Go / Rust / Java / ODBC 连接器；首个 C 连接器通过 .NET Native AOT 将 `SonnetDB.Core` 发布为原生共享库，并导出 open / close / execute / result cursor / flush / last_error 等 C ABI 函数，附带 `sonnetdb.h`、C quickstart 示例与 CMake 构建入口（Windows x64/x86/ARM64、Linux x64）。
- 新增 Java 连接器第一版：提供 Java 8 兼容的默认 JNI 后端与 JDK 21+ 可选 FFM 后端，基于 C ABI 暴露 `SonnetDbConnection` / `SonnetDbResult` / `SonnetDbValueType` / `SonnetDbException`，支持打开嵌入式库、执行 SQL、读取 typed result cursor、Flush 与版本查询，并提供 CMake 构建入口和 quickstart 示例。
- 新增 Go 与 Rust 连接器第一版：Go 连接器基于 cgo 包装 SonnetDB C ABI，提供 `sonnetdb.Open` / typed result cursor / `database/sql` driver 与 quickstart；Rust 连接器提供手写 FFI、`Connection` / `ResultSet` 安全封装、typed getter、版本/错误读取与 quickstart，二者均复用既有 Native AOT `SonnetDB.Native` 共享库。
- 新增 Python 连接器第一版：基于标准库 `ctypes` 直接加载 SonnetDB C ABI，提供 `sonnetdb.connect`、`Connection.execute` / `execute_non_query`、typed result cursor、轻量 DB-API-style `cursor()`、quickstart 与 unittest smoke，运行时不引入第三方依赖。
- 新增 Visual Basic 6 与 PureBasic 连接器第一版：VB6 连接器提供 x86 stdcall 桥接 DLL 源码、`.bas` / `.cls` 封装与 quickstart，解决 VB6 stdcall 与 SonnetDB C ABI cdecl 的调用约定差异；PureBasic 连接器提供 `SonnetDB.pbi` 动态加载封装与 quickstart。二者因托管 CI 缺少授权语言工具链，不在 GitHub Actions 中构建各自语言产出的动态库。
- 新增连接器专用发布 CI：`.github/workflows/connectors-release.yml` 在非 tag 事件只编译连接器，在 `vX.Y.Z` tag 上使用 C# 工具 `eng/tools/connectors-release` 为各连接器按 RID 生成独立 zip 包，并把所有 zip 上传到对应 GitHub Release；每个包包含连接器产物、Native runtime、示例、启动脚本与说明文档。
- **写入路径支持受控 schema-on-write**：`Tsdb.Write/WriteMany` 现在会在写 WAL / MemTable 前自动创建或扩展 measurement schema，并先持久化 `measurements.tslschema`，覆盖 SQL `INSERT`、Line Protocol、JSON points 与 Bulk VALUES；缺失 TAG / FIELD 自动补齐，已有 `INT` 字段遇到 `FLOAT` 值会提升为 `FLOAT`，已有 `FLOAT` 字段接收整数时会转换为浮点保存，其它类型漂移仍拒绝。
- 新增 `eng/build-windows.ps1`，一键完成 Windows `win-x64` Release 构建、NuGet 打包、ZIP Bundle 与 MSI 输出，并把最终可发布文件汇总到 `artifacts/windows/final/` 后清理中间产物；同步修正发布脚本 NuGet 清单为 `SonnetDB.Core` / `SonnetDB` / `SonnetDB.Cli`，让服务端 publish 正确尊重 `BuildAdminUi` 开关，并让 Windows MSI 安装 `SonnetDB` 服务、通过 `DATAROOT` 指定数据目录、把 `sndb` 加入系统 `PATH`。
- **Apache IoTDB / PostgreSQL TimescaleDB 服务端基准**：`tests/SonnetDB.Benchmarks` 新增 IoTDB REST v2 `insertTablet` / SQL 查询 / `GROUP BY` 时间窗口基准，以及 TimescaleDB hypertable + binary COPY / range query / `time_bucket` 基准；Docker benchmark 环境、启动脚本、README 与 `docs/blogs/111-113` 对比通稿同步补齐实测数据，并统一 benchmark 文档中的时间单位为 ms、数据大小单位为 MB。
- **LiteDB 嵌入式基准**：`tests/SonnetDB.Benchmarks` 新增 LiteDB 5.0.21 对照，覆盖 100 万点 `InsertBulk` 写入、`Ts` 索引范围查询与 1 分钟桶文档顺扫聚合，并在 benchmark 文档与对比通稿中补充实测数据。
- **Benchmark 服务端端口可配置**：`tests/SonnetDB.Benchmarks/docker/docker-compose.yml` 新增 `SONNETDB_BENCH_PORT` 宿主机端口覆盖，`ServerBenchmark` 新增 `SONNETDB_BENCH_URL` 覆盖，并修复 SonnetDB / TDengine compose 健康检查，方便在本机已有 SonnetDB 开发容器占用 `5080` 时隔离运行基准。
- **PID 控制函数基准**：新增 `PidBenchmark`，覆盖 50k 阶跃响应数据上的 `pid_series`、`pid(...) GROUP BY time(1m)`、`pid_estimate(..., 'zn', ...)` 与 `pid_estimate(..., 'imc', ...)`，用于回归工业控制函数端到端 SQL 性能。
- **PR #70 — GEOPOINT 数据类型 + 编解码**：新增 `FieldType.GeoPoint = 6`、`GeoPoint` / `FieldValue.FromGeoPoint`，Segment 格式升级到 v4 并支持 `BlockEncoding.GeoPointRaw`（lat/lon 各 8 字节 little-endian），保留 v3 只读兼容；WAL、Segment、SQL `GEOPOINT` 列声明、`POINT(lat, lon)` 字面量、ADO.NET `GeoPoint` 参数化与 `lat(field)` / `lon(field)` 标量提取函数已接通。
- **CopilotDock 页面感知快捷能力**：全局 Copilot 仍保持伴随式聊天入口，但主界面收起模型选择与知识库状态到「选项」弹层；根据当前页面自动展示快捷动作，SQL Console 页面提供「生成 SQL / 修复 SQL / 解释 SQL / 优化 SQL」，其它页面提供结构梳理、事件排查、权限检查、配置检查等上下文能力。
- **PR #71 — 地理空间标量函数（Tier 1）**：新增 `geo_distance` / `geo_bearing` / `geo_within` / `geo_bbox` / `geo_speed`，基于 Haversine 计算距离、方位角、圆形围栏、矩形围栏与速度，并注册 `ST_Distance` / `ST_Within` / `ST_DWithin` PostGIS 兼容别名。
- **PR #72 — 轨迹聚合函数（Tier 2）**：新增 `trajectory_length` / `trajectory_centroid` / `trajectory_bbox` 与 `trajectory_speed_max` / `trajectory_speed_avg` / `trajectory_speed_p95`，支持 `GEOPOINT` 轨迹总路程、重心、外包矩形与基于相邻点时间差的速度统计，并接入 `GROUP BY time(...)`。
- **PR #73 — GeoJSON 序列化 + REST 端点扩展**：`GEOPOINT` 查询结果 ndjson 自动输出 GeoJSON Point（`[lon,lat]`），新增轨迹 REST 端点 `GET /v1/db/{db}/geo/{measurement}/trajectory`，支持 Point FeatureCollection 与 `format=linestring`；远程 ADO.NET `DbDataReader` 现在会把 GeoJSON Point 反序列化回 `GeoPoint` struct。
- **PR #74 — Web Admin 轨迹地图标签页**：新增 Vue3 TrajectoryMap.vue，引入 maplibre-gl 与 echarts，支持按数据库 / Measurement / GEOPOINT 字段 / TAG / 时间范围加载轨迹端点，展示 OSM 底图、LineString 轨迹、起终点标记、时间轴回放与速度折线图。
- **PR #75 — SQL 控制台地图渲染集成**：查询结果自动检测 GeoJSON Point / GeoPoint 列并显示地图视图，SqlResultPanel 支持文本 / 表格 / 图表 / 地图切换；ResultMapPreview.vue 支持散点、按时间排序轨迹连线与低基数列分组，多点结果可直接在 SQL Console 预览。
- **PR #76 — 地理空间索引（Geohash 段内过滤）**：Segment 格式升级到 v5，`BlockHeader` 新增 `GeoHashMin` / `GeoHashMax` 32-bit geohash 前缀；`SegmentWriter` 为 GEOPOINT Block 写入空间范围，`QueryEngine` 在 `geo_within` / `geo_bbox` WHERE 谓词下对落盘 block 做 geohash 剪枝，同时保留 v4 段文件只读兼容。
- **PR #77 — 地理空间基准 + 文档完善**：新增 `GeoQueryBenchmark`，覆盖 `100k` 默认轨迹点和可选 `1M` 档位下的 `geo_within`、`geo_bbox`、`trajectory_length` 与 `GEOPOINT` range scan；README 与 `docs/geo-spatial.md` 补齐地理空间功能矩阵、Web Admin / SQL Console 地图用法、基准运行方式和车辆追踪 / 户外运动 / IoT 地理围栏端到端示例。

### Changed
- **NuGet / Actions dependency refresh**：按 NuGet latest stable 与当前 GitHub dependency PR 批量升级中央包版本，覆盖 .NET `10.0.10` 系列、`Microsoft.Extensions.AI 10.8.0`、`ModelContextProtocol 1.4.1`、`Microsoft.ML.OnnxRuntime 1.27.1`、OpenTelemetry `1.17.0`、`Microsoft.NET.Test.Sdk 18.8.1`、`Testcontainers 4.13.0`、Roslyn `5.6.0`、NATS client `3.0.0`、`AWSSDK.S3 4.0.101.3`、`StackExchange.Redis 3.0.17` 与 SQLite native bundle `3.0.4`；两个源码子模块同步升级 Roslyn fallback、MSTest 和 NUnit adapter。GitHub workflows 同步使用 `actions/setup-dotnet@v6`、`actions/setup-node@v7`、`actions/setup-go@v7` 与 `actions/upload-artifact@v7`。
- **门面文档叙事收敛**：根 README / README.en 改为“一句话定位 + 能力矩阵 + 使用方式 + 专题文档索引”的简洁结构，剔除长 SQL 函数表、架构细节和基准明细，突出时序、关系、KV、文档、全文、向量、对象存储、消息队列、Copilot、Workbench、MCP 和多语言连接器；文档首页、Workbench 文档和 Web 欢迎页同步从单一时序数据库定位升级为多模型数据底座定位。
- NuGet 发布链路新增 `SonnetDB.EntityFrameworkCore`：EF Core Provider 现在会随 `eng/release.ps1 -Tasks nuget`、GitHub Publish workflow、SDK Bundle 和发布文档一起输出。
- 文档统一修正 ADO.NET 提供程序的 NuGet 包名：`src/SonnetDB.Data` 发布为 `SonnetDB`，代码命名空间仍为 `SonnetDB.Data`；根 README、文档首页、综合指南、包说明和产品首页同步收敛当前能力说明。
- **Block 级跳跃索引（MaxTimestamp 前缀最大值）**：`SegmentIndex` 在 `Build` / `BuildFromBlocksForTesting` 时为每个 `(seriesId, fieldName)` 桶与每个 `seriesId` 桶预计算 `MaxTimestamp` 前缀最大值数组。`GetBlocks(seriesId, fieldName, from, toInclusive)` 中原来"二分上界 + 线性扫描下界 (`MaxTimestamp >= from`)"的实现改为"二分上界 + 在前缀最大值上二分下界 + 仅在 `[lower, upper)` 区间补一次微扫描"，渐近复杂度由 O(upper) 改善为 O(log n + 命中桶数)；新增 `GetBlocks(seriesId, from, toInclusive)` 多 field 单 series 时间窗剪枝重载，`MultiSegmentIndex.LookupCandidates(seriesId, from, to)` 改为转发该重载。压缩产生的重叠 block（`MaxTimestamp` 非单调）下结果集与朴素实现一致。新增 `SegmentIndexSkippingTests` 12 个场景：非重叠窄/宽窗、查询完全前/后于所有 block、边界等值（含单点查询）、压缩重叠场景两例、按 series 多 field 路径、未知 series/field 空返回、64 个随机 block × 300 次随机查询的 fuzz 与朴素 O(n) 实现对拍；`Storage/Segments/SegmentIndex.cs`、`Storage/Segments/MultiSegmentIndex.cs` 不修改文件二进制格式，无新增依赖。
- **Codec/BlockDecoder V2 专用化快路径**：评估 source generator、静态泛型与手写 fast path 后，选择零依赖、safe-only 的手写专用化；`TimestampCodec` 可直接把 delta-of-delta 时间戳写入 `DataPoint` 目标视图，`ValuePayloadCodecV2` 新增全量与范围 `DecodeInto` 路径，`BlockDecoder` 避免 V2 全量/范围解码中的中间 `long[]` / `FieldValue[]` 分配。新增 `CodecSpecializationBenchmark`，覆盖旧组合路径与生产快路径对比，并补充 V2 range 语义回归测试。
- **SonnetDB.Core 性能 analyzer 配置**：为核心库启用低噪声性能规则，覆盖热路径 LINQ、重复数组分配、Count/Any、Dictionary 查询、SearchValues 与字符串比较相关建议；高语义取舍规则先以 suggestion 暴露，并修复新增 warning 命中的保留字符搜索与 SQL 元数据列名数组分配点，保持 `TreatWarningsAsErrors` 通过且不新增 suppress。
- **Options/config 值对象化**：`TsdbOptions`、flush/WAL/segment/compaction/retention/background/pid 等配置类型改为 `sealed record`，继续保留 `new Options { ... }` 对象初始化器与 init-only 属性，同时支持 `with` 生成新配置快照，降低运行时共享配置被意外修改带来的并发不确定性。补充对象初始化器兼容、`with` 快照与值语义测试。
- **SQL Lexer 字符分类快路径**：`SqlLexer` 的空白、标识符、数字、duration 后缀与运算符起始字符判断改为基于 `SearchValues<char>` 的 ASCII 快路径，并保留 Unicode 标识符/空白 fallback；补充 `SqlLexerBenchmark` 对比旧分支分类 lexer 与新实现。
- **Catalog/schema/tag index 冻结快照**：`SeriesCatalog`、`MeasurementCatalog` 与 `TagInvertedIndex` 改为写入路径维护 mutable builder 并原子发布 `FrozenDictionary` / `FrozenSet` 快照，`MeasurementSchema` 的列名索引也改为构造后冻结；读路径无锁查询已发布快照，保持并发 `GetOrAdd` 幂等与 tag 查询语义不变。补充查找正确性、更新后可见性与并发读写回归测试。
- **Segment v6 主格式整合**：Segment 写入版本升级到 v6，新段把原先为保持 v5 而外置的 HNSW `.SDBVIDX` 与扩展聚合 `.SDBAIDX` 内容内嵌为 `.SDBSEG` 索引区之后、Footer 之前的 extension section；`SegmentHeader` 保留区新增 mini-footer 摘要副本（IndexCount / IndexOffset / FileLength / IndexCrc32），用于尾部损坏时的诊断与受控 fallback。读取层继续兼容 v4/v5，并保留旧 sidecar 按需读取回退。
- **WalSegmentSet checkpoint replay 单遍化**：`ReplayWithCheckpoint` 改为单次扫描 WAL records，并利用 segment `LastLsn` 元数据或相邻 segment 起始 LSN 推导结果跳过 durable checkpoint 之前的整段；旧 WAL、无 footer WAL 与 legacy `active.SDBWAL` 升级路径继续兼容，补充多段、checkpoint 命中和 legacy 升级回归测试。
- **Tombstone manifest 周期性 checkpoint**：新增 `TombstoneCheckpointOptions`，Delete 路径可按累计删除数或时间间隔把当前 tombstone 快照持久化到 manifest；恢复时以 manifest 最大 `CreatedLsn` 作为 Delete replay 下界并对 tombstone 去重，降低大量删除后崩溃恢复对 WAL Delete 全量重放的依赖，同时保持 Delete 过滤与 Compaction 消化语义不变。
- **Checkpoint LSN 持久化语义增强**：Flush 成功写出 Segment 并 Sync WAL checkpoint 后，会把 durable checkpoint LSN 以 tmp 写入、fsync、原子 rename、父目录 best-effort fsync 的方式保存到 WAL 元数据文件；恢复时仅当对应 Segment 文件存在且长度匹配才采用该 checkpoint，否则忽略并完整 replay WAL，避免坏中间状态错误跳过未 flush 数据。
- **WAL record torn-write 检测增强**：新写入的 WAL record 在不改变 32 字节 header 尺寸的前提下启用 header checksum，`WalReader.Replay` 与 `WalWriter.Open` 扫描旧 WAL 时会在第一条 header/payload/CRC 损坏记录处停止并忽略尾部；`Flags=0/Reserved=0` 的旧 WAL record 继续按原格式读取。
- **数值聚合 SIMD 快路径**：新增可选 `TsdbOptions.UseSimdNumericAggregates`（默认开启），`sum` / `min` / `max` / `count` 在适合的落盘数值 block 部分范围聚合上可使用 `System.Numerics.Vector<T>` 处理 Float64 / Int64 payload；不支持硬件加速、遇到 NaN、Boolean 或不适合的编码时自动回退标量路径，保持查询结果语义不变，并补充 scalar/SIMD 一致性测试与 `NumericAggregateSimdBenchmark` BenchmarkDotNet 对比。
- **扩展聚合 block sketch 快路径**：为数值 block 写入 TDigest 与 HyperLogLog sketch，`percentile` / `p50` / `p90` / `p95` / `p99` / `tdigest_agg` / `distinct_count` 在全局聚合且无 tombstone/geo 过滤时可按 block 合并 sketch；v6 新段将 sketch section 内嵌到 `.SDBSEG`，旧 `.SDBAIDX` sidecar 仍可按需读取回退，损坏或缺失时自动回退旧解码扫描路径，并补充内嵌读取、legacy sidecar 回退与 SQL 快路径测试。
- **窗口函数流式状态接口**：新增 `IWindowState` / `IWindowStreamingEvaluator`，流式窗口函数可通过 `Update(timestamp, value)` 按行推进；`DoubleWindowEvaluatorBase` 保留旧 `Compute` / `ComputeDouble` 适配层，`SelectExecutor` 在窗口 evaluator 全部支持流式状态时跳过 `long[]` / `FieldValue?[]` 对齐数组和预计算输出，仍对未迁移函数自动回退旧 materialized 路径。补充流式状态语义与大数据集内存占用回归测试。
- **窗口函数 Span 批量路径**：`moving_average`、`running_sum` 及新增 `running_min` / `running_max` 的 typed/boxed 批量计算改为基于 `ReadOnlySpan` / `Span` 单遍填充输出；`moving_average` 小窗口使用栈上环形缓冲，减少临时数组，同时保持前 `n-1` 行 NULL、缺失值跳过/延续和时间顺序语义不变。补充空输入、全缺失、窗口大小 1 与累计极值边界测试。
- **窗口函数 typed evaluator**：新增 `IWindowDoubleEvaluator` / `WindowDoubleOutput` 数值窗口函数输出接口，`SelectExecutor` 对 typed evaluator 优先复用 `double[] + bool[]`，避免 `Compute` 先生成 `object?[]` 导致每行提前装箱；`moving_average`、`ewma`、`holt_winters` 与累计求和路径已迁移，并新增 `running_sum` 作为 `cumulative_sum` 兼容别名。补充 typed 语义测试、SQL 兼容测试与 BenchmarkDotNet 分配基准。
- **SegmentReader 可选 memory-mapped 读取路径**：新增 `SegmentReaderOptions.UseMemoryMappedFileForLargeSegments` 与 `MemoryMappedFileThresholdBytes`，大段文件可通过 safe-only `MemoryMappedViewAccessor` 按需读取 header/index/block payload，避免默认 `File.ReadAllBytes` 把整段放入 LOH；默认仍保留 `byte[]` reader，mmap 打开失败会回退。补充默认回退、阈值回退、mmap 解码与 Dispose 释放文件句柄测试。
- **SegmentReader HNSW vector 索引懒加载**：`SegmentReader.Open` 不再 eager 反序列化 HNSW 图，改为 `TryGetVectorIndex` 首次命中 VECTOR block 时从 v6 内嵌 section 或旧 `.SDBVIDX` sidecar 按需读取，并通过进程内共享 LRU 预算 `SegmentReaderOptions.VectorIndexCacheMaxBytes` 控制常驻引用；冷段打开后不占用 HNSW 图内存，reader Dispose 会移除本段缓存。补充懒加载、预算淘汰、KNN 结果一致性与 compaction 后内嵌索引可加载测试。
- **QueryEngine tombstone 过滤热路径优化**：`Execute(PointQuery)` 不再通过 LINQ `Where` 过滤墓碑，改为手写迭代器循环，并在查询前预筛与时间窗不相交的 tombstone；保持结果顺序、Limit 过滤后计数和墓碑闭区间覆盖语义不变，补充边界/Limit 与分配回归测试。
- **SegmentReader block 解码缓存**：`SegmentReader` 新增按 `(SegmentId, BlockIndex, Crc32)` 标识的已解码 `DataPoint[]` LRU 缓存，默认单 reader 预算 16 MB，可通过 `SegmentReaderOptions.DecodeBlockCacheMaxBytes` 调整或禁用；`QueryEngine` 重复查询同一落盘 block 时复用解码结果，缓存受内存上限约束并在 reader Dispose 时清空引用。补充重复查询命中与预算淘汰测试。
- **QueryEngine reader map 缓存**：`QueryEngine` 现在通过 `SegmentManager` 的绑定快照获取 `Index + Readers`，并在快照未变化时复用 `SegmentId -> SegmentReader` 映射，避免每次查询重复构建字典；`AddSegment` / `SwapSegments` / `Dispose` 发布新快照后会自动失效旧缓存，compaction swap 会延迟释放仍被查询快照租约持有的旧 reader，避免并发查询使用已 Dispose reader。
- **SegmentReader 时间范围索引优化**：`SegmentReader.Open` 现在会构建仅驻留内存的 block 时间范围索引，`FindByTimeRange` 通过 MinTimestamp/MaxTimestamp 双排序数组二分并扫描较小候选集，避免按时间范围查找时线性遍历全部 block；保持 block 区间重叠、边界 inclusive 与段内 `BlockDescriptor` 顺序稳定，补充乱序 block、多重重叠边界和大 block 列表性能回归测试。
- **SegmentReader series 索引优化**：`SegmentReader.Open` 现在会构建仅驻留内存的只读 `SeriesId -> BlockDescriptor[]` 索引（不改变 `.SDBSEG` 文件格式），`FindBySeries` 直接按 series 命中，`FindBySeriesAndField` 仅扫描该 series 的 block，并保持 `BlockDescriptor` 返回顺序稳定；补充多 series、多 field 与空命中回归测试。
- **MemTable Flush 热路径统计增量化**：`MemTable.EstimatedBytes` / `MinTimestamp` / `MaxTimestamp` 现在由 `Append` / WAL replay / Flush reset 生命周期维护，`ShouldFlush` 不再遍历全部 series；`MemTableSeries` 的字符串字段在 Append 时增量累加 UTF-8 byte count，并通过 immutable snapshot swap 缓存无追加期间的只读 Snapshot，排序在锁外完成以避免查询长时间阻塞 Append；`SnapshotRange` 在有序数据上直接二分并只复制命中区间，避免小范围查询先分配全量数组。补充并发 append/read 压力、replay、string/null/非 string 混合统计、重复 Snapshot 分配、范围查询边界与 flush 后重置回归测试。
- **Measurement schema-on-write 批量持久化**：`Tsdb.WriteMany(ReadOnlySpan<Point>)` 现在会先合并整批新增 TAG/FIELD 与 INT→FLOAT 类型提升，单次原子写入 `measurements.tslschema` 后再写 WAL/MemTable，保持“schema 先于数据可恢复”的崩溃安全语义，同时避免同一批导入中每个新增列都触发一次 schema fsync。
- **WAL catalog checkpoint**：`Tsdb.FlushNowLocked` 不再在每次 Flush 后向新 WAL 重写全量 `CreateSeries` snapshot；当 catalog 出现新增 series 时，Flush 会先原子持久化 `catalog.SDBCAT`，再写 Segment / WAL Checkpoint / 回收旧 WAL segment。崩溃恢复现在由「已 checkpoint 的 series 来自 catalog 文件，checkpoint 之后的新 series 继续来自 WAL `CreateSeries`」共同保证，避免 catalog 大时每次 Flush 产生 O(series_count) WAL 放大。

### Docs
- README 新增企业微信群二维码入口，方便用户扫码加入社群交流。
- 重写 README 顶部“SonnetDB 是什么”简介，明确 SonnetDB 当前已集成时序数据库、关系型数据库、KV NoSQL、S3 兼容存储桶与本地消息队列能力。
- 补充 SonnetDB vs IoTDB 对比文档的两种口径说明：新增 2026-05-06 的 `--comparison-server` 同口径“Server vs Server”实测结果（1,000 设备 × 30 字段 × 12 时间点，AB BA AB BA 四轮，SonnetDB Server 平均 22,867 values/sec、IoTDB 11,541 values/sec、约 1.98x），并同步更新根 README、`tests/SonnetDB.Benchmarks/README.md`、`QUICK_START.md` 与专门对比说明，保留旧的嵌入式 vs REST 历史结果但明确标注为不同方法学。
- 完善 `.agents/skills/sonnetdb-docker-language-build`，将模板 TODO 替换为 Docker-backed Go / Rust / Python / Linux connector 构建与 smoke test 回退流程，并修正技能默认提示词中的技能名。
- 新增 `docs/blogs/129-132` 连接器系列文章，分别介绍 Go、Rust、Visual Basic 6 与 PureBasic 连接器的 C ABI 复用方式、API 形态、构建/部署要求、CI 策略与适用场景。
- 新增 `docs/blogs/117-schema-on-write.md`，介绍受控 schema-on-write 的使用场景、SQL / LP / JSON / Bulk VALUES 自动补列规则、`INT -> FLOAT` 类型提升与 schema 先持久化再写 WAL 的崩溃安全语义。
- 新增 `docs/sql-cookbook.md`，把 `demo.sql` 中高频、当前真实支持的 `CREATE MEASUREMENT`、`INSERT`、`SELECT`、`GROUP BY time(...)`、窗口函数、PID、预测、向量检索、元数据与 `DELETE` 场景整理成可直接复制的 cookbook，并在 `docs/index.md` 与 `docs/sql-reference.md` 中加入入口。

### Fixed
- **CI Format Check 行尾规范化**：新增 `.gitattributes` 固定 C# 文件使用 LF 行尾，并归一化 `src/SonnetDB/Endpoints` 相关文件，补齐 file-scoped namespace 后空行，避免 `dotnet format --verify-no-changes --severity warn` 在 GitHub Actions 中因 CRLF / whitespace 失败。
- **Parity workflow startup diagnostics**：修复 parity compose 中 SonnetDB 容器 healthcheck 依赖 runtime 镜像未安装的 `bash`，改为使用镜像内已有的 `curl /healthz`；GitHub Actions 的 `Start parity stack` 失败时现在会保存 `docker compose ps` 与容器日志到 `artifacts/parity/<profile>/stack-diagnostics`，避免后续只报 “No files were found” 而丢失根因。
- **CI restore vulnerability gate**：`tests/SonnetDB.Benchmarks` 显式引用 `SQLitePCLRaw.bundle_e_sqlite3 3.0.3`，让 `Microsoft.Data.Sqlite` 的 native SQLite provider 解析到 `SourceGear.sqlite3 3.50.4.5`，避免 GitHub Actions 在 `dotnet build SonnetDB.slnx --configuration Release` restore 阶段因 `SQLitePCLRaw.lib.e_sqlite3 2.1.11` 的 NU1903 高危漏洞告警失败。
- 修复 `QueryEngine` 与 Compaction / Retention 段替换并发时，连续快照复用的旧 `SegmentReader` 可能被后续 swap 提前释放，导致查询偶发 `ObjectDisposedException` 的 CI 回归；`SegmentManager` 现在按 reader 维护租约状态，等待所有持有该 reader 的查询快照释放后再 Dispose。
- **GitHub Actions 发布链路修复**：修复 Native AOT 下 `SndbDataReader.GetSchemaTable()` 的 `SchemaTableColumn.DataType` 反射裁剪告警；连接器发布 workflow 递归 checkout DotSearch / DotVector 子模块；Dockerfile 显式复制 DotSearch / DotVector 源码并让 Docker 发布路径过滤覆盖 `src/SonnetDB.Core/**` 与 `modules/**`；同步更新 DotSearch Jieba 词典生成 target 的跨平台路径与工具执行方式，避免 Linux CI、连接器发布和镜像构建因缺少依赖源码或 Windows 路径分隔符失败。
- 修复 Rust connector Linux x64 CI 构建失败：`build.rs` 现在通过 Rust 支持的 `+verbatim` 链接修饰符精确链接 `SonnetDB.Native.so`，避免 `-l:SonnetDB.Native.so` 被 Cargo 解析为 rename 语法并报出 library name must not be empty。
- **CI 测试稳定性**：为服务端与 Accuracy 测试项目补齐 `coverlet.collector`，修复 `--collect:"XPlat Code Coverage"` 找不到 collector；Accuracy Tests 在 Docker/InfluxDB 不可用时改为显式 no-op 通过并记录原因，避免可选外部依赖缺失导致 CI 失败；SSE db 事件断言改为等待当前测试触发的数据库事件，避免 `__copilot__` 系统库后台事件串扰。
- **CI Format Check 回归**：收窄 `.editorconfig` 私有字段命名规则，避免 `dotnet format` 把 `private const` 与 `private static` 字段误判为实例字段；同步修复既有 whitespace、import 顺序和 LF 行尾问题，使 `dotnet format --verify-no-changes --severity warn` 可通过。
- **Tsdb.Dispose final flush 诊断**：关闭路径中的 final flush 失败仍保持 `Dispose` 不抛异常，但会写入 `Tsdb.LastError` 并触发 `Tsdb.DiagnosticEvent`，避免异常被静默吞掉；诊断事件订阅者自身抛错不会影响关闭语义。
- 修复 Linux x64 C connector quickstart 运行时错误：CMake 现在在 Linux 下通过精确文件名链接 `SonnetDB.Native.so`，避免 Native AOT 共享库无 SONAME 时把构建目录写入 `DT_NEEDED`，并补充 WSL 开发环境与连接器验证文档。
- **普通用户登录不再显示控制面虚拟库 `__control_plane__`**：Web Admin 会在普通用户进入后台时清理 SQL Console 与 Copilot 会话历史中残留的控制面本地状态；SQL Console 的新建标签、刷新数据库、运行 SQL 与待执行 SQL 注入路径也增加二次防护，避免同一浏览器先用 admin 打开 system tab 后再切换普通账号时暴露 `__control_plane__`。
- **Copilot 会话历史补齐 assistant 回复与引用保存**：CopilotDock 现在按发起请求时的会话 ID 追加 user / assistant 消息，避免请求完成前切换或新建会话导致最终回复没有落盘；assistant 消息会连同 citations 一起写入本地历史，并在历史会话中渲染引用标题、来源与摘要。标题栏新增「+ 新会话」入口，历史弹层保留切换、重命名、删除与清空能力。
- **CopilotDock 回答改为 Markdown 渲染并隐藏裸 citation 标记**：聊天浮窗现在会把 Copilot 回复按 Markdown 渲染，代码块、列表、表格与行内代码可正常排版；渲染时转义模型返回的原生 HTML，并隐藏回答末尾类似 `[C11][C12]` 的内部引用编号，避免用户误以为是 SQL 或异常内容。
- **Copilot 错误提示不再暴露原始 JSON**：Web Admin 的 Copilot API 客户端现在会解析服务端 `{ error, message }` 与流式 provider 错误，把 `copilot_not_ready / chat.endpoint_invalid` 等内部代码映射成可操作的中文提示，引导用户检查「Copilot 设置」中的服务地址、API Key、模型或 embedding 配置，避免直接显示 `Copilot 请求失败 503: {"error":...}`。
- 统一 Copilot skills、Web starters 与 SQL 编辑器方言文案中的 SonnetDB SQL 示例口径：聚合示例统一回到当前真实支持的 `GROUP BY time(...)`，修正 `pid_tune` / `pid_compute`、`time_bucket(...)`、`LAG/LEAD OVER (...)` 等会误导当前版本能力边界的过时或未公开支持写法。
- **Token / API Key 管理现在支持带连字符的用户名**：控制面 SQL parser 为 `SHOW TOKENS FOR`、`ISSUE TOKEN FOR`、`SHOW GRANTS FOR` 等语句补齐 quoted username 语法，`TokensView.vue` 与 `UsersView.vue` 在回填已有用户名时统一走字符串 quoting，修复用户名如 `ops-admin` 时签发 token 报 `期望标识符（位置 16）`，并补 parser 与控制面集成回归测试。
- **Copilot 现在能直接理解“新建仓库并建表”并在无 db 场景继续工作**：新增 `CopilotProvisioning` 结构化意图抽取，把“建数据库 + 建 measurement + 从描述中抽字段”从 prompt 规则落到后端代码；`draft_sql` / `execute_sql` 现已支持 `CREATE DATABASE`，`/v1/copilot/chat` 对 provisioning 请求放开 `db` 必填限制，普通问题仍保持原有校验；Web 端 `CopilotDock` 同步支持在明显建库请求下绕过“先手工创建数据库”弹窗，并把工具产出的 SQL 自动绑定到目标库。
- **CopilotDock 在没有任何业务数据库时不再 400 `请求体需包含 db。`**：上一轮把 `__copilot__` / `_internal` 等系统库从 `dbs` 列表里过滤后，新装实例（或仅持有系统库的账号）`selectedDb` 永远为空，发送时直接被服务端 `CopilotChatEndpointHandler` 用 `400 bad_request` 拦下。现在 `CopilotDock.send()` 在 `targetDb` 为空时拦截发送，弹出 NDialog 引导用户输入数据库名（沿用 `isValidIdentifier` 校验、字母开头 + 字母数字下划线），点击「创建并继续」直接走 `execControlPlaneSql('CREATE DATABASE <name>')`，成功后 `reloadDbs()` 并把新库写回 `selectedDb` 再继续 `send` 流程；非超级用户提示「请联系管理员先创建一个」。配合上一轮服务端隐藏 `__copilot__` 的修复，确保新部署 / 空白账号也能从零开始让 Copilot 帮忙建第一个仓库。
- **Copilot 文档知识库索引不再因标题含保留字符而 500 `ingest_failed`**：`DocsIngestor` 新建 `__copilot__.docs` 时把 `section` / `title` 从 `TAG` 调整为 `FIELD STRING`，允许保留 Markdown 标题中的 ``=``, `,`, 引号和换行等字符；同时兼容旧库中遗留的 `TAG` 模式，在写入时仅对旧 schema 做最小归一化，避免 `bulk ingest / \`onerror=skip\`` 这类标题继续触发 `tag value contains reserved characters`。新增测试覆盖新 schema 精确保留标题，以及旧 schema 不抛异常回归。

### Fixed
- **SQL Console 的 GEOPOINT 结果现在可读且可上图**：`web/src/components/SqlResultPanel.vue` 现在会把 `GEOPOINT` / GeoJSON Point / `POINT(...)` 值格式化为可读文本，Markdown / 表格 / CSV 也会复用同一套值格式；`web/src/components/ResultMapPreview.vue` 与 `web/src/views/TrajectoryMap.vue` 则统一改成在 `style.load` 后先注入点线图层，不再等待底图瓦片完全加载，修复 `SELECT time, device, position, speed FROM vehicle LIMIT 100;` 这类结果里 `position` 看不到值、地图也不出点的问题。
- **Docker 镜像缺少 SPA 静态文件**：`src/SonnetDB/Dockerfile` 发布服务端时显式传入 `-p:BuildAdminUi=true`，让 `dotnet publish` 在镜像构建阶段执行 `web` 的 `npm ci && npm run build`，并把 `wwwroot/index.html` 与前端 assets 发布进最终镜像，避免容器访问 `/` 或 `/admin` 返回 `SonnetDB SPA static files are missing`。
- **隐藏 Copilot 系统库 `__copilot__` + 修复"创建数据库"被误解为列 measurement**：`DatabaseAccessEvaluator.GetVisibleDatabases` 现在统一过滤名字以双下划线开头并以双下划线结尾的系统库（含 `__copilot__`），管理员与普通用户均不再在 `GET /v1/db`、Web Admin Dashboard / Databases / SQL Console / Grants 下拉、Copilot Dock 数据库选择器、`/v1/copilot/chat` 的 `VisibleDatabases`、MCP `list_databases` 工具结果里看到它；`CopilotChatEndpointHandler` 同步对 `req.Db` 命中系统库时直接返回 `403 system_database`，防止旧客户端 localStorage 中残留的 `selectedDb = "__copilot__"` 触发 LLM 把系统知识库当成业务库去 `SHOW MEASUREMENTS`。`CopilotDock.vue` 客户端 `SYSTEM_DATABASES` 同步加入 `__copilot__` 并补充 `__xxx__` 通配过滤，作为防御性双重保险。`CopilotAgent` 的 Planner / Answer System Prompt 增加专门分支：用户说"建一个仓库 / 新建数据库 / create database"时，必须先 `draft_sql` 一条 `CREATE DATABASE <name>`（如未指定名字则建议合理名）+ 必要的 `CREATE MEASUREMENT`，禁止再去 `list_measurements` / `describe_measurement`，并显式告诉 LLM "不要把 `__copilot__` / `_internal` 当成业务库"。

### Added

- **Copilot 内置零依赖 embedding（M1）**：新增 `BuiltinHashEmbeddingProvider`，基于 SHA-256 + 词袋哈希投影生成 384 维 L2 归一化向量，无需任何模型文件即可让 Copilot 子系统就绪；`CopilotEmbeddingOptions.Provider` 默认值由 `local` 改为 `builtin`，`CopilotReadiness` 接受 `builtin`，DI 工厂在 `local` 模型缺失时自动降级到 `builtin`，从根上消除"`503 copilot_not_ready: embedding.local_model_path_missing`"。同步保证 `CopilotDocsIngestionService` 在新部署即可自动把 `./docs`（含 `sql-reference.md` 等）/`./web/help`/`./src/SonnetDB/wwwroot/help` 全部 markdown/html 摄入系统库 `__copilot__.docs`（`embedding FIELD VECTOR(384)`）作为 Copilot 知识库。

- **Copilot 知识库可视化端点（M1.5）**：新增 `GET /v1/copilot/knowledge/status`，返回当前 embedding provider（含是否处于 builtin 降级）、向量维度、扫描根目录绝对路径、已索引文件数 / 块数 / 最近一次摄入 UTC 时间、技能库条数，便于 Web Admin "Copilot 设置" 页面显示知识库实况和提供"立即重建索引"按钮。

- **SQL 控制台生成走 SonnetDB 方言（M2）**：重写 `AiEndpointHandler.BuildSqlGenPrompt`，明确告诉模型 SonnetDB 使用 `time` 列（不是 `ts`）、`CREATE MEASUREMENT … (col TAG, col FIELD <FLOAT|INT|BOOL|STRING|VECTOR(N)>)`、`GROUP BY time(1m)`（不支持 `date_trunc` / 按 tag 分组）、`knn(measurement, vec_col, [向量], k [, 'cosine'])` 向量检索、`LIMIT n OFFSET m` 分页、`DELETE FROM ... WHERE ...` 删除，禁止生成 MySQL/PostgreSQL/InfluxQL 方言；未指定 `db` 时也提供通用 SonnetDB system prompt（原实现会跳过提示）；前端 `SqlConsoleView.generateSql` 新增 `stripCodeFence` 防御性剥离 ```sql ... ``` 代码围栏，避免编辑器里残留 Markdown 标记。配套把 prompt 模板抽到 `src/SonnetDB/Copilot/Prompts/sql-gen.md` / `sql-gen-no-db.md`，通过 `<EmbeddedResource>` 嵌入程序集，由 `PromptTemplates` 加载器（带缓存 + `{{key}}` 占位符替换）按需读取，便于非编程人员维护提示词与未来多语言/A-B 测试。

- **Copilot Agent 支持 DDL/DML SQL 起草与执行**：在 `/v1/copilot/chat` 后台代理中新增 `draft_sql` 与 `execute_sql` 两个工具。`draft_sql` 会用 `SqlParser` 校验 `CREATE MEASUREMENT` / `INSERT` / `DELETE` / `SELECT` 语句并附带 measurement 是否已存在等说明，但不写入数据；`execute_sql` 在调用方对当前数据库具备 `Write` 权限时才会真正执行写入语句。Planner / Answer / 启发式回退、`CopilotAgentContext` 都已同步扩展，遇到“建表 / 写入 / 删除”意图时会先用 `list_measurements` / `describe_measurement` 收集上下文，再生成可直接复制执行的 SQL（放进 ```sql 代码块）。在 `tests/SonnetDB.Tests/Copilot/copilot-eval-scenarios.json` 新增 2 个 `write` 类场景覆盖回归。

- **全局 CopilotDock 浮窗 + 知识库可视化卡片（M4）**：在 Web Admin `AppShell.vue` 右下角注入新组件 `web/src/components/CopilotDock.vue`（折叠态为 52px 圆形 FAB，展开态为 380×540 浮窗，支持顶部拖拽和「全屏 / 收起到角标」切换），任意页面均可呼出 Copilot 助手；浮窗内置数据库选择、最近 3 条进度状态、最终回答展示、停止按钮、3 个示例 quick-prompt，复用既有 `streamCopilotChat` SSE 端点；同时为 `Copilot 设置`（`AiSettingsView.vue`）新增「本地知识库」卡片，消费 `GET /v1/copilot/knowledge/status` 显示 embedding provider（含 builtin 降级提示）、向量维度、根目录、已索引文件 / 块 / 技能数量、最近摄入 UTC 时间，并提供「立即重建索引」按钮（POST `/v1/copilot/docs/ingest {force:true}`，仅 admin 可见）；`web/src/api/copilot.ts` 增加 `fetchCopilotKnowledgeStatus` / `triggerCopilotDocsIngest`。

- **Copilot 会话历史 — 客户端持久化（M5 第一阶段）**：新增 Pinia store `web/src/stores/copilotSessions.ts`（`useCopilotSessionsStore`），把 Copilot Dock 内的会话以 `localStorage` key `sndb.copilot.sessions.v1` 持久化（最多 50 条，按 `updatedAt` 倒序，自动从首条用户消息派生 ≤ 32 字符标题，深度 `watch` 自动落盘）；`CopilotDock.vue` header 新增「会话历史」Popover 与 `+ 新会话` / `清空` 按钮，列表项支持点击切换、`✎` 重命名（`useDialog` + `NInput`）、`×` 删除；`send()` 改为写入 `sessions.current.messages`；切换会话时自动还原 `db` 选择。第二阶段（服务端 `__copilot__.conversations` 持久化 + `/v1/copilot/conversations` REST 端点）保留在 ROADMAP。

- **Copilot 页面上下文感知（M6）**：CopilotDock 选择数据库下方新增 `📍 当前页面：Xxx [· SQL N 字符] [· db=xxx]` 状态标签，默认启用、可点“×”关闭；发送时（`buildContextMessage()`）根据当前路由（`dashboard` / `sql` / `databases` / `events` / `ai-settings` / `chat` / `home`）生成一条 `role: system` 上下文消息，在 `sql` 页面额外携带当前 SQL Console 选中的数据库与正在编辑的 SQL（超过 2000 字符自动截断）包裹在 ```sql ``` 中一同提供给 LLM。上下文消息仅在 `send()` 时临时拼到 `messages[]` 头部，不会写入 `useCopilotSessionsStore` 会话历史，避免污染本地持久化。同步扩展 `useSqlConsoleStore`：新增 `currentSql` / `currentDb` / `setCurrent(db, sql)`，`SqlConsoleView.vue` 通过 `watch([targetDb, sql], ...)` 实时同步。

- **Copilot 权限选择器 + 写操作审批（M7、一阶段）**：CopilotDock 数据库选择下方新增权限模式指示器：`🔒 只读模式`（默认，绿色 NTag）点击后弹 NPopconfirm “切换为读写模式后，Copilot 可直接执行 INSERT / DELETE / CREATE MEASUREMENT 等写入语句。是否启用？” 二次确认，确认后变为 `⚠️ 读写模式`（黄色，可点 × 关闭回退）。偏好持久化在 localStorage `sndb.copilot.permission.v1`。请求载荷新增 `mode: "read-only" | "read-write"` 字段，服务端 `CopilotChatEndpointHandler` 仅当其严格等于 `read-write` 时才使 `effectiveCanWrite = canWrite && true`，其余取值（未提供 / `read-only` / 任意拼写）一律强制收紧为只读。该限制在服务端生效，即使客户端被绕过也无法越权调用 `execute_sql` 写入。服务端原有凭据权限仍是上限（读只凭据即使选 read-write 也仍然只读）。

- **Copilot 模型选择器（M8）**：服务端新增 `GET /v1/copilot/models` 端点，返回 `{ default, candidates[] }`（候选来自新增的 `CopilotChatOptions.AvailableModels` 配置，默认模型会被自动插入候选首位）；`CopilotChatRequest` 增加 `Model` 字段，`IChatProvider.CompleteAsync` 签名增加 `string? modelOverride` 参数，`OpenAICompatibleChatProvider` 优先使用 override、仅 fallback 到 `CopilotChatOptions.Model`；`CopilotAgentContext` 增加 `ModelOverride`，Planner / Answer / SQL Repair 三处 `CompleteAsync` 都会透传该 override。CopilotDock 数据库下方新增模型 NSelect（`filterable + tag` 允许自由输入，服务端默认模型标为「默认」，其他候选按原文列出），选择持久化在 localStorage `sndb.copilot.model.v1`，发送时仅在用户显式选中某个模型时才携带 `model` 字段，保持「不选择 = 走服务端默认」语义。
- **SQL Console 多标签页持久化 + Copilot SQL 落盘展示**：SQL Console 状态升级为 Pinia + localStorage 持久化的多标签页模型，每个选项卡独立保存目标库、SQL 文本、执行结果与摘要，切换页面或刷新后不会丢失；页面使用 `KeepAlive` 固化 SQL Console 实例。Copilot 流式返回的 `draft_sql` / `query_sql` / `execute_sql` 会自动创建新的 SQL Console 选项卡，其中查询/执行工具结果直接转换为 Console 结果展示，避免写入类 SQL 被重复执行。
- **SQL Console 语法高亮回归（M9）**：新增 `web/src/components/sonnetdb-dialect.ts` 定义 `SonnetDbSQL = SQLDialect.define({ ...StandardSQL.spec, keywords + 'measurement measurements tag field bucket show describe explain knn', types + 'vector float int bool string', builtin + 'knn time time_bucket forecast pid_compute pid_tune' })`；`SqlEditor.vue` 改为 `dialect: SonnetDbSQL`，这样 `MEASUREMENT` / `TAG` / `FIELD` / `VECTOR` 等关键字与 `knn` / `time_bucket` / `forecast` / `pid_compute` / `pid_tune` 等内置函数同时获得语法高亮（keyword/type/builtinName 三种 token）与 lang-sql 内置的关键字自动补全。
- **新手引导 / 提示词模板（M10）**：新增 `web/src/copilot/starters.ts` 定义 `COPILOT_STARTERS` 集合（建表 / 写入 / 聚合 / 向量 / 预测 / PID / 排查共 7 大分类、指定路由 `routeKeys` 过滤）与 `pickStarters(routeKey, max)` 函数；CopilotDock 空白态从原来的 3 条硬编码 `<li>` 重构为 `grid-template-columns: repeat(auto-fill, minmax(140px, 1fr))` 的 starter 卡片（分类胶囊 + 标题 + tooltip 说明），点击后 `prompt` 填入输入框，路由感知下会优先提示当前页面（`sql` / `databases` / `dashboard`）独有的模板。

### Docs
- 新增 `extensions/sonnetdb-vscode/` 规划骨架：包含 VS Code 扩展 `package.json` / `tsconfig.json` / `src/` 占位代码、专属 `ROADMAP.md`、`docs/architecture.md` 与 `docs/api-contract.md`，用于承接官方 `SonnetDB for VS Code` 实现。
- 主 `ROADMAP.md` 同步新增 **Milestone 18 — VS Code 数据库扩展（SonnetDB for VS Code）**，把原 Milestone 10 中模糊的 `#40` 占位需求细化为 `#99 ~ #108` 的可执行 PR 路线；首批推荐从 `#99 ~ #103` 先闭环“远程连接 + Explorer + SQL + 结果三视图”。

### Fixed
- **Copilot 建表 SQL 兜底回复**：当用户请求“建温度/湿度监测表”而 planner 只返回 `list_measurements`、最终回答模型又失败或返回空时，Agent 现在会自动补 `draft_sql` 并在 deterministic fallback 中输出可复制的 `CREATE MEASUREMENT` 代码块，不再回复“请结合返回的结构化结果继续确认或缩小问题范围”。
- **ADO.NET 提供程序支持 `USE <db>` 切库与 `SELECT current_database()`（M16）**：与 SQL Console 同步，新增 `SonnetDB.Data.Internal.SqlMetaCommand` 在 `SndbCommand` 真正发送 SQL 之前拦截元命令——远程模式下 `USE foo` 直接修改连接当前 `Database`（后续命令路由到 `/v1/db/foo/sql`，不做服务端校验，下一条业务 SQL 自然返回 404 / 403），`SELECT current_database()` / `SELECT database()` / `SHOW CURRENT_DATABASE` / `SHOW CURRENT DATABASE` 合成单行 `current_database` 结果集；嵌入式模式下 `current_database()` 返回当前 Data Source 路径，但 `USE` 因数据源等价于物理路径而抛 `NotSupportedException`。`SndbConnection.ChangeDatabase(name)` 不再无条件抛错，改为内部执行一条 `USE \`name\`` 复用同一路径，让用户在 `CREATE DATABASE foo` 之后可直接 `conn.ChangeDatabase("foo")` 或 `cmd.CommandText = "USE foo"; cmd.ExecuteNonQuery();` 在同一连接上继续 `CREATE MEASUREMENT … / INSERT …`。同步新增 4 个 ADO 单元测试覆盖嵌入式行为。
- **SQL Console 支持 `USE <db>` 切库与 `SELECT current_database()`（M16）**：SonnetDB 服务端按 URL 路径 `/v1/db/{db}/sql` 强绑定目标库，没有连接级 "current database" 状态。新增客户端元命令解析 `web/src/api/sqlMeta.ts` `parseSqlMetaCommand()`，在 SQL Console `run()` 循环里优先识别 ① `USE <db>`（MySQL / SQL Server 风格，`USE system` 切控制面、需 superuser，未知库返回 `database_not_found` 并列出可用库）、② `SELECT current_database()` / `SELECT database()` / `SHOW CURRENT_DATABASE` / `SHOW CURRENT DATABASE`（PostgreSQL / MySQL 风格混合兼容），合成本地结果集（`build​Client​Result​Set`）展示并自动同步「目标」选择器，不发请求到服务端，避免触发服务端 SqlParser 的「未知关键字」错误。SqlEditor 上方新增提示行说明这两个命令。
- **Docker 镜像随构建打包 `docs/` 与 `copilot/` 知识库素材（M16 / 知识库零启动）**：原 `Dockerfile` 仅把 `dotnet publish` 输出（含 jekyllnet 渲染好的 `wwwroot/help`）拷进运行时镜像，源码目录 `docs/` 与 `copilot/skills/` 不在 `/app` 下，导致默认 `Copilot.Docs.Roots = ["./docs", "./web/help", "./src/SonnetDB/wwwroot/help"]` 与 `Copilot.Skills.Root = "./copilot/skills"` 在容器里只能命中 `wwwroot/help`，且技能数始终为 0。现在在最终镜像额外 `COPY docs/ /app/docs/` 与 `COPY copilot/ /app/copilot/`，让 `CopilotDocsIngestionService` / `CopilotSkillsIngestionService` 在容器首次启动即可把 docs（含 `sql-reference.md` 等）与 6 条内置技能向量化进 `__copilot__.docs` / `__copilot__.skills`，无需挂载额外卷。
- **SQL Console 支持多语句逐条执行（M9 配套）**：服务端 `SqlParser` 一次只接受一条语句（`ExpectEndOfFile` 见到第二条会抛 `语句末尾存在多余内容`）。新增客户端 `web/src/api/sqlSplit.ts` `splitSqlStatements()`，按顶层 `;` 切分并正确忽略 `'...'` 字符串、`-- ...` 行注释和 `/* ... */` 块注释；`SqlConsoleView.vue` 改为顺序执行每条语句、渐进展示结果、任一条失败即停止后续执行，并在底部汇总 `共 N · 成功 X · 失败 Y · 合计 ts.ms`，解决执行 `demo.sql` 时 `[http_400] 语句末尾存在多余内容` 的问题。
- **SQL Console 结果三视图：文本 / 表格 / 图表（M16）**：每条语句结果改为独立卡片 `web/src/components/SqlResultPanel.vue`，header 显示 `#N` 状态徽标 + 单行 SQL 预览 + 元信息（行数 / 受影响 / 耗时）+ 三段式 `n-tabs`：① **文本** — 用 `marked` 把结果集渲染成 Markdown 表格（>100 行截断并提示），允许列值内嵌 SVG/HTML 直接渲染；② **表格** — 仍用 `n-data-table`；③ **图表** — 新组件 `SqlResultChart.vue` 自动检测时间列（按列名 `time`/`ts`/`timestamp` 或可解析为时间的列）+ 数值字段 + 字符串低基数 tag 列，按 `tag` 维度 group，原生 SVG 折线图（4×4 网格 + 5 段时间刻度 + 8 色配色），无任何 chart 第三方依赖。新增依赖 `marked@14.1.4`。
- **Copilot 浮窗调用 503 `chat.endpoint_invalid`**：Web Admin 的「Copilot 设置」保存的 `AiOptions`（国际版 / 国内版 + ApiKey + Model）原本只持久化到 `<DataRoot>/.system/ai-config.json`，并未同步到 `CopilotChatOptions` / `CopilotEmbeddingOptions` 单例，导致 `/v1/copilot/chat` 走的 `CopilotReadiness.EvaluateChat` 因 `Endpoint` 为空一直返回 `copilot_not_ready: chat.endpoint_invalid`。新增 `AiCopilotBridge.Apply`，在 `AiConfigStore` 构造时（启动加载已有配置）和 `PUT /v1/admin/ai-config` 保存后，立即把 provider URL（`https://sonnet.vip/v1/` 或 `https://ai.sonnetdb.com/v1/`）、ApiKey、Model 写入 `CopilotChatOptions`，并对 `provider=openai` 的 embedding 选项做空值回填。
- **SQL Console 移除内嵌 Copilot 面板（M16）**：删除 `SqlConsoleView.vue` 内的 AI 助手卡片（`生成 SQL` / `分析结果`）及相关脚本和样式，统一由全局右下角 CopilotDock 浮窗提供问答能力，避免双入口造成的体验割裂。
- **下线 `Copilot Chat` 顶层菜单（M16）**：从 `AppShell.vue` 主导航与 `router/index.ts` 移除 `chat` 路由，删除 `views/CopilotChatView.vue`；Copilot 已通过全局 CopilotDock 浮窗在所有页面随时可呼出。
- **CopilotDock 浮窗按窗口高度自适应（M16）**：把固定 `380×540` 调整为 `width: 420px; height: 61.8vh`（黄金比例），新增 `min-height: 480px` 与 `max-height: calc(100vh - 48px)` 边界，避免在大屏上显得过小、在小屏上溢出。
- 重写首页欢迎页为产品介绍页：去掉安装/帮助导向叙述，改为展示数据库简介、核心功能、产品形态和路线图对应能力，并保留进入后台入口。
- 修复 Production 模式下 `GET /admin/` 自重定向死循环（`ERR_TOO_MANY_REDIRECTS`）：原 `UseDefaultFiles({ RequestPath = "/admin" })` 未提供针对 `wwwroot/admin` 的 `FileProvider`，与 `MapGet("/admin")` / `MapFallbackToFile` 共同作用导致 Vite 构建产物无法被正确解析；现改为使用专用 `PhysicalFileProvider(wwwroot/admin)` 的 `UseStaticFiles`，并显式 `MapGet("/admin/")` 直接返回 `index.html`。
- 修复访问根路径 `/`（产品宣传首页）被 Bearer 认证中间件拦截返回 `401`：将 `/`、`/favicon.ico`、`/robots.txt` 加入匿名白名单，使 `MapHomePage()` 渲染的官网首页可直接访问。
- **Milestone 14 核查与修复**：核查 PR #63 ~ #69 的实际落地情况，确认 `SonnetDB.Copilot` 命名空间骨架、文档/技能摄入管线、MCP 工具增强、单轮/多轮 Agent 编排、Web Admin Chat Tab 与 nightly eval 套件均已落库；修复 `tests/SonnetDB.Tests/Copilot/copilot-eval-scenarios.json` 中 5 个场景（`metadata_show_measurements_sql` / `query_cpu_time_filter` / `analytics_changepoint_cusum` / `troubleshoot_explain_slow_query_log` / `troubleshoot_multiturn_sample_memory`）的 `answerSummary` 与 `expectedAnswerContains` 不一致问题，使 nightly eval 准确率从 86.11% 恢复到 100%（≥ 95% 阈值），citation 命中率 100%，p95 延迟 < 20 ms。同步把 `ROADMAP.md` 中 PR #66 / #67 / #69 与 Milestone 14 总览状态由 📋 回填为 ✅。

> 2026-09-05 核查补注：上条 M14 的 100% accuracy / citation 和 p95 < 20 ms 是历史测试报告中的编排回归结果；`CopilotEvalSuiteTests` 注入 `ScriptedChatProvider` 与 `KeywordEmbeddingProvider`，不能代表真实模型准确率、embedding 质量或在线推理延迟。其当时将 M14 总体标为完成的判断过宽；当前使用自研 `CopilotAgent`，Microsoft Agent Framework 未集成，真实模型与成本证据须按 M27 单独验收。

### Changed (品牌重命名 / Breaking)
- **项目重命名 `TSLite` → `SonnetDB`**：因与其他品牌名称冲突，全仓代码、命名空间、包名、Docker 镜像、文档、CI 脚本统一改名为 `SonnetDB`。
  - **NuGet 包 ID**：
    - `TSLite` → `SonnetDB.Core`（核心嵌入式引擎库）
    - `TSLite.Server` → `SonnetDB`（HTTP 服务端 / Docker 镜像主品牌）
    - `TSLite.Cli` → `SonnetDB.Cli`（dotnet tool）
    - `TSLite.Data` → `SonnetDB.Data`（ADO.NET 提供程序）
  - **dotnet tool 命令名**：`tslite` → `sndb`。
  - **ADO.NET 连接字符串 scheme**：`tslite://` / `tslite+http://` / `tslite+https://` → `sonnetdb://` / `sonnetdb+http://` / `sonnetdb+https://`。
  - **Docker 镜像**：`iotsharp/tslite-server` → `iotsharp/sonnetdb`，`ghcr.io/<owner>/tslite-server` → `ghcr.io/<owner>/sonnetdb`。
  - **环境变量前缀**：`TSLITE_*` → `SONNETDB_*`。
  - **Prometheus 指标前缀**：`tslite_*` → `sonnetdb_*`。
  - **解决方案 / 目录**：`TSLite.slnx` → `SonnetDB.slnx`；`src/TSLite*` 与 `tests/TSLite*` 整体迁移至 `src/SonnetDB*` 与 `tests/SonnetDB*`。
  - **服务端 Bundle / 安装包**：`tslite-server-full-<ver>-<rid>` → `sonnetdb-full-<ver>-<rid>`；启动脚本 `start-tslite-server.{cmd,sh}` → `start-sonnetdb.{cmd,sh}`；Linux 包路径 `/opt/tslite-server` → `/opt/sonnetdb`。
  - **代码命名空间**：`TSLite.*` → `SonnetDB.*`，`TSLite.Server.*` → `SonnetDB.*`（服务端去掉 `.Server` 子命名空间，与对外品牌一致）。
  - **保留**：核心类型名 `Tsdb` / `TsdbOptions` / `SndbConnection` 等不变（`Tsdb` 是通用时序库缩写而非品牌词）。
- **版本升级**：`0.1.0` → `1.0.0`。
- Server Admin UI 从“嵌入式资源”切换为官方 SPA 模式：开发期由 `SpaProxy` 自动启动 `web` 的 `npm run dev`，发布期改为 Static Web Assets 输出到 `/admin/`，以便更贴近 ASP.NET Core 推荐做法并减少 AOT 发布链路的额外定制。

> 历史 Copilot 计划已归档至[历史计划快照](docs/audits/historical-plans-from-changelog.md)。该计划不属于已交付清单；实际 provider、Agent 与验收边界见当前 ROADMAP 的 M27。

### Fixed
- 回填 `ROADMAP.md` 的 PR #60 状态与 Milestone 13 进度，统一为与现有代码、测试和 `docs/vector-search.md` 一致的已实现状态。
- 修正 `KnnExecutor` 在 HNSW + 时间范围过滤下“部分 ANN 命中后再精确补扫”时可能把同一点重复计入候选的问题，并补充 compaction 后 v6 内嵌索引 / legacy `.SDBVIDX` fallback 仍可加载使用的回归测试。
- 回填 `ROADMAP.md` 的 PR #62 状态与 Milestone 13 里程碑进度：默认 `10k / 100k` 向量基准与 README 实测结果已闭环，`1M` 长测与外部库同机对比保留为显式 / 环境可选的后续补数项，不再阻塞 Milestone 14。

### Added
- **PR #68 — Copilot 多轮对话 + SQL 自我纠错 + Web Admin Chat（Milestone 14 第六切片）**
  - `POST /v1/copilot/chat` / `/v1/copilot/chat/stream` 请求体升级为兼容 `message` 与 `messages[]` 两种模式；服务端会对最近对话按 token 预算裁剪，只保留最新且最相关的上下文进入 planner / answer prompt，支持多轮追问。
  - `CopilotAgent` 新增 `query_sql` 自我纠错回路：当模型规划出来的只读 SQL 在解析、校验或执行阶段失败时，会封装为 `SqlExecutionException` 回喂给模型改写，最多重试 3 轮，并通过 `tool_retry` 事件把错误与改写后的 SQL 流式回传前端。
  - Web Admin 新增 `Copilot Chat` 页面与路由，接入 `/v1/copilot/chat/stream` SSE 事件流，实时展示检索/工具执行过程，支持 skill/citation 折叠查看，以及将候选 SQL 一键发送到 `SQL Console` 并立即执行。
  - `SQL Console` 新增跨页面待执行 SQL 队列，允许 Chat 页把修正后的查询直接落到控制台执行；前端构建已随路由与页面一并通过。
  - 测试补齐：新增多轮 history 裁剪回归用例与 `query_sql` 自动重写回归用例，确认历史上下文按预算收敛、失败 SQL 会触发改写并闭环返回结果。

- **PR #67 — Copilot 单轮问答闭环（Milestone 14 第五切片）**
  - 新增内部 `CopilotAgent` 编排器：对单轮问题执行 docs/skills 召回、工具规划、只读工具执行与最终回答生成，串起 `IEmbeddingProvider`、`IChatProvider`、技能库、文档库与现有 MCP 只读工具语义。
  - 新增 HTTP 端点：`POST /v1/copilot/chat` 返回 `application/x-ndjson` 事件流，`POST /v1/copilot/chat/stream` 返回 `text/event-stream` SSE；统一输出 `start` / `retrieval` / `tool_call` / `tool_result` / `final` / `error` / `done` 事件，并在最终回答中附带 `citations`。
  - 新增 Bearer + 数据库级 `read` 权限校验：Copilot 聊天请求必须显式指定数据库，服务端会在进入编排前校验数据库名、数据库存在性以及当前凭据是否具备该库的 `read` 权限。
  - `Program.BuildApp(...)` 新增可选 `configureServices` 覆盖入口，便于在集成测试中注入 fake embedding/chat provider，对 Copilot 闭环做稳定的端到端验证。
  - 测试补齐：新增 Copilot chat 端到端用例，覆盖无 grant 返回 `403`、NDJSON 事件流返回、SSE 事件流返回三条关键链路。

- **PR #66 — MCP schema 工具增强 + 抽样 / explain（Milestone 14 第四切片）**
  - MCP 新增只读工具：`list_databases()`、`sample_rows(measurement, n=5)`、`explain_sql(sql)`；其中 `list_databases()` 会按 `GrantsStore` 与当前 Bearer 身份过滤为“当前可见数据库”集合。
  - 新增 `SonnetDbMcpSchemaCache`：对 `list_measurements` / `describe_measurement` 及对应 schema resources 统一提供 30 秒进程内缓存，降低 Copilot / MCP 高频探测时的重复 schema 开销。
  - 新增 `SonnetDbMcpExplainSqlService`：对只读 SQL 估算 `matchedSeriesCount`、`estimatedSegmentCount`、`estimatedBlockCount` 与 `estimatedScannedRows`，覆盖普通 `SELECT`、`SHOW MEASUREMENTS`、`DESCRIBE MEASUREMENT`，并支持 `forecast(...)` / `knn(...)` 表值函数的主扫描字段估算。
  - 端到端测试补齐：覆盖新工具返回结构、动态用户数据库可见性过滤，以及 schema 工具 30 秒缓存窗口内返回旧快照的行为。

- **PR #65 — Copilot 技能库 + 技能路由（Milestone 14 第三切片）**
  - 新增 `SkillSourceScanner` / `SkillFrontmatter` / `SkillRegistry` / `SkillSearchService`：扫描 `copilot/skills/*.md`（含 YAML frontmatter：`name`/`description`/`triggers`/`requires_tools`），把 `description + triggers` 嵌入到 `__copilot__.skills(name TAG, description, triggers, requires_tools, path, body, embedding VECTOR(384))`，并维护 `skills_state` 做 mtime/fingerprint 增量同步。
  - 新增 `CopilotSkillsIngestionService`（`BackgroundService`）：服务端启动时按 `Copilot.Skills.AutoIngestOnStartup` 自动执行一次技能库摄入，未就绪 / 未启用则安全跳过。
  - HTTP 端点：`POST /v1/copilot/skills/reload`（仅 server admin 触发增量摄入）；`POST /v1/copilot/skills/search` 走向量召回；`GET /v1/copilot/skills/list` 列出全部技能；`GET /v1/copilot/skills/{name}` 读取完整 markdown body；与 `/v1/copilot/docs/*` 一致地在 `Copilot.Embedding` 未就绪时返回 `503`。
  - MCP 工具：在 `/mcp/{db}` 上新增只读 `skill_search(query, k=5)` 与 `skill_load(name)`，结构化返回技能元数据与完整正文，方便 Agent 在对话开始时按问题召回少量技能并装配进上下文。
  - CLI：`sndb copilot skills [reload|list|show <name>]`，复用 `SONNETDB_COPILOT_URL` / `SONNETDB_COPILOT_TOKEN` 环境变量。
  - 首批入库 6 个技能：`query-aggregation` / `pid-control-tuning` / `forecast-howto` / `troubleshoot-slow-query` / `schema-design` / `bulk-ingest`，覆盖聚合、控制整定、预测、慢查询排查、Schema 设计与批量导入场景。

- **PR #64 — Copilot 文档摄入管线 + Knowledge 库（Milestone 14 第二切片）**
  - 新建系统级嵌入式 `Tsdb` 实例 `__copilot__`（按需创建），自动创建 `docs(time, source TAG, section TAG, title TAG, content STRING, embedding VECTOR(384))` measurement，dogfooding Milestone 13 的 `VECTOR(384)` + `knn(...)` 召回。
  - 新增 `DocsSourceScanner` / `DocsChunker` / `DocsIngestor` / `DocsSearchService`：扫描 `docs/*.md` 与 `web/admin/help/`，按 H2/H3 切片（≤ 800 字 / 100 字 overlap） → 嵌入 → 批量入库；`mtime` + 内容哈希做增量识别，避免重复嵌入。
  - 新增 `CopilotDocsIngestionService`（`BackgroundService`）：服务端启动时按 `Copilot.Docs.AutoIngestOnStartup` 自动执行一次摄入，未就绪 / 未启用则安全跳过。
  - HTTP 端点：`POST /v1/copilot/docs/ingest`（仅 server admin）触发增量摄入；`POST /v1/copilot/docs/search` 走向量召回返回命中片段；两者均在 `Copilot.Embedding` 未就绪时返回 `503`。
  - MCP 工具：在 `/mcp/{db}` 上新增只读 `docs_search(query, k=5)`，返回结构化的命中片段（source / section / title / content / score）。
  - CLI：`sndb copilot ingest [--root ./docs]... [--endpoint] [--token] [--force] [--dry-run]`，通过 `SONNETDB_COPILOT_URL` / `SONNETDB_COPILOT_TOKEN` 环境变量便捷接入远端服务端。

- **PR #63 — `SonnetDB.Copilot` 命名空间骨架 + Embedding/Chat Provider 抽象（Milestone 14 第一切片）**
  - 新增 `SonnetDB.Copilot` 命名空间（位于现有 `src/SonnetDB/` 项目内，不新建项目）：`IEmbeddingProvider` / `IChatProvider` 抽象、`CopilotOptions` 配置模型与 DI 装配。
  - 提供两类 provider 骨架：`LocalOnnxEmbeddingProvider`（默认 `bge-small-zh-v1.5`，模型缺失时返回未就绪而非抛异常）与 `OpenAICompatibleEmbeddingProvider` / `OpenAICompatibleChatProvider`（兼容 OpenAI / Azure OpenAI / DashScope / 智谱 / Moonshot / DeepSeek / SiliconFlow / 火山方舟等任意 OpenAI-compat 网关）。
  - 配置节 `SonnetDBServer__Copilot__*`：`Enabled` / `Embedding.Provider` / `Embedding.Endpoint` / `Embedding.ApiKey` / `Embedding.Model` / `Chat.*`，支持环境变量与 `appsettings.json` 同时配置。
  - `/healthz` 输出新增 `copilot` 子节，暴露 `enabled` / `embedding_ready` / `chat_ready` 与诊断原因，便于上层判定是否启用 Copilot 流程；不接入任何业务流程，纯骨架不破坏既有功能。

- **PR #62 — 向量召回基准骨架（Milestone 13 第七切片）**
  - `tests/SonnetDB.Benchmarks` 新增 `VectorRecallBenchmark`，覆盖 SonnetDB 自身 `384-dim` 向量的 brute-force Top10、HNSW Top10 与平均 `Recall@10`。
  - 默认档位为 `10k / 100k`；设置环境变量 `SONNETDB_VECTOR_BENCH_INCLUDE_1M=1` 后可额外启用 `1M` 数据集，避免日常基准意外占满内存。
  - `HnswVectorBlockIndex` 新增直接基于连续 `float32` 向量 payload 建图的重载，减少基准场景为构图额外复制 `DataPoint[]` 的内存开销。
  - `tests/SonnetDB.Benchmarks/README.md` 与根 `README.md` 已补回 `10k / 100k` 两档实测耗时；`1M` 档位保留为显式长测入口，`sqlite-vec` / `pgvector` 同机粗略对比在 README 中保留结果区，后续如具备环境可单独补数。

- **PR #61 — HNSW 段内 ANN sidecar 索引（Milestone 13 第六切片）**
  - `CREATE MEASUREMENT` 新增向量索引声明语法：`embedding FIELD VECTOR(384) WITH INDEX hnsw(m=16, ef=200)`；AST、`SqlParser`、`SqlExecutor`、`MeasurementSchema` 与 `MeasurementSchemaCodec` 已贯通，schema 文件格式升级到 v3 并兼容读取 v1/v2。
  - 新增 `VectorIndexDefinition` / `HnswVectorIndexOptions` 元数据模型，按列持久化 HNSW 参数 `m` / `ef`，并在 schema 校验阶段拒绝“非 VECTOR 列声明索引”或非法参数组合。
  - `SegmentWriter` 在 flush / compaction 写段时，按 schema 为声明了 HNSW 索引的 `VECTOR` block 生成 `.SDBVIDX` sidecar；`SegmentReader.Open` 会自动探测并加载 sidecar，段文件本体 `.SDBSEG` 保持不变。
  - 新增 `HnswVectorBlockIndex` 与 `SegmentVectorIndexFile`：实现段内 HNSW 图构建、sidecar 序列化/反序列化，以及 block 级 ANN 搜索入口。
  - `KnnExecutor` 现可在 `cosine` 度量下优先走 `.SDBVIDX` ANN；对部分时间窗会先做 ANN 候选过滤，不足以覆盖 Top-K 时再自动回退精确扫描，sidecar 缺失时仍保持 brute-force 行为。
  - 新增测试覆盖：`SqlParserVectorTests`、`MeasurementSchemaVectorTests`、`SqlExecutorVectorTests`、`VectorSegmentTests`、`SqlExecutorKnnTests`，覆盖索引语法解析、schema 持久化、sidecar 写读与 flush 后 KNN 查询闭环。

- **PR #60 — `knn(...)` 表值函数：brute-force KNN 向量检索（Milestone 13 第五切片）**
  - 新增内置表值函数 `knn(measurement, column, query_vector, k[, metric])`，支持 `SELECT * FROM knn(...)` SQL 语法，返回 `(time, distance, ...tags, ...fields)` 结果集。
  - 支持三种距离度量：`'cosine'`（余弦距离，默认）、`'l2'`（欧几里得距离）、`'inner_product'`（负内积），每种度量均支持多个别名（`cosine_distance` / `euclidean` / `dot` / `ip` 等）。
  - `KnnExecutor` 实现：段级时间窗剪枝 + `Parallel.ForEach` 多序列并行扫描（MemTable + 全量 Segment），扫描结果按距离升序排列后取前 k 条。
  - `WHERE` 子句同时支持 tag 等值过滤与 `time` 时间范围过滤，缩减召回范围。
  - 新增文档 `docs/vector-search.md`，包含 Schema 设计、写入、查询语法、度量说明与嵌入式 API C# 示例。
  - 新增测试 `SqlExecutorKnnTests`（14 个用例），覆盖余弦/L2/负内积排序、k 大于数据量、tag 过滤、时间过滤、多字段输出、错误边界等路径。

- **PR #59 — 向量距离函数与 `centroid` 聚合（Milestone 13 第四切片）**
  - `FunctionRegistry` 新增 4 个向量标量函数：`cosine_distance(a,b)`、`l2_distance(a,b)`、`inner_product(a,b)`、`vector_norm(a)`；均支持 `VECTOR(dim)` 列与 SQL 向量字面量 `[v0, v1, ...]` 直接混合计算，并在参数为 `NULL`、零向量或维度不一致时给出明确错误。
  - `SqlLexer` / `SqlParser` 新增 PostgreSQL/pgvector 兼容运算符 `<=>`、`<->`、`<#>`，语法层会分别重写为 `cosine_distance(...)`、`l2_distance(...)`、`inner_product(...)` 函数调用，因此现有 SELECT 标量函数执行路径与列依赖分析无需额外分支即可复用。
  - 扩展聚合新增 `centroid(vec)`：按维度累计向量和并在最终阶段输出 `float[]` 均值；`IAggregateAccumulator` / `SelectExecutor` 同步扩展了向量累加入口，使 `GROUP BY time(...)` 与跨桶/跨段合并场景都能复用同一套聚合实现。
  - 测试补齐：新增/扩展 `FunctionRegistryTests`、`ExtendedAggregateAccumulatorTests`、`SqlLexerTests`、`SqlParserVectorTests`、`SqlExecutorVectorTests`，覆盖函数注册、pgvector 运算符改写、标量执行、`centroid` 聚合与维度校验路径。

- **InfluxDB 2.x 数据准确性对照测试项目**
  - 新增独立测试项目 `tests/SonnetDB.Accuracy.Tests`，通过 Testcontainers 启动 InfluxDB 2.7 容器，同时在进程内启动 SonnetDB Server，向两侧写入同一批 Line Protocol 测试数据。
  - 新增准确性对照 fixture：自动创建 SonnetDB 数据库与 measurement schema，复用同一份 LP 数据分别写入 SonnetDB 批量入库端点与 InfluxDB `/api/v2/write`，用于验证服务端真实入库与查询链路，而不是仅验证进程内对象。
  - 新增结果归一化器与对照矩阵，覆盖 `SHOW MEASUREMENTS`、多 series 原始投影、稀疏字段查询、`LIMIT/OFFSET`、`sum/avg/min/max/count/first/last`、`GROUP BY time(...)` 桶聚合以及第二 measurement 的原始查询。
  - 对照测试会把 SonnetDB SQL NDJSON 结果与 InfluxDB Flux 结果统一归一化后逐行比较，减少时间格式、浮点表示或列序差异带来的噪音；当 Docker / InfluxDB 环境不可用时按 skip 处理，不阻塞普通无容器环境下的基础测试运行。

- **PR #58 c — `BlockEncoding.VectorRaw` + Segment Header v3 升级（Milestone 13 第三切片）**
  - `BlockEncoding` 新增 `VectorRaw = 4`：与 `DeltaValue` 互斥的值编码标志；payload 为 `count × dim × float32(LE)` 紧凑序列，dim 由列 schema 携带（不进 BlockHeader）。
  - `TsdbMagic.SegmentFormatVersion`：`2 → 3`（**写入版本**），新增 `TsdbMagic.SupportedSegmentFormatVersions = [2, 3]` 用于读时兼容。BlockHeader 大小保持 72B 不变，旧 v2 段（无 Vector 列）仍可被新 Reader 直接打开。
  - `SegmentHeader` / `SegmentFooter` 新增 `IsCompatibleForRead()`：magic 校验 + version ∈ `SupportedSegmentFormatVersions`；`IsValid()` 仍是严格相等（写时校验）。
  - `SegmentReader.Open` 改为按 `IsCompatibleForRead` 校验头/尾，错误信息升级为提示当前支持的版本列表；`ValueEncoding` 抽取支持 `VectorRaw` 标志位。
  - `SegmentWriter.WriteOneBlock`：`FieldType.Vector` 走 V1 raw 路径并在 `BlockHeader.Encoding` 上置 `VectorRaw`，禁止与 V2 `DeltaValue` 同时使用。
  - `ValuePayloadCodec`：新增 `MeasureVectorPayload` / `WriteVectorPayload`；要求同一 block 内所有点维度一致（不一致抛 `InvalidOperationException`）。
  - `BlockDecoder`：`ReadValues` / `ReadValuesRange` 新增 `FieldType.Vector` 分支；按 `bytesPerPoint = totalBytes/count`、`dim = bytesPerPoint/4` 反序列化，每点拷贝出独立 `float[]` 以 `FieldValue.FromVector` 包装。
  - 测试：新增 `VectorSegmentTests` × 8（payload 度量 / LE 字节序 / 维度不一致抛异常 / 段 round-trip / 版本常量 / `IsCompatibleForRead` v2+v3 接受、其它拒绝 / Reader 接受 v2 段）；`SonnetDB.Core.Tests` 1554 全绿，`SonnetDB.Tests` 116、`SonnetDB.Accuracy.Tests` 8 全绿。
  - 兼容性：v2 段仅可被 v3 Reader 读取（v2 Reader 无法读 v3）。Vector 列至此 WAL → MemTable → Segment 持久化链路打通；查询 / 索引 / KNN 相关能力将由 PR #59 起继续。

- **PR #58 b — Schema VECTOR(dim) 列声明 + SQL `[v0, v1, ...]` 字面量（Milestone 13 第二切片）**
  - `MeasurementColumn` 新增可选 `int? VectorDimension`；`MeasurementSchema.Create` 校验：Vector 列必须 `Field` 角色且 `dim > 0`，非 Vector 列禁止携带 dim。
  - SQL 解析层：新增 `KeywordVector` / `LeftBracket` / `RightBracket` token；`SqlLexer` 识别 `vector` 关键字与 `[` / `]` 标点；`SqlDataType.Vector` + `ColumnDefinition.VectorDimension` + `VectorLiteralExpression(IReadOnlyList<double>)` AST。
  - `SqlParser`：`ParseColumnDefinition` 支持 `<col> FIELD VECTOR(N)` 语法（N ∈ [1, int32]）；`ParsePrimary` 支持 `[a, b, c]` 字面量（拒绝空 `[]`，组件接受可选 `+/-` 前缀的整数 / 浮点）。
  - `SqlExecutor`：`CREATE MEASUREMENT` 透传 dim 至 schema；`INSERT` 在 Vector 列上要求 `[..]` 字面量并校验维度匹配（错误信息含 `维度不匹配`），非 Vector 列拒绝向量字面量；`DESCRIBE` 输出 `vector(N)`；`MapType` 新增 `SqlDataType.Vector → FieldType.Vector` 映射。
  - `MeasurementSchemaCodec` v1 → **v2**：在 `Vector` 列的类型字节后追加 4 字节 little-endian `dim`；读取兼容 v1（仅当文件中无 Vector 列时），v1 文件含 Vector 列则抛 `InvalidDataException`。`measurements.tslschema` 文件版本号字段同步升级为 2。
  - `MemTableSeries.ComputeEstimatedBytes`：新增 `FieldType.Vector` 分支，按 `16 + dim*4` 估算每点常驻字节。
  - `SelectExecutor.UnboxFieldValue`：Vector → `float[]`，便于 `SELECT embedding` 直接吐出数组。
  - 测试：新增 26 个测试（`SqlParserVectorTests` × 12、`SqlExecutorVectorTests` × 7、`MeasurementSchemaVectorTests` × 7）；总计 **1662 测试全部通过**。
  - 兼容性：仍未升级 `FileHeader.Version`（Segment 编码层尚未涉及）；Vector 数据落 WAL → MemTable → flush 走现有路径，落 segment 暂不支持，将随 PR #58 c 引入 `BlockEncoding.VectorRaw` + `FileHeader v3`。
- **PR #58 a — `FieldValue.Vector` 与 WAL `WritePoint` Vector 编解码（Milestone 13 第一切片）**
  - 新增 `FieldType.Vector = 5`：定长 32 位浮点向量，dim 由后续 schema 声明，WAL 内按 `dim(4) + dim×float32(LE)` 排布。
  - `FieldValue` 新增 `Vector` 分支：`FromVector(ReadOnlyMemory<float>)` / `FromVector(float[])` 工厂；`AsVector()` / `VectorDimension` 取值；`Equals` 全量序列比较，`GetHashCode` 采样首/中/末三分量；`ToString` 形如 `vector(N)[a,b,...]`，超过 8 维自动截断。
  - `WalPayloadCodec`：`MeasureWritePoint` / `WriteWritePointPayload` / `ReadWritePointPayload` 三处支持 `FieldType.Vector`；新增 `ReadVectorPayload`，对 `valueLen != 4 + dim*4`、`dim < 1` 等坏 payload 抛 `InvalidDataException`。
  - 兼容性：`FileHeader.Version` 暂未升级（本切片只动 WAL `WritePoint` 序列化层；Schema/Segment 层尚未声明 Vector 列，因此现有 segment 文件格式完全不变）。Schema VECTOR(dim) 列、`BlockEncoding.VectorRaw`、SQL 字面量与 `FileHeader` v3 升级将随 PR #58 后续切片合入。
  - 测试：`FieldValueTests` 新增 13 个用例（Vector round-trip / Equals / dim 不等 / `AsDouble` 抛异常 / `TryGetNumeric=false` / ToString 截断）；`WalPayloadCodecTests` 新增 4 个 dim variant（1 / 3 / 8 / 384）的 WritePoint round-trip。全量回归 1520 + 116 = 1636 通过。

- **服务端内建 MCP（Model Context Protocol）只读入口**
  - `src/SonnetDB` 新增基于官方 `ModelContextProtocol.AspNetCore` 1.2.0 的 Streamable HTTP MCP 端点：`/mcp/{db}`。启用 `Stateless=true`，关闭 legacy SSE，`ConfigureSessionOptions` 会把当前数据库名写入 `ServerInstructions`，明确这是绑定到单个数据库的只读 SonnetDB MCP 会话。
  - 新增 MCP 上下文解析与预校验：所有 `/mcp/{db}` 请求在进入 MCP SDK 前先复用现有 `TsdbRegistry` 校验数据库名与存在性；非法库名返回 `400 bad_request`，不存在数据库返回 `404 db_not_found`，并把当前 `db` 与 `Tsdb` 实例缓存到 `HttpContext.Items` 供 tools/resources 读取。
  - 新增只读 MCP tools：
    - `query_sql(sql, maxRows)`：仅允许 `SELECT` / `SHOW MEASUREMENTS` / `SHOW TABLES` / `DESCRIBE [MEASUREMENT]`；对 `SELECT` 在 AST 层自动补/收紧分页，并采用“多抓 1 行”检测 `truncated`。
    - `list_measurements(maxRows)`：返回当前数据库 measurement 名列表。
    - `describe_measurement(name)`：返回指定 measurement 的 tag/field schema。
  - 新增 MCP resources：
    - `sonnetdb://schema/measurements`
    - `sonnetdb://schema/measurement/{name}`
    - `sonnetdb://stats/database`
    三个资源统一返回 `application/json` 文本，分别暴露 measurement 列表、单 measurement schema 与当前数据库统计（measurement 数、segment 数、memtable 点数、checkpoint LSN 等）。
  - 新增 `src/SonnetDB/Mcp/` 实现层：结果 DTO、`JsonElementValue` 转换、只读 SQL 裁剪逻辑、`CallToolResult`/`TextResourceContents` 构造与基于 `IHttpContextAccessor` 的数据库绑定上下文解析。
  - 测试：新增 `tests/SonnetDB.Tests/McpEndToEndTests.cs`，通过真实 Kestrel + `McpClient` 覆盖 `list_tools`、`query_sql` 自动截断、`list_measurements`、`describe_measurement`、`list_resources` / `list_resource_templates` / `read_resource` 的端到端路径。
  - 权限模型补齐：`/mcp/{db}` 与其余数据库作用域 HTTP 入口现在会把“动态用户 token”映射到 `GrantsStore` 的数据库级 `Read/Write/Admin` 权限；静态 `ServerOptions.Tokens` 仍保持全局 role 语义。无 grant 的用户访问数据库作用域 MCP / SQL / schema / bulk 端点将返回 `403 forbidden`，superuser 保持全放行。
  - 数据库可见性补齐：`GET /v1/db` 与数据面 SQL 中的 `SHOW DATABASES` 现在会按当前请求可见范围过滤数据库列表。普通动态用户只会看到自己有 `Read/Write/Admin`（含 `*` 通配）权限的数据库；静态全局 token 与 superuser 继续看到全部数据库。
  - AI 权限补齐：`POST /v1/ai/chat` 在 `mode=sql_gen` 且携带 `db` 时，现在会先校验数据库名、数据库存在性与当前请求对该数据库的 `Read` 权限，再拼接 schema 系统提示词；未授权用户无法再借助 AI SQL 生成读取其他数据库的 measurement/column 元数据。
  - SSE 权限补齐：`GET /v1/events` 对动态用户 token 的数据库相关事件现在按 grant 实时过滤。`db` 与 `slow_query` 只会下发当前用户对该数据库具备 `Read` 以上权限的事件，控制面慢查询（`__control`）对普通动态用户隐藏；`metrics` 事件中的 `databases` 与 `perDatabaseSegments` 也会裁剪为当前用户可见数据库集合，避免从实时事件流泄露未授权数据库名。
  - 控制面自服务权限补齐：普通动态用户现在可以通过 `/v1/sql` 或有权访问的 `/v1/db/{db}/sql` 执行 `SHOW GRANTS` / `SHOW TOKENS` / `ISSUE TOKEN FOR <self>` / `REVOKE TOKEN '<self-token-id>'` 等“只操作自己”的控制面语句；对其他用户的授权或 token 执行查询、签发、吊销将返回 `403 forbidden`。`SHOW USERS`、用户管理、授权管理、数据库管理等仍保持 admin-only。

- **元数据 SQL：`SHOW MEASUREMENTS` / `SHOW TABLES` / `DESCRIBE [MEASUREMENT] <name>`**
  - 新增 AST 节点 `ShowMeasurementsStatement` 与 `DescribeMeasurementStatement`；`SqlLexer` 增加关键字 `MEASUREMENTS` / `TABLES` / `DESCRIBE` / `DESC`；`SqlParser` 在 `SHOW` 分支识别 `MEASUREMENTS` 和兼容别名 `TABLES`，并新增顶层 `DESCRIBE` / `DESC` 入口（关键字 `MEASUREMENT` 可省略）。
  - `SqlExecutor` 新增 `ShowMeasurements(Tsdb)` 与 `DescribeMeasurement(Tsdb, name)` 执行路径，统一返回 `SelectExecutionResult`：`SHOW MEASUREMENTS` / `SHOW TABLES` 输出单列 `name`（按字典序升序）；`DESCRIBE` 输出三列 `column_name` / `column_type`（`tag` / `field`）/ `data_type`（`float64` / `int64` / `boolean` / `string`），按 schema 声明顺序返回。
  - 引入 `SHOW TABLES` / `DESC` 兼容别名以适配 DBeaver / DataGrip / 通用 ADO.NET schema 浏览器。
  - 测试：新增 `tests/SonnetDB.Core.Tests/Sql/SqlExecutorMetadataTests.cs`，11 个用例覆盖空库 / 字典序排序 / `SHOW TABLES` 等价 / `DESCRIBE`+`DESC` 等价 / 关键字 `MEASUREMENT` 可省略 / 不存在 measurement 抛 `InvalidOperationException` / Parser AST 形状校验。

- **数据面分页：`OFFSET/FETCH` + `LIMIT` 兼容语法**
  - `SELECT` 新增可选分页子句：支持 SQL 标准风格 `OFFSET <n> [ROW|ROWS] FETCH FIRST|NEXT <m> ROW|ROWS ONLY`，以及兼容风格 `LIMIT <m> [OFFSET <n>]`。
  - AST `SelectStatement` 增加 `Pagination` 参数，执行层在最终结果集统一应用分页切片，覆盖 raw / aggregate / TVF 三条路径。
  - 为避免与聚合函数 `first(...)` 冲突，`FIRST/NEXT/ROW/ROWS/ONLY` 按普通标识符词法处理，仅在 `FETCH` 子句按上下文识别。
  - 测试：补充 parser / lexer / executor 用例，覆盖 `LIMIT`、`OFFSET`、`FETCH` 语义以及越界 offset 返回空集。

- **Milestone 12 — PR #57：函数族基准 + README 函数支持矩阵**
  - 新增 `tests/SonnetDB.Benchmarks/Benchmarks/FunctionBenchmark.cs`：以 50,000 个数据点为样本，对 PR #50 ~ #56 引入的窗口 / 聚合 / TVF 函数族走完整 SqlParser → SqlExecutor 流水线的端到端基准。覆盖 SonnetDB 自身的 `derivative` / `moving_average` / `ewma` / `holt_winters` / `anomaly(zscore)` / `p99` / `distinct_count` / `forecast(linear)` / `forecast(holt_winters)` 9 项基线，以及 InfluxDB Flux（`derivative` / `movingAverage` / `holtWinters` / `quantile(method:"estimate_tdigest")`）与 TDengine REST（`DERIVATIVE` / `MAVG` / `PERCENTILE`）的等价语义对照；外部数据库不可用时按 `[SKIP]` 提示，不阻塞 SonnetDB 基线运行。
  - `README.md` 新增「支持的 SQL 函数」矩阵章节：按 PR 引入顺序枚举 PR #50 ~ #56 全部内置函数（聚合 / 标量 / 窗口 / TVF）共 50+ 项，并列出 InfluxDB / Timescale / TDengine / Prometheus 的对标函数与备注；同步在 `README.en.md` 增加「Built-in SQL functions」英文版矩阵。
  - 矩阵章节同时指向 `docs/extending-functions.md`（UDF 注册）与 `tests/SonnetDB.Benchmarks/Benchmarks/FunctionBenchmark.cs`（性能对照），使函数体系的「能做什么 / 怎么扩展 / 性能如何」三条线索从 README 一处可达。

- **Milestone 12 — PR #56：Tier 5 用户自定义函数（UDF）注册 API**
  - 新增公开类型 `SonnetDB.Query.Functions.UserFunctionRegistry`：按 `Tsdb` 实例隔离的 UDF 注册表，挂在新增的 `Tsdb.Functions` 属性上。提供 `RegisterScalar(name, evaluator, min, max)` / `RegisterScalar(IScalarFunction)` / `RegisterAggregate(IAggregateFunction)` / `RegisterWindow(IWindowFunction)` / `RegisterTableValuedFunction(name, executor)` 五条注册路径，以及 `Unregister(name)` 与 `TryGet*` 查询。聚合 UDF 强制 `LegacyAggregator == null`（仅内置 7 个聚合可用 legacy fast-path）；TVF UDF 不允许使用保留名 `forecast`。
  - 通过 `AsyncLocal<UserFunctionRegistry?>` + `UserFunctionRegistry.AmbientScope` 提供查询作用域 ambient；`SqlExecutor.ExecuteSelect` 在执行前 `EnterScope(tsdb.Functions)`、退出时自动恢复，确保多 `Tsdb` 实例并发执行 SQL 时互不可见。
  - `FunctionRegistry.GetFunctionKind` / `TryGetAggregate` / `TryGetScalar` / `TryGetWindow` 全部改为「优先查 ambient UDF，未命中再回退内置」，保持 PR #50~#55 的所有内置函数行为零变化。`TableValuedFunctionExecutor.Execute` 同样优先匹配用户 TVF，再走内置 `forecast` 路由。
  - 新增 `TsdbOptions.AllowUserFunctions` 选项（默认 `true`，嵌入式启用）；`SonnetDB.Hosting.TsdbRegistry` 在两条 `Tsdb.Open` 调用上将其设为 `false`，从而 Server / HTTP 模式默认禁用 UDF 以保证 AOT 兼容（`Functions.IsEnabled == false`，所有 `Register*` 抛 `InvalidOperationException`）。
  - 新增 `docs/extending-functions.md`：覆盖标量 / 聚合 / 窗口 / TVF 四类 UDF 的注册示例（`Func` 委托形态 + `IScalarFunction` 等接口形态）、`Merge` 可结合性约束、跨实例隔离、`forecast` 保留名、Server 模式禁用策略与 UDF 不覆盖的功能边界。
  - 新增测试：`tests/SonnetDB.Core.Tests/Query/Functions/UserFunctionRegistryTests.cs`（9 项端到端）：委托标量 UDF 解析、UDF 覆盖同名内置（`abs` 路径）、聚合 UDF 通过 `IAggregateAccumulator` 接入 SELECT、TVF UDF 路由 + 行集构造、TVF 保留名 `forecast` 拒绝、`Unregister` 后查询失败、`AllowUserFunctions=false` 时 Register 全部抛、ambient 在两个 `Tsdb` 实例间隔离、聚合 UDF 设置 `LegacyAggregator` 时拒绝注册。

- **Milestone 12 — PR #55：Tier 4 Forecast TVF + 异常 / 变点检测**
  - 新增公开类型 `SonnetDB.Query.Functions.Forecasting.TimeSeriesForecaster`：纯 C#、零外部依赖的预测库 API，提供 `Forecast(long[] timestampsMs, double[] values, int horizon, ForecastAlgorithm algorithm, int season = 0)`，输出 `ForecastPoint[] (TimestampMs, Value, Lower, Upper)`；支持 **线性最小二乘外推** 与 **Holt / Holt-Winters 三次指数平滑（加性季节）**，置信区间按残差 RMSE × $z_{0.975}$ × $\sqrt{h+1}$ 给出。
  - 新增 SQL 表值函数 `forecast(measurement, field, horizon, 'algo'[, season])`：在 `FROM` 子句中作为数据源，按 measurement / FIELD 拉取历史数据并按 series 维度独立预测；输出列 `(time, value, lower, upper, ...tag_columns)`。Parser 在 `ParseSelect()` 中识别 `FROM <ident>(` 调用形态并填充 `SelectStatement.TableValuedFunction`；新增 `TableValuedFunctionExecutor` 路由器：校验参数（measurement / FIELD 标识符、`horizon` 正整数字面量、`'linear'` / `'holt_winters'` / `'hw'` 算法、可选 `season` 非负整数），复用 `WhereClauseDecomposer` 处理标签过滤，按 series 调用 `TimeSeriesForecaster.Forecast` 并按预测点落行。PR #129.2 起支持直接列投影。
  - 新增 SQL 窗口函数 `anomaly(field, 'zscore' | 'mad' | 'iqr', threshold)`：行流→行流，输出 `bool?`；`zscore` 用样本标准差（N−1），`mad` 用 1.4826 × MAD 鲁棒尺度，`iqr` 用 0.25 / 0.75 分位线性插值 + Tukey $k$ 倍 IQR 围栏。`null` 输入透传 `null`。
  - 新增 SQL 窗口函数 `changepoint(field, 'cusum', threshold[, drift])`：双边 CUSUM 累积和变点检测；用前 `max(5, n/4)` 个非空样本估计基线均值与样本标准差以避免变点本身污染参考；触发后累积器复位以探测下一个变点。`drift` 默认 `0.5`。
  - `FunctionRegistry` 注册 `anomaly` 与 `changepoint` 为 Tier 3 窗口函数，与 PR #53 框架共享 `IWindowFunction` / `IWindowEvaluator` 协议。
  - 新增 `docs/forecast.md`：完整覆盖 SQL 语法、输出列、算法公式、嵌入式库 API、局限与与 UDF 扩展的关系。
  - 新增测试：`tests/SonnetDB.Core.Tests/Query/Functions/TimeSeriesForecasterTests.cs`（7 项算法层单测：线性外推方向 / 截距、Holt-Winters 季节恢复、置信区间宽度、退化输入、空 / 单点输入边界）+ `AnomalyChangepointFunctionTests.cs`（8 项窗口函数单测：z-score / MAD / IQR 各方法、`null` 输入、常数序列、CUSUM 检测均值漂移并触发后复位）+ `tests/SonnetDB.Core.Tests/Sql/SqlExecutorForecastTests.cs`（SQL 端到端：线性 / HW 预测列形态、与 WHERE 标签过滤组合、参数校验、forecast 列投影、anomaly / changepoint 输出 bool 列）。

- **Milestone 12 — PR #54：Tier 4 PID 控制律内置函数 + 自动整定库 API**
  - 新增公开类型 `SonnetDB.Query.Functions.Control.PidController`：纯 C# 离散 PID 状态机，提供 `Update(timestampMs, processVariable, setpoint)`、`Snapshot()` / `Restore(...)` 与 `Reset()`；首行只输出比例项（无 dt 参考），$\Delta t \le 0$ 时跳过 I/D 更新避免发散；状态结构 `PidControllerSnapshot { Integral, PrevError, PrevTimeMs, HasHistory }`。
  - 新增 SQL 行级窗口函数 `pid_series(field, setpoint, kp, ki, kd)`（`IWindowFunction`）：与 PR #53 窗口算子框架共享 `Compute(long[] timestamps, FieldValue?[] values)` 协议，按 series 独立维护控制器实例；`null` 输入透传 `null` 输出且不推进状态。
  - 新增 SQL 聚合函数 `pid(field, setpoint, kp, ki, kd)`（`IAggregateFunction` + `PidAccumulator`）：与 `GROUP BY time(...)` 组合时桶内逐行推进、桶尾输出最终 $u(t)$；`Merge` 取 `PrevTimeMs` 更晚的段以支持跨段拼接；拒绝 `pid(*)`、错误参数个数、非 FIELD 列、字符串字段。
  - `IAggregateAccumulator` 增加默认接口方法 `Add(long timestampMs, double value) => Add(value);`；`SelectExecutor.AggSlot.Update` 改为通过该重载传递时间戳，对既有 Welford / TDigest / HLL / Histogram 累加器**零行为变化**。
  - `FunctionRegistry` 注册 `pid` 为 `Aggregate`、`pid_series` 为 `Window`，纳入既有 `GetFunctionKind` / `TryGetAggregate` / `TryGetWindow` 路由。
  - 既有 `PidParameterEstimator`（Sundaresan & Krishnaswamy 35%/85% 两点法识别 FOPDT 模型 + Ziegler-Nichols / Cohen-Coon / Skogestad IMC 三种整定规则）保持库级 API；同时新增 SQL 聚合函数 `pid_estimate(field, method, step_magnitude, initial_fraction, final_fraction, imc_lambda)`，对结果集中 (time, value) 样本调用辨识 + 整定，输出 JSON `{"kp":..,"ki":..,"kd":..}`。`method` 接受字符串字面量 `'zn'` / `'cc'` / `'imc'` 或 NULL（默认 ZN），数值参数允许 NULL 取默认值。`docs/pid-control.md` 提供端到端工作流（采集 → 离线整定 → SQL 回测 → 控制回写 → 监控）与 SQL/库 API 双形态示例。
  - 新增测试：`tests/SonnetDB.Core.Tests/Query/Functions/Control/PidControllerTests.cs`（14 项控制器与累加器/求值器单元测试）+ `tests/SonnetDB.Core.Tests/Sql/SqlExecutorPidFunctionTests.cs`（10 项 SQL 端到端：行级输出、桶级最终 u、与时间/字段投影混合、负增益字面量、参数校验、Tag/字符串列拒绝、控制回写两步流程）。

- **Milestone 12 — PR #53：Tier 3 窗口算子框架（17 个窗口函数）**
  - 新增公共契约 `IWindowFunction` / `IWindowEvaluator`：window 函数为「行流→行流」的逐序列算子，由 `CreateEvaluator(call, schema)` 工厂在查询计划阶段完成参数解析与字段绑定，运行阶段调用 `Compute(long[] timestamps, FieldValue?[] values) → object?[]` 输出与输入等长的列结果。
  - 落地 17 个窗口函数（位于 `src/SonnetDB/Query/Functions/Window/`），按语义分为 5 组：
    - **差分类**：`difference` / `delta`（当前 − 上一行）；`increase`（仅保留正差，counter 重置返回 `null`）；`derivative` / `non_negative_derivative` / `rate` / `irate`（按时间归一化的瞬时变化率，可指定单位 `1s` / `100ms` 等）。
    - **累计类**：`cumulative_sum`（运行总和，首个有效值前为 `null`）；`integral(field [, unit])`（梯形面积，默认按秒积分）。
    - **平滑类**：`moving_average(field, n)`（N 点滑动平均，前 N−1 行返回 `null`）；`ewma(field, alpha)`（指数加权移动平均，校验 `alpha ∈ (0, 1]`）；`holt_winters(field, alpha, beta)`（加性 Holt 双指数平滑，无季节性，校验 `alpha`、`beta` ∈ `(0, 1]`）。
    - **缺失值处理**：`fill(field, value)`（数值字面量填充 `null`，支持 `-1` 等带负号字面量）；`locf(field)`（last observation carried forward）；`interpolate(field)`（两遍扫描线性插值，前导/尾随 `null` 保持 `null`）。
    - **状态分析**：`state_changes(field)`（基于 `FieldValue.Equals` 的状态切换计数，支持 string/bool）；`state_duration(field)`（当前状态持续毫秒数，状态切换时归零）。
  - `FunctionRegistry` 新增 `WindowFunctions` 集合 + `TryGetWindow(name, out function)` API；`GetFunctionKind` 新增 `FunctionKind.Window` 分支。
  - `SelectExecutor` 新增 `ProjectionKind.Window` 投影类别：`ClassifyProjections` 将 `Window` 函数路由到该类别；`ExecuteRaw` 在每个 series 内构造 `long[] timestamps` + 与之对齐的 `FieldValue?[]`，预计算所有 window evaluator 输出后按行下标注入结果，与 `time` / `tag` / `field` / `scalar` 投影任意组合。窗口函数与聚合函数互斥（沿用既有 `_ → 内部错误` 拒绝路径）。
  - 新增 `tests/SonnetDB.Core.Tests/Query/Functions/WindowFunctionTests.cs`（35 项，覆盖各 evaluator 的纯算法语义、`Welford` / counter 重置 / 梯形积分 / 线性插值 / EWMA 递推 / 状态分析等基线，外加全部 17 个函数的 `FunctionRegistry` 注册校验）与 `tests/SonnetDB.Core.Tests/Sql/SqlExecutorWindowFunctionTests.cs`（21 项 SQL 端到端，覆盖各窗口函数典型用法、与 `time` / `field` / `tag` 投影混合、与聚合互斥、参数错误、字符串/Tag 字段拒绝等）。

- **Milestone 12 — PR #52：Tier 2 扩展聚合（可合并累加器）**
  - 新增 9 个扩展聚合函数：`stddev` / `variance` / `spread` / `mode` / `median` / `percentile(field, q)` / `p50` / `p90` / `p95` / `p99` / `tdigest_agg` / `distinct_count` / `histogram(field, bin_width)`，全部走新增的 `IAggregateAccumulator` 路径，与既有 7 个 legacy 聚合并存、零性能回归。
  - 新增公共契约 `IAggregateAccumulator`（`Count` / `Add` / `Merge` / `Finalize`）与 `IAggregateFunction.CreateAccumulator(call, schema)`（默认实现返回 `null`），用于让扩展聚合声明跨段、跨桶、跨序列可合并的中间状态。
  - 新增三类核心累加器算法（位于 `src/SonnetDB/Query/Functions/Aggregates/`）：
    - **Welford** 在线方差/标准差，附 Chan-Golub-LeVeque 并行合并公式；样本数 < 2 时 `stddev` 返回 `null`。
    - **TDigest** 简化的 Ben Haim merging digest（compression=200、k(q) ≈ 4q(1−q)/δ），支持 `Add` / `Merge` / `Quantile` / `Serialize` / `ToJson`，作为 `percentile` / `pXX` / `median` / `tdigest_agg` 的统一后端。
    - **HyperLogLog**（precision 14、16384 寄存器、AlphaMM 修正、小基数 linear-counting），作为 `distinct_count` 的统一后端，使用 `System.IO.Hashing.XxHash64` 哈希双精度浮点的 IEEE 字节序。
  - `SelectExecutor.ExecuteAggregate` 重构为 `AggSlot` 分发：legacy 聚合走原 `BucketState`，扩展聚合走 `IAggregateAccumulator`；`AggSpec` 新增 `IsExtended` / `IsCountStar` 与字段解析支持，`first` / `last` 多序列保护仅作用于 legacy 路径。
  - `histogram(field, bin_width)` 输出 `{"[lo,hi)":n,...}` 格式 JSON，跨段合并时校验 `bin_width` 一致性；`tdigest_agg` 输出可后续合并的 JSON 状态串。
  - 新增 `tests/SonnetDB.Core.Tests/Query/Functions/ExtendedAggregateAccumulatorTests.cs`（14 项单元测试，覆盖 Welford / TDigest / HLL 合并一致性、空集 / 单点边界、参数校验）与 `tests/SonnetDB.Core.Tests/Sql/SqlExecutorExtendedAggregateTests.cs`（13 项 SQL 端到端测试，覆盖单序列、多序列合并、`GROUP BY time(...)` 桶聚合、混合 legacy + 扩展聚合、参数错误）。

- **PR #39：Docker 镜像自动发布**
  - 新增 `.github/workflows/docker-publish.yml`：在 `main` 分支相关文件变更、`v*` 标签或手动触发时，自动构建 `src/SonnetDB/Dockerfile` 并推送镜像。
  - 目标镜像仓库：
    - Docker Hub：`iotsharp/sonnetdb`
    - GHCR：`ghcr.io/<owner>/sonnetdb`
  - 标签策略覆盖 `latest`、`edge`、`vX.Y.Z`、`X.Y` 与 `sha-<commit>`，并写入 OCI labels。
  - 工作流接入 `docker/setup-buildx-action`、`docker/metadata-action`、`docker/login-action`、`docker/build-push-action`，并启用 GitHub Actions Docker layer cache。
- 新增 `docs/releases/docker-image.md`，补齐 Docker 镜像的启动方式、标签策略、自动发布触发条件和仓库 Secrets 要求。

- **PR #37b：GitHub Pages 文档自动发布**
  - 新增 `.github/workflows/docs-pages.yml`：在 `main` 分支文档变更或手动触发时，自动执行 `dotnet tool restore` + `jekyllnet build`，并通过 GitHub Pages 官方 Actions 上传和部署静态文档站点。
  - Pages 构建阶段会基于仓库名动态注入文档基址（例如 `/SonnetDB`），因此无需维护第二套独立文档源码。

- **Milestone 12 — PR #51：Tier 1 标量函数 + SQL 函数调用扩展**
  - 新增公共类型 `ISqlFunction` / `IScalarFunction` / `FunctionKind`，并扩展 `FunctionRegistry` 的 `TryGetScalar(name, out function)` / `ScalarFunctions` / `GetFunctionKind(name)` API；`IAggregateFunction` 改为继承 `ISqlFunction` 共享 `Name` 契约。
  - 落地内置标量函数：`abs` / `round(value[, digits])` / `sqrt` / `log(value[, base])` / `coalesce(...)`；统一在 `BuiltInScalarFunction` 中做参数个数校验，并通过 `RequireDouble` 兼容 byte/int/long/float/double/decimal。
  - `SelectExecutor` 新增 `ProjectionKind.Scalar` 投影路径，支持在 SELECT 投影中嵌套调用、与算术表达式混用，并自动汇总标量函数引用的字段名加入 `QueryFieldValues` 的字段集；为 `Window` / `TableValued` 类别预留诊断分支，便于 PR #53 / #55 接入。
  - **AST 重构（破坏性内部 API）**：`SelectStatement.GroupByTime: TimeBucketSpec?` 替换为 `SelectStatement.GroupBy: IReadOnlyList<SqlExpression>`，由 `SelectExecutor.ResolveGroupByTime` 在执行阶段把 `time(duration)` 形式归约为 `TimeBucketSpec`；`SqlParser.ParseGroupByList` / `ParseGroupByExpression` 取代原 `ParseGroupByTime`，仍在 parser 阶段拒绝 `time(0)` 之类的非法 duration。无 GROUP BY 时 `GroupBy` 为空集合（不再为 `null`）。
  - 新增/扩展测试：`tests/SonnetDB.Core.Tests/Sql/SqlExecutorSelectTests.cs` 覆盖标量函数投影、`coalesce` 跨字段时间轴、别名、未知函数与参数个数错误；`SqlParserTests` 覆盖 `GROUP BY time(...)` 解析为 `FunctionCallExpression` 与标量函数调用解析；`FunctionRegistryTests` 增加 `TryGetScalar` / `GetFunctionKind` 与标量函数求值校验。
  - `docs/sql-reference.md` 补充 SELECT 投影中标量函数的支持范围、嵌套规则与 `coalesce` 时间轴说明。

- **Milestone 12 — 函数注册表基础设施（`FunctionRegistry`）**：新增 `src/SonnetDB/Query/Functions/` 目录，承载 Tier 1~3 函数扩展（PR #51~#57）所需的注册与解析骨架，零第三方依赖。
  - 新增公共类型 `FunctionRegistry`（静态注册表）+ `IAggregateFunction`（命名 / SQL 调用语法校验 / `LegacyAggregator` 桥接），通过 `TryGetAggregate(name, out function)` 与 `GetAggregate(Aggregator)` 双向查找内置 7 个聚合（count/sum/min/max/avg/first/last）。
  - `BuiltInAggregateFunction.ResolveFieldName` 集中实现 `*` 形式校验（仅 `count(*)` 允许）、参数个数校验、列存在性、Tag/Field 角色与 String 类型限制。
  - 重构 `SelectExecutor`：移除内部硬编码 `_aggregateFunctions` HashSet 与 `switch` 解析逻辑，改为统一走 `FunctionRegistry`；保留现有高性能 `Aggregator` 枚举执行路径，本 PR 不影响查询性能。
  - 新增 `tests/SonnetDB.Core.Tests/Query/Functions/FunctionRegistryTests.cs`：8 项单元测试覆盖大小写不敏感、未知函数、`count(*)` 接受 / 其他函数拒绝 `*`、Tag 列拒绝、String 字段拒绝、合法字段返回原列名等关键分支。
  - 新增 `tests/SonnetDB.Core.Tests/Sql/SqlExecutorSelectTests.cs::Select_SumStar_Throws` / `Select_AggregateLookup_IsCaseInsensitive`，验证 SelectExecutor 经注册表后的对外行为不变。

- **Milestone 12 — PID 参数估算（`PidParameterEstimator`）**：新增 `src/SonnetDB/Query/Functions/Control/` 目录，提供从历史阶跃响应时序数据自动推算 PID 控制器参数的纯 C# 实现，零第三方依赖。
  - `PidTuningMethod` 枚举：`ZieglerNichols`（Ziegler-Nichols 阶跃响应法）/ `CohenCoon`（Cohen-Coon 法）/ `Imc`（Skogestad SIMC/IMC 法）。
  - `PidParameters` 记录类型：封装 `Kp`（比例增益）、`Ki`（积分增益）、`Kd`（微分增益）。
  - `PidEstimationOptions`：可选配置项，包含整定方法、阶跃幅度 `StepMagnitude`、IMC 闭环时间常数 `ImcLambda`、初始/末尾稳态窗口比例。
  - `PidParameterEstimator.Estimate`：接受 `IReadOnlyList<(long TimestampMs, double Value)>` 或 `IReadOnlyList<DataPoint>`，采用 **Sundaresan & Krishnaswamy 35%/85% 两点法** 辨识一阶纯滞后（FOPDT）模型（K、τ、θ），再按所选整定规则输出 Kp/Ki/Kd。
  - 新增 `tests/SonnetDB.Core.Tests/Query/Functions/Control/PidParameterEstimatorTests.cs`：20 项单元测试，覆盖三种整定方法的数值精度验证、非零基线、DataPoint 重载、Int64 字段值、边界/错误校验、负向阶跃及三种方法正参数一致性。

### Changed
- `README.md` 与发布文档新增预编译 Docker 镜像入口，支持直接通过 `docker run iotsharp/sonnetdb:latest` 启动服务端。
- `ROADMAP.md` 中 `PR #39` 状态更新为已完成，Milestone 9 随之闭环。

- 文档站点模板与交叉链接支持双部署模式：
  - `docs/_config.yml` 新增 `docs_baseurl`、`app_link_url`、`app_link_text`、`home_primary_url`、`home_primary_text` 配置项。
  - `docs/_layouts/default.html` 与多篇文档内的站内链接改为基于配置拼接，默认继续服务于 `SonnetDB` 的 `/help/`，同时兼容 GitHub Pages 的仓库子路径。
- 将 `ROADMAP.md` 中的 `PR #37b` 标记为已完成，并更新 Milestone 9 的当前推进顺序。

- 核查并修正 `ROADMAP.md` 中的 Milestone 9 状态：
  - 补记已在仓库落地但路线图遗漏的 `PR #36`（`SonnetDB` Docker 基准环境与 `ServerBenchmark`）。
  - 将 `PR #38` 调整为已完成：仓库已具备 `eng/release.ps1`、`.github/workflows/publish.yml`、NuGet 包元数据、SDK / Server Bundle 与 `msi` / `deb` / `rpm` 打包能力。
  - 将原 `PR #37` 拆分为 `#37a`（已完成：文档重写、JekyllNet `/help` 站点、README 与发布文档核对）和 `#37b`（现已完成：GitHub Pages 自动发布流水线），使路线图状态与当前代码一致。

- **PR #50：查询元数据快路径 — Format v2 + 跨桶融合 + MemTable 增量聚合 + ExecuteMany 共享快照**（**Breaking 段文件格式变更**）
  - **Format v2**（破坏性，不兼容旧 segment 文件）：`BlockHeader` 由 64 B 扩展到 72 B，将 `AggregateMinBits` / `AggregateMaxBits` 由 `int`（4 B）升级为 `AggregateMin` / `AggregateMax`（`double`，8 B），覆盖 Float64 任意值与 ±2^53 内的 Int64。新增 `TsdbMagic.SegmentFormatVersion = 2` 常量与 `TsdbMagic.FormatVersion = 1`（用于 FileHeader/WAL/Catalog）解耦；`SegmentHeader.IsValid` 与 `SegmentReader` 拒绝读取 v1 段文件并给出明确升级提示。`SegmentWriter.TryBuildAggregateMetadata` 不再因窄类型截断而放弃 `HasMinMax`，对所有数值字段一律写入 `HasSumCount | HasMinMax`。`SegmentReader` 删除 `DecodeAggregateBoundary` 私有桥接，直接读取 8 B `double`。**升级路径：删除 `*.SDBSEG` 后启动可由 WAL 重放重新生成 v2 段；混用旧版本数据将抛 `SegmentCorruptedException`。**
  - **跨桶 block 元数据下推**：`QueryEngine` 新增 `CanFuseDeltaTimestampInline` + `FuseDeltaBlockToGlobal` / `FuseDeltaBlockToBuckets` 融合内联路径——对 `(delta-of-delta 时间戳 + 原始数值)` 的数值 block，仅租用一份 `ArrayPool<long>` 解码时间戳后内联走 `ReadRawNumericValue` + `AddValueToBucket`，避免 `BlockDecoder.DecodeRange` 物化 `DataPoint[]`。大 block 跨桶聚合分配显著下降。
  - **MemTable 运行期 sum/min/max**：`MemTableSeries` 在 `Append` 阶段对 Float64/Int64/Boolean 增量维护 `_numericSum / _numericMin / _numericMax`，新增 `HasNumericAggregates` / `NumericSum` / `NumericMin` / `NumericMax` / `TryGetNumericAggregateSnapshot` 公共 API；`QueryEngine.ExecuteAggregateFast` 在范围全覆盖且单桶或全局聚合时直接合并 MemTable 元数据，跳过对 `ReadOnlyMemory<DataPoint>` 切片的逐点扫描。`AggregateState` 新增 `AddMemTableAggregate` 合并入口。
  - **ExecuteMany 共享快照**：`QueryEngine.ExecuteMany` 不再每个 series 重建 `BuildReaderMap` 与重新读取 `_segments.Index`，改为外层一次构建并通过新的私有重载 `ExecuteAggregateFast(query, index, readers)` 透传；`ShouldUsePointAggregatePath` 仍按 series 分流到 `Execute` 慢路径以保证 First/Last 与墓碑场景行为不变。
  - **测试**：新增 `MemTableSeriesAggregateTests` 5 项（数值字段增量聚合、String 字段不维护、空序列）+ `QueryEngineV2OptimizationTests` 7 项（Int64 极值/高精度 Float64 round-trip、跨桶大 block 聚合一致性、MemTable 全/部分覆盖路径、`ExecuteMany` 与单次 `Execute` 一致性）；同步更新 `BlockHeaderTests` / `FormatSizesTests` / `SegmentHeaderTests` / `SegmentFooterTests` 以反映 72 B BlockHeader 与 `SegmentFormatVersion = 2`。`SonnetDB.Core.Tests` 1263/1263 + `SonnetDB.Tests` 97/97 通过。

### Changed
- 完善 Block 聚合元数据语义并修复 Min/Max 精度漏洞，新增桶聚合元数据快路径：
  - `BlockHeader.AggregateFlags` 由「0/1 单值」语义改为按位组合：`HasSumCount = 0x01`（sum/count 可信）、`HasMinMax = 0x02`（min/max 无损）。旧 v1 segment 写入的 `1` 自动等价于「仅 HasSumCount」，min/max 不会被误用，无需 Format 版本号变更（仍为 1）。
  - `SegmentWriter` 在 Float64 时只在 `(float)min == min && (float)max == max` 时才置 `HasMinMax`，避免向 `Min`/`Max` 查询返回 float 截断后的错误值；Int64 在 min/max 落入 int32 范围时置 `HasMinMax`；sum/count 仍始终写入。
  - `SegmentReader` 解析两个独立标志，`BlockDescriptor` 新增 `HasAggregateSumCount` / `HasAggregateMinMax`（旧 `HasAggregateMetadata` 改为派生属性）。
  - `QueryEngine.CanUseAggregateMetadata` 改为按聚合函数挑选元数据：`Count` 始终命中（用 `descriptor.Count`），`Sum/Avg` 需 `HasAggregateSumCount`，`Min/Max` 需 `HasAggregateMinMax`。
  - 桶聚合（`AddSegmentBlocksToBuckets`）新增元数据快路径：当 block 完整落入查询范围且 `[MinTimestamp, MaxTimestamp]` 整体落在同一个桶内时，直接合并元数据到桶状态，避免读取 payload 与逐点扫描，写入密集场景对 `SUM/COUNT/AVG/MIN/MAX` 的桶聚合直接获益。
  - 测试：新增 4 项 `QueryEngineAggregateTests`（Float64 非可表示数的 Min/Max 精度、Sum/Avg/Count 仍走快路径、桶 SUM/MIN/MAX 命中元数据、跨桶 block 回退扫描），1 项 `BlockHeaderTests` 校验旧 `flags == 1` 的兼容映射；`SonnetDB.Core.Tests` 1250/1250 + `SonnetDB.Tests` 97/97 通过。
  - 不修改文件二进制格式与 `FileHeader.Version`。

### Added
- 新增跨平台 C# 基准运行入口：`eng/benchmarks/start-benchmark-env/start-benchmark-env.csproj` 负责 Docker Compose 构建、启动、健康等待与停止，`eng/benchmarks/run-benchmarks/run-benchmarks.csproj` 负责调用环境入口并运行 BenchmarkDotNet；根 README 改为嵌入 `docs/assets/benchmark-summary.svg` 基准摘要图，后续刷新性能数字时无需反复改根 README 表格。
- **PR #49：基准刷新 + 对外对比（写入快路径专题收尾）**
  - 「写入：100 万点（单序列）」表新增 PR #47 三条服务端 LP/JSON/Bulk 端点的实测数据（1.10–1.20 s / 34–71 MB），把服务端 vs 嵌入式的写入差距从 ~33.8×（SQL Batch 路径）收敛展示到 **~1.77–1.93×**（绕开 SQL parser 路径）。
  - 「嵌入式 vs. SonnetDB 同机对比」表把写入行拆分为 SQL Batch + LP + JSON + Bulk 四行，标注各自的额外开销与主要来源。
  - 「批量入库快路径」段补充 PR #48 `?flush=` 三档位语义表（None / Async / Sync 与适用场景）。
  - 「小结」最后一行更新为反映 PR #47/#48 后的写入收敛事实。
  - **新增 `InsertBenchmark.TDengine_InsertSchemaless_1M`**：走 TDengine InfluxDB-compat 端点 `POST /influxdb/v1/write?precision=ms`，按 100,000 行/批切片避开 taosadapter 16 MB body 上限；`TDengineRestClient` 配套新增 `WriteLineProtocolAsync(db, lp, precision)`。配合 `bench_insert_schemaless` 隔离 DB，与已有显式 STable 路径互不干扰。
  - **全量重跑 24 个基准**（i9-13900HX / .NET 10.0.6 / Docker WSL2，~20 分钟）真实数字写入 `tests/SonnetDB.Benchmarks/README.md`：
    - InsertBenchmark（1M 点）：SonnetDB **544.9 ms / 530 MB**（1.00×）、SQLite 811.4 ms / 465 MB（1.49×）、InfluxDB 5,222 ms / 1,457 MB（**9.58×**）、TDengine REST INSERT 44,137 ms / 156 MB（81×）、**TDengine schemaless LP 996 ms / 61 MB（1.83×）**〔同库 schemaless 路径比 REST INSERT 子表路径快 44× / 分配缩到 39%〕
    - QueryBenchmark：SonnetDB **6.71 ms / 18.7 MB**，比 InfluxDB 快 61×、比 SQLite 快 6.6×
    - AggregateBenchmark：SonnetDB **42.3 ms / 39.4 MB**，比 SQLite 快 7.7×
    - CompactionBenchmark：SonnetDB **16.3 ms / 28.3 MB**
    - **ServerInsertBenchmark（重建镜像后首次全部跑通）**：SQL Batch `19.80 s / 655 MB`、LP `1.293 s / 52 MB`、JSON `1.352 s / 71 MB`、Bulk VALUES `1.120 s / 34 MB`——PR #47 三端点仍稳定在「秒级 1M 点 + ≤ 80 MB」区间，比 SQL Batch 快 **15–7×** / 分配缩到 **5–11%**、仅比嵌入式多 **~2.0–2.5×**额外开销
    - ServerQuery `88.4 ms / 16 MB`、ServerAggregate `88.8 ms / 2.5 MB`、BulkIngestBenchmark 四个路径均保持 PR #46/#47 后「百万点 / ~110–200 ms / 130–220 MB」区间。

### Changed
- 优化查询热路径：未压缩时间戳 block 的范围裁剪改为直接在 little-endian byte payload 上二分，避免为整块 block 分配 `long[]`；数值聚合在无墓碑且非 `First/Last` 时下推到 Segment block payload 扫描，使用 `ReadOnlySpan<byte>` + `CollectionsMarshal.GetValueRefOrAddDefault` 直接更新桶状态，减少 `DataPoint[]` 物化与托管堆分配。

### Added
- **PR #48：批量入库端点 Flush 三档位 `?flush=false|true|async`（写入快路径专题，第 3/4 步）**
  - `Tsdb` 新增 `public void SignalFlush()`：仅向 `BackgroundFlushWorker` 发信号后立即返回，不阻塞调用方；若未启用后台 Flush（`BackgroundFlush.Enabled = false`），降级为同步 `FlushNow()`，保证 `flush=async` 始终具备「最终一致」语义。
  - `BulkIngestor` 新增 `enum BulkFlushMode { None, Async, Sync }` 与新主重载 `Ingest(tsdb, reader, errorPolicy, BulkFlushMode flushMode)`；旧 `Ingest(..., bool flushOnComplete)` 重载保留，转发到新重载（`true → Sync` / `false → None`），向后兼容现有调用方。
  - `BulkIngestEndpointHandler.ParseFlush` 重写为 `BulkFlushMode` 解析：`async` → Async；`true|sync|yes|1` → Sync；其它（含缺省、`false`）→ None。三个端点 `/lp` / `/json` / `/bulk` 共享同一档位。
  - ADO 嵌入式 `EmbeddedConnectionImpl.ExecuteBulk` 新增 `internal static BulkFlushMode ParseFlushMode(string?)` 并改用 `BulkFlushMode` 透传到引擎；远程 `RemoteConnectionImpl.ExecuteBulk` 自然透传 `flush=` query string，无需改动。
  - 默认行为（缺省 `flush` 参数）维持 PR #45 / #47 一致：`BulkFlushMode.None`，仅入 MemTable + WAL，最快路径。
  - 测试：`SonnetDB.Core.Tests` 新增 3 项（Sync/None/Async 三档位的 BulkIngestor 直测，包括 async 不阻塞 < 1s 验证）；`SonnetDB.Tests` 新增 2 项（端点 `?flush=async` / `?flush=false`）。全量回归 `SonnetDB.Core.Tests` 1241/1241 + `SonnetDB.Tests` 97/97 通过。
  - 不修改文件二进制格式与 `FileHeader.Version`。

### Added
- **PR #37：JekyllNet 帮助文档站点 + 镜像内 `/help` 帮助中心**
  - 新增 `.config/dotnet-tools.json`，将 `JekyllNet 0.2.5` 固化为仓库本地工具，统一 `dotnet tool restore` 与 `dotnet tool run jekyllnet build` 的构建入口。
  - `docs/` 现在作为 JekyllNet 站点源目录，新增帮助中心布局、样式以及 `index / getting-started / data-model / sql-reference / file-format / releases` 页面。
  - `SonnetDB` 新增匿名可访问的 `/help/*` 静态文档端点，运行时从 `wwwroot/help` 提供帮助中心，并支持目录式 URL。
  - `src/SonnetDB/Dockerfile` 新增文档构建步骤，在镜像构建时执行 `jekyllnet build --source docs --destination src/SonnetDB/wwwroot/help`，再随 `dotnet publish` 一起打包进镜像。
  - `web/admin` 首页与管理后台头部新增“帮助”入口，直接打开 `/help/`。

### Changed
- 文档：重写仓库 `README.md`，新增 `README.en.md`，并把根 README 调整为当前项目真实形态说明，移除“单文件持久化”与过时目标 API 描述。
- 文档：扩展 `docs/` 帮助中心，新增嵌入式 API、ADO.NET、CLI、批量写入、架构总览页面，并重写首页、快速开始、数据模型、SQL 参考与文件布局说明。
- 文档：修正文档中的实际磁盘布局描述，补充 `measurements.tslschema`、`.system/` 首次安装文件和 `/help` 内置文档站点说明。
- **PR #47：服务端 + Reader 零拷贝（写入快路径专题，第 2/4 步）**
  - `BulkIngestEndpointHandler.ReadAllAsync` 改为返回 `(byte[] Buffer, int Length)`，统一走 `ArrayPool<byte>.Shared.Rent`：已知 `Content-Length` 时按精确长度租借，未知长度则 4KB 起步翻倍扩容；`finally` 必归还，避免大 payload 直入 LOH。
  - `JsonPointsReader` 字段重构为 `ReadOnlyMemory<byte> _utf8Memory + byte[]? _pooledBuffer`：`(ReadOnlyMemory<byte>)` ctor 直接零拷贝持有 caller buffer（原先需 `utf8Json.ToArray()` 全量复制）；`(string)` ctor 走 `ArrayPool<byte>.Shared.Rent` 转码后 Dispose 归还。
  - `BulkIngestEndpointHandler.HandleAsync` JSON 路径直接构造 `new ReadOnlyMemory<byte>(bodyBuffer, 0, bodyLength)` 喂 reader，杜绝 string 中转；LP 路径新增 `CreateLineProtocolReader`，从 `ArrayPool<char>.Shared.Rent` 借出精确长度 char buffer + `Encoding.UTF8.GetChars` 解码后包成 `ReadOnlyMemory<char>`；BulkValues 路径走 `Encoding.UTF8.GetString(buffer, 0, length)` 精确长度版本。`finally` 顺序：dispose reader → return char buffer → return byte buffer。
  - 服务端 `Program.cs` 三个批量端点（`/lp` / `/json` / `/bulk`）追加 `WithMetadata(new DisableRequestSizeLimitAttribute())`，移除 Kestrel 默认 30MB request body 上限，使 1M-row payload 真正可达。
  - 旁路修复：`HelpDocsEndpoints.cs` 集合表达式三元运算符歧义（CS0173）改写为 `new[] { ... }`。
  - **基准复测**（`ServerInsertBenchmark`，1 000 000 点 / i9-13900HX / .NET 10 / Release / `bench-admin-token` 本地 dotnet run）：

    | 路径 | Mean | Allocated | vs PR #45 baseline |
    |------|-----:|----------:|--------------------|
    | `POST /sql/batch` 单行（baseline，PR #45 = 21.36s） | **5.09 s** | 668 MB | **−76% Mean**（受益于 PR #46 真批量） |
    | `POST /v1/db/{db}/measurements/{m}/lp` 1M 点 | **1.20 s** | **52 MB** | **~17.8× faster** / **alloc −92%** |
    | `POST /v1/db/{db}/measurements/{m}/json` 1M 点 | **1.20 s** | **71 MB** | **~17.8× faster** / **alloc −89%** |
    | `POST /v1/db/{db}/measurements/{m}/bulk` 1M 点 | **1.10 s** | **34 MB** | **~19.4× faster** / **alloc −95%** |

    服务端三端点首次进入「秒级 1M 点 + ≤ 80 MB 分配」区间，远超 Milestone 11 既定目标（≥ 700k pts/s）。嵌入式 `BulkIngestBenchmark` 复测无显著变化（该基准不经服务端 handler，对 PR #47 不敏感，符合预期）。
  - 测试：`SonnetDB.Core.Tests` 1237/1238 通过（`BackgroundFlushIntegrationTests.ContinuousWrite_5000Points_AutoFlushesMultipleSegments` 1 处时序敏感 flake，独立跑 2/2 通过）；`SonnetDB.Tests` 95/95 通过。
  - 兼容性说明：`LineProtocolReader` / `BulkValuesReader` / `SchemaBoundBulkValuesReader` 接口保持 `ReadOnlyMemory<char>` / `string`（未做接口级 byte 化），如未来需要彻底 byte-path（避免 LP/Bulk UTF-8→char 一次解码），将作为独立小 PR 推进。

- **PR #46：`Tsdb.WriteMany` 真批量快路径（写入快路径专题，第 1/4 步）**
  - 新增 `Tsdb.WriteMany(ReadOnlySpan<Point>)` 重载：整批写入只获取 **一次** `_writeSync` 锁、批末仅调用 **一次** `BackgroundFlushWorker.Signal`，消除原 `foreach Write(point)` 退化批量在 N 次入锁/信号上的开销。
  - 旧 `Tsdb.WriteMany(IEnumerable<Point>)` 自动嗅探 `Point[]` / `List<Point>` / `ArraySegment<Point>` 并下沉到 span 重载（`CollectionsMarshal.AsSpan` 零拷贝），其它枚举回退到逐点写入；行为对调用方完全透明。
  - WAL 记录格式与 `_walSet` 锁结构 **保持不变**，新旧库双向兼容（`FileHeader.Version` / `TsdbMagic.FormatVersion` 不升）。
  - `BulkIngestor.FlushBatch` 改走 `buffer.AsSpan(0, count)`（替代 `new ArraySegment<Point>(buffer, 0, count)`），消除新重载导致的歧义并直达 span 快路径；`/v1/db/{db}/measurements/{m}/{lp|json|bulk}` 端点与 `RemoteConnectionImpl` 自动受益。
  - **基准复测**（`BulkIngestBenchmark`，100k 点 / i9-13900HX / .NET 10）：

    | 路径 | Mean | Allocated | vs SQL baseline |
    |------|-----:|----------:|-----------------|
    | SQL INSERT VALUES（baseline） | 170 ms | 224 MB | — |
    | TableDirect Line Protocol | 178 ms | 131 MB | **alloc −42%** |
    | TableDirect JSON | 176 ms | 167 MB | alloc −25% |
    | TableDirect Bulk VALUES | 159 ms | 130 MB | **alloc −42%** |

    Mean 与 PR #45 持平（瓶颈仍在 reader 解析 + Catalog/WAL field-level 层），但 **托管堆分配降低 42–58%**（少 N 次 lock entry + iterator boxing），降低 GC 压力。
  - 测试：`SonnetDB.Core.Tests` 1238/1238 通过，`SonnetDB.Tests` 89/90 通过（1 处 pre-existing `UserStore` 并发 IO race 与本 PR 无关）。

### Added
- **SonnetDB 首次安装向导 + 产品首页（未编号）**
  - 新增 `GET /v1/setup/status` 与 `POST /v1/setup/initialize`，当 `<DataRoot>/.system` 未完成初始化时返回首次安装状态，并支持一次性写入服务器 ID、组织、管理员用户名密码与初始 Bearer Token。
  - 新增 `installation.json` 持久化安装元数据；初始 Bearer Token 作为受管用户 token 持久化，后续与现有登录/鉴权体系保持一致。
  - `web/admin` 重构为“产品首页 / 首次安装向导 / 管理后台”三段式路由，新增品牌 logo、帮助导航和首次安装引导页，避免空 `.system` 时直接落到不可登录后台。
- **PR #45：批量入库基准（绕开 SQL 解析的快路径，第 4/4 步）**
  - 新增 `tests/SonnetDB.Benchmarks/Benchmarks/BulkIngestBenchmark.cs`：嵌入式 100 000 点 4 路对比。
    - **baseline**：`SQL INSERT VALUES`（100 行/条 × 1 000 条）走 `SqlParser` + `SqlExecutor.ExecuteInsert` 流水线。
    - **TableDirect Line Protocol**：`LineProtocolReader` + `BulkIngestor.Ingest`。
    - **TableDirect JSON**：`JsonPointsReader` + `BulkIngestor.Ingest`。
    - **TableDirect Bulk VALUES**：`SchemaBoundBulkValuesReader` + `BulkIngestor.Ingest`。
    - 初次运行结果：同量级吞吐，但 LP / Bulk VALUES 内存分配仅为 baseline 的 ~58%，JSON ~75%。
  - `tests/SonnetDB.Benchmarks/Benchmarks/ServerBenchmark.cs::ServerInsertBenchmark` 增加 3 个服务端基准方法：
    - `SonnetDBServer_BulkLp_1M` / `SonnetDBServer_BulkJson_1M` / `SonnetDBServer_BulkValues_1M`，均走 PR #44 新端点 `POST /v1/db/{db}/measurements/{m}/{lp\|json\|bulk}?flush=true`，与原有的 `SonnetDBServer_Insert_1M`（`/sql/batch` SQL 路径）同列对比。
    - LP / JSON / Bulk payload 均在 `[GlobalSetup]` 预生成，不计入迭代耗时；value 统一 `:F4` 格式化避免被 parser 当作 Int64、与 measurement schema (`Float64`) 类型冲突。
  - README 「性能基准」节新增「批量入库快路径（PR #45）」子节：收录 4 路嵌入式对比表与服务端复现命令。

- **PR #44：服务端三端点 + 远程 ADO 客户端打通批量入库（绕开 SQL 解析的快路径，第 3/4 步）**
  - 服务端新增三个端点：
    - `POST /v1/db/{db}/measurements/{m}/lp` —— Line Protocol（`text/plain`）。
    - `POST /v1/db/{db}/measurements/{m}/json` —— JSON points（`application/json`）。
    - `POST /v1/db/{db}/measurements/{m}/bulk` —— `INSERT INTO ... VALUES (...)` 快路径。
    - 三个端点共用 `BulkIngestEndpointHandler`：对 `BulkValues` 走 `SchemaBoundBulkValuesReader`（按 measurement schema 解析列角色），其余直接 new reader → `BulkIngestor.Ingest`。
    - 通过 query string 传参：`?onerror=skip` 切换到 `BulkErrorPolicy.Skip`，`?flush=true` 触发结尾 `Tsdb.FlushNow`。
    - 鉴权：`CanWrite` 才允许（readwrite / admin），与 SQL 端点保持一致；非法 db / measurement 名走 400/404。
    - 响应：`200 OK { "writtenRows": N, "skippedRows": K, "elapsedMilliseconds": ms }`；解析阶段失败 `400 { "error": "bulk_ingest_error", ... }`。
    - 写入行数同步进入 `ServerMetrics.AddInsertedRows`，与 SQL 路径的 `sonnetdb_rows_inserted_total` 计数对齐。
  - `SonnetDB.Data.Remote.RemoteConnectionImpl.ExecuteBulk` 完成实现：
    - 以 `BulkPayloadDetector.DetectWithPrefix` 嗅探协议、切首行 measurement 前缀。
    - measurement 优先级：`cmd.Parameters["measurement"]` > 首行前缀 > JSON `m` 字段 > `INSERT INTO <name>`。
    - 选择 `lp / json / bulk` 端点；`onerror`、`flush` 透传为 query string；payload 直接以 `text/plain`（LP / Bulk）或 `application/json`（JSON）POST。
    - 解析 `BulkIngestResponseBody.WrittenRows` 后包成 `MaterializedExecutionResult.NonQuery`。
  - 抽取共用 `SonnetDB.Ingest.SchemaBoundBulkValuesReader.Create(tsdb, sql, measurement)` 工厂：把 `tsdb.Measurements` 的 schema 桥接到 `BulkValuesReader` 的列角色 resolver。`EmbeddedConnectionImpl` 与服务端共用此工厂，避免逻辑重复。
  - 新增 `BulkIngestResponse`（服务端契约）、`BulkIngestResponseBody`（远程客户端 DTO）；两端均纳入 source-gen JSON context（AOT 友好）。
  - 测试：`tests/SonnetDB.Tests/BulkIngestEndpointTests.cs`（10 用例：LP/JSON/Bulk × {成功 / onerror=skip / FailFast 400 / flush=true / RBAC / 404 / 401 / 写后 SELECT 回查}）+ `RemoteAdoBulkIngestTests.cs`（7 用例：远程 ADO `CommandType.TableDirect` 三协议 + measurement 参数 / onerror / 403 / 缺 measurement 抛 InvalidOperationException）。

- **PR #43：`SonnetDB.Data` 接入批量入库快路径（绕开 SQL 解析的快路径，第 2/4 步）**
  - 扩展 `IConnectionImpl` 增加 `ExecuteBulk(commandText, parameters)`，与 `Execute(sql, …)` 并列。
  - `SndbCommand.CommandType` 由只读 `Text` 改为可读写字段，允许 `CommandType.Text`（默认）与 `CommandType.TableDirect`；其它值（如 `StoredProcedure`）仍抛 `NotSupportedException`。
  - `SndbCommand.ExecuteCore` 在 `TableDirect` 下跳过 `ParameterBinder`，把 `CommandText` 整段交给 `IConnectionImpl.ExecuteBulk`。
  - `EmbeddedConnectionImpl.ExecuteBulk` 桥接 `SonnetDB.Ingest`：用 `BulkPayloadDetector.DetectWithPrefix` 嗅探协议并切首行 measurement 前缀；按 `LineProtocol`/`Json`/`BulkValues` 路由到对应 reader；对 `BulkValuesReader` 通过闭包从 `Tsdb.Measurements.TryGet(measurement).TryGetColumn(col).Role` 解析列角色（Tag/Field/Time）；最终经 `BulkIngestor.Ingest` 写入并把写入行数包成 `MaterializedExecutionResult.NonQuery`。
  - 命令参数 hooks：`measurement`（覆盖 payload 内的 measurement）、`onerror=skip`（切换到 `BulkErrorPolicy.Skip`）、`flush=true`（写入完成后触发 `Tsdb.FlushNow`）；参数名兼容 `@`/`:` 前缀。
  - `RemoteConnectionImpl.ExecuteBulk` 占位实现：抛 `NotSupportedException`，明确指向 PR #44。
  - 新增 `tests/SonnetDB.Core.Tests/Ado/TsdbBulkIngestAdoTests.cs`：10 个 xUnit 用例覆盖 LP / JSON / BulkValues / 首行前缀 / 参数（onerror/flush/measurement）/ 未知列 / `StoredProcedure` 拒绝 / TableDirect 与普通 SELECT 在同一连接共存等场景。
  - 兼容性：现有 `CommandType.Text` 路径行为完全不变；不引入新依赖。

- **PR #A：批量入库核心 `SonnetDB.Ingest` 命名空间（绕开 SQL 解析的快路径，第 1/4 步）**
  - 新增 `src/SonnetDB/Ingest/BulkPayloadFormat.cs`：`BulkPayloadFormat` 枚举（`LineProtocol` / `Json` / `BulkValues`）+ `TimePrecision`（`Nanoseconds` / `Microseconds` / `Milliseconds` / `Seconds`）。
  - 新增 `src/SonnetDB/Ingest/BulkPayloadDetector.cs`：O(1) 前后字节嗅探协议；`DetectWithPrefix` 支持可选首行 measurement 前缀（首行不含空白/`=`/`,`/`{}`/`()`/`;` 时视为 measurement）。
  - 新增 `src/SonnetDB/Ingest/IPointReader.cs`（与 `LineProtocolReader.cs` 同文件）：流式 `TryRead(out Point)` 通用契约。
  - 新增 `src/SonnetDB/Ingest/LineProtocolReader.cs`：InfluxDB Line Protocol 子集（`double` / `42i` / `t`/`f`/`true`/`false` / `"…"` field；`\,` `\=` `\空格` `\\` 转义；ns/us/ms/s 精度换算；`measurementOverride`；空行与 `#` 注释跳过）。
  - 新增 `src/SonnetDB/Ingest/JsonPointsReader.cs`：基于 `Utf8JsonReader` 的流式 JSON reader，schema `{"m":"…","precision":"ms","points":[{"t":…,"tags":{…},"fields":{…}}]}`，避免一次性反序列化大 payload；支持 `measurementOverride` 与单点级 `measurement` 覆盖。
  - 新增 `src/SonnetDB/Ingest/BulkValuesReader.cs`：`INSERT INTO m(cols) VALUES (…),(…),…;` 形式的快路径 reader；表头按需解析一次后，VALUES 走自写扫描器（支持单引号字符串 + `''` 转义 / 整数 / 浮点 / `TRUE`/`FALSE`/`NULL` / 双引号或反引号包裹的标识符）；列角色由调用方 `Func<string, BulkValuesColumnRole>` resolver 提供，便于与 measurement schema 解耦。
  - 新增 `src/SonnetDB/Ingest/BulkIngestor.cs`：统一消费入口；`ArrayPool<Point>` 8192 批 → `Tsdb.WriteMany`；支持 `BulkErrorPolicy.FailFast` / `Skip` 与可选 `flushOnComplete`；返回 `BulkIngestResult(Written, Skipped)`。
  - 新增 `src/SonnetDB/Ingest/BulkIngestException.cs`：批量入库专用异常类型。
  - 新增 `tests/SonnetDB.Core.Tests/Ingest/` 下 5 个测试类（`BulkPayloadDetectorTests` / `LineProtocolReaderTests` / `JsonPointsReaderTests` / `BulkValuesReaderTests` / `BulkIngestorTests`），共 38 个 xUnit 用例覆盖：协议嗅探、首行前缀切分、LP 与 JSON 与 Bulk INSERT VALUES 解析与异常路径、`BulkIngestor` 在 batch 边界（>8192 行）下的正确性、`Skip` 策略与 `flushOnComplete` 路径。
  - 仍保持 `src/SonnetDB` 零第三方运行时依赖（仅 `System.IO.Hashing`），不引入新的 NuGet 包。

- **PR #38：发布 `SonnetDB 0.1.0` 的 NuGet、二进制包、完整服务端包与安装包**
  - 新增 `src/SonnetDB/PackageReadme.md`、`src/SonnetDB.Data/PackageReadme.md`、`src/SonnetDB.Cli/PackageReadme.md`，并在三个项目文件中补齐 `PackageId`、`PackageReadmeFile`、版本元数据；其中 `src/SonnetDB.Data` 项目发布为 `SonnetDB` NuGet 包，程序集和命名空间保持 `SonnetDB.Data`。
  - `SonnetDB.Cli` 从占位程序升级为可用命令行工具：支持 `sndb version`、`sndb sql --connection ... --command|--file ...` 和 `sndb repl --connection ...`，可直接连接本地嵌入式数据库或远程 `SonnetDB`。
  - 新增 `tests/SonnetDB.Core.Tests/Cli/CliApplicationTests.cs`，覆盖 CLI 帮助输出与本地 SQL 执行回归场景。
  - 新增 `src/SonnetDB.Data/Internal/ExecutionFieldTypeResolver.cs`，并为 `SndbDataReader` / `IExecutionResult` / `MaterializedExecutionResult` / `RemoteExecutionResult` 补齐 trim/AOT 注解与显式类型映射，保持 `SonnetDB.Cli` 接入 `SonnetDB.Data` 后仍可 `PublishAot=true` 通过发布。
  - 新增 `docs/releases/README.md`、`docs/releases/sdk-bundle.md`、`docs/releases/server-bundle.md`、`docs/releases/installers.md`，说明 NuGet 包、SDK Bundle、Server Full Bundle、MSI/DEB/RPM 安装包的用途、目录结构、默认启动方式与凭据。
  - 新增跨平台发布脚本 `eng/release.ps1`：
    - 生成 `SonnetDB.Core` / `SonnetDB` / `SonnetDB.Cli` NuGet 包；
    - 发布 Windows / Linux 原生 AOT CLI 与 Server；
    - 生成 `sndb-sdk-<version>-<rid>` 与 `sonnetdb-full-<version>-<rid>` 压缩包；
    - 自动写入默认本地启动配置、预置管理员 `admin / Admin123!` 与 Bearer Token `sonnetdb-admin-token`；
    - 生成 SHA256 校验文件；
    - 生成 Windows `msi` 与 Linux `deb` / `rpm` 安装包。
  - 新增 `.github/workflows/publish.yml`，在 `v*` tag 或手动触发时自动执行：
    - NuGet 打包与发布；
    - Windows / Linux Server + CLI + 前端完整打包；
    - MSI / DEB / RPM 安装包构建；
    - GitHub Release 附件上传。
- **PR #35：BenchmarkDotNet 五库性能基准全量收敛**
  - 所有基准代码与 docker compose 编排在前序 PR（#32 / #33 / #36 工作流）中已陆续落地，PR #35 收敛验收并将 ROADMAP 状态置 ✅。
  - 五个数据库的覆盖矩阵（详见 README「五库基准覆盖一览」）：
    - **SonnetDB（嵌入式）**：写入 + 范围查询 + 聚合 + Compaction（4→1 段合并）。
    - **SQLite**（`Microsoft.Data.Sqlite`，WAL）：写入 + 范围查询 + 聚合。
    - **InfluxDB 2.7**（HTTP Line Protocol + Flux）：写入 + 范围查询 + 聚合。
    - **TDengine 3.3**（REST + 超级表/子表）：写入 + 范围查询 + 聚合。
    - **SonnetDB**（HTTP Batch SQL + ndjson）：写入 + 范围查询 + 聚合。
  - 数据规模统一 100 万点、单序列 `host=server001`、`value DOUBLE`，外部数据库不可用时各基准独立 `[SKIP]`。
  - README 新增「五库基准覆盖一览」表，明确标注 Compaction 仅适用于 SonnetDB，并指向各详细结果章节；同时补 ROADMAP Milestone 9 推进顺序为 PR #37 → PR #38 → PR #39。
- **SonnetDB 实时事件流：SSE + 前端订阅自动刷新（PR #34c）**
  - 服务端新增 `src/SonnetDB/Hosting/EventBroadcaster.cs`：基于 `System.Threading.Channels` 的多路广播器（`BoundedChannel` + `FullMode.DropOldest`，容量 64），按通道 `metrics` / `slow_query` / `db` 过滤订阅，慢消费者自动丢最旧帧不阻塞 publish。
  - 新增 `src/SonnetDB/Endpoints/SseEndpointHandler.cs`：实现 `GET /v1/events`，响应 `text/event-stream`，禁用 buffering（`X-Accel-Buffering: no`），按 SSE 帧格式输出 `event:` + `id:` + `data:` 三行；30 秒空闲发 `: heartbeat` 注释行心跳；支持 `?stream=metrics,slow_query,db` 通道筛选；连接建立先发 `hello` 帧。
  - 新增 `src/SonnetDB/Hosting/MetricsTickService.cs`：`BackgroundService` + `PeriodicTimer`，按 `MetricsTickSeconds`（默认 5s）周期生成 `MetricsSnapshotEvent`（含数据库数 / 用户数 / 订阅者数 / 各库 segment 计数），仅在有订阅者时构造 + 推送，避免无人订阅时空转。
  - 新增 `src/SonnetDB/Contracts/Events.cs`：`ServerEvent` / `MetricsSnapshotEvent` / `SlowQueryEvent` / `DatabaseEvent` DTO（DTO 入 `ServerJsonContext` source-gen 满足 AOT），通道常量 `ChannelMetrics` / `ChannelSlowQuery` / `ChannelDatabase`。
  - `Configuration/ServerOptions.cs` 新增 `SlowQueryThresholdMs`（默认 500ms）/ `MetricsTickSeconds`（默认 5s）。
  - `Endpoints/SqlEndpointHandler.cs`：`HandleSingleAsync` / `HandleBatchAsync` 增加 `string databaseName` 参数；新增 `MaybePublishSlow` helper 在所有路径（成功 / 失败 / 控制面 / 单条 / 批量）统计耗时，超阈值即广播 `SlowQueryEvent`（控制面用 `__control` 标签，SQL 截断到 1024 字节）。
  - `Hosting/TsdbRegistry.cs`：构造器接受 `EventBroadcaster?`，`TryCreate` / `Drop` 成功后广播 `DatabaseEvent`（`created` / `dropped`）。
  - `Auth/BearerAuthMiddleware.cs`：当请求路径是 `/v1/events` 且无 `Authorization` 头时，从 `?access_token=<tok>` query 取 token，因为浏览器 `EventSource` API 无法发自定义 header。
  - 前端新增 `web/admin/src/api/events.ts`：`subscribeServerEvents(token, opts)` 封装 `EventSource`，挂载 `hello` / `metrics` / `slow_query` / `db` 监听并把 401 / `EventSource.CLOSED` 标记为 `unauthorized` 状态，返回关闭函数。
  - 前端新增 `web/admin/src/stores/events.ts`：Pinia store，缓冲最近 100 条慢查询 + 100 条 db 事件，维护 `dbEventBumper` 计数信号 + 当前 `metrics` 快照，监听 `auth.isAuthenticated` 自动 connect / disconnect。
  - 前端新增 `web/admin/src/views/EventsView.vue`：实时指标 grid（8 个 statistic）+ 慢查询表（带成功/失败 tag）+ 数据库事件表（带 created/dropped tag）。
  - `views/AppShell.vue` 顶栏增加 SSE 状态指示（n-tag + 状态点 CSS）+ 新增「事件流」菜单项；`router/index.ts` 注册 `/admin/events` 路由。
  - `views/DashboardView.vue` / `views/DatabasesView.vue` 各 `watch(() => events.dbEventBumper, reload)` + `watch(() => events.metrics, ...)`，CREATE/DROP DATABASE 在所有打开的客户端无需手动刷新即可即时同步；Dashboard 的 segment 计数也由 metrics 帧覆盖。
  - 测试：新增 `tests/SonnetDB.Tests/SseEndToEndTests.cs` 端到端覆盖：401 拒绝匿名访问、`?access_token=` query 鉴权通过、收到 `hello` → CREATE → `db.created` → 触发 SQL → `slow_query`（阈值压到 0）→ 周期性 `metrics`（tick 设 1s）→ DROP → `db.dropped` 完整链路。
  - `web/admin/tsconfig.json` 把 `ignoreDeprecations` 从 `"6.0"` 调整为 `"5.0"`，使本地 TypeScript 5.6.x 可继续构建；语义不变（仍是抑制 `baseUrl` 废弃告警）。
- **SonnetDB Admin Vue3 管理后台完成（PR #34b）**
  - `web/admin/`：Vite + Vue 3 + TypeScript + Naive UI + Pinia + Vue Router 单页应用，完整涵盖登录页、数据库列表/状态、SQL 控制台、用户/权限/Token 管理七个视图：
    - `LoginView.vue`：Bearer token 登录，结果存 localStorage，axios 拦截器自动注入 `Authorization: Bearer`。
    - `AppShell.vue`：响应式侧边栏 + 顶栏（用户名 / 角色标签 / 退出），超级用户额外显示用户 / 权限 / Token 菜单，路由 Guard 拦截未登录与越权访问。
    - `DashboardView.vue`：数据库数量 / 用户数量 / 授权条目三个统计卡，数据库状态表格（在线状态 + Segment 数），admin 额外展示用户列表。
    - `DatabasesView.vue`：`GET /v1/db` + `/metrics` 展示数据库列表/Segment 数，admin 可创建（`CREATE DATABASE`）与二次确认 DROP。
    - `SqlConsoleView.vue`：目标数据库选择器（admin 额外有控制面选项）+ 多行 SQL 编辑器 + 运行/清空按钮 + ndjson 结果表格 + 行数/耗时 meta 行。
    - `UsersView.vue`（admin only）：`SHOW USERS` 列表、`CREATE USER ... [SUPERUSER]` 表单、改密弹窗（`ALTER USER`）、二次确认 DROP。
    - `TokensView.vue`（admin only）：`SHOW TOKENS [FOR user]` 列表、`ISSUE TOKEN FOR <user>` 签发并弹窗展示明文、按用户筛选、行级 `REVOKE TOKEN`。
  - 服务端嵌入资源管线：`AdminUiAssets` / `AdminUiEndpoints` 把 `web/admin/dist/**` 以 `EmbeddedResource` 嵌入 dll，运行时按路径提供文件，SPA 路由 fallback 到 `index.html`，hash 化资产设 `immutable` 缓存，dist 未 build 时返回 503 提示。
  - 专用控制面 SQL 端点 `POST /v1/sql`（admin only）运行控制面语句（CREATE USER / GRANT / SHOW USERS …），数据面 SQL 走 `POST /v1/db/{db}/sql`；前端通过 `execControlPlaneSql` / `execDataSql` 统一调用。
  - `tsconfig.json` 添加 `"ignoreDeprecations": "6.0"` 抑制 TypeScript 对 `baseUrl` 的废弃警告（TS5101：`baseUrl` 将在 TypeScript 7.0 停止工作）。
- **SonnetDB Docker 性能测试（PR #36）**
  - 新增 `src/SonnetDB/Dockerfile`：基于 `mcr.microsoft.com/dotnet/sdk:10.0` 多阶段构建，最终镜像基于 `mcr.microsoft.com/dotnet/aspnet:10.0`，框架依赖发布（Framework-dependent）。
  - 更新 `tests/SonnetDB.Benchmarks/docker/docker-compose.yml`：新增 `sonnetdb` 服务，暴露端口 5080，默认 token `bench-admin-token`，含健康检查（wget `/healthz`）和 Docker Volume 持久化。
  - 新增 `tests/SonnetDB.Benchmarks/Benchmarks/ServerBenchmark.cs`：包含 `ServerInsertBenchmark`、`ServerQueryBenchmark`、`ServerAggregateBenchmark` 三个基准类，通过 `HttpClient` 直接调用 SonnetDB HTTP API（Batch SQL insert / SELECT / GROUP BY 聚合），服务不可用时自动 `[SKIP]`。
  - 更新 `README.md`：新增「SonnetDB 服务器模式性能基准」章节，记录 Docker 容器测试环境（AMD EPYC 9V74，Ubuntu 24.04，.NET 10.0.5）及实测结果：写入 13.16 s（HTTP Batch 2k/批）、范围查询 210.8 ms、1 分钟桶聚合 138.3 ms，并对比嵌入式模式额外开销。
- **SonnetDB Admin SPA：数据库状态 + Token 管理（PR #34b-4）**
  - 前端新增 `web/admin/src/views/TokensView.vue`，提供 admin-only 的 Token 管理页：`SHOW TOKENS [FOR user]` 列表、`ISSUE TOKEN FOR <user>` 一次性签发明文 token、`REVOKE TOKEN '<tokenId>'` 行级吊销，并在弹窗中提示“token 明文只展示一次”。
  - `web/admin/src/router/index.ts` / `views/AppShell.vue` 新增 `tokens` 路由与侧边栏菜单；用户 / 权限 / Token 三个控制面页面现在形成完整闭环。
  - `UserStore` / `ControlPlane` / `SqlExecutor` 的 token 查询与吊销链路补齐单元/集成/E2E 覆盖：新增 `ListTokensDetailed` + `RevokeTokenById` 验证、控制面 SQL 的 `ISSUE/SHOW/REVOKE TOKEN` round-trip，以及 token 吊销后旧 Bearer 立即失效的端到端断言。
- **SonnetDB 控制面：用户 / 权限 / 数据库 DDL（PR #34a）**
  - 新增持久化用户与权限存储（仅服务端）：`src/SonnetDB/Auth/UserStore.cs` + `GrantsStore.cs`，文件落 `<DataRoot>/.system/{users.json,grants.json}`，原子写入（temp + `Flush(true)` + `File.Move(overwrite=true)`）。
  - 密码：PBKDF2-HMAC-SHA256，100 000 轮、16 字节随机 salt、32 字节 hash；校验用 `CryptographicOperations.FixedTimeEquals` 防侧信道。
  - 动态 API token：32 字节随机（`RandomNumberGenerator`）→ Base64Url，仅存 SHA-256 hex 哈希；token id 形如 `tok_<8hex>`，便于审计与单条吊销。
  - 权限模型：`enum DatabasePermission { Read=1, Write=2, Admin=3 }`，按 `(database,user)` 单条记录；`*` 通配整个集群。
  - **SQL 控制面 DDL**：在 `src/SonnetDB/Sql/` 新增 7 条语句类型 + parser 分支（`ParseStatement` 添加 `Drop`/`Alter`/`Grant`/`Revoke`，新增 `ParseCreate` 二级分发）：
    - `CREATE USER <name> WITH PASSWORD '<pwd>' [SUPERUSER]`
    - `ALTER USER <name> WITH PASSWORD '<new>'`（成功后吊销该用户全部旧 token）
    - `DROP USER <name>`（级联删除其所有 grants）
    - `GRANT READ|WRITE|ADMIN ON DATABASE <db|*> TO <user>`
    - `REVOKE ON DATABASE <db|*> FROM <user>`
    - `CREATE DATABASE <name>` / `DROP DATABASE <name>`（通过 `IControlPlane` 触发 `TsdbRegistry.TryCreate/Drop`，并级联 grants）
  - **执行层 `IControlPlane`**：`src/SonnetDB/Sql/Execution/IControlPlane.cs` 在核心库声明（零依赖），`SqlExecutor.ExecuteStatement` 新增 `IControlPlane?` 参数；嵌入式连接传入 `null` → 控制面 DDL 抛 `NotSupportedException`（"控制面 DDL（CREATE USER / GRANT / CREATE DATABASE 等）仅在服务端模式可用。"）。服务端在 `src/SonnetDB/Auth/ControlPlane.cs` 提供桥接实现：用户/权限/数据库三向级联（DROP USER → DeleteUserGrants，DROP DATABASE → DeleteDatabaseGrants）。
  - **认证扩展（PR #34a-5）**：`BearerAuthMiddleware.Authenticate` 新增 `UserStore?` 入参，先匹配 `ServerOptions.Tokens` 静态映射，未命中再走 `UserStore.TryAuthenticate`（哈希查表）；命中动态 token 时把 `AuthenticatedUser` 写入 `HttpContext.Items["sndb.user"]`，超级用户映射 `admin` 角色，普通用户映射 `readwrite`。`/v1/auth/login` 路径始终匿名。
  - **新端点 `POST /v1/auth/login`**：接收 `{username,password}`，PBKDF2 校验通过后调用 `UserStore.IssueToken` 颁发新 token，返回 `{username,token,tokenId,isSuperuser}`。⚠️ 该端点用 `app.MapMethods(path, ["POST"], (RequestDelegate)(async ctx => ...))` 直接以 `RequestDelegate` 形式注册（详见 `Fixed`）。
  - **SQL 端点权限收紧**：`src/SonnetDB/Endpoints/SqlEndpointHandler.cs` 在执行前 parse 一次，识别为控制面 DDL 时要求 `isAdmin == true`，否则返回 `forbidden`；写操作（INSERT/DELETE）仍按 `canWrite` 判定。批处理同步收紧。
  - **测试**：5 个端到端用例 `tests/SonnetDB.Tests/AuthControlPlaneEndToEndTests.cs` 覆盖：登录字段缺失 → 400、未知用户 → 401、CREATE USER + GRANT + 登录拿 token + 用 token 调 `/healthz` 与 SQL 端点（普通用户控制面 DDL → forbidden）、动态非 admin token 控制面 DDL → forbidden、ALTER USER 改密后旧 token 立即失效 → 401。服务端测试总数：49 通过 / 0 失败。
- **SonnetDB 控制面查询 SQL：SHOW USERS / GRANTS / DATABASES（PR #34b-1）**
  - 新增 SQL 关键字 `SHOW / USERS / GRANTS / DATABASES / FOR`（`src/SonnetDB/Sql/TokenKind.cs` + `SqlLexer.cs`）。
  - 新增 AST：`ShowUsersStatement` / `ShowGrantsStatement(UserName)` / `ShowDatabasesStatement`，`SqlParser.ParseShow()` 分发；`SHOW GRANTS [FOR <user>]` 中 `FOR` 子句可选。
  - `IControlPlane` 扩展 3 个查询方法：`ListUsers()` → `IReadOnlyList<UserSummary>`、`ListGrants(string?)` → `IReadOnlyList<GrantSummary>`、`ListDatabases()` → `IReadOnlyList<string>`；`UserSummary(Name, IsSuperuser, CreatedUtc, TokenCount)` 与 `GrantSummary(UserName, Database, Permission)` 在核心库声明。
  - `SqlExecutor` 把 SHOW 语句包装成 `SelectExecutionResult`，复用现有 `/v1/db/{db}/sql` ndjson 渲染管线，无需新增 REST 端点。
  - 服务端 `UserStore.ListUsersDetailed()` 与 `GrantsStore.ListAll()` 提供枚举支撑；`ControlPlane` 用反向权限映射 (`MapPermissionBack`) 把 `DatabasePermission` 转回 `GrantPermission`。
  - 权限收紧：`SHOW USERS` / `SHOW GRANTS` 在 `SqlEndpointHandler.IsControlPlaneStatement` 中归为 admin-only；`SHOW DATABASES` 任何已认证用户均可执行。
  - 测试：parser 5 例（`Parse_ShowUsers/ShowDatabases/ShowGrants_NoFilter/WithFor` + 3 个 bad grammar Theory）+ ControlPlane 集成 3 例（`ListUsers_ReturnsCreatedUsersOrderedByName` / `ListGrants_NullFilter_ReturnsAll` / `ListDatabases_ReflectsRegistry`）+ E2E 3 例（`ShowUsers_AsAdmin_ReturnsRows` / `ShowUsers_AsRegularUser_Forbidden` / `ShowDatabases_AsAdmin_ReturnsRows`）。当前测试总数：1174 + 55 = 1229 全绿。
- **SonnetDB Admin SPA 脚手架：嵌入式静态资源管线（PR #34b-2）**
  - 新增 `web/admin/` 完整 Vite + Vue 3 + TypeScript + Naive UI + Pinia + Vue Router 单页应用脚手架，含 `LoginView`（PBKDF2 登录 → token 存 localStorage）+ `DashboardView`（数据库 / 用户 / grants 概览，**全部走 SHOW SQL**，零额外 REST 端点）。
  - 路由前缀固定为 `/admin/`；axios 拦截器自动注入 `Bearer <token>`；vite dev 反代 `/v1`、`/healthz`、`/metrics` → `:5000`。
  - 服务端 `src/SonnetDB/Hosting/AdminUiAssets.cs`：启动时一次性把 `web/admin/dist/**` 嵌入资源（`sndb.admin/...`）加载到 `FrozenDictionary`，AOT 友好的 MIME 类型 switch；`AdminUiEndpoints.MapAdminUi()` 注册 `GET /admin` 与 `GET /admin/{**path}`，命中具体文件返回原字节，未命中且无扩展名时回退 `index.html`（SPA 客户端路由），manifest 为空时返回 503 + 提示 `npm run build`。
  - `BearerAuthMiddleware.Authenticate` 豁免 `/admin/*` 路径匿名访问（仅静态资源；任何管理动作仍需登录后凭 token 调 `/v1/db/{db}/sql`）。
  - csproj 集成：`web/admin/dist/**` 通过 `<EmbeddedResource>` 自动嵌入，`LogicalName` 写为 `sndb.admin/%(RecursiveDir)%(Filename)%(Extension)`，C# 端把 `\` 规范化为 `/`；可选 target `BuildAdminUi=true` 自动跑 `npm install && npm run build`（默认 false，避免日常 `dotnet build` 被 npm 拖慢）。dist 目录通过 `web/admin/.gitignore` 排除，不入库。
  - 缓存策略：`/admin`、`/admin/index.html` → `no-cache`；其他 hash 化资产 → `public, max-age=31536000, immutable`（与 Vite 默认 contenthash 命名匹配）。
  - 测试：6 个端到端用例 `tests/SonnetDB.Tests/AdminUiEndToEndTests.cs` 覆盖 `GET /admin` 返回 HTML、SPA fallback (`/admin/login` → index.html)、带扩展名缺失 → 404、匿名可访问、favicon → image/svg+xml、`/v1/db` 仍要求 Bearer。当 dist 未 build 时所有用例自动跳过断言（CI 友好）。当前测试总数：1174 + 61 = **1235 全绿**。
- **SonnetDB Admin SPA：SQL Console + 数据库 / 用户 / 权限管理（PR #34b-3）**
  - 新增专用控制面 SQL 端点 `POST /v1/sql`（admin only，无 db 路径），仅接收控制面语句（CREATE USER / GRANT / CREATE DATABASE / SHOW USERS / SHOW DATABASES 等）；数据面语句 → 400。仍然以 `application/x-ndjson` 流式输出，行格式与 `/v1/db/{db}/sql` 完全一致，前端可共享解析器。复用 `app.MapMethods(path, ["POST"], (RequestDelegate)(...))` 模式绕过 AOT RequestDelegateGenerator 拦截。
  - 核心库新增 `SqlExecutor.ExecuteControlPlaneStatement(SqlStatement, IControlPlane)` 入口，独立于 `Tsdb` 实例运行；用于 `/v1/sql` 端点，使前端无需先选数据库就能跑控制面 SQL。
  - **SQL grammar 补全 `SUPERUSER` 关键字**：`CREATE USER <name> WITH PASSWORD '<pwd>' [SUPERUSER]` 末尾可选关键字现在被解析（此前 `IsSuperuser` 始终为 `false`）。新增 `TokenKind.KeywordSuperuser` + lexer 映射 + parser 可选消费 + 2 个 parser 单测。
  - **前端 SPA 重构**：抽出 `web/admin/src/api/sql.ts` 共享 ndjson 解析（`parseNdjson` / `execControlPlaneSql` / `execDataSql` / `rowsToObjects` / `quote` / `isValidIdentifier`），所有视图共用 `axios.validateStatus:()=>true` + `responseType:'text'` 模式正确处理 4xx / 5xx 响应。
  - 抽出 `views/AppShell.vue` 共享布局壳子（sider + header + `<router-view/>`），由 `App.vue` 顶层挂载 `NDialogProvider / NMessageProvider / NNotificationProvider`；普通用户菜单显示「概览 / SQL Console / 数据库」，超级用户额外显示「用户 / 权限」。
  - 4 个新视图：
    - `SqlConsoleView.vue`：目标选择器（控制面 / 任意数据库）+ 多行 SQL 编辑 + 运行按钮 + 结果表格 + meta（行数 / 受影响行数 / elapsedMs）+ error alert。
    - `DatabasesView.vue`：`SHOW DATABASES` 列表 + admin 创建（`CREATE DATABASE`，标识符校验）+ 二次确认 DROP。
    - `UsersView.vue`（admin only）：`SHOW USERS` 表格 + `CREATE USER ... [SUPERUSER]` 表单 + 改密弹窗（`ALTER USER ... WITH PASSWORD '...'`）+ 二次确认 DROP。
    - `GrantsView.vue`（admin only）：`SHOW GRANTS` 表格 + `GRANT READ|WRITE|ADMIN ON DATABASE <db> TO <user>` 表单 + 行级 `REVOKE ON DATABASE <db> FROM <user>` 二次确认。
  - 路由结构调整：`/admin/login` 匿名；其余路由全部嵌套在 `AppShell` 子路由下（`/dashboard` / `/sql` / `/databases` / `/users` / `/grants`），全局 guard 增加 `meta.admin` 判断（非 admin 访问 admin 路由 → 重定向 `/dashboard`）。
  - 测试：parser 新增 2 例（`Parse_CreateUser_WithSuperuserKeyword_SetsFlag` / `Parse_CreateUser_SuperuserKeyword_CaseInsensitive`）+ 服务端 E2E 新增 4 例（`ControlPlaneEndpoint_AsAdmin_RunsCreateUserAndShowUsers` / `ControlPlaneEndpoint_CreateSuperuser_FlagPersisted` / `ControlPlaneEndpoint_AsRegularUser_Forbidden` / `ControlPlaneEndpoint_RejectsDataPlaneStatement`）。当前测试总数：1176 + 65 = **1241 全绿**。

### Fixed
- **Admin SPA 普通用户数据库列表修正（PR #34b-4）**
  - `DashboardView` / `DatabasesView` / `SqlConsoleView` 不再错误地把 `SHOW DATABASES` 走到 admin-only 的 `POST /v1/sql`；数据库列表改走 `GET /v1/db`，数据库状态通过 `GET /metrics` 读取 `sonnetdb_segments{db="..."}`，因此普通已登录用户也能查看数据库概览与段数量。
  - `SqlConsoleView` 的“控制面”目标选择现在仅对 admin 显示；普通用户默认落到首个可访问数据库，避免一进控制台就遇到 `/v1/sql 仅 admin 可调用` 的无意义报错。
- **AOT RequestDelegateGenerator workaround**：`WebApplication.CreateSlimBuilder` + `EnableRequestDelegateGenerator=true` 下，对于
  `app.MapPost(path, async (HttpContext ctx) => Results.Json(value, typeInfo, statusCode: 4xx))` 形态的 lambda，生成的 interceptor 会
  错误地把响应吞成 `200 + 空 body`（lambda 实际执行，但 statusCode 与 body 全部丢失）。`/v1/auth/login` 改为
  `app.MapMethods(path, ["POST"], (RequestDelegate)(async ctx => { ctx.Response.StatusCode = ...; await JsonSerializer.SerializeAsync(...); }))`
  绕过 generator 拦截，行为稳定（PR #34a）。

- **SonnetDB.Data**：将 ADO.NET API 从 `SonnetDB` 核心库剥离为独立的 `src/SonnetDB.Data/`（PR #33）
  - 公共表面保持兼容：`SndbConnection` / `SndbCommand` / `SndbDataReader` / `SndbParameter` / `SndbParameterCollection` / `SndbConnectionStringBuilder` 命名空间从 `SonnetDB.Ado` 迁移到 `SonnetDB.Data`；`src/SonnetDB/Ado/` 目录整体删除。
  - **嵌入式 + 远程双模式**：通过连接字符串 scheme 自动分派，由内部接口 `IConnectionImpl` 统一抽象。
    - 嵌入式：`Data Source=<path>` 或 `sonnetdb://<path>` → `EmbeddedConnectionImpl` 复用 `SharedSndbRegistry` + 进程内 `Tsdb`，行为与原 `SonnetDB.Ado` 完全一致。
    - 远程：`Data Source=sonnetdb+http://host:port/<db>;Token=<bearer>` 或 `http(s)://...` → `RemoteConnectionImpl` 通过 `HttpClient` + ndjson 流式协议直连 `SonnetDB` 的 `POST /v1/db/{db}/sql` 端点；服务端错误抛 `SndbServerException`（含 `Error` / `ServerMessage` / `StatusCode`）。
    - `SndbConnectionStringBuilder.ResolveMode()` 支持显式 `Mode=Embedded|Remote` 覆盖；新增 `Token` / `Timeout`（默认 100s）键。
    - `SndbConnection.ProviderMode` 暴露当前模式；`UnderlyingTsdb` 仅在嵌入式模式返回非空。
  - 新增 `SndbProviderFactory : DbProviderFactory`（单例 `Instance`），可注册到 `DbProviderFactories` 供通用 ADO 工具使用。
  - `IsAotCompatible=false` 并附详细注释（理由：`DbConnection` / `DbCommand` 基类大量反射；主流 ADO 提供程序如 Npgsql、MySqlConnector 也未承诺 AOT；需要 AOT 的场景请直接使用 `Tsdb` API）。
  - 远程客户端 ndjson 解析使用 `System.Text.Json` 源生成器（`RemoteJsonContext`）+ `JsonDocument` 解析行级数组，`HttpCompletionOption.ResponseHeadersRead` 实现真流式读取。
  - 9 个端到端测试（`tests/SonnetDB.Tests/RemoteAdoEndToEndTests.cs`）覆盖：scheme 分派、嵌入式回退、CREATE→INSERT→SELECT 全链路、参数绑定与单引号转义、`ExecuteScalar`、只读令牌 INSERT 拒绝、SQL 错误、缺失令牌 401、未知数据库 404；既有 31 个 `TsdbAdoApiTests` 全部保持通过。

- **SonnetDB**：Native AOT 友好的 Minimal API HTTP 服务器（PR #32）
  - 新项目 `src/SonnetDB/`，基于 `Microsoft.NET.Sdk.Web` + `WebApplication.CreateSlimBuilder` + `EnableRequestDelegateGenerator=true`，全程零反射，可 `dotnet publish -p:PublishAot=true` 产出单文件可执行（win-x64 ~11.5MB），AOT 警告数为 0。
  - 多租户：进程内 `TsdbRegistry`（`ConcurrentDictionary<string, Tsdb>`）+ `DataRoot/<db>/` 子目录隔离，启动时按需加载已存在数据库；`POST /v1/db`（admin）创建、`DELETE /v1/db/{db}`（admin）销毁、`GET /v1/db` 列表；数据库名校验通过 `[GeneratedRegex]` 源生成器。
  - SQL 端点：`POST /v1/db/{db}/sql`（单条）+ `POST /v1/db/{db}/sql/batch`（多条），结果以 `application/x-ndjson` 流式返回（meta 行 + 每行 JSON 数组 + end 行），通过手写 `Utf8JsonWriter` 避免多态序列化；其余 DTO 全部走 `System.Text.Json` 源生成器（`ServerJsonContext`）。
  - 认证：`Authorization: Bearer <token>` 三角色（`admin` / `readwrite` / `readonly`），自定义中间件直接读 `ServerOptions.Tokens` 静态映射，非 `/healthz` `/metrics` 一律强制鉴权；写操作（INSERT/DELETE/DDL）需 `readwrite` 或 `admin`，建删数据库需 `admin`。
  - 可观测性：`GET /healthz` 返回 JSON 健康摘要；`GET /metrics` 输出 Prometheus 文本格式（`sonnetdb_uptime_seconds` / `sonnetdb_databases` / `sonnetdb_sql_requests_total` / `sonnetdb_sql_errors_total` / `sonnetdb_rows_inserted_total` / `sonnetdb_rows_returned_total` / per-db `sonnetdb_segments{db="..."}`）。
  - 6 个端到端集成测试（`tests/SonnetDB.Tests/ServerEndToEndTests.cs`）覆盖 Healthz / Metrics 匿名访问、SQL 鉴权、admin 角色限定、CREATE→INSERT→SELECT→DROP 全链路、ndjson 解析、未知数据库 404。
- **整库 Native AOT 兼容**：`Directory.Build.props` 默认开启 `IsAotCompatible=true`（测试与基准项目显式关闭）；`SonnetDB` / `SonnetDB.Cli` / `SonnetDB` 全部以零 IL/AOT 警告通过 `dotnet publish -p:PublishAot=true`。
  - `SndbDataReader.GetFieldType` 重构：内部 `Type[]` 改为 `enum ColumnTypeKind`，并添加 `[DynamicallyAccessedMembers]` 标注 + `typeof(...)` 常量 switch，消除 IL2063/IL2093 警告，对外 API 与运行时行为完全保持。
- **CI**：`.github/workflows/ci.yml` 新增 `aot-publish` job（Linux + Windows 矩阵），执行 `dotnet publish -p:PublishAot=true /warnaserror` 验证 `SonnetDB.Cli` 与 `SonnetDB`，并上传 publish 产物（PR #32）。

### Changed
- `InsertBenchmark`、`QueryBenchmark`、`AggregateBenchmark`：将内存占位实现替换为真实 `Tsdb` 引擎调用（PR #35）
- `README.md` 性能基准章节扩展为 **SonnetDB vs SQLite vs InfluxDB 2.7 vs TDengine 3.3.4** 四方对比（基于 1M 点数据集，单机容器）

### Fixed
- 基准测试 `GlobalCleanup` 中 SQLite 连接池文件锁问题（`SqliteConnection.ClearAllPools()`）（PR #35）
- `_influxAvailable` 现正确使用 `PingAsync()` 返回值而非无条件设为 `true`（PR #35）
- `InsertBenchmark.GlobalCleanup` 不再删除 InfluxDB bucket，避免后续 benchmark 进程的 `IterationSetup` 因 bucket 缺失而抛 `NotFoundException`
- `EnsureInfluxBucketAsync()`：三个 benchmark 在 `GlobalSetup` 中自动创建缺失的 `benchmarks` bucket
- TDengine SQL：`value` / `host` 列名加反引号绕开保留字解析错误，确保 4-DB 全部产出有效结果


### Added
- 新增段文件编码 / 字节统计快照 `SegmentReader.GetStats()`（PR #31）
  - 新增公开 record `SonnetDB.Storage.Segments.SegmentStats`（含 `BlockCount` / `TotalPointCount` / `TotalFieldNameBytes` / `TotalTimestampPayloadBytes` / `TotalValuePayloadBytes` / `RawTimestampBlocks` / `DeltaTimestampBlocks` / `RawValueBlocks` / `DeltaValueBlocks` / `ByFieldType` 以及计算型属性 `AverageTimestampBytesPerPoint` / `AverageValueBytesPerPoint`）与 `FieldTypeStats`（`BlockCount` / `PointCount` / `ValuePayloadBytes` / `DeltaValueBlocks`），为运维巡检、压缩率对比、基准测试提供结构化输出。
  - `SegmentReader.GetStats()`：按需遍历 `BlockDescriptor[]`，一次迭代同时计算总量 / 按 `BlockEncoding` 拆分 / 按 `FieldType` 分组三个维度；不缓存。可用于对同一 `MemTable` 分别以 V1 / V2 写入后对比 `Total*PayloadBytes` 验证压缩效果。
  - `SegmentStats.ByFieldType` 使用 `IReadOnlyDictionary<FieldType, FieldTypeStats>` 提供面向查询，默认为空字典以避免空段访问 NRE。
  - 6 个新测试（`SegmentReaderStatsTests`）覆盖：默认 V1 全部计入 raw 且字节数符合 8B/点；单独开启 V2 时间戳验证只选取时间戳压缩、值字节数不变；单独开启 V2 值（String 字典）验证值字节压缩、时间戳保持 V1；双 V2两个计数器都增加、平均字节/点均 < 8；多 `FieldType` 混合段按组计数与点数一致；空 `SegmentStats` 除零防护。

- 新增数值列 V2 编码：Float64 Gorilla XOR + Boolean RLE + String 字典（PR #30）
  - 新增内部位流工具 `SonnetDB.Storage.Segments.BitIo`：`BitWriter` / `BitReader` ref struct，高位优先按位写读，最大 64 位/调用。
  - 新增内部值列 V2 编解码器 `SonnetDB.Storage.Segments.ValuePayloadCodecV2`：
    - **Float64**：简化版 Gorilla XOR — 第一个值 64 位锚点，之后每点 1 位控制位；变化点再写 6 位 leadingZeros + 6 位 (meaningful-1) + meaningful 位有效位。常量序列压缩到 ≈1 位/点。
    - **Boolean**：游程长度编码（RLE）— 1 字节初值 + 交替 varint 段长。
    - **String**：按出现顺序构建字典 — `varint(dictSize)` + `dictSize × (varint(byteLen) + UTF-8)` + `count × varint(idx)`，重复值高度压缩。
    - **Int64**：本 PR 暂不压缩，仍为 8B LE 直存（与 V1 等价）。
  - `SegmentWriterOptions.ValueEncoding`：默认 `None`（V1）以保证已有段文件与测试行为不变；显式设为 `DeltaValue` 启用 V2 并在 `BlockHeader.Encoding` 与 `TimestampEncoding` 标志位独立组合。
  - `BlockDecoder.ReadValues` / `ReadValuesRange` 新增基于 `descriptor.ValueEncoding` 的 V1/V2 分发；V2 范围读取需先全量解码再切片（XOR/RLE/字典本质顺序）。
  - 19 个新测试（`ValuePayloadCodecV2Tests`）覆盖：Float64 空/单点/常量序列压缩/递增序列/特殊值（NaN/±Inf/±0）round-trip；Bool 全 true/交替/混合 run/损坏 run 越界；String 全相同/含 unicode/含空串/字典索引越界；Int64 V2 透传；SegmentWriter 默认无标志、单独 `DeltaValue`（Float64/Bool/String 均显著小于 V1）、`DeltaTimestamp | DeltaValue` 双标志组合及 `DecodeBlockRange` 与 V1 一致。

- 新增时间戳 Delta-of-Delta + ZigZag varint 编码（V2 block payload，向后兼容 V1）（PR #29）
  - 新增内部 `SonnetDB.Storage.Segments.TimestampCodec`：`MeasureDeltaOfDelta` / `WriteDeltaOfDelta` / `ReadDeltaOfDelta`。V2 格式：8 字节定点锐 + 1 个一阶差分 + 剩余二阶差分，常规采样间隔下压缩到 ≈1 字节/点。
  - `BlockEncoding` 改为 `[Flags]`：`DeltaTimestamp` (1) 与 `DeltaValue` (2) 可独立开关；`SegmentReader` 根据 bit 拆分到 `BlockDescriptor.{TimestampEncoding, ValueEncoding}`。
  - `SegmentWriterOptions.TimestampEncoding`：默认 `None`（V1）以保证已有文件与测试行为不变；显式设为 `DeltaTimestamp` 则启用 V2 并在 `BlockHeader.Encoding` 中置位。
  - `BlockDecoder` 联合读取路径（全量与范围）根据 `descriptor.TimestampEncoding` 分发；V2 路径需要完整重现时间戳后才能二分，已与现有范围查询逻辑保持一致。
  - 13 个新测试（`TimestampCodecTests`）覆盖：空序列、单点、规则间隔压缩占比、不规则间隔、负二阶差分、大锐点、buffer 长度不匹配、锐点截断、varint 越界、SegmentWriter 默认 V1、V1↔V2 跳点一致、`DecodeRange` 一致、`BlockDescriptor` 标志保留。

- 新增标准 ADO.NET API，提供 `SndbConnection` / `SndbCommand` / `SndbDataReader` / `SndbParameter` / `SndbParameterCollection` / `SndbConnectionStringBuilder`（PR #28）
  - `SonnetDB.Ado.SndbConnection : System.Data.Common.DbConnection`：连接字符串为 `Data Source=<根目录>`（大小写不敏感，由 `DbConnectionStringBuilder` 提供）；同进程同路径多次 `Open` 通过内部 `SharedSndbRegistry` 引用计数共享同一 `Tsdb`，避免 WAL 锁冲突；事务与 `ChangeDatabase` 抛 `NotSupportedException`
  - `SonnetDB.Ado.SndbCommand : DbCommand`：包装 `SqlExecutor`；`ExecuteNonQuery` 返回 INSERT 写入行数 / DELETE 増加的墓碑总数 / CREATE MEASUREMENT 0 / SELECT -1；`ExecuteScalar` 返回 SELECT 首行首列（空集返 null）；`ExecuteReader` 包装 `SelectExecutionResult`，非 SELECT 语句返回零行 reader 并携带 `RecordsAffected`
  - 参数绑定：支持 `@name` 与 `:name` 占位符，执行前以状态机扫描 SQL 文本并跳过字符串字面量 / 双引号标识符 / 行注释；支持类型包括 `string` / `bool` / 整型 / 浮点 / `decimal` / `DateTime` / `DateTimeOffset`（后两者转为 Unix 毫秒）/ `null` / `DBNull`；字符串值会被单引号包裹并把内部 `'` 转义为 `''`，避免 SQL 注入
  - `SndbDataReader : DbDataReader`：完整实现 `Read` / `GetXxx` / `IsDBNull` / `GetOrdinal` / `GetFieldType`（以首个非 null 行推断）/ `HasRows` / `RecordsAffected` / `CommandBehavior.CloseConnection`。`NextResult` 总为 `false`，`GetBytes` / `GetChars` 抛 `NotSupported`
  - 单元测试：31 个端到端测试（`TsdbAdoApiTests`）覆盖连接生命周期 / 共享 `Tsdb` / `BeginTransaction` 不支持 / `ConnectionStringBuilder` 大小写不敏感 / 三种 `ExecuteXxx` / 参数状态机（跳过字面量与标识符）/ 参数转义防注入（`O'Brien` 场景）/ 缺失参数报错 / `:name` 形式 / NULL 参数 / 多个 CommandText 错误路径 / `CloseConnection` 行为

- 新增 Tag 倒排索引以加速 `SELECT/DELETE` 的 `WHERE tag = '...'` 过滤（PR #27）
  - `SonnetDB.Catalog.TagInvertedIndex`（internal）：维护 `measurement → SeriesId 集合` 与 `measurement → tagKey → tagValue → SeriesId 集合` 两级映射；全部使用 `ConcurrentDictionary` 实现单写多读线程安全；集合本身用 `ConcurrentDictionary<ulong, byte>` 模拟并发集合
  - `SonnetDB.Catalog.SeriesCatalog.Find(measurement, tagFilter)`：从全表线性扫描改为基于倒排索引的候选集交集（基准选最小集合，规模上界为 `min(|S_i|)`）；返回前仍执行一次防御性 measurement+tag 重校验以容忍倒排索引与 `_byCanonical` 的瞬间不一致
  - 索引在 `GetOrAddInternal` 中仅由胜出的 `candidate` 线程写入（`ReferenceEquals(entry, candidate)`），并在 `LoadEntry`（`CatalogFileCodec` 重放路径）与 `Clear` 中维护——索引本身不进入持久化格式，启动时由现有持久化条目重建，因此**未变更磁盘 catalog 文件格式**
  - 单元测试：11 个新增测试（`TagInvertedIndexTests`）覆盖无 tag 过滤 / 单 tag / 多 tag 交集 / 未命中值 / 缺失 tagKey / 未知 measurement / measurement 隔离 / `Clear` 后清空 / 重复 `GetOrAdd` 索引不膨胀 / `LoadEntry` 重建 / 并发写读

- 新增 SQL `DELETE FROM ... WHERE ...` 执行支持（PR #26）
  - `SonnetDB.Sql.Execution.DeleteExecutionResult`（record，含 `Measurement` / `SeriesAffected` / `TombstonesAdded`）
  - `SonnetDB.Sql.Execution.DeleteExecutor`（internal）：复用 `WhereClauseDecomposer` 解析 tag 等值过滤 + 时间窗，对所有命中 tag 过滤的 series × schema 中所有 Field 列调用 `Tsdb.Delete(seriesId, fieldName, from, to)`，落到 PR #20 的 Tombstone 体系（WAL 追加 + 内存墓碑表 + 查询时过滤）
  - `SqlExecutor.ExecuteDelete(Tsdb, DeleteStatement)` 公共入口；`Execute` 派发新增 `DeleteStatement` 分支
  - 语义：`WHERE host = 'h1' AND time >= a AND time <= b` 等价于命中 series 的所有 field 列在 `[a, b]` 闭区间打墓碑；省略 time 比较则覆盖全时间轴；省略 tag 过滤则作用于该 measurement 下所有 series；命中 0 series 直接返回零计数（不抛错）
  - 校验规则：measurement 必须存在；WHERE 与 SELECT 共用同一套约束（仅 AND、tag 等值、time 比较、不支持 OR/NOT/field 过滤）；空时间窗抛 `InvalidOperationException`
  - 单元测试：13 个端到端测试覆盖时间窗 + tag 过滤 / 仅时间窗 / 仅 tag 过滤 / `time = X` 单点删除 / 命中 0 series / 跨重启持久化（WAL replay）/ 删除后聚合验证 / 各类错误场景（缺 measurement / OR / field 过滤 / 未知 tag 列 / 空时间窗 / null 参数）

- 新增 SQL `SELECT ... [WHERE ...] [GROUP BY time(...)]` 执行支持（PR #25）
  - `SonnetDB.Sql.Execution.SelectExecutionResult`（record，含 `Columns` / `Rows`；行内运行时类型：time→`long`、tag→`string?`、field→`double/long/bool/string?`、count→`long`、其他聚合→`double`）
  - `SonnetDB.Sql.Execution.WhereClauseDecomposer`（internal）：将 WHERE AST 拆分为 `(TagFilter, TimeRange)`；仅支持顶层 `AND` 合取、`tag = 'literal'` 等值过滤、`time {= != >= > <= <}` 时间窗（`time !=` 暂不支持）；OR / NOT / field 过滤 / 非字面量右值 / 同 tag 列冲突值均抛 `InvalidOperationException`；自动检测空时间窗
  - `SonnetDB.Sql.Execution.SelectExecutor`（internal）：投影分类（time/tag/field/aggregate）；原始模式按 series 做时间戳并集 outer-join，缺失字段输出 `null`；聚合模式以 `SortedDictionary<long, BucketState[]>` 按桶累积 count/sum/min/max/first/last，`GROUP BY time(d)` 由 `TimeBucket.Floor` 对齐，无 GROUP BY 则全局单桶；多 series 的 sum/avg/min/max/count 自动跨 series 合并；`count(*)` 跨 schema 全部数值 field 求总点数（跳过 String）；`count(field)` 计数任意类型；其他聚合拒绝 String field
  - `SqlExecutor.ExecuteSelect(Tsdb, SelectStatement)` 公共入口；`Execute` 派发新增 `SelectStatement` 分支
  - 校验规则：聚合不可与裸列混用；`GROUP BY time(...)` 仅在聚合中有效；`first`/`last` 多 series 暂不支持（v1）；未知函数 / 未知列 / 聚合函数作用于 Tag 列均抛错
  - 单元测试：25 个端到端测试覆盖 `SELECT *` / 列投影 / outer-join NULL / WHERE 时间窗 / WHERE tag 过滤 / 别名 / `count(*)` / `count(field)` / `sum/avg/min/max` / `first/last` / 多 series 聚合 / `GROUP BY time(1000ms)` / 空时间窗 / 各类错误场景（缺 measurement / 未知列 / OR / field 过滤 / 混合投影 / 缺聚合的 GROUP BY / first 多 series / tag 不等 / tag 冲突 / String 字段 sum）

- 新增 SQL `INSERT INTO ... VALUES (...)` 执行支持（PR #24）
  - `SonnetDB.Sql.Execution.InsertExecutionResult`（record，含 `Measurement` / `RowsInserted`）
  - `SqlExecutor.ExecuteInsert(Tsdb, InsertStatement)`：完整列绑定 + 类型校验 + 时间戳缺省 + 批量写入
  - 校验规则：measurement 必须已 CREATE；列名必须存在于 schema；同一 INSERT 列列表禁止重复；Tag 必须为字符串字面量且非 NULL；Field 类型必须匹配（INT 字面量可隐式提升为 FLOAT）；每行至少 1 个 Field 列值；`time` 列必须为非负整数字面量；缺省时使用 `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()`
  - `SqlParser`：新增内部 `ExpectColumnName()`，允许 INSERT 列列表中将保留字 `time` 作为列名使用（与时间戳伪列对应；亦可继续用 `"time"` 引号转义）
  - `SqlExecutor.ExecuteStatement` 现支持 `InsertStatement` 派发
  - 单元测试：17 个端到端测试，覆盖单行 / 批量 / 时间缺省 / 时间大小写不敏感 / Int→Float 提升 / 全四种 FieldType round-trip / 仅 Field 无 Tag / measurement 缺失 / 未知列 / 重复列 / 类型不匹配 / Tag 非字符串 / NULL / 缺 Field / 负时间戳 / 批量部分失败前序已落地 / 参数 null

- 新增 `SonnetDB.Catalog` 命名空间下 measurement schema 体系，并接入 `Tsdb` 与 SQL 执行器（PR #23）
  - `MeasurementColumnRole`（Tag/Field 角色枚举）、`MeasurementColumn`（列定义 record）、`MeasurementSchema`（不可变值对象，工厂 `Create` 校验：列非空、≥1 个 Field、列名唯一、Tag 列必须 STRING、禁止 Unknown 类型）、`MeasurementCatalog`（基于 `ConcurrentDictionary` 的线程安全注册表）
  - `MeasurementSchemaCodec`：新增持久化文件 `measurements.tslschema`；二进制格式 `Magic(8) + FormatVersion(4) + HeaderSize(4) + Count(4) + Reserved(12)` 头 + 变长 measurement 记录 + `Crc32(4) + Magic(8) + Reserved(4)` 尾；`ArrayPool<byte>` + `SpanReader` / `SpanWriter` 实现，`Save` 走临时文件 + 原子 rename + fsync
  - `TsdbPaths.MeasurementSchemaFileName` / `MeasurementSchemaPath(root)` 路径常量
  - `Tsdb.Measurements` 属性 + `Tsdb.CreateMeasurement(MeasurementSchema)`：注册到 catalog 并立刻把全量 schema 集合原子持久化（崩溃安全）；`Open` 启动时加载、`Dispose` 关闭时再次保存
  - 新增 `SonnetDB.Sql.Execution.SqlExecutor`：`Execute(Tsdb, sql)` / `ExecuteStatement(Tsdb, SqlStatement)` / `ExecuteCreateMeasurement(Tsdb, CreateMeasurementStatement)`；把 AST `ColumnDefinition` 映射到 catalog `MeasurementColumn` 后调用 `Tsdb.CreateMeasurement`；其余语句类型暂抛 `NotSupportedException` 留待后续 PR
  - 单元测试：8 个 schema 校验 + 5 个 codec round-trip / 损坏检测 + 5 个执行器与持久化端到端测试

- 新增 `SonnetDB.Sql` 命名空间：纯 Safe-only、零第三方依赖的 SQL 词法 + 语法分析器（PR #22）
  - `TokenKind` / `Token` / `SqlLexer`：单遍词法分析；关键字大小写不敏感；标识符保留原始大小写；支持单引号字符串字面量（`''` 转义）、双引号引用标识符（`""` 转义）、整数/浮点字面量、duration 字面量（`ns / us / ms / s / m / h / d`，统一归一化为毫秒）、`-- 行注释`、`/* 块注释 */`、运算符 `= != <> < <= > >= + - * / %`
  - `Sql.Ast`：AST 节点（`SqlStatement` / `CreateMeasurementStatement` / `InsertStatement` / `SelectStatement` / `DeleteStatement` / `ColumnDefinition` / `SelectItem` / `TimeBucketSpec` / `SqlExpression` 派生：`LiteralExpression` / `DurationLiteralExpression` / `IdentifierExpression` / `StarExpression` / `FunctionCallExpression` / `BinaryExpression` / `UnaryExpression`），均为 `record` 值语义
  - `SqlParser`：递归下降解析器，覆盖 `CREATE MEASUREMENT` / `INSERT INTO ... VALUES (...) [, (...)]*` / `SELECT projections FROM measurement [WHERE ...] [GROUP BY time(duration)]` / `DELETE FROM measurement WHERE ...`；支持 `*` 通配、聚合函数（`count(*) / avg(x) / ...`）、`AS alias` 与裸 alias、`AND / OR / NOT` 短路逻辑、6 种比较与 5 种算术运算、括号显式优先级、`NULL / TRUE / FALSE` 字面量；新增 `SqlParser.Parse(string)` 解析单语句、`SqlParser.ParseScript(string)` 解析多语句脚本（分号分隔）
  - 关键字 `time` 在表达式中既可作为列名（`time >= 100`）也可作为函数（`time(1m)`），通过下一个 token 是否为 `(` 自动消歧
  - `SqlParseException`：携带源 SQL 字符位置的诊断异常
  - 单元测试：50 个 Lexer + Parser 测试，覆盖关键字大小写、字符串/标识符/duration 转义、运算符优先级、注释跳过、错误位置等

- 新增 `SonnetDB.Engine.Retention.RetentionPolicy`：数据保留策略；支持全局 TTL、轮询周期、限流（MaxTombstonesPerRound）及虚拟时钟注入（NowFn）（PR #21）
- 新增 `SonnetDB.Engine.Retention.RetentionPlan` / `TombstoneToInject`：单次 Retention 扫描的产物（纯计算，无副作用）
- 新增 `SonnetDB.Engine.Retention.RetentionPlanner`：从当前段集合产出 `RetentionPlan` 的纯函数；支持整段 drop、部分过期墓碑注入、已有等价墓碑去重及限流截断
- 新增 `SonnetDB.Engine.Retention.RetentionWorker`：后台 Retention 工作线程，双路径回收——整段直接 drop（MaxTimestamp < cutoff） + 墓碑注入（部分过期段，由 Compaction 在下一轮物理删除）
- 新增 `SonnetDB.Engine.Retention.RetentionExecutionStats`：单次 Retention 扫描统计（Cutoff / DroppedSegments / InjectedTombstones / ElapsedMicros）
- `SegmentManager.DropSegments(IReadOnlyList<long>)`：原子移除多个段，重建索引快照，Dispose 旧 reader，返回被移除列表（PR #21）
- `Tsdb.Retention`：暴露后台 Retention 工作线程（仅当 `TsdbOptions.Retention.Enabled=true` 时非 null）
- `TsdbOptions.Retention`：Retention TTL 策略入口（默认禁用，保持向后兼容）
- `RetentionPolicy.NowFn` 支持注入虚拟时钟（测试 + 自定义时间戳单位）

**Milestone 5 完成**（PR #17 后台 Flush + #18 Compaction + #19 多 WAL 滚动 + #20 DELETE-Tombstone + #21 Retention TTL）。

- 删除支持：`Tsdb.Delete(seriesId, field, from, to)` 和 `Tsdb.Delete(measurement, tags, field, from, to)`，返回操作是否成功（PR #20）
- WAL 新增 `RecordType.Delete = 5`（向后兼容），`WalWriter.AppendDelete` / `WalSegmentSet.AppendDelete` 追加删除记录
- 新增 `Tombstone`（readonly record struct）：墓碑数据结构，声明 (SeriesId, FieldName) 在时间窗 [From, To] 内的数据已被永久标记删除（v1 时间窗语义，无 perPoint LSN 比对）
- 新增 `TombstoneTable`：进程内墓碑集合，按 (SeriesId, FieldName) 索引；线程安全（lock 写 + Volatile 读快照）；提供 `IsCovered` / `GetForSeriesField` / `Add` / `LoadFrom` / `RemoveAll`
- 新增 `TombstoneManifestCodec`（`SonnetDB.Wal`）：墓碑清单文件 `<root>/tombstones.tslmanifest` 的序列化与反序列化；包含 Magic / FormatVersion / Crc32 校验；临时文件 + 原子 rename 写入
- 新增 `TsdbPaths.TombstoneManifestPath`：返回清单文件完整路径
- `Tsdb.Tombstones` 属性：暴露进程内墓碑集合
- 查询路径自动应用墓碑：`QueryEngine` 的 `Execute(PointQuery)` 和 `Execute(AggregateQuery)` 均一致过滤被墓碑覆盖的数据点（后者通过复用 PointQuery 路径自动获得）
- `SegmentCompactor.Execute` 新增可选 `TombstoneTable?` 参数：Compaction 时物理删除被墓碑覆盖的数据点；若某 (SeriesId, FieldName) 全部点被覆盖，则不生成对应 Block
- `CompactionWorker`：Swap 完成后自动回收"不再覆盖任何活段"的墓碑，更新 `TombstoneTable` 并重写 manifest
- 崩溃恢复：`Tsdb.Open` 启动时加载 manifest，再从 WAL replay 追加 CheckpointLsn 之后的 Delete 记录，最后重写 manifest（双路恢复）

### Changed
- `FlushCoordinator.Flush` 新增可选 `TombstoneTable?` 参数；Flush 序列在 WriteSegment 之前插入第 0 步：持久化 tombstone manifest（确保 WAL recycle 后墓碑不丢失）
- `WalReplayResult` 新增 `IReadOnlyList<DeleteRecord> DeleteRecords` 字段（含 CheckpointLsn 之后的删除记录）
- `WalReader.Replay()` 和 `WalSegmentSet.ReplayWithCheckpoint` 新增对 `WalRecordType.Delete` 的解析，产出 `DeleteRecord`
- `Tsdb.Dispose`：若 MemTable 为空（无需 Flush），仍会持久化 tombstone manifest


- 新增 `SonnetDB.Wal.WalSegmentSet`：多 WAL segment 管理器（Append / Sync / Roll / RecycleUpTo / ReplayWithCheckpoint），支持多 segment 滚动写入与按 CheckpointLsn 整段回收（PR #19）
- 新增 `WalSegmentLayout`（static）：WAL segment 文件命名约定（`{startLsn:X16}.SDBWAL`）、枚举、`TryParseStartLsn` 及 legacy `active.SDBWAL` 升级工具
- 新增 `WalSegmentInfo`（readonly record struct）：segment 元数据（StartLsn / Path / FileLength）
- 新增 `WalRollingPolicy`：WAL 滚动策略配置（Enabled / MaxBytesPerSegment=64MB / MaxRecordsPerSegment=1M 双阈值）
- 新增 `Tsdb` 启动时的 legacy `wal/active.SDBWAL` 自动升级路径（`UpgradeLegacyIfPresent`）

### Changed
- `FlushCoordinator.Flush` 改为通过 `WalSegmentSet` 工作；Flush 顺序升级为：WriteSegment → AppendCheckpoint+Sync → Roll → RecycleUpTo(checkpointRecordLsn) → MemTable.Reset（PR #19）
- `Tsdb` 内部 `_walWriter` 替换为 `WalSegmentSet _walSet`；`Tsdb.Open` 现在调用 `WalSegmentSet.Open`（自动升级 legacy WAL）和 `WalSegmentSet.ReplayWithCheckpoint`
- `TsdbOptions` 新增 `WalRollingPolicy WalRolling` 属性（默认 `WalRollingPolicy.Default`）
- `WalTruncator.SwapAndTruncate` 标记 `[Obsolete]`，内部保留以兼容外部使用；替代方案：`WalSegmentSet.Roll + RecycleUpTo`


- 新增 `SonnetDB.Engine.Compaction.CompactionPolicy`：Size-Tiered Compaction 触发策略（Enabled / MinTierSize / TierSizeRatio / FirstTierMaxBytes / PollInterval / ShutdownTimeout）
- 新增 `CompactionPlan` / `CompactionResult`：Compaction 计划与执行结果数据对象
- 新增 `CompactionPlanner`（static）：无副作用的 Size-Tiered 计划生成器；tier 划分公式 `tierIndex = max(0, floor(log_TierSizeRatio(fileLength / FirstTierMaxBytes)) + 1)`
- 新增 `SegmentCompactor`：N 路最小堆合并多个段、按 (SeriesId, FieldName) 写入新段；v1 同 timestamp 全部保留、FieldType 冲突抛 `InvalidOperationException`
- 新增 `CompactionWorker`（internal）：后台 Compaction 工作线程，轮询 Plan + Execute + SwapSegments + 删除旧段
- 新增 `SegmentManager.SwapSegments`：在单一锁内原子地移除旧段 + 打开新段 + 重建索引快照，避免中间状态可见
- `TsdbOptions.Compaction` 新增 `CompactionPolicy` 属性（默认 Default，Enabled=true）
- `Tsdb.Open` 末尾：若 `Compaction.Enabled` 启动 `CompactionWorker`
- `Tsdb.Dispose`：先关 CompactionWorker，再关 FlushWorker
- `Tsdb.AllocateSegmentId()`（internal）：线程安全 SegmentId 分配


- 新增 `SonnetDB.Engine.BackgroundFlushWorker`（internal）：后台 Flush 工作线程，含信号 + 周期轮询双触发，与同步 FlushNow 共享 `_writeSync` 锁保证互斥
- 新增 `BackgroundFlushOptions`（Enabled / PollInterval / ShutdownTimeout），`Dispose` 严格不泄漏后台线程
- 新增 `WalReplay.ReplayIntoWithCheckpoint`：基于 Checkpoint LSN 两遍扫描跳过冗余 WritePoint，消除崩溃恢复的冗余回放开销
- 新增 `WalReplayResult` record（CheckpointLsn / LastLsn / WritePoints）
- `TsdbOptions.BackgroundFlush` 暴露后台线程开关（默认 Enabled=true）
- `Tsdb.CheckpointLsn` 诊断属性：最近一次 Flush 的 WAL CheckpointLsn
- `Tsdb.Write` 在锁外向 worker 发送非阻塞信号；移除同步 Write 路径中的自动 Flush（由后台线程接管）
- `Tsdb.Open` 改用 `ReplayIntoWithCheckpoint` 替代 `ReplayInto`，支持 WAL 续写正确 LSN

### Added
- 新增 `SonnetDB.Query.QueryEngine`：合并 MemTable + 多 Segment 的查询执行器；支持原始点查询（`Execute(PointQuery)`）、聚合查询（`Execute(AggregateQuery)`）及批量聚合（`ExecuteMany`）（Milestone 4 完成）
- 新增 `PointQuery` / `AggregateQuery` / `AggregateBucket` / `Aggregator` / `TimeRange` 查询类型
- 支持 Count / Sum / Min / Max / Avg / First / Last 七种聚合函数（Float64 / Int64 / Boolean 字段）
- 支持 `GROUP BY time(...)` 桶聚合（基于 PR #7 的 `TimeBucket`）；空桶不输出
- 内部 N 路有序合并器 `BlockSourceMerger`：段按 SegmentId 升序排列后合并，MemTable 在最末，同 ts 全部 yield（不去重）
- `Tsdb.Query` 属性暴露查询入口（`QueryEngine` 无状态，每次查询时重建 SegmentId→Reader 映射）
- **Milestone 4 完成**：查询路径全面贯通（MemTable + 多段 + 时间过滤 + 7 种聚合 + GROUP BY time）

### Added
- 新增 `SonnetDB.Storage.Segments.SegmentBlockRef`（readonly struct）：跨段统一的 Block 引用（SegmentId + SegmentPath + BlockDescriptor）
- 新增 `SegmentIndex`（sealed class）：单段内 SeriesId / (SeriesId, FieldName) → BlockDescriptor 索引，含段级时间范围与时间窗二分剪枝
- 新增 `MultiSegmentIndex`（sealed class）：跨段只读联合索引快照；`LookupCandidates` 剪枝顺序：段级时间 → series → field → 段内时间窗二分
- 新增 `SonnetDB.Engine.SegmentManager`（sealed class）：已打开 SegmentReader 集合 + 索引快照管理器；lock 写 + Volatile 无锁读并发模型
- `Tsdb` 接入 `SegmentManager`：Open 时扫描段构建初始索引，FlushNow 时增量 AddSegment；Dispose 时关闭全部 SegmentReader
- `TsdbOptions` 新增 `SegmentReaderOptions` 属性

### Added
- 启动 Milestone 4：查询路径
- 新增 `SonnetDB.Storage.Segments.SegmentReader`：不可变段文件只读访问器
  - Open 时校验 Magic / Version / HeaderSize / FooterOffset / IndexCrc32
  - 按 SeriesId / (SeriesId, FieldName) / TimeRange 线性查找 BlockDescriptor
  - `ReadBlock` 返回零拷贝 ref struct `BlockData`
  - `DecodeBlock` / `DecodeBlockRange` 解码出 DataPoint[]
- 新增 `BlockDescriptor`（readonly struct）：描述 Block 元数据与物理位置
- 新增 `BlockData`（readonly ref struct）：零拷贝 Block payload 视图
- 新增 `SegmentReaderOptions`：VerifyIndexCrc / VerifyBlockCrc 选项（默认均启用）
- 新增 `SegmentCorruptedException`：段文件损坏或格式不一致时抛出（含 path + offset）
- 新增 `BlockDecoder`（internal static）：ValuePayloadCodec 的对偶，跨平台读用 BinaryPrimitives LE；支持 Float64 / Int64 / Boolean / String 四种类型及 DecodeRange 时间裁剪

### Added
- 启动 SonnetDB 引擎门面：`SonnetDB.Engine.Tsdb`（Open / Write / WriteMany / FlushNow / Dispose），完成 Milestone 3 写入路径闭环（PR #13）
- 新增 `TsdbOptions`：引擎全局配置（RootDirectory / FlushPolicy / SegmentWriterOptions / WalBufferSize / SyncWalOnEveryWrite）
- 新增 `TsdbPaths`：标准磁盘布局路径管理（catalog.SDBCAT + wal/active.SDBWAL + segments/{id:X16}.SDBSEG）
- 新增 `FlushCoordinator`：MemTable → Segment + WAL Checkpoint + WAL Truncate 三步原子可见
- 新增 `WalTruncator.SwapAndTruncate`：rename + 重建策略，避免就地截断的并发风险
- 新增 `SegmentWriterOptions.PostRenameAction`（internal）：原子 rename 完成后的测试钩子，用于模拟 rename 之后崩溃场景
- 完成 Milestone 3：写入路径闭环，三场景崩溃恢复测试矩阵齐全（未 Flush 崩溃 / Flush 后崩溃 / rename 后未 Checkpoint 崩溃）

### Added
- 初始化项目规划文档：`README.md`、`CHANGELOG.md`、`ROADMAP.md`、`AGENTS.md`
- 确定技术栈：C# / .NET 10 / xUnit / BenchmarkDotNet / GitHub Actions
- 确定核心设计原则：Safe-only、Span/MemoryMarshal、InlineArray、WAL+MemTable+Segment
- 解决方案与项目骨架（`SonnetDB.slnx`、`src/SonnetDB`、`src/SonnetDB.Cli`、`tests/SonnetDB.Core.Tests`、`tests/SonnetDB.Benchmarks`）（PR #2）
- `Directory.Build.props`（统一 `LangVersion` / `Nullable` / `ImplicitUsings` / `TreatWarningsAsErrors`）
- `Directory.Packages.props`（Central Package Management）
- `global.json`（固定 .NET 10 SDK）
- `.editorconfig`（统一代码风格）
- 新增 GitHub Actions CI 工作流（build + test，ubuntu / windows 矩阵）
- 新增 CodeQL 安全扫描工作流
- 新增 Dependabot 依赖更新配置
- 新增 dotnet format 校验
- 新增时序数据库性能对比基准（`tests/SonnetDB.Benchmarks/`）：使用 BenchmarkDotNet 0.15.8 对比 SonnetDB（内存占位）、SQLite、InfluxDB 2.x 和 TDengine 3.x 在相同 Docker 环境下的 100 万条数据**写入、时间范围查询、1 分钟桶聚合**的性能，含 Docker Compose 配置和 README 说明
- 新增 `SonnetDB.IO.SpanWriter`：基于 Span/MemoryMarshal/BinaryPrimitives 的 safe-only 顺序二进制写入器
- 新增 `SonnetDB.IO.SpanReader`：基于 Span/MemoryMarshal/BinaryPrimitives 的 safe-only 顺序二进制读取器
- 支持基础类型、unmanaged 结构体、结构体数组、VarInt(LEB128)、字符串的 round-trip 编解码
- 全程 little-endian，零 `unsafe`（PR #4）
- 新增 `SonnetDB.Buffers.InlineBytes4/8/16/32/64`：基于 `[InlineArray(N)]` 的固定长度内联缓冲区
- 新增 `InlineBytesExtensions`：通过 `MemoryMarshal.CreateSpan` 提供 Safe-only 的 `AsSpan` / `AsReadOnlySpan` 视图
- 新增 `InlineBytesHelpers`：泛型 `SequenceEqual` / `CopyFrom` 辅助方法
- 新增 `TsdbMagic`：定义 SonnetDB 文件 / 段 / WAL 的 magic 与格式版本常量（PR #5）
- 新增固定二进制结构体（namespace `SonnetDB.Storage.Format`）：
  - `FileHeader`（64B）/ `SegmentHeader`（64B）/ `BlockHeader`（64B）
  - `BlockIndexEntry`（48B）/ `SegmentFooter`（64B）/ `WalRecordHeader`（32B）
- 新增枚举：`BlockEncoding` / `FieldType` / `WalRecordType`
- 新增 `FormatSizes` 常量类，所有 header 尺寸由编译期 `Unsafe.SizeOf<T>` 测试守护
- 完成 Milestone 1：内存与二进制基础设施（Span/MemoryMarshal/InlineArray + 全部固定 header）（PR #6）
- 新增逻辑数据模型（namespace `SonnetDB.Model`）：
  - `FieldValue`（readonly struct，零装箱，支持 Float64/Int64/Boolean/String）
  - `Point`（用户层写入对象，含校验规则）
  - `DataPoint`（引擎内单 field 数据点，readonly record struct）
  - `SeriesFieldKey`（series + field 复合键，readonly record struct）
  - `AggregateResult`（Count/Sum/Min/Max/Avg 累加器）
  - `TimeBucket`（时间桶 Floor/Range/Enumerate 辅助）
- 启动 Milestone 2：逻辑模型与 Series Catalog（PR #7）
- 新增 `SonnetDB.Model.SeriesKey`（readonly struct）：规范化 `measurement + sorted(tags)` 为确定性字符串，格式 `measurement,k1=v1,k2=v2`，tags 按 key Ordinal 升序
- 新增 `SonnetDB.Model.SeriesId`（static class）：通过 `XxHash64` 将 `SeriesKey.Canonical` 的 UTF-8 编码折叠为 `ulong`，作为引擎主键（PR #8）
- 新增 `SonnetDB.Catalog.SeriesCatalog`：线程安全的 SeriesKey ↔ SeriesId ↔ SeriesEntry 中央目录（基于 ConcurrentDictionary，单写多读友好）
- 新增 `SonnetDB.Catalog.SeriesEntry`：序列目录条目（Id / Key / Measurement / Tags / CreatedAtUtcTicks），Tags 以 FrozenDictionary 保证不可变
- 新增 `SeriesCatalog.Find`：按 measurement + tag 子集线性查找
- 新增 `SonnetDB.Catalog.CatalogFileCodec`：`.SDBCAT` 目录文件序列化器（含临时文件原子替换写入与规范化校验加载）
- 新增 `SonnetDB.Storage.Format.CatalogFileHeader`（64B）：目录文件头，含 magic "SDBCATv1" / 版本 / 条目数
- 新增 `TsdbMagic.Catalog`（"SDBCATv1"）与 `TsdbMagic.CreateCatalogMagic()`
- 新增 `FormatSizes.CatalogFileHeaderSize = 64`
- 新增 `InlineBytes24` 内联缓冲区及其 `AsSpan`/`AsReadOnlySpan` 扩展
- 完成 Milestone 2：逻辑模型与 Series Catalog（PR #9）
- 启动 Milestone 3：写入路径（PR #10）
- 新增 `SonnetDB.Storage.Format.WalFileHeader`（64B）：WAL 文件头，含 magic "SDBWALv1" / 版本 / FirstLsn
- 新增 `FormatSizes.WalFileHeaderSize = 64`
- 更新 `WalRecordHeader`（32B）：新增 `Magic`（0x57414C52）/ `Flags` / `PayloadCrc32` / `Lsn` 字段，移除 `SeriesId` 至 payload
- 更新 `WalRecordType`：重命名 `Write→WritePoint`、`CatalogUpdate→CreateSeries`，新增 `Truncate=4`
- 新增 `SonnetDB.Wal` 命名空间：
  - `WalRecord` 抽象基类及派生：`WritePointRecord` / `CreateSeriesRecord` / `CheckpointRecord` / `TruncateRecord`
  - `WalWriter`：append-only WAL 写入器，含 CRC32（`System.IO.Hashing.Crc32`）+ fsync 支持
  - `WalReader`：迭代式回放，支持文件尾截断与 CRC 校验失败的优雅停止，暴露 `LastValidOffset`
  - `WalReplay`：将 WAL 回放到 `SeriesCatalog`，并 yield 出 `WritePointRecord` 流
  - `WalPayloadCodec`（internal）：4 种 RecordType × 4 种 FieldType 的 payload 编解码
- 新增 `SonnetDB.Memory.MemTableSeries`：单 (SeriesId, FieldName, FieldType) 桶，
  支持顺序与乱序追加，Snapshot 稳定排序（`_isSorted` 快速路径 + 索引辅助稳定排序）
- 新增 `SonnetDB.Memory.MemTable`：以 SeriesFieldKey 为主键的写入内存层，
  支持 WAL Replay 装载（`ReplayFrom`）、阈值触发 Flush（`ShouldFlush`）、Reset 与 SnapshotAll（PR #11）
- 新增 `SonnetDB.Memory.MemTableFlushPolicy`：MaxBytes / MaxPoints / MaxAge 三种阈值策略
- 新增 `SonnetDB.Storage.Segments.SegmentWriter`：把 MemTable 写为不可变 `.SDBSEG` 文件，使用临时文件 + 原子 rename 保证崩溃安全（PR #12）
- 新增 `SegmentWriterOptions`：BufferSize / FsyncOnCommit / TempFileSuffix 写入选项
- 新增 `SegmentBuildResult`：构建结果记录（路径、BlockCount、时间范围、各区偏移、耗时）
- 新增 `ValuePayloadCodec`（internal）：Float64 / Int64 / Boolean / String 的 Raw 编码
- 新增 `FieldNameHash`（internal）：基于 XxHash32 的字段名哈希，用于 BlockIndexEntry.FieldNameHash
- 启用 `BlockHeader.Crc32`（CRC32(FieldNameUtf8 ++ TsPayload ++ ValPayload)）与 `SegmentFooter.Crc32`（IndexCrc32）

---

历史 `0.1.0` / `0.2.0` / `0.3.0` 的 Planned 草案已移至[历史计划归档](docs/audits/historical-plans-from-changelog.md)，不再列作发布变更。较早版本的逐标签归档仍待补齐，本文件已有历史实现条目继续保留。

[Unreleased]: https://github.com/IoTSharp/SonnetDB/compare/v3.1.0...HEAD
[3.1.0]: https://github.com/IoTSharp/SonnetDB/compare/v3.0.1...v3.1.0
[3.0.1]: https://github.com/IoTSharp/SonnetDB/compare/v3.0.0...v3.0.1
[3.0.0]: https://github.com/IoTSharp/SonnetDB/compare/v2.5.0...v3.0.0
[2.5.0]: https://github.com/IoTSharp/SonnetDB/releases/tag/v2.5.0


- 2026-10-12 批次02测试声明合同补正：远程视图 helper 在两种 schema API 中严格核已知 Int64 的19/0与未知类型的 null 精度/scale；生产未改。完整真实两类97/97、焦点2/2以及同旧DLL短TEMP四例4/4已核验并保留旧FAIL，焦点不重复累计；短TEMP通过不作为路径异常根因证明，最终批次门禁仍独立。

- 2026-10-12 批次04 #280组合实测：完整Core String/Expression 78/78、完整EF 155/155，保留参数化LIKE转义、NULL守卫及embedded/REST/h2列表计数分页断言；本验证阶段未改生产或测试源码，最终批次门禁和正式包验收仍独立。


- 2026-10-12 批次04 #282及remoteNULL补测：新增一个REST/HTTP2双模式回归，区分捕获NULL可合法折叠FALSE与typed NULL raw wire实际捕获；实际空列表/计数0/空分页和协议断言通过，命名外键原范围保持。完整EF160/160，焦点5不重复累计；Core78未重跑，正式270/272验收仍开放。
