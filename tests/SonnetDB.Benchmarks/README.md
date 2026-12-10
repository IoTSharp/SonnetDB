# SonnetDB.Benchmarks — 时序数据库性能对比基准

本项目使用 [BenchmarkDotNet](https://benchmarkdotnet.org/) 在相同环境下对比以下数据库的
**100 万条数据写入、时间范围查询、60,000 ms 桶聚合与 Compaction** 的性能：

| 数据库 | 类型 | 说明 |
|--------|------|------|
| **SonnetDB** | 嵌入式时序数据库 | 真实引擎路径，覆盖 WAL、MemTable、Segment、查询、聚合与 Compaction |
| **SQLite** | 嵌入式关系数据库 | 文件模式，WAL 日志，事务批量提交 |
| **LiteDB** | 嵌入式文档数据库 | 单文件文档库，`InsertBulk`、`Ts` 索引范围查询、文档顺扫聚合 |
| **InfluxDB 2.x** | 时序数据库 | Line Protocol 写入，Flux 查询 |
| **TDengine 3.x** | 时序数据库 | REST API，超级表模型 |
| **Apache IoTDB 2.x** | 时序数据库 | REST v2 `insertTablet` 写入、SQL 范围查询、`GROUP BY` 时间窗口聚合 |
| **PostgreSQL/TimescaleDB** | 时序数据库扩展 | hypertable，binary COPY 写入，`time_bucket` 聚合 |

---

## 快速开始

### 1. 一键运行（推荐）

```bash
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *
```

该入口会先调用 `start-benchmark-env.csproj` 执行 `docker compose build`、`docker compose up -d`，等待 `sonnetdb`、InfluxDB、TDengine、IoTDB、TimescaleDB 容器健康检查通过后，再以 Release 模式运行 BenchmarkDotNet。

常用筛选：

```bash
# 仅运行写入基准
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *Insert*

# 仅运行查询基准
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *Query*

# 仅运行聚合基准
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *Aggregate*

# 仅运行压缩（Compaction）基准
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *Compaction*

# 仅运行 SegmentManager 维护发布基准（不需要外部数据库）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *SegmentManagerMaintenance*

# 快速验证 #124 基准的 setup / 并发 query / cleanup 生命周期
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --segment-maintenance-smoke

# 关系表逐行删除 / 批量 tombstone / generation / TRUNCATE 对照（不需要外部数据库）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter '*TableDelete*'

# 快速验证 #126.1 四条 delete/truncate 路径
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --table-delete-smoke

# M41 #368 五类固定关系查询与执行证据报告（本地 smoke，不代表固定硬件门禁）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --m41-baseline-evidence --quick --output artifacts/m41-performance-baseline

# M41 #369～#371 IN semijoin / 索引并集 / 倒序 Top-N 对拍（不需要外部数据库）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter '*M41P0AccessPath*'

# M41 #372 JOIN 前单表谓词、索引候选和投影裁剪对拍（不需要外部数据库）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter '*M41RelationInputPushdown*'

# 仅运行向量召回基准
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *Vector*

# 仅运行 KV / 缓存模型基准（10k 键，点读与 GetMany）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter '*KvModel*'

# 仅运行 JSON 文档模型基准（10k 文档，ID 点读与 JSON path 索引查询）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter '*DocumentModel*'

# 仅运行对象存储模型基准（256 个 64 KiB 对象，完整与 Range 读取）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter '*ObjectStorageModel*'

# KV / Document / Object Storage 单次原生请求的真实 P50/P95/P99 smoke artifact
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --model-read-latency-evidence --quick --output artifacts/model-read-latency

# 仅运行 PID 控制函数基准
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *Pid*

# 持久化全文索引 block 冷读/热读对照（不需要外部数据库）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter '*FullTextBlockReadBenchmark*'
```

### M42-H01 关系热点写本机基线

先构建 Release。为微试和正式采样分别指定一个新输出目录。

```powershell
dotnet build tests/SonnetDB.Benchmarks/SonnetDB.Benchmarks.csproj -c Release
dotnet tests/SonnetDB.Benchmarks/bin/Release/net11.0/SonnetDB.Benchmarks.dll --m42-hot-write-baseline --quick --output artifacts/m42-hot-write-quick
dotnet tests/SonnetDB.Benchmarks/bin/Release/net11.0/SonnetDB.Benchmarks.dll --m42-hot-write-baseline --output artifacts/m42-hot-write-local
```

微试以单客户端运行五个场景，每个场景 8 个请求，全次预算 10 秒。正式采样每个场景运行 1 次单客户端对照和 3 次四客户端短基线，每次 256 个请求，单组预算 30 秒，全次预算 15 分钟。Ctrl+C 请求取消。用带进程树回收的外层超时约束正在执行的同步 I/O。

场景 A 并发更新同键计数与库存，账本记录库存不足返回的零影响行数。B 使用同表异键，C 使用同库独立表，D 使用不同数据库。混合场景将热点写、普通键读写和一次并发 Checkpoint 放到同一测量窗口。各场景使用新建 LSM 数据库及逐写 WAL 同步。运行时直接调用嵌入式 SQL，测量包括解析、绑定和 SQL 诊断开销。

每组 JSON 保存请求 SQL、目标、客户端、开始偏移、耗时、影响行数或读值、错误、适用 SQL 指标，以及实际值和预期值。使用 `summary.json` 中的吞吐和 nearest-rank P50/P95/P99 可对照原始请求耗时复算。混合流量按 `plan.operation` 和 `plan.key` 重算普通流量延迟。独立的维护操作包含在测量窗内，请求分母只计客户端请求。进程工作集峰值为进程生命周期峰值。

`configuration.json` 包含程序集 SHA-256、机器和持久性配置、观测缺口及阈值清单。业务性能阈值仍为 `NOT_READY`。Server 准入、开放到达率、目标机容量、生产负载和恢复由各自的验收保留。

本机 Server 探针通过同进程 Kestrel 的 HTTP/1.1 REST SQL 入口运行六个有界场景。`same-key-admission` 先占用一个准入名额触发排队，其他场景使用每库四个名额并读取自然排队指标。场景包括同键、同表异键、同库跨表、跨库和混合读写。微试每场景 8 个请求，默认本机档每场景 32 个请求，每场景使用独占数据库并开启逐写 WAL 同步。

```powershell
dotnet tests/SonnetDB.Benchmarks/bin/Release/net11.0/SonnetDB.Benchmarks.dll --m42-hot-write-server --quick --output artifacts/m42-hot-write-server-quick
dotnet tests/SonnetDB.Benchmarks/bin/Release/net11.0/SonnetDB.Benchmarks.dll --m42-hot-write-server --output artifacts/m42-hot-write-server-local
```

`server-report.json` 按 SQL 注释标记对齐逐请求终态与 Server 诊断，并记录独立读回的最终值、初值、每场景延迟分位和程序集 SHA-256。单条 REST UPDATE 诊断包含 parse、bind、execute、response 阶段耗时，`diagnosticsMs` 明确为空。主动占用名额的排队仅在 `same-key-admission` 场景采样，业务阈值仍为 `NOT_READY`。

### 2. 单独管理 Docker 环境

只构建并启动外部数据库/服务端：

```bash
dotnet run --project eng/benchmarks/start-benchmark-env/start-benchmark-env.csproj --
```

重置卷后重新启动：

```bash
dotnet run --project eng/benchmarks/start-benchmark-env/start-benchmark-env.csproj -- --reset-volumes
```

停止并删除卷：

```bash
dotnet run --project eng/benchmarks/start-benchmark-env/start-benchmark-env.csproj -- --down --remove-volumes
```

### 3. 手工运行基准测试

> **注意：** BenchmarkDotNet 必须以 Release 模式运行。

```bash
# 运行所有基准
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *

# 仅运行写入基准（最耗时，约 3 × 4 次 100 万条写入）
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *Insert*

# 仅运行查询基准
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *Query*

# 仅运行聚合基准
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *Aggregate*

# 仅运行压缩（Compaction）基准
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *Compaction*

# 仅运行向量召回基准
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *Vector*

# 仅运行 PID 控制函数基准
dotnet run -c Release --project tests/SonnetDB.Benchmarks -- --filter *Pid*
```

### 4. 停止外部数据库

```bash
dotnet run --project eng/benchmarks/start-benchmark-env/start-benchmark-env.csproj -- --down --remove-volumes
```

---

## 基准说明

### 数据集

- 数据量：**1,000,000 条**
- 时间范围：2024-01-01 00:00:00 UTC — 2024-01-12 13:46:39 UTC（每 1,000 ms 1 条）
- 序列键：`measurement=sensor_data, host=server001`
- 字段：`value=double`（随机值，范围 0–100，固定随机种子 42）

### InsertBenchmark（写入）

| 方法 | 说明 |
|------|------|
| `SonnetDB_Insert_1M` | 真实 `Tsdb.WriteMany` + `FlushNow` 路径（MemTable + WAL + Segment） |
| `SQLite_Insert_1M` | 文件数据库 + WAL + 单事务批量 INSERT |
| `LiteDB_Insert_1M` | LiteDB 单文件文档库 + `InsertBulk` 批量写入 |
| `InfluxDB_Insert_1M` | WriteApiAsync，10,000 条/批 Line Protocol |
| `TDengine_Insert_1M` | REST API，1,000 条/批 SQL INSERT（显式 STable + 子表） |
| `TDengine_InsertSchemaless_1M` | InfluxDB-compat schemaless 端点 `POST /influxdb/v1/write?precision=ms`，100,000 行/批 LP（PR #49 引入） |
| `IoTDB_Insert_1M` | Apache IoTDB REST v2 `insertTablet`，10,000 行/批 |
| `TimescaleDB_Insert_1M` | PostgreSQL/TimescaleDB hypertable，binary COPY |

运行策略：Monitoring（0 次预热，3 次迭代）。

### QueryBenchmark（范围查询）

查询最后 10% 的时间段（约 100,000 条）：`ts >= 2024-01-11T09:46:40Z && ts < 2024-01-12T13:46:40Z`

LiteDB 使用 `Ts` 索引做范围查询，并物化约 100k 个文档用于和其他嵌入式读取路径对齐。
IoTDB 使用 REST v2 SQL 查询 non-aligned timeseries；TimescaleDB 使用 hypertable + `(host, time DESC)` 索引。

### AggregateBenchmark（聚合）

对全量 100 万条按 **60,000 ms 桶** 计算 AVG / MIN / MAX / COUNT，
结果约含 **16,667 个桶**。

LiteDB 没有 SonnetDB/SQL/TSDB 等价的时间桶聚合算子，本基准采用文档顺序扫描后在进程内分桶，结果表中会标注该语义差异。
IoTDB 使用 `GROUP BY ([start,end), 60000ms)`；TimescaleDB 使用 `time_bucket('1 minute', time)`。

### CompactionBenchmark（压缩）

预先写入多个 `.SDBSEG` 段，然后执行一次 `4 -> 1` 的段合并，
用于度量 SonnetDB 引擎在真实段文件上的 Compaction 耗时与内存分配。

### 多模型读取基准

`KvModelBenchmark`、`DocumentModelBenchmark` 与 `ObjectStorageModelBenchmark` 分别走 KV、JSON 文档和对象存储原生 API；每项使用固定落盘语料，报告 BenchmarkDotNet 的迭代统计、吞吐与托管分配。BenchmarkDotNet 的分位列来自迭代均值分布，`OperationsPerInvoke` 还会归一化批请求成本，因此这些列不能解释为单次请求尾延迟。

`--model-read-latency-evidence` 逐次计时单个原生 API 请求，按 nearest-rank 输出真实 P50/P95/P99、分配、吞吐和可离线复算的原始样本 JSON；quick 只属于本机热读取 smoke。服务端排队、并发上限、冷缓存、物理 I/O、固定 x64/ARM64、Native AOT、现场同语料和生产发布门禁仍需独立证据。

### SegmentManagerMaintenanceBenchmark（M19 #124）

预先生成 16 / 256 / 1024 个小段，分别测量 `AddSegment`（flush 发布）、
`SwapSegments`（compaction 发布）和 `DropSegments`（retention 发布）。
`QueryWorkers=4` 时由真实 `QueryEngine` 持续执行跨段点查询，覆盖快照租约与 reader 延迟释放；
`FullIndexRebuildReference` 复现 #207 前对全部存活段执行 `SegmentIndex.Build` 的参考成本。
输出 Median、P90 与维护线程托管分配，具体边界与解释见
[M19 优化项复核](../../docs/benchmarks/m19-optimization-reassessment.md)。

### M41P0AccessPathBenchmark（M41 #369～#371）

在 30k 行固定关系数据上保留值完全相同的已索引列和未索引镜像列，逐组比较主键/二级索引 `IN (SELECT ...)` MultiGet 与关系扫描、两个索引 OR 分支与全表扫描、反向索引 Top-N 与全扫有界堆 Top-N。数据刻意保留在 mutable overlay，不通过 setup checkpoint 隐藏快照复制成本；索引并集因此也覆盖全部分支复用单一稳定快照的回归。每次迭代都会核对结果校验和、目标表全扫次数和 MultiGet 次数；setup 还会确认快速查询的共享 `EXPLAIN` access path，避免错误计划产生无效性能数据。

该基准输出只用于同机回归。木垒同语料、固定 ARM64/x64 硬件和生产发布 gate 在获得独立证据前保持 `NOT_RUN`。

### PidBenchmark（PID 控制函数）

- 默认规模：**50k** 反应器阶跃响应点。
- 数据模型：`reactor(device TAG, temperature FIELD FLOAT)`。
- 覆盖函数：`pid_series(...)`、`pid(...) GROUP BY time(60000ms)`、`pid_estimate(..., 'zn', ...)`、`pid_estimate(..., 'imc', ...)`。
- 当前 PID benchmark 聚焦 SonnetDB 内置控制函数；SQLite、InfluxDB、TDengine 等对照库没有等价内置 PID 语义，后续如需横向比较可追加客户端侧 UDF / SQL 表达式方案。

### GeoQueryBenchmark（地理空间 / 轨迹）

- 默认规模：**100k** 轨迹点。
- 可选规模：设置 `SONNETDB_GEO_BENCH_INCLUDE_1M=1` 后追加 **1M** 轨迹点档位。
- 数据模型：`vehicle(device TAG, region TAG, position FIELD GEOPOINT, speed FIELD FLOAT)`。
- 数据分布：16 个设备在上海附近生成连续轨迹，写入后 `FlushNow()`，使 segment / geohash block 剪枝路径参与查询。

| 方法 | 说明 |
|------|------|
| `GeoWithinFilter` | `geo_within(position, lat, lon, radius_m)` 圆形围栏过滤 |
| `GeoBboxCount` | `geo_bbox(position, lat_min, lon_min, lat_max, lon_max)` + `count(position)` |
| `TrajectoryLengthSql` | 单设备 `trajectory_length(position)` 总路程聚合 |
| `GeoPointRangeScan` | 直接通过 `QueryEngine` 扫描单设备 `GEOPOINT` 范围，作为基础路径参考 |

> 当前 Geo benchmark 以 SonnetDB 嵌入式真实引擎路径为主。PostGIS / 其他空间数据库同机对比需要额外服务编排，后续可在独立 PR 中补充。
### VectorRecallBenchmark（向量召回）

- 向量维度：**384**
- Top-K：**10**
- Query 批次：每次基准固定 **10 个 query**
- 度量方式：`cosine`
- 数据分布：随机生成后做 L2 归一化的 `float32` 向量
- 默认规模：**10k / 100k**
- 可选规模：设置环境变量 `SONNETDB_VECTOR_BENCH_INCLUDE_1M=1` 后追加 **1M**

基准方法：

| 方法 | 说明 |
|------|------|
| `BruteForce_Top10` | 顺扫全量向量，计算精确 Top10 作为延迟基线 |
| `Hnsw_Top10` | 使用 `HnswIndex<int>` 做 ANN Top10 查询 |
| `Hnsw_RecallAt10` | 对同批 query 重新执行 HNSW 查询，并与精确 Top10 计算平均 Recall@10 |

说明：

- 当前实现优先覆盖 **SonnetDB 自身的 brute-force vs HNSW** 算法对比，便于持续回归。
- `1M` 属于显式长测档位，仅在设置 `SONNETDB_VECTOR_BENCH_INCLUDE_1M=1` 时启用，不作为日常回归必跑项。
- `sqlite-vec`、`pgvector (IVF/HNSW)` 的同机粗略对比需要额外外部环境；本仓库已预留结果区，后续如具备环境可单独补数。

---

## 外部数据库连接配置

### SonnetDB Server

| 参数 | 值 |
|------|----|
| URL | `http://localhost:${SONNETDB_BENCH_PORT:-5080}` |
| Token | `bench-admin-token` |

如本机 `5080` 已被开发服务器占用，可使用：

```powershell
$env:SONNETDB_BENCH_PORT="5081"
$env:SONNETDB_BENCH_URL="http://localhost:5081"
dotnet run --project eng/benchmarks/run-benchmarks/run-benchmarks.csproj -- --filter *Server*
```

### InfluxDB

| 参数 | 值 |
|------|----|
| URL | `http://localhost:8086` |
| Token | `my-super-secret-auth-token` |
| Org | `sndb` |
| Bucket | `benchmarks` |

### TDengine

| 参数 | 值 |
|------|----|
| REST URL | `http://localhost:6041` |
| Username | `root` |
| Password | `taosdata` |

### Apache IoTDB

| 参数 | 值 |
|------|----|
| REST URL | `http://localhost:18080` |
| Username | `root` |
| Password | `root` |

### PostgreSQL/TimescaleDB

| 参数 | 值 |
|------|----|
| Host | `localhost` |
| Port | `${TIMESCALEDB_BENCH_PORT:-5433}` |
| Username | `postgres` |
| Password | `postgres` |
| Database | `benchmarks` |
| Override | `TIMESCALEDB_BENCH_CONNECTION` |

如需修改外部数据库连接参数，请编辑各 `*Benchmark.cs` 文件顶部的常量。

---

## 预期结果样例

> 以下数据为 **PR #49** 实测结果（i9-13900HX / Windows 11 / .NET 10.0.6 / Docker Desktop + WSL2，全集 24 个基准 ~20 分钟）。InfluxDB 2.7、TDengine 3.3.4.3、`sonnetdb` 均跑在本机 docker 容器中，仅作同机粗略对比，不代表生产部署性能。

```
// InsertBenchmark（100 万条，IterationCount=3）
| Method                              | Mean        | Allocated  | vs SonnetDB |
|------------------------------------ |------------:|-----------:|----------:|
| SonnetDB_Insert_1M                    |    544.9 ms |  529.74 MB |     1.00× |
| SQLite_Insert_1M                    |    811.4 ms |  465.40 MB |     1.49× |
| InfluxDB_Insert_1M                  |  5,222.3 ms | 1457.45 MB |     9.58× |
| TDengine_Insert_1M (REST INSERT)    | 44,137.4 ms |  156.08 MB |    81.0×  |
| TDengine_InsertSchemaless_1M (新增) |    996.0 ms |   61.22 MB |     1.83× |

// QueryBenchmark（最近 10% 时间窗口范围查询，~100k 条）
| Method               | Mean       | Allocated |
|--------------------- |-----------:|----------:|
| SonnetDB_Query_Range   |   6.71 ms  |  18.69 MB |
| SQLite_Query_Range   |  44.54 ms  |   9.82 MB |
| InfluxDB_Query_Range | 411.13 ms  | 280.52 MB |
| TDengine_Query_Range |  56.29 ms  |  14.00 MB |

// AggregateBenchmark（60,000 ms 桶 AVG/MIN/MAX/COUNT，16,667 桶）
| Method                  | Mean       | Allocated |
|------------------------ |-----------:|----------:|
| SonnetDB_Aggregate_1Min   |   42.26 ms |  39.41 MB |
| SQLite_Aggregate_1Min   |  327.29 ms |   2.50 MB |
| InfluxDB_Aggregate_1Min |   81.48 ms |  47.24 MB |
| TDengine_Aggregate_1Min |   59.63 ms |   3.08 MB |

// CompactionBenchmark
| Method                       | Mean      | Allocated |
|----------------------------- |----------:|----------:|
| SonnetDB_Compaction_4_to_1     |  16.25 ms |  28.28 MB |

// ServerInsertBenchmark（SonnetDB 同机容器×100 万条）
| Method                                | Mean      | Allocated |
|-------------------------------------- |----------:|----------:|
| SonnetDB Server SQL Batch (/sql/batch)  | 19,797 ms | 655.45 MB |
| SonnetDB Server LP    (/measurements/.../lp)   | 1,293 ms |  52.36 MB |
| SonnetDB Server JSON  (/measurements/.../json) | 1,352 ms |  71.43 MB |
| SonnetDB Server Bulk  (/measurements/.../bulk) | 1,120 ms |  34.24 MB |

// ServerQueryBenchmark / ServerAggregateBenchmark
| Method                       | Mean      | Allocated |
|----------------------------- |----------:|----------:|
| SonnetDB Server Query (10%)    |  88.40 ms |  16.07 MB |
| SonnetDB Server Aggregate 1Min |  88.82 ms |   2.47 MB |

// VectorRecallBenchmark（PR #62，2026-04-22 本机实测：10k / 100k）
| Method                           | Dataset | Mean | Recall@10 |
|--------------------------------- |--------:|-----:|----------:|
| BruteForce_Top10                 |   10k   |  5.015 ms |   1.000   |
| Hnsw_Top10                       |   10k   |  1.766 ms | ≥ 0.90 (注 1) |
| Hnsw_RecallAt10 (batch average)  |   10k   |  1.678 ms | ≥ 0.90 (注 1) |
| BruteForce_Top10                 |  100k   | 44.624 ms |   1.000   |
| Hnsw_Top10                       |  100k   |  2.468 ms | ≥ 0.90 (注 1) |
| Hnsw_RecallAt10 (batch average)  |  100k   |  2.504 ms | ≥ 0.90 (注 1) |
```

> 当前已回填 `10k / 100k` 两档的 BenchmarkDotNet 实测耗时（Windows 11 / Intel Core Ultra 9 185H / .NET 10.0.7，`IterationCount=3`、`WarmupCount=1`）。`1M` 保留为显式长测入口，不作为日常回归必跑项；`sqlite-vec` / `pgvector` 同机粗略对比在本 README 中保留结果区，后续如具备环境可单独补数。
>
> 说明：`Hnsw_RecallAt10` 这一行的 `Mean` 是“计算平均 Recall@10 这段逻辑本身的耗时”，而不是 Recall 数值；BenchmarkDotNet 摘要不会直接展示该方法的返回值，因此 Recall 数值由独立单元测试保证。
>
> **注 1：Recall@10 ≥ 0.90 由 CI 测试 [`HnswIndexRecallTests`](../SonnetDB.Core.Tests/Vector/Index/Hnsw/HnswIndexRecallTests.cs)（M=16, Ef=200, 384-d, cosine）持续断言。**最近一次本机实测样本：N=1 000 → avg Recall@10 = 1.0000；N=5 000 → avg Recall@10 = 0.9400（8/20 query 命中 9 个真值）。10k/100k 的 BenchmarkDotNet 行未在 CI 断言其具体召回值；本表所注 `≥ 0.90` 仅基于该测试在 1k/5k 上的可复现下界，并假定 HNSW 在更大 N 上召回不会显著下降——若你要为大 N 严格设门，可扩展该测试覆盖到 10k/100k 并相应调整 `Assert.True` 下界。

### LiteDB 补跑结果

> 以下数据为 2026-04-26 在 Windows 11 / Intel Core Ultra 9 185H / .NET 10.0.7 上补跑 `--filter *LiteDB*` 的结果。外部 TDengine 容器未启动，因此日志中出现 TDengine skip 信息，但本段只使用 LiteDB 三项 BenchmarkDotNet 导出值。

| Method | Mean | Allocated | 说明 |
|--------|-----:|----------:|------|
| `LiteDB_Insert_1M` | 10,960 ms | 15,308.80 MB | `InsertBulk` 写入 100 万文档 |
| `LiteDB_Query_Range` | 239.0 ms | 208.73 MB | `Ts` 索引范围查询，返回约 100k 文档 |
| `LiteDB_Aggregate_1Min` | 1,550 ms | 2,037.76 MB | 文档顺扫 + 进程内 60,000 ms 桶分组 |

### IoTDB / TimescaleDB 补跑结果

> 以下数据为 2026-04-26 在 Windows 11 / Intel Core Ultra 9 185H / .NET 10.0.7 上补跑 IoTDB 与 TimescaleDB 单项 filter 的结果。TimescaleDB 的分配为 .NET 客户端托管分配，不包含数据库服务端进程内存；IoTDB 写入与查询分布波动较大，表中按 BenchmarkDotNet Mean 填写。

| Method | Mean | Allocated | 说明 |
|--------|-----:|----------:|------|
| `IoTDB_Insert_1M` | 7,036 ms | 148.87 MB | REST v2 `insertTablet`，10,000 行/批 |
| `TimescaleDB_Insert_1M` | 5,285 ms | 0.09 MB | binary COPY 到 hypertable |
| `IoTDB_Query_Range` | 113.7 ms | 8.23 MB | REST v2 SQL，返回约 100k 行 JSON |
| `TimescaleDB_Query_Range` | 36.81 ms | 3.86 MB | hypertable + `(host, time DESC)` 索引 |
| `IoTDB_Aggregate_1Min` | 866.1 ms | 4.38 MB | `GROUP BY ([start,end), 60000ms)` |
| `TimescaleDB_Aggregate_1Min` | 90.43 ms | 0.01 MB | `time_bucket('1 minute', time)` |

### SonnetDB Server vs IoTDB Server 对比结果

> 以下数据为 2026-05-06 在 Windows 11 / Intel Core Ultra 9 185H / .NET 10.0.7 上运行 `--comparison-server` 的真实结果。该组结果与旧的“SonnetDB 嵌入式 vs IoTDB REST”口径不同：本次两边都走服务端路径，SonnetDB 使用 `POST /v1/db/{db}/measurements/{m}/json`，IoTDB 使用 REST v2 `insertTablet`。完整日志见 `tests/SonnetDB.Benchmarks/artifacts/database-comparison-server-20260506-183522.log`。

| 项目 | 值 |
|------|----|
| 设备数 | 1,000 |
| 字段/设备 | 30 |
| 时间点 | 12 |
| 每阶段行数 | 12,000 |
| 每阶段字段值总数 | 360,000 |
| 执行顺序 | AB BA AB BA |

| 轮次 | 数据库 | 耗时(ms) | 吞吐量(values/sec) |
|------|--------|---------:|-------------------:|
| 1 | SonnetDB Server | 7,402 | 48,636 |
| 1 | IoTDB Server | 22,019 | 16,350 |
| 2 | IoTDB Server | 31,142 | 11,560 |
| 2 | SonnetDB Server | 23,297 | 15,453 |
| 3 | SonnetDB Server | 28,342 | 12,702 |
| 3 | IoTDB Server | 41,267 | 8,724 |
| 4 | IoTDB Server | 37,774 | 9,530 |
| 4 | SonnetDB Server | 24,529 | 14,677 |

| 数据库 | 平均耗时(ms) | 最小耗时(ms) | 最大耗时(ms) | 平均吞吐量(values/sec) |
|--------|-------------:|-------------:|-------------:|-----------------------:|
| SonnetDB Server | 20,892 | 7,402 | 28,342 | 22,867 |
| IoTDB Server | 33,050 | 22,019 | 41,267 | 11,541 |

相对性能：SonnetDB Server 平均吞吐约为 IoTDB Server 的 **1.98x**。专门的对比说明、命令和两种口径对照见 [Benchmarks/DATABASE_COMPARISON_BENCHMARK_README.md](Benchmarks/DATABASE_COMPARISON_BENCHMARK_README.md)。

### PR #49 关键结论

- **SonnetDB 嵌入式写入**：544.9 ms / 1M 点 ≈ **1.83 M pts/s**，比 InfluxDB 快 **9.6×**、比 TDengine REST INSERT 子表路径快 **81×**、比 TDengine schemaless LP 快 **1.8×**。
- **SonnetDB 范围查询**：6.71 ms / 100k 条，比 InfluxDB 快 **61×**、比 SQLite 快 **6.6×**。
- **SonnetDB 聚合**：42 ms / 16,667 桶，比 SQLite 快 **7.7×**。
- **TDengine schemaless LP**（996 ms / 61.22 MB）比同库 REST INSERT 子表路径（44,137 ms / 156.08 MB）快约 **44×**、分配缩到 **39%**，体现 schemaless 快路径与走 SQL parser 路径的差异。
- **SonnetDB LP / JSON / Bulk 三端点**（1,120–1,352 ms / 34–71 MB）已进入「约 1,000 ms 级 1M 点 + ≤ 80 MB 分配」区间，比 SQL Batch (/sql/batch) 路径快约 **15–17×**、分配缩到 **5–11%**；比嵌入式仅多 **~2.0–2.5×**额外开销（HTTP + Kestrel + Auth + JSON/LP 解析）。
```
