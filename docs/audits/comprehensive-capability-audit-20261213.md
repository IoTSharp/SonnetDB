# SonnetDB 全仓能力、事实与路线综合审计

审计日期为 2026-12-13（Asia/Shanghai）。本报告以共享工作树 `main@75d297297a375a32c04e74c72eba698e49734730` 为源码基线，结合 `ROADMAP.md`、`CHANGELOG.md`、`HANDOFF.md`、专题合同、源码入口、自动化测试目录和现有审计证据进行交叉核对。工作树已有两个外部子模块指针修改，分别是 `extensions/MQTTnet.AspNetCore.Routing` 和 `extensions/sonnetdb-grafana`。它们属于既有工作，未在本次审计中覆盖、回滚或重写。

本报告的结论有明确证据边界。源码存在、类名存在、导航存在、原型可以点击、单元测试通过、真实服务通过、公开包可消费、干净安装通过、固定硬件通过、现场运行通过和长期运行通过分别记账。一个层级的结果不能升级另一个层级。状态使用 `PASS`、`FAIL`、`UNKNOWN`、`NOT_RUN` 和 `BLOCKED`。

本轮采用源码入口、现有测试命名和报告、能力索引、路线图、CHANGELOG、HANDOFF、README、专题合同和管理台页面的有界交叉核对。没有把所有历史提交逐行重放，也没有在本轮重新运行全量测试、全量构建、公开包、固定硬件、物理掉电或生产现场。报告把这些项目明确保留为 `NOT_RUN`、`UNKNOWN` 或路线缺口，后续 G0 负责把它们机器化为五层证据矩阵。

## 一、审计结论

### 1. 产品事实

1. SonnetDB 当前是单节点多模型引擎。九种原生模型是时序、关系表、KV、JSON 文档、全文、向量、对象与内容、SonnetMQ、原生属性图。空间/轨迹、流处理与订阅、CDC 与同步、AI/RAG、治理与恢复观测是五项跨模型平台能力，不应计入九模型数量。
2. `docs/audits/fourteen-capability-evidence-index.json` 的九个 `native_model` 全部为 `partial`，Graph 为 `beta`。这与代码规模和接口数量并不矛盾。它表示已实现有边界的切片，整体验收边界尚未闭合。
3. 当前代码已经能支持嵌入式 Core、Server REST/Frame、SQL、ADO.NET、EF Core、CLI、Web Admin、Studio、VS Code、MCP 和多语言连接器的不同子集。每一个入口的模型覆盖、预算、取消、恢复和发布证据不同，不能合并成一个统一的“已支持”结论。
4. 现有文档整体倾向于诚实地保留缺口。主要风险来自读者把“有入口”“有算法名称”“CHANGELOG 已记录”“UI 有页面”理解成生产能力。Vector、Graph、备份、MQ 实例恢复、NativeAOT、固定硬件和长稳最容易发生这种误读。
5. 事实层存在时间漂移。审计前 ROADMAP 和 CHANGELOG 仍以 `e48f48d9` 为当前核对锚点，HANDOFF 顶部保留以 `00da08bd` 为起点的历史记录。当前文档已更新到 `75d297297a375a32c04e74c72eba698e49734730`，能力索引仍保留更早的 M43 生成范围，因此不能单独作为 2026-12-13 的完整状态快照。

### 2. “虚标、打折扣、撒谎”核对结果

| 判断 | 结论 | 依据 |
| --- | --- | --- |
| 把九模型写成全部生产就绪 | 未发现当前主线这样直接宣称 | README、能力成熟度和路线图保留 `partial`、`beta` 及环境门禁边界 |
| 把原型或类名当成完整能力 | 存在被误读的风险 | Vector 的 HNSW/IVF 类入口、M47 规划页签、Graph API 和 MCP 工具数量都不能证明质量、容量或生产门禁 |
| 把 CHANGELOG 条目当成发布资格 | 文档规则已经明确禁止，实际阅读仍容易误判 | CHANGELOG 记录实现切片，真实服务、公开包、安装和现场证据分开保存 |
| 把局部测试扩大成全部模型可用 | 不成立 | 多数模型证据索引明确写着远程、规模、固定硬件、物理掉电或长稳未验 |
| 是否存在蓄意撒谎 | 当前证据不足以支持该判断 | 需要把过时锚点、入口与成熟度、源码与运行证据拆开，不能把文档漂移直接定性为欺骗 |

审计结论是“实现真实，成熟度被有意压低，但索引和部分产品入口需要重新标注”。后续文档必须把“实现了什么”“可用于什么规模和入口”“没有验证什么”放在同一行，减少只看到正向词的误读。

## 二、九大原生模型矩阵

### 1. 时序数据库

**当前可用切片**

