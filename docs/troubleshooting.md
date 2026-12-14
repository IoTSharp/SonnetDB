---
layout: default
title: "故障排查"
description: "SonnetDB 慢查询定位、Diagnostic Dump 解读与运行时故障排查指南。"
permalink: /troubleshooting/
---

# 故障排查

排查顺序建议保持一致：先看 `/healthz/ready` 判断依赖是否可用，再用 metrics 确认异常时间窗，用 trace 定位路径，最后采集 Diagnostic Dump 查看当时的进程和数据库 metadata。Diagnostic Dump 不替代持续监控，也不包含用户数据点、WAL 内容、measurement 名或绝对路径。

## SQL 请求过载保护

`POST /v1/db/{db}/sql`、`/sql/batch` 与 `Protocol=frame-http2` 的 SQL query 帧共享同一个数据库级并发限制。每个数据库默认允许 4 个执行中请求和 8 个异步排队请求；REST 队列满后立即返回 `503 Service Unavailable`、`Retry-After: 1`，且不会先读取或反序列化请求体。frame-http2 队列满后保持 HTTP 200 帧协议语义，返回原 `streamId` 的 `sql_overloaded` 错误帧；若 HTTP 响应尚未开始，也附带 `Retry-After: 1`。

容器现场可通过环境变量调整：

```text
SONNETDB_SonnetDBServer__SqlHttpAdmission__PermitLimit=4
SONNETDB_SonnetDBServer__SqlHttpAdmission__ReservedNonWaitingPermits=0
SONNETDB_SonnetDBServer__SqlHttpAdmission__QueueLimit=8
SONNETDB_SonnetDBServer__SqlHttpAdmission__QueueByteLimit=0
SONNETDB_SonnetDBServer__SqlHttpAdmission__GlobalQueueLimit=0
SONNETDB_SonnetDBServer__SqlHttpAdmission__GlobalQueueByteLimit=0
SONNETDB_SonnetDBServer__SqlHttpAdmission__DrainTimeoutMilliseconds=0
SONNETDB_SonnetDBServer__SqlHttpAdmission__QueueTimeoutMilliseconds=30000
```


`SqlHttpAdmission.ReservedNonWaitingPermits` 允许从 0 配到每库 `PermitLimit`。默认 0 关闭。若每库有 4 个许可、该值为 1，则同时等待关系锁的普通自动提交 UPDATE 最多 3 个。不同表和行共享这 3 个名额，每个请求只计一次。配置为 4 时只允许立即获锁。超限沿用 `sql_lock_limit_exceeded`。按行和按库规则同时开启时，两者都要满足。显式事务、慢查询、连接会话等待仍可占用许可。

REST SQL、Frame 查询与写入、REST 和 Frame 存储过程统一先取得 SQL 许可，再取得逻辑连接会话。队列等待期间不会占住会话。过载时可能先收到 `sql_overloaded`，取得许可后才检查连接会话是否有效。SQL 队列超时与连接会话等待分别计时。
每库许可数为 1～256，等待请求数为 0～4096，排队超时为 1～300000 毫秒。排队超时只覆盖准入等待。客户端收到明确的准入拒绝时应遵守适用的 `Retry-After` 并使用有界重试。写入结果未知时需先对账。

`QueueByteLimit` 默认为 0，关闭独立字节限制。负值会导致启动校验失败。启用正值后，各数据库独立统计等待许可的编码字节。REST 单条和批量 SQL 读取正文前按 Content-Length 计算，REST 存储过程按实际读取的 JSON 长度计算，Frame SQL 和过程按帧载荷长度计算。长度未知或超出剩余预算时只能立即取得许可，否则沿用过载响应。请求出队、取消、超时或关闭均释放预留。正在执行的请求、解析后内存和其他数据库不计入本库排队字节。该值无法限制进程总内存。

