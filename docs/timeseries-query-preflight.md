# 时序 Query API 与建模预检（M36 #315）

## 单毫秒多点核验

同一毫秒有多次写入时，按时间归并的查询不能展示所有可见值。在实现该功能的 Server 上，使用 `POST /v1/db/{db}/measurements/{measurement}/points-at` 读取唯一的无标签序列。调用需要该库的读取权限，使用与 SQL 读取相同的准入队列。该接口没有修改数据、重放消息或确认消费进度的行为。

请求示例使用两个字段，每个字段最多返回两个可见点。

```json
{"timestamp":1713676800000,"fields":["eventId","temperature"],"limit":2}
```

同一读视图中的响应按请求的字段顺序返回。

```json
{"timestamp":1713676800000,"fields":[{"name":"eventId","type":"string","values":["a","b"]},{"name":"temperature","type":"float64","values":[21.5,22.0]}]}
```

各字段独立保留升序 `PointQuery` 对同一时间戳的可见点顺序，删除标记仍生效。并列点按段块、封存内存表、活跃内存表顺序归并，不能据此推断全局提交顺序。字段可能稀疏，数组下标本身无法证明两个字段来自同一事件。核验多条事件时需另外核对事件标识、数量、值和顺序。

三个请求成员均必填。时间戳为非负毫秒整数。字段名区分大小写，不能为空或重复，最多 512 个，同时受库的列数限制。每字段上限为 1 至 128，全响应最多 8192 个可见点，类型为 `int64`、有限的 `float64`、`boolean` 或 `string`。不支持标签参数、多序列、向量和地理点。请求最多 64 KiB，响应最多 1 MiB，获得查询配额后有 10 秒协作期限。每个请求还限制源数据为 2,097,152 个候选点、64 MiB、各类来源数量上限 4096。候选块按完整块计费，不能由返回点数推算读取量。

参数错误返回 400，请求体过大返回 413，序列不唯一或有标签、字段缺点、超限与不支持的类型返回 422。读取超时返回 504，过载或存储不可用时可能返回 503。任一字段不能完整读取时，调用方不得将本次核验标记为成功。拆分请求会产生独立的读视图，需重新验证事件标识和顺序。

## 嵌入式预检

`TimeSeriesQueryBuilder` 已有的 range、aggregate、window、gap-fill 和 TSQ001～004 保持原合同。新增的嵌入式 `Preflight` 读取真实 schema、series/tag 目录、实际数据库 retention 配置，以及目标序列/字段/时间范围内的有界原始点样本。所有原始点仍通过现有 `QueryEngine` 的快照、合并、墓碑和排序路径取得，不创建第二套查询引擎。

```csharp
var report = database.ForSeries(seriesId, "temperature")
    .Between(fromTimestamp, toTimestamp)
    .Window(60_000, Aggregator.Avg)
    .Preflight(new TimeSeriesPreflightOptions
    {
        MaxSamplePoints = 256,
        MaxSourcePoints = 8192,
        MaxSources = 256,
        MaxSourceBytes = 8 * 1024 * 1024,
        SeriesWarningThreshold = 100_000,
        TagValueWarningThreshold = 10_000,
    }, cancellationToken);

string json = JsonSerializer.Serialize(
    report, TimeSeriesQueryJsonContext.Default.TimeSeriesPreflightReport);
```

预检不会执行聚合、补桶、flush、retention、修复或 schema 修改。原始点 `Limit` 不影响预检的样本预算；按配置方向检查最多 `MaxSamplePoints` 个点，并最多额外读取一个点来判断截断。聚合与 gap-fill 的范围仍是原始点预检的范围。

## 证据与边界

| 报告 | 证据来源 | 解释边界 |
|---|---|---|
| `HasSchema`、`DeclaredFieldType` | 当前 measurement 的真实 `MeasurementCatalog` | Schema 可以来自显式创建或写入推导，不能从存在性推断它由用户显式创建。空数据不能证明字段不存在。数值聚合允许 Float64/Int64/Boolean，Count 支持其他类型；Float64 schema 允许历史 Int64 点。 |
| `MeasurementSeriesCount`、`Tags` | 真实 `TagInvertedIndex` 中现成集合的 Count | 测量级全部登记序列和 tag 不同值数量，包含多个 series；不是 retention 内活跃基数或生产容量结论。只返回有限 tag 项，超过时 `TagsTruncated=true`。并发写入/删除期间各计数分别观察，不是跨组件事务快照。 |
| `RetentionEnabled`、`RetentionTtl/Now/Cutoff` | 当前 `TsdbOptions.Retention` 与本次真实 `NowFn()` | 优先使用 `TtlInTimestampUnits`，否则按毫秒换算实际 TTL。时间戳严格小于 cutoff 才过期。禁用时不调用时钟；无效 TTL 或减法下溢不伪造 cutoff。时间单位仍由调用方与数据库配置负责一致。 |
| `SampledPoints`、`ObservedFieldTypes` | 现有查询引擎输出的可见原始点 | 仅覆盖单个目标 series/field/range；不会借一个 series 推断整个 measurement 的所有实际类型。合法同时间戳覆盖和乱序写入经原引擎处理，不视为坏点。 |
| `NonFinitePoints`、`SchemaMismatchPoints`、`ExpiredPoints` | 实际样本中 Float64 非有限值、类型不符、严格早于 cutoff 的点数 | 不返回业务原始值，不检查所有向量分量或推测传感器值域；超过 TTL 的可见点表示异步清理尚未使其不可见。 |