- Measurement、TAG、FIELD、时间列、schema 演进、Line Protocol、MQTT 和时间窗口聚合。
- 默认毫秒时间精度。单 Point WAL v2 原子恢复、catalog v2 降级屏障、rotation、checkpoint、flush、取消和未知写入结果对账已经有代码与本地回归。
- 直接 measurement 的受支持 `ORDER BY time` 结果可在多序列间归并。查询预算和结果物化预算已经接入部分入口。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core`、`src/SonnetDB.Data/TimeSeries` 和 `src/SonnetDB/Endpoints`。
- 现有证据包含 WAL、崩溃恢复、FlushAtomicity、并发、MaterializationBudget、远程 Frame 和有序流式测试。
- 综合成熟度为 `partial`。代码和本地自动化为 `PASS`，原规模、物理掉电、固定硬件、长稳和现场恢复为 `NOT_RUN` 或 `UNKNOWN`。

**优点**

- 写入恢复边界比许多原型型时序模块清楚。单点 WAL、catalog 屏障和失败后停止写入降低了静默损坏风险。
- TAG 过滤和有界结果路径适合工业设备状态、告警和最近值查询。
- 可以和关系表、文档、向量及 MQ 在同一个数据库目录和权限入口下协作。

**缺点与业务风险**

- `WriteMany` 不是整批原子单元。业务方不能把批量摄取响应理解成全有或全无。
- 默认仍为毫秒、`KEEP_ALL` 和全局 TTL。高频采集、分区裁剪、迟到数据和长期保留成本尚未形成完整合同。
- 跨段重复点策略、分区和每库 us/ns 精度仍在路线中。高基数 TAG 的索引内存和 compaction 成本缺少原规模门禁。
- OS flush、每写 fsync、物理掉电和介质故障没有证据支持零丢失承诺。

**对标学习与筛选**

- 学习 TDengine、IoTDB、TimescaleDB 的设备维度、分区、Retention、downsample、迟到数据和持续聚合语义。
- 学习 InfluxDB、QuestDB、VictoriaMetrics 的窗口、采样和填补边界。
- 保持单节点和现有 Segment/WAL 格式，不直接引入 TsFile 或承诺分布式时序集群。

**下一步**

1. P0 冻结分区、Retention、重复点、提交顺序和恢复语义。
2. P0 建立高基数 TAG、跨段查询、TTL churn、compaction、冷读和强杀账本。
3. P1 交付每库精度和可选时间单位，保留旧目录兼容策略。
4. P2 在固定硬件与长稳环境复核写入尾延迟、恢复峰值和介质故障。

### 2. 关系表与 SQL

**当前可用切片**

- 表、主键、二级索引、唯一约束、外键、JOIN、子查询、窗口、聚合、`DATE_TRUNC`、JSON 更新、迁移、OwnsMany、保存点和远程事务子集。
- Shared-LSM 表对行、索引、序列和行数使用同一批 WAL。Legacy 与 LSM 均有 schema migration 和确定性强杀恢复路径。
- #437、#439、#440、#461、#462、#463 对应的统计聚合、分批迁移、排序、迁移脚本、自引用外键和嵌套 JSON 投影已进入主线范围。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/Sql`、`src/SonnetDB.Core/Tables`、`src/SonnetDB.Data`、`src/SonnetDB.EntityFrameworkCore` 和 Server REST/Frame。
- Core、Server、EF、远程 SQL、迁移和崩溃测试提供了较多自动化证据。完整 SQL 标准、原规模热点并发、混合布局和现场恢复为 `NOT_RUN` 或 `UNKNOWN`。
- 综合成熟度为 `partial`。SQL 是 SonnetDB 的声明子集，不构成 PostgreSQL、MySQL 或 SQLite 的完整兼容。

**优点**

- 事务、索引、迁移和解释路径比单纯 KV 之上的表包装更完整。
- 关系表能够引用文档、向量和 measurement 的部分功能，便于业务实体与设备事实联合查询。
- 大结果排序、覆盖索引分页和统一预算已经有明确的成本边界。

**缺点与业务风险**

- 代价模型、统计信息、JOIN 选择和聚合 spill 的系统性基准仍不完整。局部查询通过不能推导生产级吞吐。
- 跨 keyspace、跨模型和外部副作用没有分布式事务合同。关系事务成功不能自动保证 MQ、对象或外部 API 同步成功。
- EF Server AOT 证据不能推导完整 EF 应用 NativeAOT。远程提交未知仍需业务键对账。

**对标学习与筛选**

- 学习 PostgreSQL 的 MVCC/WAL、隔离级别、NULL 语义、EXPLAIN 和统计可见性。
- 学习 DuckDB、ClickHouse 的批执行、向量化、聚合状态、spill 和统计跳读。
- 采用机制和可验证语义，保持 SonnetDB SQL 子集边界，不复制完整方言。

**下一步**

1. P0 完成 H01-H07A 的热点写、锁等待、WAL、准入和过载故障矩阵，冻结可复算阈值。
2. P0 固化事务隔离、提交未知、取消、恢复和迁移切换的逐请求账本。
3. P1 补统计信息、JOIN/聚合成本模型、spill 和原规模并发基准。
4. P1 为 EF、ADO.NET、REST、Frame 分别发布能力矩阵，不以 Server 测试替代应用消费证据。

### 3. KV 与缓存

**当前可用切片**