`GlobalQueueLimit` 限制同一 Server 的全部数据库等待请求总数，`GlobalQueueByteLimit` 限制对应正文总字节。两项均默认 0 关闭，负数拒绝启动。启用后同时满足按库和全局额度才能排队。空正文和未知长度均占一个等待名额。任一字节限制启用时，未知长度只能立即执行。全局队列已满时，仍允许直接取得其他库的空闲许可。

`DrainTimeoutMilliseconds` 默认 0 关闭。设为 1～300000 时，宿主进入停止阶段后拒绝新准入，撤回等待项，等待活动 SQL 租约归还。期限届满或宿主取消时记录警告并继续关停。此期限只覆盖 SQL 准入和租约，连接会话、进程总退出时间与写入结果仍需分别确认。

`SonnetDBServer:SqlExecution:MaxWaitersPerRow` 默认 0 关闭，启用范围为 1～1024。普通自动提交单条 UPDATE 申请单个实际行锁受阻时按表身份和行键限制等待者，超限返回 `sql_lock_limit_exceeded`。显式事务、批量语句和多资源申请沿用原有规则。该限制在获得 SQL 许可之后生效，无法保证冷键始终有可用许可。

## KV SST 冷读预算

`SonnetDBServer:Kv:MaxInFlightSstReadBytes` 限制同一读取预算中所有前台 SST 物理读取同时占用的字节数。默认 0 关闭，负数拒绝启动。服务端环境变量为 `SONNETDB_SonnetDBServer__Kv__MaxInFlightSstReadBytes`。KV 管理器、关系表管理器和独立打开的键空间分别计费。

启用后，每次物理读取在分配缓冲区之前同时申请读槽和字节额度。单次读取超过上限会立即抛出 `KvReadOverloadedException`。剩余额度暂时不足时按 FIFO 等待，仍受 `MaxQueuedStateReads` 和 `StateReadWaitTimeoutMilliseconds` 限制。大请求排在前面时，小请求也可能等待。核对上限时应覆盖最大数据块、元数据块及块尾，避免同一冷块反复被拒绝。

额度随物理读取结束释放。已缓存的块、返回调用方的结果、后续解码、维护读取及其他内存分配不计入该值。共享库重开和行数重建使用独立维护通道。

## KV 后台合并输出预算

`SonnetDBServer:Kv:MaxBackgroundCompactionOutputBytes` 限制一次后台合并作业写出的所有 SST 的总字节数，环境变量为 `SONNETDB_SonnetDBServer__Kv__MaxBackgroundCompactionOutputBytes`。默认 0 关闭，负数拒绝启动。数据块、索引、过滤器、块尾和文件尾共享额度。该值不限制 WAL、普通刷盘、显式 `CompactAll`、整个目录或其他实例的空间。

输出将超限时，后台停止本次作业，清理未发布输出，不更新 MANIFEST，原输入继续可读。同一版本不会重复写出已拒绝的作业。新刷盘产生版本或重新打开后可再尝试。真实写入和清理失败按引擎故障处理。

通过 `POST /v1/db/{db}/kv/{keyspace}/diagnostics` 读取 `backgroundCompactionOutputRejections`，请求体可用 `{"topHotKeys":0}`。该值从本次打开开始计数，共享引擎按整个实例统计。持续拒绝可能导致 L0 文件积压和写入超时。应核对可用空间与单次合并规模，再调整配置。手动合并须另行评估所需空间。

### 跨引擎共享合并输出预算

`SonnetDBServer:Kv:MaxSharedBackgroundCompactionOutputBytes` 默认为 0，正值开启。负值拒绝启动。Server 在同一注册表共用一份 KV 配置。嵌入式宿主可以复用同一个 `KvOptions`，保留共享上限的 `with` 副本沿用同一个池，单独构造的配置各有自己的池。

需要写 SST 的后台合并按共享上限和单作业上限中较小的值预留额度。只设置共享上限时，一个作业会独占该池。若共享上限是 1 GiB，单作业上限是 256 MiB，该池至多容纳四个同时预留的作业，实际并行数还取决于调度器。额度不足时按 FIFO 排队并让出工作线程。作业退出后释放额度。输入、旧文件、WAL、普通刷盘和手动合并另计。