`DataChecked=false` 表示没有完成数据检查；`SampleComplete=false` 表示不能断言已检查完整目标范围。即使 `SampleComplete=true`，结论也只对应本次目标范围和引擎快照。`HasErrors=false` 不能代替“全量健康”；调用者必须同时查看证据数量、完整性和提示。

直接通过 `QueryEngine.ForSeries` 创建的构建器没有数据库 schema/retention 上下文，相关字段明确为 null 并返回 TSP001。它仍可检查真实原始点；不会套用默认数据库配置。已知数据库内不存在的 series 保留 TSQ001，且不读取数据。

## 有界工作

仅设置输出 `LIMIT` 不足以限制诊断工作，因此采样在同一查询执行路径添加独立的预算准入：

- 在逐个 reader 获取租约之前，检查当前已加载段数；段快照变化重试时重新检查且传播取消。
- MemTable 的点数/估算字节预算检查与快照在同一个桶锁内完成。乱序桶可能全桶排序，因此按全桶计费，即使查询范围很窄。
- 从现成 `(series, field)` 段索引直接获取无复制列表；先检查索引项数量，再遍历范围候选。不调用会全量分配候选列表的诊断捷径。
- 候选块按完整块点数和压缩块字节计费，因为部分范围也可能解码整个块。MemTable 与候选块共用累计点数/字节预算。
- 墓碑列表不复制，过滤前检查数量；段、内存表、块索引项和墓碑的各自上限由 `MaxSources` 控制。
- 目录基数不调用 `Catalog.Snapshot()`、`Find()`、并发字典 `Keys/Values` 或全量 `ToArray()`；只读取已维护的集合计数并枚举有限 tag 项。

硬上限：样本 4096 点、源数据 65536 点、各类来源/索引项 4096、源字节 64 MiB、tag 项 256。所有参数都有下限与上限校验。超过预算返回 TSP010，不自动加预算，不悄悄取一个未经完整合并的子源样本。保守准入可能拒绝一个最终输出很小的查询，调用者可缩小时间范围或转入专门的离线验证。

`MaxSourceBytes` 计量段的压缩块长度和 MemTable 的现有字节估算，不承诺总解码堆内存硬上限。Tag 预算保证有限枚举并对已选项排序，不承诺截断时选出全体 tag 中字典序最小的 N 项。

取消在访问前、实际时钟调用前后、快照重试、每个有界来源与结果点之间检查；同步桶锁、一次块解码和外部 `NowFn` 本身不能被强制中断。存储 I/O、校验和、数据格式和引擎类型冲突异常正常传播，不变成空样本或“健康”。

## 新增诊断代码

| 代码 | 含义 |
|---|---|
| TSP001 | 缺少数据库元数据上下文 |
| TSP002 | measurement 目录没有 schema |
| TSP003 | 目标字段未声明或实际是 Tag |
| TSP004 | 声明类型或真实样本不兼容数值聚合 |
| TSP005 / TSP006 | 实际 series / tag 值基数达到调用方阈值 |
| TSP007 | tag 项达到上限，部分基数未检查 |
| TSP008 | TTL 配置无效或截止时间溢出 |
| TSP009 | 查询范围包含 cutoff 之前的数据 |
| TSP010 | 源工作量预算不足，数据质量未检查 |
| TSP011 | 没有可见点，未取得质量/类型样本 |
| TSP012 | 样本截断，只检查了查询方向上的前缀 |
| TSP013 | 样本有 NaN/正负无穷 |
| TSP014 | 样本类型与目录 schema 不兼容 |
| TSP015 | 样本中有过期但仍可见的点 |

原有 `Info=0`、`Error=1` 数值保持不变，新增 `Warning=2`。预检 DTO、选项和静态查询诊断注册到公开 `TimeSeriesQueryJsonContext`；`TimeRange` 明确 JSON 构造函数，支持非零范围的 source-generated round-trip。

## 验收状态

本地实现覆盖 schema、cardinality、retention、坏点检查及真实引擎预算合同。回归覆盖真实目录的多 series、字段/Tag 区分、数值聚合类型、声明与历史数据冲突、TTL 单位与边界、非有限值、有界方向采样、源点/字节/段/墓碑预算、预取消与中途取消、source-generated JSON 和持久化重开后的 schema/catalog/segment/tombstone 读取。

本次本地验证新增 29 个预检测试用例，与既有 builder、QueryEngine、MemTableSeries 和 SegmentManager 定向回归合计 168 个通过。Core Release 构建通过；Core/Data 显式开启 `IsAotCompatible`、`EnableAotAnalyzer`、`EnableTrimAnalyzer` 的 Release Rebuild 为 0 警告、0 错误。该结果属于构建与真实本地引擎 fixture 证据，不是远程服务或现场报告。

这些合同测试使用真实本地引擎，测试数据仍是明确构造的 fixture。远程入口与真实服务 parity、现场恢复、长期容量和性能证据仍需独立验收；本项不声称已完成九模型 #310/#311 或 M20 nightly 门禁。