- 当前源码默认 `KvStorageEngine.Lsm`，`LegacyMigration=Auto`。已有 Legacy 目录首次打开时迁移，迁移后的目录由旧二进制拒绝打开。
- Put/Get、NX/XX、GetAndSet、GetAndDelete、Increment、CAS、批量条件写、TTL、前缀扫描、分页、快照、游标、命名空间和缓存 provider 已有嵌入式及远程入口。
- LSM WAL、MANIFEST、SST、generation、迁移、回滚、故障注入、旧版本拒绝、pin 回收和有序快照已有代码或局部测试。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/Kv`、`src/SonnetDB.Core/Kv/Lsm`、`src/SonnetDB.Data/Kv` 和 REST/Frame endpoints。
- 相关 Core 与 CrashTests 较多，远程和原规模容量证据仍未闭合。
- 综合成熟度为 `partial`。`KvWriteBufferManager` 是软预算，不是进程级硬内存上限。

**优点**

- 当前默认引擎和迁移边界在源码中清楚。单 keyspace mutation batch、WAL CRC 和恢复停止点有利于故障诊断。
- 条件写、TTL 和 prefix scan 适合设备状态、会话、配置和小型缓存。
- 可以作为关系表、文档、元数据和 CDC 的共享持久化底座。

**缺点与业务风险**

- 原规模容量、写放大、冷 I/O、fsync、TTL churn、TRUNCATE/DROP 和随机崩溃规模未闭合。
- 状态文件并发读预算不等于磁盘吞吐、CPU、返回页内存或 OS 同步硬上限。
- 历史文档和旧交接记录出现 Legacy 默认值，容易误导升级和降级决策。

**对标学习与筛选**

- 学习 RocksDB 的 compaction、MANIFEST、snapshot、TTL 和 write-buffer 观测。
- 学习 Redis 的原子条件操作和运维可见性。
- 不承诺 Redis wire、跨 keyspace MVCC 或分布式缓存一致性。

**下一步**

1. P0 统一所有文档中的默认 LSM 与自动迁移事实。
2. P0 完成冷读、写放大、TTL、compaction、fsync 和物理空间的原规模测量。
3. P1 将 soft budget 与硬进程预算分开设计，提供明确拒绝和回压。
4. P1 完成远程 atomic parity、取消和未知结果对账。

### 4. JSON 文档

**当前可用切片**

- Collection CRUD、JSON path、过滤、投影、排序、多键和 wildcard 索引、validator、bulk、findOneAndModify、TTL、aggregation、change feed、全文桥接和向量桥接。
- JSON SQL 和直接文档 API 已有有界物化、来源字段、排序和结果预算切片。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/Documents`、`src/SonnetDB.Core/Documents/Vector`、`src/SonnetDB.Data/Documents` 和 REST/Frame。
- 文档查询、索引一致性、bulk、更新、validator、全文、向量以及远程 JSON 测试存在。
- 综合成熟度为 `partial`。MongoDB wire、完整 MQL/BSON、复制、分片和百万级容量明确不在当前合同。

**优点**

- 文档、全文、向量和关系 SQL 可以在同一数据域组合，适合设备资产、知识条目和半结构化业务记录。
- validator、索引和 change feed 为业务校验和增量处理提供基础。

**缺点与业务风险**

- 大文档局部更新、嵌套索引维护、跨请求 cursor 快照和全堆限制仍不完整。
- 文档 API 的 Mongo-like 表述容易被误读为 MongoDB 驱动兼容。

**下一步**

1. P0 建立 Mongo-like 差异矩阵，把已支持子集和明确拒绝的 MQL 形状写成机器可读合同。
2. P1 交付跨请求 cursor、索引维护成本、删除/恢复一致性和大文档故障注入。
3. P1 把全文、向量、CDC 的文档桥接权限和删除传播纳入同一验收旅程。

### 5. 全文检索

**当前可用切片**

- BM25、中文和多语言 tokenization、phrase/fuzzy、过滤、排序、分页、highlight、facets、exact TotalHits 和有界结果预算。
- 完整过滤集合在评分前确定，超时或预算不足时不交付可消费的部分结果。
- 本地 10,003 条语料、独立排序 oracle 和独立进程消费者已有证据。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/FullText`、Document integration、Server endpoints 和 typed client。
- 外部远端、公开新 NuGet consumer、相关性质量、跨页 snapshot、跨请求合并工作集和原规模容量为 `NOT_RUN` 或 `UNKNOWN`。
- 综合成熟度为 `partial`。

**优点**

- 预算、取消和无 partial result 语义适合管理台和 AI 检索，不容易把截断结果误报为完整结果。
- 中文、多语言和文档桥接为工业知识库提供较好底座。

**缺点与业务风险**

- 相关性质量缺少公开语料、NDCG/Recall、分词错误和版本回归指标。
- continuation 读取当前视图，不是跨页一致性快照。长时间翻页的结果可能变化。
- block cache、刷新、增量删除和原规模索引构建成本仍需测量。

**下一步**

1. P1 建立语言和业务语料评测集，记录 Recall、MRR/NDCG、延迟和内存。
2. P1 对 refresh、删除、重建、跨页和权限过滤做可重复恢复测试。
3. P2 在固定硬件上测百万文档和并发查询，保留当前预算合同。

### 6. 向量检索

**当前可用切片**

- 精确检索、受限 Top-K、向量参数绑定、REST/NDJSON `float[]` 传输、Document vector index、HNSW/IVF/IVF-PQ/Vamana 相关索引切片、hybrid search 和 VectorData adapter。
- Web Admin/Studio Playground 可查看维度、metric、Top-K、metadata filter 和命中详情。
- Exact fallback 和查询预算是当前最可靠的路径。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/Vector`、Document vector、`src/SonnetDB.Data/VectorData`、REST 和 Frame endpoints。
- Core 3/3、Kestrel REST 2/2 和向量参数回归已有证据。generic filtered ANN、Frame E2E、Recall@K、真实模型质量、删除重建、固定硬件和容量为 `NOT_RUN` 或 `UNKNOWN`。
- 综合成熟度为 `partial`，不能由 HNSW 类名或 Playground 页面升级为生产 ANN。