KV 诊断中的 `sharedCompactionDeferrals` 表示本引擎因额度不足进入等待的累计次数。服务器管理员还可查看 `sharedCompactionReservedBytes` 和 `sharedCompactionWaiters`。预留量与实际写出的字节数分别计算。

### 后台合并保留磁盘余量

`SonnetDBServer:Kv:MinBackgroundCompactionFreeBytes` 的单位为字节，环境变量为 `SONNETDB_SonnetDBServer__Kv__MinBackgroundCompactionFreeBytes`。默认 0 关闭，负值拒绝启动。启用后，后台合并创建和写入 SST 前检查目标目录所在文件系统对当前用户的可用空间。同一作业会累计扣减已写出的字节，以覆盖未刷盘的数据。其他进程仍可能在检查后占用空间。

空间不足时，放弃未发布输出，保留原输入并归还共享额度。相同版本按 1、2、4 秒退避，随后停止定时重试。若 L0 已达停写线，仍在等待的写入最多每 8 秒唤醒一次合并，重试前按版本引用和在途输出保护回收可释放的旧文件。单作业输出额度不足仍等待新版本或重开。诊断字段 `backgroundCompactionSpaceRejections` 记录因余量不足放弃的作业次数。若持续增加，应先检查目标卷、配额和 L0 积压。查询磁盘空间或实际 I/O 失败仍按存储故障处理。普通刷盘、WAL 和手动合并不受此设置保护。

## SQL 内部资源预算

`SqlHttpAdmission` 控制进入数据库的 HTTP/Frame SQL 请求数；`SqlExecution` 控制每个数据库实例内部的阻塞算子内存和查询内部 worker。两者不是同一个并发旋钮，不能通过无限增加内部 worker 代替请求排队治理。

默认配置如下，修改后需重启 Server，使新打开和自动加载的数据库取得同一份冻结资源快照：

```text
SONNETDB_SonnetDBServer__SqlExecution__QueryLimitBytes=67108864
SONNETDB_SonnetDBServer__SqlExecution__GlobalLimitBytes=268435456
SONNETDB_SonnetDBServer__SqlExecution__MaxParallelWorkers=8
SONNETDB_SonnetDBServer__SqlExecution__ParallelismMinRows=2048
SONNETDB_SonnetDBServer__SqlExecution__ParallelWorkerMemoryBytes=65536
```

`QueryLimitBytes` 限制单条 SQL 的阻塞算子工作集，有效范围为 1 MiB～16 GiB；`GlobalLimitBytes` 限制同一数据库全部并发 SQL 的共享工作集，有效范围为 1 MiB～64 GiB，并会自动提高到不小于单查询预算。预算不足时 Hash Join、排序/Top-N、GROUP BY、DISTINCT 等支持的算子会 spill 到数据库临时目录，不会静默截断结果；过低预算可能显著增加磁盘 I/O。

`MaxParallelWorkers` 的有效上限为当前进程可见处理器数与 64 的较小值，且只影响已接入受控并行的算子；`ParallelismMinRows` 有效范围为 1～1,000,000,000。`ParallelWorkerMemoryBytes` 有效范围为 4 KiB～64 MiB，绑定时还会按 `GlobalLimitBytes / MaxParallelWorkers` 收紧，保证数据库全部内部 worker 的固定预留不超过共享预算。提高请求许可或内部 worker 前，应以吞吐、P95/P99、SQL 队列等待、锁等待、spill 和 ThreadPool 积压的阶梯压测结果为依据。

## 关系表 `IN (SELECT ...)` 更新与删除

关系表 `UPDATE` / `DELETE` 支持以普通关系表或 measurement 为数据源的非相关、单列 `IN (SELECT ...)` 与 `NOT IN (SELECT ...)`。子查询在外层行遍历前只执行一次，参数、`ORDER BY`、`LIMIT`、空结果和 `NULL` 三值逻辑均按普通 `SELECT` 处理；多列结果与相关子查询会在执行重型扫描前明确拒绝。Document、information schema、TVF、vector/hybrid 等暂未建立静态绑定合同的数据源会在扫描前返回明确的“不支持”错误。正向单列主键 `IN` 会把物化结果转为主键点读，避免外层再次全表解码宽行。