**优点**

- 精确回退和预算使结果可解释，适合先保证正确性再引入近似检索。
- 文档、对象、全文和 Copilot/RAG 可以共享向量身份和权限过滤。

**缺点与业务风险**

- filtered ANN 的候选预过滤、ACL 过滤、删除 tombstone、重建和版本一致性未形成完整合同。
- 没有绑定真实 embedding profile、数据集和 Recall@K 的质量门禁，无法宣称语义效果。
- Frame 远程证据不足，不能把 REST 通过推导为所有传输路径可用。

**下一步**

1. P0 固化 embedding profile、维度、metric、归一化、模型版本和数据集哈希。
2. P1 先完成 filter-before-distance、删除/重建和 exact fallback 对拍，再开放 ANN 默认策略。
3. P1 建立 Recall@K、NDCG、P95/P99、内存和构建恢复基准。
4. P2 完成 Frame、真实远程、固定硬件和大规模验证。

### 7. 对象与内容存储桶

**当前可用切片**

- Bucket、对象 key、版本、Range 读取、multipart、传输管理器、分页、presigned 风格入口和对象向量派生的基础合同。
- 对象正文可以配置到数据库外置卷，按数据库名隔离。复制失败时保留旧正文读取路径。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/ObjectStorage`、`src/SonnetDB.Data/ObjectStorage`、Server endpoints 和 CLI transfer runner。
- 对象分页和传输验证已有回归。固定硬件、大文件强杀恢复、完整备份和外置卷长期运行仍未闭合。
- 综合成熟度为 `partial`。不承诺完整 AWS S3、SigV4、IAM 或所有兼容性。

**优点**

- Range 和 multipart 适合工业图片、附件和模型文件。
- 版本、保留和 checksum 方向适合治理和恢复。

**缺点与业务风险**

- 大文件断点、临时分片 GC、引用删除、校验失败和恢复期间的目录一致性需要更完整的故障矩阵。
- 单库备份、外置对象卷和对象正文的恢复范围容易被混淆。

**下一步**

1. P0 固化对象、外置卷、数据库 manifest 和实例 MQ 的独立恢复域。
2. P1 完成 multipart 强杀、断点续传、checksum、版本 GC 和并发 Range 测试。
3. P1 增加对象列表的有界索引证据和权限/出域审计。
4. P2 在目标硬件测大文件尾延迟和长期容量。

### 8. SonnetMQ

**当前可用切片**

- Topic、publish/batch、pull、push、ACK、NACK、replay、consumer group、delivery governance、retention、DLQ、实例快照和离线 inspect/restore CLI。
- Server 的 SonnetMQ 物理持久化位于实例级 `.system/mq`。数据库名称只参与逻辑命名空间和权限。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/Mq`、`src/SonnetDB.Data/Mq`、Server endpoints、CLI 和 MQTT/CoAP 桥接。
- ACK、恢复、冷读和消息目录段测试较多。默认 flush 到 OS，未启用每 publish fsync。数据库备份不包含实例 MQ。
- 综合成熟度为 `partial`。At-least-once 不等于业务 exactly-once，不承诺 Kafka 复制、重平衡或分布式事务。

**优点**

- offset、replay、DLQ 和实例恢复边界写得相对清楚。
- 可把时序摄取、CDC、CAP 和设备协议连接到同一消息模型。

**缺点与业务风险**

- 数据库恢复与实例 MQ、身份、配置、外部对象不能由一次数据库备份自动闭合。
- OS flush 和物理掉电证据不足。消费者若没有幂等业务键，重放可能重复副作用。

**下一步**

1. P0 形成实例级备份、恢复、身份和配置的编排合同。
2. P1 提供消费者幂等键、重放账本、lag、DLQ 和未知发布状态的模板。
3. P1 对 fsync 策略、段恢复、强杀和跨模型 outbox 进行分层基准。

### 9. 原生属性图

**当前可用切片**

- 顶点、边、标签、属性、双向邻接、唯一索引、seek、Expand、BFS、DFS、路径、最短路径、统计、EXPLAIN、分页重建、导入和 KnowledgeGraphMapper。
- 原生 API、SQL/PGQ、受限 GQL-style 入口、REST/Frame 和 typed client 已有边界实现。

**证据与状态**

- 源码入口为 `src/SonnetDB.Core/Graphs`、`src/SonnetDB.Data/Graphs`、Server endpoints 和 Web Graph Workbench。
- 固定 one-hop scalar、有界行数/估算字节预算和局部恢复测试存在。外部 Neo4j 对拍、完整 GQL/Cypher、容量、AOT、Couplet、物理掉电和长稳为 `NOT_RUN` 或 `UNKNOWN`。
- 综合成熟度固定为 `beta`。UI、README、MCP 和发布页都必须保留 Beta。

**优点**

- 邻接和有界遍历适合设备拓扑、资产关系和 GraphRAG 证据链。
- 显式预算和路径限制降低无限遍历风险。

**缺点与业务风险**

- Planner、索引维护、snapshot 与 transient decode 分配、恢复和图查询质量还没有生产门禁。
- “支持 GQL/PGQ”容易被误解为完整语言兼容。

**下一步**

1. P0 固化 Beta 能力矩阵和明确拒绝的 GQL/Cypher 形状。
2. P1 完成索引维护、删除、重开、分页、权限和大图容量基准。
3. P2 做 Neo4j 语义对拍和固定硬件验证。对拍只用于兼容判断，不改变单节点方向。

## 三、五项跨模型平台能力

| 能力 | 当前事实 | 主要缺口 |
| --- | --- | --- |
| 空间、地理与轨迹 | 类型和工业入口存在，Web/SQL/设备路径有切片 | 跨模型权限、规模和真实设备旅程仍为 `partial` |
| 流处理与订阅 | 文件订阅、watermark、checkpoint、tumbling/sliding/session、DLQ、CDC outbox 有本地实现 | 远程 parity、业务副作用事务、跨分区和现场恢复未闭合 |
| CDC、边缘同步与复制 | 版本 codec、spool、change feed、snapshot replica、有限拓扑和 target receipt 有实现 | 跨目录事务、冲突/模式策略、远程传输和现场同步未闭合 |
| 多模态 AI 与 RAG | Provider、Copilot、image search、持久 RAG、Studio Native 和 BrowserDirect 合同存在 | 真实模型质量、成本、数据出域、删除传播、双网、多实例接管未验 |
| 治理、备份、恢复、观测与安全 | 认证、数据库授权、审计、健康、指标、预算、数据库备份和九模型只读探针存在 | 实例级完整恢复、硬资源上限、跨架构、干净安装、物理掉电和长稳未闭合 |

九模型探针只能说明探针所执行的只读健康动作。它不能证明模型 CRUD、事务、索引、恢复、容量或性能。

## 四、核心能力与组件审计

### 1. 存储和恢复

核心优点是每个模型拥有清楚的持久化边界，并逐步加入 WAL、catalog、manifest、generation、snapshot 和故障注入。核心风险是恢复域彼此分开。数据库目录、实例级 MQ、身份/授权、配置、外置对象卷、CDC spool、RAG 派生状态和外部对象不能自动组成一致性快照。

后续需要建立统一的恢复账本。每次操作记录版本、目录、WAL/segment、提交终态、重开读回、是否可对账和是否需要人工介入。物理掉电和介质故障必须在目标设备上单独取证。

### 2. SQL、查询和资源预算

已有 SQL 子集、Frame、REST、ADO.NET、EF、MCP 和管理台入口。查询预算覆盖多个局部执行路径，仍存在模型专用预算、SQL 准入、Frame 响应、KV 读预算和 KV 写软预算之间的边界差异。下一阶段应提供统一的请求预算摘要，包括 CPU 时间、扫描行数、物化字节、临时文件字节、锁等待、WAL 字节、结果字节和取消原因。

### 3. 事务和并发

关系表共享 LSM 的同表事务、保存点、迁移和远程未知提交已有可靠基础。跨模型事务没有统一合同。MQ、对象、向量索引更新和外部 AI 调用应采用 outbox、receipt、幂等键和人工对账，而不是暗示分布式 exactly-once。

### 4. 安全、权限和出域

Server 身份、数据库权限、系统库隔离、MCP 工具权限、Copilot 出域选项和管理台审批已经存在。后续应把每种模型的读写、导入、索引维护、恢复、对象下载和 AI 出域权限放入同一 capability registry，并在 UI 显示“已实现、需要权限、未支持、证据未闭合”的原因。

### 5. 组件和生态

`SonnetDB.Core` 是多模型与持久化核心。`SonnetDB` 提供 Server、REST/Frame、认证、MCP、Admin、Copilot、MQTT 和帮助站。`SonnetDB.Data` 提供 ADO.NET 和 VectorData。EF Core、CLI、Studio、Quartz、CAP、缓存 provider、媒体、C/Go/Java/Python/Rust/VB6/PureBasic/ODBC 及 WorkBuddy 构成生态层。