该快路只消除外层重复扫描，不改变内层 `SELECT` 的访问路径。如果内层按无索引列过滤或排序，`TableStore` 仍需扫描并解码完整行；图片、视频或大 Base64 列所在宽表不应以秒级周期运行这类清理 SQL。应先降低调度频率、使用有界批次，并通过访问路径计数或实际内存指标确认内层扫描成本可接受。轻事务中目标表已有缓冲写时，带 `IN` 子查询的 `UPDATE` / `DELETE` 会被明确拒绝，避免内外层事务视图不一致。

## 慢查询入口

慢查询采集默认开启，基础、警告和严重阈值分别为 10、30、60 秒。可以通过配置调整：

```text
SONNETDB_SonnetDBServer__Observability__SlowQueryLog__Enabled=true
SONNETDB_SonnetDBServer__Observability__SlowQueryLog__ThresholdMs=10000
SONNETDB_SonnetDBServer__Observability__SlowQueryLog__WarningThresholdMs=30000
SONNETDB_SonnetDBServer__Observability__SlowQueryLog__CriticalThresholdMs=60000
```

有数据库读权限的用户只能看到自己可读数据库的记录；admin 可以查看全部数据库和控制面 SQL。

```http
GET /v1/diagnostics/slow-queries?database=plant&limit=100
GET /v1/diagnostics/top-queries?database=plant&limit=20
```

先按 `fingerprint` 聚合同形 SQL，比较 `p50Ms`、`p95Ms`、`maxMs` 和 `failedCount`。单次尖峰优先对照 trace；稳定高 P95 再检查查询形状、Segment 数量和并发资源。

## 常见慢查询模式

| 现象 | 常见原因 | 核查与处理 |
| --- | --- | --- |
| Raw SELECT 返回量持续增大 | 缺少时间范围或 `LIMIT`，跨多个 series/field 物化大量行 | 增加窄时间窗与分页；监控 `query.duration`、Segment read bytes |
| `OFFSET` 越大越慢 | 引擎仍需读取并跳过前面的结果 | 优先按 time/业务键续查，避免深分页 |
| 聚合读块突然增加 | 范围只覆盖 Block 的一部分，无法使用完整 Block metadata 快路径 | 对齐查询时间窗或接受部分块解码；对照 `segment.block.reads` |
| 带残差、跨字段或 Geo 条件的聚合较慢 | 为保证正确性需要逐点过滤，不能走全部聚合下推 | 缩小时间范围，减少无关字段，确认谓词落在正确列上 |
| `ORDER BY`、高基数 TAG 或宽投影占用高 | 排序、series 展开和结果编码成本上升 | 只投影需要的列，使用有限 `LIMIT`，拆分高基数查询 |
| 冷查询慢、第二次明显变快 | OS page cache 或 Block decode cache 首次未命中 | 区分冷/热基准；物理读取会出现 `sonnetdb.segment.read`，缓存命中时不会产生该 span |
| Flush 期间写入或查询抖动 | MemTable 达阈值后编码落盘，磁盘或 WAL fsync 延迟较高 | 对照 `flush.pending`、`flush.duration`、`wal.fsync.duration` 与磁盘延迟 |
| Segment 数长期增长 | Compaction 跟不上写入或存储吞吐不足 | 查看 `segments.count`、dump 的 `pendingCompactionTasks` 与 compaction span |
| Copilot 查询慢但 SQL 本身快 | provider、工具轮次或回答生成占主要耗时 | 在 trace 中拆分 `copilot.chat`、`run_tool`、Core query 与 provider HTTP span |

不要只根据一次 `maxMs` 扩容。相同 fingerprint 的 P95、物理读字节、Segment 数和 ThreadPool 积压同时上升，才更像持续资源瓶颈。

## 采集 Diagnostic Dump