生态层当前最大风险是消费证据不对称。一个 provider 项目能构建，不代表真实消费者、NativeAOT、安装、跨架构和公开包已经通过。应按模型、操作、语言、协议、版本和失败状态逐批发布，而不是以连接器数量作为完成度指标。

## 五、模型之间的协调和用户旅程

| 业务旅程 | 推荐模型组合 | 必须保证的合同 |
| --- | --- | --- |
| 工业设备状态与告警 | 时序 + KV + MQ + 关系 | 设备身份在 KV/关系中稳定，时序点和 MQ 事件可按设备键对账，告警副作用具备幂等键 |
| 资产与文档知识 | 关系 + 文档 + 对象 + 全文 + 向量 | 删除、权限、版本和 embedding profile 一致传播，检索结果带来源和版本 |
| 拓扑诊断 | 关系 + 图 + 时序 + 全文 | 图路径有界，时序窗口和实体关系使用同一权限快照，证据不足时拒答 |
| 业务事件处理 | 关系 + MQ + CDC/流 | 事务提交、消息发布、消费确认和外部副作用分别记录，未知结果进入对账 |
| 管理台运维 | 九模型 + 观测 + 备份 | 显示 persistence scope、备份范围、权限、预算、恢复点和证据等级 |

通用用户体验应遵循同一套连接、数据库、对象、工作区、结果、审批和审计上下文。断线后只恢复输入和上下文，不自动重放危险写操作。长结果必须显示是否完整、是否截断、是否为当前视图、是否跨页快照以及预算消耗。

## 六、竞品对标与采纳边界

| 竞品或家族 | 应学习的机制 | 采纳边界 |
| --- | --- | --- |
| PostgreSQL、MySQL、SQLite | MVCC/WAL、事务隔离、NULL、EXPLAIN、统计可见性 | 采用语义和可观测性，不复制完整方言 |
| DuckDB、ClickHouse | 批执行、向量化、并行聚合、spill、统计跳读 | 保持单节点嵌入式优势，不把列式分析吞掉所有模型 |
| TDengine、IoTDB、TimescaleDB | 分区、Retention、downsample、迟到数据和持续聚合 | 先冻结 event-time 与恢复语义，再做优化 |
| RocksDB、Redis | LSM compaction、snapshot、TTL、原子条件写和运维指标 | 不承诺 Redis wire、跨 keyspace 事务或分布式缓存一致性 |
| MongoDB | cursor、索引、collation、局部更新、validator | 维护 Mongo-like 差异矩阵，不承诺 MongoDB wire/MQL/BSON |
| Elasticsearch、OpenSearch | BM25、segment、block skip、refresh、相关性评测 | 保留完整预算和无 partial result 语义 |
| Qdrant、pgvector、Weaviate | filtered ANN、exact fallback、Recall@K、删除重建 | 先证明质量和 ACL 过滤，再考虑默认 ANN |
| S3、MinIO | multipart、checksum、version、lifecycle、Range 和一致性 | 不承诺全 AWS S3、SigV4 或 IAM |
| Kafka、Redpanda | offset、replay、lag、consumer group、at-least-once | 不承诺 Kafka 复制、重平衡和业务 exactly-once |
| Neo4j、Memgraph | 有界 traversal、path、index、EXPLAIN、图检查器 | 保持 Graph Beta，不复制 Bolt/Cypher 产品边界 |
| Flink、Materialize、RisingWave | event-time、checkpoint、retract、upsert 和增量物化 | 只实现可证明等价的 SQL 子集 |
| dbx、DBeaver、DataGrip、pgAdmin、Compass、RedisInsight、Kafka UI、MinIO Console | Explorer、SQL/Notebook、结果面板、模型专用工作台和状态反馈 | 统一 SonnetDB Workbench，不以页面数量冒充能力完成 |

竞品性能只能在相同版本、机器、语料、索引、并发和故障注入下比较。算法名称、相似页面或单次 quick profile 都不构成科学优越性证据。

建议采用的学术和工程基线包括 ARIES 的 redo/undo 恢复思想、LSM tree 的分层压实权衡、MVCC/Serializable SSI 的冲突语义、Malkov 与 Yashunin 2018 的 HNSW 召回与 `ef` 成本、BM25 的 IDF 与字段归一化、Block-Max WAND 的检索跳过、Arrow 风格的列式批执行、Flink 的 event-time/watermark/checkpoint、Kafka 的 offset 与 at-least-once 语义、S3 multipart/checksum/versioning 语义和 OpenTelemetry semantic conventions。采用这些基线是为了让指标和失败终态可复算，不表示 SonnetDB 已经实现对应产品或完整论文算法。

## 七、可视化管理界面重新梳理

当前 M47 的共享外壳、Explorer、结果、历史、审批、九模型资源身份、Web Admin、Studio 和 VS Code 边界设计是正确方向。M47 文档明确写了“规划页面数量不表示生产页面全部完成”，这条必须保留。

下一版管理界面应优先展示证据和边界。

1. 顶部固定连接、数据库、权限、版本、协议和在线状态。
2. Explorer 分为九模型和五项平台能力。每个资源显示 `maturity`、`persistenceScope`、最近探针时间和备份范围。
3. 每个模型工作台都具备正常、空、加载、局部失败、只读、无权限、离线、长内容和危险确认状态。
4. Result Plane 统一显示结果是否完整、是否当前视图、是否 continuation、行数、字节、预算、取消和错误码。
5. 关系页提供数据、设计器、索引、ER、DDL、导入导出和 EXPLAIN。时序页提供时间窗、TAG、downsample、Retention 和轨迹。文档页提供 JSON Tree/Raw、validator、索引、change feed 和导入。KV 页提供 prefix、TTL、类型化值和 CAS 预览。MQ 页提供 offset、lag、DLQ、replay 和恢复状态。向量页显示 profile、维度、metric、filter、Recall 证据和索引状态。全文页显示 analyzer、highlight、token、重建进度和质量评测。对象页显示 Range、multipart、checksum、version 和保留。Graph 页强制显示 Beta、遍历边界和审批状态。
6. 写入、导入、恢复、索引维护和 Graph 编辑全部走 staged preview、影响范围、dry-run、人工确认、执行、审计和可对账结果。断线不自动重放。
7. Web Admin、Studio 和 VS Code 共享资源、权限、结果、审批和设计令牌。任何宿主未通过自己的安装或真实旅程，不标记为三面整体完成。

## 八、路线重排建议

路线调整为四个阶段。现有 M42、M43、M44、M45、M46、M47、M48、M49、M50、M51 编号继续保留，以下是跨里程碑的执行顺序。

### P0：事实基线与核心可靠性

| ID | 交付 | 验收 |
| --- | --- | --- |
| G0 | 以 source commit、生成时间、证据新鲜度和五层状态重生成十四项能力索引，修正 README、ROADMAP、CHANGELOG、HANDOFF 和 KV/Vector 入口文档 | 每项能力都有源码、自动化、真实服务、公开包和环境字段。未知不得填充为支持 |
| G1 | 统一 WAL、commit-unknown、replay、catalog/manifest、锁、快照、取消、超时、强杀和重开账本 | 九模型逐项有恢复旅程。数据库、实例 MQ、身份配置、外置对象卷分开验收 |
| G2 | 完成关系 H01-H07A、SQL 准入、锁等待、WAL 和过载基准 | 语料、机器、并发、阈值、逐请求结果和失败原因可复算 |
| G3 | 完成 KV-LSM 冷读、写放大、TTL、compaction、fsync、空间和原规模计量 | 不把 soft budget 写成硬内存或磁盘门禁 |
| G4 | 完成时序分区、Retention、重复点、跨段、精度和恢复合同 | 默认 ms/KEEP_ALL 与新策略分别兼容和验收 |

### P1：模型性能、语义和跨模型可靠性

| ID | 交付 | 验收 |
| --- | --- | --- |
| G5 | 文档 cursor、索引一致性、全文质量评测和大文档预算 | 语料哈希、Recall/MRR/NDCG、分页一致性和取消可复现 |
| G6 | 向量 filtered ANN、exact fallback、删除重建、Frame E2E 和 Recall@K | embedding profile、数据集、硬件、P95/P99 和质量阈值绑定 |
| G7 | 对象 multipart 强杀、checksum、version GC、外置卷和备份对账 | 大文件、空间不足、断点、恢复和权限记录完整 |
| G8 | MQ 实例级快照、ACK/replay/DLQ、fsync 策略和跨模型 outbox/receipt | 明确 at-least-once，未知发布进入对账，不能写 exactly-once |
| G9 | Graph Beta 索引维护、分页、权限、容量和外部语义对拍 | 继续 Beta，拒绝完整 GQL/Cypher/Neo4j 承诺 |
| G10 | CDC、流窗口、checkpoint、retract/upsert 和业务副作用边界 | 跨分区、远程、冲突和恢复状态分层记录 |

### P2：生态、真实消费者与管理台

| ID | 交付 | 验收 |
| --- | --- | --- |
| G11 | .NET/C/Go/Java/Python/Rust/ODBC/VB6/PureBasic/WorkBuddy 按模型和操作分批取证 | 公开包、匹配 Server、版本、协议、取消、未知和重开逐项记录 |
| G12 | EF Core 最小真实 NativeAOT 应用，连接器远程 Frame/TLS/ALPN | 应用 AOT 与 Server AOT 分开，零警告和真实消费分别验收 |
| G13 | M47 Web Admin、Studio、VS Code 共享合同和九模型工作台 | 逐页状态、权限、预算、恢复、安装和宿主旅程通过 |
| G14 | AI/RAG 三条业务旅程，质量、成本、删除、权限、恢复和人工写回 | 真实模型和真实数据，不以 fixture 或 hash fallback 证明质量 |

### P3：环境资格与发布

固定硬件、干净安装、物理掉电、介质故障、现场设备、公开包、Docker 镜像和 168 小时或 7 天长稳进入环境路线。它们不能被本地单元测试或源码审计替代，也不能阻塞已经完成的普通代码合同。