端点默认不映射，需显式启用并重启 Server：

```text
SONNETDB_SonnetDBServer__Observability__DiagnosticDump__Enabled=true
```

该端点仅允许 admin 访问。可直接请求，也可用 CLI 保存到文件：

```powershell
$env:SONNETDB_DIAG_URL = "http://127.0.0.1:5080"
$env:SONNETDB_DIAG_TOKEN = "<admin-token>"
sndb diag dump --output sonnetdb-dump.json
```

在异常期间连续采集 2 至 3 份、间隔几十秒，比单个快照更容易判断计数是在增长还是保持稳定。Dump 可能包含数据库名与 WAL 文件名，分享前仍应按组织策略审查。

## Dump 字段解读

### Process 与 GC

| 字段 | 如何判断 |
| --- | --- |
| `workingSetBytes` | 进程实际驻留内存；明显高于托管 heap 时，同时考虑 mmap、文件缓存和 native 组件 |
| `totalMemoryBytes` / `heapSizeBytes` | 当前托管对象与 GC heap 规模；连续增长且 Gen2 同步增长时检查长期存活对象 |
| `fragmentedBytes` | 与 `heapSizeBytes` 比例持续升高表示碎片化压力，单次快照不能证明泄漏 |
| `memoryLoadBytes` / `highMemoryLoadThresholdBytes` | 接近阈值表示 GC 已感知系统内存压力 |
| `pinnedObjectsCount` | 持续上升可能限制 GC compaction，应与 workload 和 trace 对照 |
| `finalizationPendingCount` | 长期积压说明终结器处理跟不上或资源释放延迟 |
| `gen0/1/2Collections` | 两份 dump 的增量比绝对值更有意义；频繁 Gen2 通常表示长期对象或内存压力 |

### ThreadPool

`pendingWorkItemCount` 持续增长且 `availableWorkerThreads` 接近 0，说明线程池饥饿或同步阻塞。若 worker 充足而 `availableCompletionPortThreads` 很低，优先检查网络与异步 I/O。`completedWorkItemCount` 在两份 dump 间不增长则可能已经停滞。

### 数据库

| 字段组合 | 可能含义 |
| --- | --- |
| `memTablePointCount`、`memTableEstimatedBytes` 增长且 `pendingFlushTasks=0` | 尚未达到 Flush 阈值，通常正常 |
| MemTable 增长且 `pendingFlushTasks` 持续大于 0 | Flush 落后，检查磁盘、编码耗时和 `flush.duration` |
| `segmentCount` 与 `pendingCompactionTasks` 同时增长 | Compaction 吞吐跟不上或策略暂未收敛 |
| 活跃 WAL `fileLength` 增长 | 正常写入；需结合 `checkpointLsn` 是否推进判断回收是否正常 |
| 多个非活跃 WAL 长期保留且 checkpoint 不推进 | Flush/checkpoint 可能受阻，检查 Flush 错误日志和存储健康 |
| `copilot.inFlightSessions` 长期偏高 | provider 慢、工具轮次多或客户端并发高，继续查看 Copilot trace |

`pendingCompactionTasks` 是按当前稳定 Segment 快照可立即规划的任务数，不是后台队列的精确长度。WAL metadata 只报告文件名、长度、LSN 范围与 active 状态，不读取记录正文。

## 快速决策

1. readiness 存储项 `Unhealthy`：先保护数据并修复磁盘、权限或挂载，不继续压测。
2. readiness 仅 provider `Degraded`：数据库仍可服务，隔离 Copilot 故障并检查 endpoint/token。
3. 查询 P95 与 Segment read bytes 同涨：先缩小查询范围、检查分页与 Segment/Compaction 状态。
4. ThreadPool pending 增长但磁盘正常：查找同步阻塞和外部 provider 延迟。
5. 指标恢复但原因不明：保留同时间窗的 trace、结构化日志、Top-N 与 dump，避免只保留截图。

指标、span 名称和本地观测栈配置见[可观测性]({{ site.docs_baseurl | default: '/help' }}/observability/)。