## 九、文档和证据修订清单

1. ROADMAP、CHANGELOG、HANDOFF 的最新交接和核对锚点已统一到 `75d297297a375a32c04e74c72eba698e49734730`，同时保留历史核对日期和旧证据链接。后续 G0 继续重生成完整证据索引。
2. 能力索引增加 `generatedAtUtc`、`sourceCommit` 以及每项能力的 `code`、`automated`、`runtime`、`release`、`field` 五层状态字段。当前 JSON 没有独立的 `evidenceFreshness` 字段，`generatedAtUtc` 只提供快照时间，更新脚本和校验器尚未把新鲜度期限机器化。重生成前不把旧索引当当前全集。
3. README 的 Vector 行改为“支持 exact fallback 和声明式 ANN 局部路径，filtered ANN、Frame、Recall@K、质量和固定硬件未验”。对象、MQ 和 Graph 行直接显示备份域、at-least-once、S3 边界和 Beta。
4. `docs/kv-keyspace.md` 保留远程 REST/Frame 已接通的事实，并说明完整 parity、容量、写放大、冷读和旧版本迁移仍按证据矩阵验收。
5. `docs/vector-search.md` 增加入口矩阵，分开 Core、REST、Frame、Document、VectorData 和 Playground 的真实状态。
6. `docs/capability-maturity.md` 和 `docs/observability.md` 明确九模型探针是健康检查，不代表 CRUD、恢复、容量或生产资格。
7. CHANGELOG 只记录本次审计文档与路线顺序修订。具体研究结论放在本报告，未来工作只放 ROADMAP。

## 十、最终判定

SonnetDB 已经是一个有真实核心代码、有九模型入口、有较强故障和预算意识的单节点多模型工程。它的主要价值在于减少组件数量、共享权限和恢复工具、让关系、时序、文档、向量、对象、消息和图能够在同一业务旅程中协作。它当前还不是九个专用数据库性能的简单叠加，也没有证据支持完整协议兼容、分布式高可用、跨模型 exactly-once、物理掉电零丢失、ANN 质量领先或 Graph 生产就绪。

下一阶段应先完成事实索引、核心恢复、预算和每模型可用性矩阵，再扩展性能、连接器、AI 和 UI。这样可以把已有能力变成用户可以依赖的能力，也可以让每一项“已实现”都有清晰的使用条件、失败行为和可复算证据。

## 十一、本轮已开始实现的工程切片

本轮已经开始落实路线，而不是只更新建议。

- G0 增加 `eng/update-fourteen-capability-index.ps1` 和 `eng/validate-fourteen-capability-index.ps1`。能力索引升级为 schema 1.1，记录完整 source commit、生成时间、五层证据摘要和状态合同。当前自动化、真实服务、公开发行物和现场层没有被伪造为通过。
- G1 增加 [恢复证据账本](../design/recovery-evidence-ledger.md) 和 `eng/validate-recovery-evidence-ledger.ps1`。账本要求 source commit、环境、scope、正常/空/非法/取消/超时/未知/强杀/重开场景、原始工件 SHA-256、资源指标和五层证据状态。
- G0 验证器正例、绝对路径拒绝、越界路径拒绝、空状态描述拒绝和重复阶段拒绝均通过。G1 正例账本和缺字段反例验证通过。
- 真实运行证据已整理到[运行与现场证据对账](runtime-field-evidence-20261213.md)。线上 Demo、内网 194、延安路流水线和 Uixe 站点分别按版本、窗口和未闭合边界记录，没有将旧候选或单窗口运行升级为当前 HEAD 全面通过。
- 当前 HEAD 的九模型限定重开测试为 9/9 PASS。2026-12-14 将 CrashTests 拆成有界分片后，CrashReliability 的功能分组和 KV-LSM 后续方法分组共读回 148 个已通过结果。原始 `CrashReliabilityTests|KvLsmFollowupCrashTests` 合跑仍保留 120 秒 `UNKNOWN`，并保留 KV 合跑中一次 ready 文件锁导致的 13/14 `FAIL`，不能用分片结果把原合跑升级为整体 PASS。H01 当前 HEAD quick 1 次和 local 3 次通过报告校验，但阈值保持 `NOT_READY`。H02 诊断修复后的 Server 准入测试为 13/13 PASS。
- 2026-12-14 续查更正了木垒与内网 194 的路由归属。木垒专线可达，认证管理接口返回 0 个任务，日备份开关关闭、目标未挂载，判定 FAIL。旧分片的 148 条通过记录去重后为 139 个用例。本轮 G1 提供 9 项计量重开、19 项异常和 9 项强杀账本，H02 增加按库等待字节预算。详见[续接报告](comprehensive-capability-audit-continuation-20261214.md)。

本轮仍没有提交、推送、部署、重启、生产配置变更或数据库迁移。下一步工程工作是为 G1 账本补每个模型的适用回归和真实环境同 SHA 对齐，而不是把历史真机证据直接复制到当前源码状态。
