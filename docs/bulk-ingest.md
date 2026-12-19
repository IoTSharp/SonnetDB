---
layout: default
title: "批量写入"
description: "使用 TableDirect、Line Protocol、JSON points 和 Bulk VALUES 快路径批量写入数据。"
permalink: /bulk-ingest/
---

## 为什么有批量快路径

除了普通 SQL `INSERT`，SonnetDB 还支持绕开 SQL 解析器的批量写入路径，适合：

- 更高吞吐量
- 更低分配
- 直接消费已经序列化好的 payload

当前支持三种格式：

- Line Protocol
- JSON points
- `INSERT INTO ... VALUES (...)` 快路径

## ADO.NET `CommandType.TableDirect`

```csharp
using System.Data;
using SonnetDB.Data;

using var connection = new SndbConnection("Data Source=./demo-data");
connection.Open();

using var command = connection.CreateCommand();
command.CommandType = CommandType.TableDirect;
command.CommandText = "cpu,host=server-01 value=1.0 1\ncpu,host=server-01 value=2.0 2";

var written = command.ExecuteNonQuery();
Console.WriteLine(written);
```

## 格式 1：Line Protocol

标准 payload：

```text
cpu,host=server-01 value=1.0 1
cpu,host=server-01 value=2.0 2
cpu,host=server-02 value=3.0 3
```

嵌入式模式下，上面这种 payload 可以直接写入。

远程模式下，为了让客户端在发送前确定目标 measurement，推荐两种做法：

### 做法 A：首行 measurement 前缀

```text
cpu
ignored,host=server-01 value=1.0 1
ignored,host=server-02 value=2.0 2
```

### 做法 B：通过参数显式指定

```csharp
using System.Data;
using SonnetDB.Data;

using var connection = new SndbConnection(
    "Data Source=sonnetdb+http://127.0.0.1:5080/metrics;Token=your-token");
connection.Open();

using var command = connection.CreateCommand();
command.CommandType = CommandType.TableDirect;
command.CommandText = "ignored,host=server-01 value=1.0 1\nignored,host=server-02 value=2.0 2";
command.Parameters.AddWithValue("measurement", "cpu");

command.ExecuteNonQuery();
```

## 格式 2：JSON points

```json
{
  "m": "cpu",
  "points": [
    {
      "t": 1,
      "tags": { "host": "server-01" },
      "fields": { "value": 1.5 }
    },
    {
      "t": 2,
      "tags": { "host": "server-02" },
      "fields": { "value": 2.5 }
    }
  ]
}
```

ADO.NET 示例：

```csharp
using System.Data;
using SonnetDB.Data;

using var connection = new SndbConnection("Data Source=./demo-data");
connection.Open();

using var command = connection.CreateCommand();
command.CommandType = CommandType.TableDirect;
command.CommandText = """
{
  "m": "cpu",
  "points": [
    {"t": 1, "tags": {"host": "server-01"}, "fields": {"value": 1.5}},
    {"t": 2, "tags": {"host": "server-02"}, "fields": {"value": 2.5}}
  ]
}
""";

command.ExecuteNonQuery();
```

## 格式 3：Bulk VALUES 快路径

```sql
INSERT INTO cpu(host TAG, value, time) VALUES
('server-01', 1.0, 1),
('server-02', 2.0, 2),
('server-03', 3.0, 3)
```

ADO.NET 示例：

```csharp
using System.Data;
using SonnetDB.Data;

using var connection = new SndbConnection("Data Source=./demo-data");
connection.Open();

using var command = connection.CreateCommand();
command.CommandType = CommandType.TableDirect;
command.CommandText = """
INSERT INTO cpu(host TAG, value, time) VALUES
('server-01', 1.0, 1),
('server-02', 2.0, 2)
""";

command.ExecuteNonQuery();
```

## 批量参数

`TableDirect` 当前支持以下参数名：

- `measurement`
- `onerror`
- `flush`

参数名大小写不敏感，也接受 `@measurement`、`:measurement` 这样的形式。

### `onerror=skip`

遇到坏行时跳过，而不是整批失败：

```csharp
command.Parameters.AddWithValue("onerror", "skip");
```

### `flush`

当前支持三档：

- `false` 或缺省：只写入 MemTable + WAL，最快
- `async`：只发出后台 flush 信号，不等待落盘完成
- `true`、`sync`、`1`、`yes`：同步 flush，等待落盘

例如：

```csharp
command.Parameters.AddWithValue("flush", "async");
```

## 直接调用 HTTP 端点

服务端提供三个专用批量入口：

| 端点 | 格式 |
| --- | --- |
| `POST /v1/db/{db}/measurements/{m}/lp` | Line Protocol |
| `POST /v1/db/{db}/measurements/{m}/json` | JSON points |
| `POST /v1/db/{db}/measurements/{m}/bulk` | Bulk VALUES |

### Line Protocol

```bash
curl -X POST "http://127.0.0.1:5080/v1/db/metrics/measurements/cpu/lp?flush=async" \
  -H "Authorization: Bearer <your-token>" \
  -H "Content-Type: text/plain" \
  --data-binary $'cpu,host=server-01 value=1.0 1\ncpu,host=server-02 value=2.0 2'
```

### JSON points

```bash
curl -X POST "http://127.0.0.1:5080/v1/db/metrics/measurements/cpu/json" \
  -H "Authorization: Bearer <your-token>" \
  -H "Content-Type: application/json" \
  -d '{"m":"cpu","points":[{"t":1,"tags":{"host":"server-01"},"fields":{"value":1.5}}]}'
```

### Bulk VALUES

```bash
curl -X POST "http://127.0.0.1:5080/v1/db/metrics/measurements/cpu/bulk?onerror=skip" \
  -H "Authorization: Bearer <your-token>" \
  -H "Content-Type: text/plain" \
  --data-binary "INSERT INTO cpu(host, value, time) VALUES ('server-01', 1.0, 1),('server-02', 2.0, 2)"
```

## JSON 逐项回执与对账

需要区分同一批中哪些点已确认、哪些点明确失败、哪些结果仍未知时，使用 5.3.0 引入的独立路径。5.2.0 客户端和旧批写入口不会自动切换。

~~~text
POST /v1/db/{db}/measurements/{m}/json/receipts/{batchId}
GET  /v1/db/{db}/measurements/{m}/json/receipts/{batchId}
~~~

两个方法均要求数据库写权限。客户端为每个批次分配全库唯一的非全零 UUID，使用带连字符的 D 格式。保留 measurement 路径原拼写、原始 UTF-8 请求字节以及每个下标对应的租户、设备、消息标识和来源序号。两个方法都不接受查询参数。GET 查询无须发送正文。

POST 最多 1 MiB，顶层只允许一个 `points` 数组，含 1 至 512 个元素。时间精度只支持 `ms`，可省略 `precision`。每个点都要显式传入整数 `t`，URL 决定目标 measurement。下面这批数据中，第二个点缺少时间。

~~~json
{"precision":"ms","points":[{"t":10,"fields":{"v":1}},{"fields":{"v":2}},{"t":12,"fields":{"v":3}}]}
~~~

HTTP 200 响应包含 `batchId`、`payloadSha256` 和 `items`。摘要是原始字节的 SHA-256 小写十六进制。先核对批次、摘要和条数，再按从零开始的 `index` 关联来源。上述示例在合法写入时返回的 `items` 如下。

~~~json
[
  {"index":0,"status":"confirmed"},
  {"index":1,"status":"failed","errorCode":"invalid_point"},
  {"index":2,"status":"confirmed"}
]
~~~

| 返回值 | 调用方处理 |
| --- | --- |
| `confirmed` | 点已写入，服务端完成 WAL 同步后发布回执。该状态描述当次写入，后续删除或保留策略仍生效。 |
| `failed` | `invalid_point` 表示解析或点校验失败，`point_rejected` 表示写入前检查拒绝。修正后只把明确失败的点加入新批次。 |
| `unknown` | `write_unconfirmed` 表示结果尚未确认。写入中或中断后都可能出现，部分点可能已写入。保留原批次，按原路径 GET 对账，持续未知时核查来源与数据。 |
| 400 / 413 | UUID、参数、整包格式或大小不合法，新请求未进入写入阶段。 |
| 409 | 同库 ID 已绑定其他目标或其他字节。即使只改变空格也会冲突。 |
| 410 `receipt_expired` | 原批次身份已归档。保留来源和原批次供审计，禁止静默重写。 |
| 413 `backfill_batch_too_large` | 新补算批次超过每秒点数上限，仅拆分明确未准入的批次。 |
| 429 `receipt_busy` | 在读取请求体前拒绝。等待该类别释放并发或字节额度。 |
| 429 `backfill_rate_limited` | 已读请求体，补算点数额度暂时不足。按 `Retry-After` 等待，保留原 ID、目标和字节重试。 |
| 507 `receipt_capacity_exceeded` | 新批次容量不足或容量扫描不完整。先核对容量和既有回执。 |
| 404 / 503 / 504 / 断链 | 未见该目标的回执或结果暂不可确认。用原 ID 核查，不能据此判定写入失败或换 ID 重发。 |

首次写入先在数据库的 `measurement-receipts/` 目录保存带校验和的 SDBR1 意图，再逐点写入。相同 ID、目标和字节的后续 POST 只返回已有回执，即使仍有未知项也不补写。损坏的记录会拒绝使用。失败和取消不回滚已写的点。整库备份保留活动回执及其确认或冲突标记和过期身份，排除时序模型或按名称选择 measurement 的备份不包含该库级身份目录。调用方可在独立核对后通过 `/ack` 路径将确认标记写入 SDBR2 回执，再由嵌入式 `Tsdb.PruneAcknowledgedReceipts` 按保留期和批次数有界清理。清理先把身份归入 SDBX1 `.expired` 桶，再删除活动回执。原目标、原字节重放返回 410，目标或字节不同返回 409，未知、冲突和未确认批次不会删除。容量查询见 `GET /v1/db/{db}/json/receipts/capacity`，`complete=false` 时不得把结果当作完整容量结论。恢复较旧的备份或迁移时须单独核对批次覆盖范围。

POST 可传 `X-SonnetDB-Workload: realtime`（默认）或 `X-SonnetDB-Workload: backfill`。在 `SonnetDBServer` 下分别配置 `MaxRealtimeReceiptRequestsPerDatabase` 和 `MaxBackfillReceiptRequestsPerDatabase`。每个数据库实例、每个类别独立计数，0 关闭，负值拒绝启动。满额直接拒绝，GET 不占用写许可。底层写锁、WAL、磁盘和后台维护仍然共享。应用负责可信分类和设备内排序。

### 跨 measurement 逐项回执

当前源码新增同一数据库内多个 measurement 共用一个批次的写入、查询和确认路径，尚未包含在 5.3.0 发布包中。

~~~text
POST /v1/db/{db}/points/receipts/{batchId}
GET  /v1/db/{db}/points/receipts/{batchId}
POST /v1/db/{db}/points/receipts/{batchId}/ack
~~~

三条路径都要求数据库写权限，沿用上面的 UUID、原始字节摘要、逐项状态、WAL 同步和原批查询规则。请求体最多 1 MiB，含 1 至 640 个点。必须显式给出一次 `"precision":"ms"`，顶层不允许 `m` 和 `measurement`。每个点必须给出唯一的 `measurement`、非负整数毫秒 `t` 和非空 `fields`，可选 `tags`。不能用缩写 `m` 指定单点目标。重复的目标、时间、标签或字段会使对应点失败。整数必须在有符号 64 位范围内，使用小数点或指数表示有限浮点数。其他字段值可以是字符串或布尔值。嵌套对象需要调用方按业务规则转换。

~~~json
{
  "precision": "ms",
  "points": [
    {"measurement":"deviceA","t":100,"tags":{},"fields":{"source":"q:1","current":1.0}},
    {"measurement":"deviceB","t":100,"tags":{},"fields":{"source":"q:2","online":true}},
    {"measurement":"deviceA","t":100,"tags":{},"fields":{"source":"q:3","count":2}}
  ]
}
~~~

服务端按数组顺序处理，逐点提交。同一毫秒内的多次上报各占一个下标。一个点被拒绝时，后续点仍可能完成。调用方必须保留每一点的来源，只可按业务顺序推进已确认的连续前缀。聚合查询和按时间去重的结果不足以核对物理点数。响应丢失后只用同一路径 GET 对账，严禁切换到单表、普通批写或 SQL 重发。

单表与多表路径共用库内 UUID、容量、补算配额及管理员维护入口。两种目标分开校验，即使原文相同也不能交换路径。跨目标查询返回 404，错误目标或摘要的提交和确认会标记冲突。已标记冲突的多表批次在原路径查询或再次提交返回 409，需要人工核对。确认使用与单表相同的 `X-SonnetDB-Payload-SHA256` 请求头，不代替业务规则或消费确认。

多表活动回执使用 SDBR3，原单表继续读写 SDBR1 和 SDBR2。整库备份保留两种路径的身份，归档仍使用 SDBX1。升级前保留整库备份。一旦产生 SDBR3 记录，旧版本无法核验这些活动回执，不能直接降级后继续写入。回退前须保全新增数据和待处理消息，先在独立目录恢复兼容备份并核对位点、身份及规则副作用。

## 普通批写响应体

三个端点统一返回：

```json
{
  "writtenRows": 1024,
  "skippedRows": 0,
  "elapsedMilliseconds": 12.3
}
```

## 注意事项

- 目标 measurement 可以预先通过 `CREATE MEASUREMENT` 定义，也可以由首次写入自动推断创建。
- Line Protocol / JSON points 会根据 payload 中的 `tags` / `fields` 自动补齐缺失列。
- `Bulk VALUES` 会按已有 measurement schema 校验列角色和类型；未知列默认按 `FIELD` 推断，包括字符串列。要新增 TAG，在列列表中显式写 `host TAG`；`name FIELD` 可显式标注 FIELD。提示与已有列角色冲突时拒绝写入。
- 已有 `INT` 字段遇到 `FLOAT` 写入会提升为 `FLOAT`；已有 `FLOAT` 字段接收整数时会转换为浮点保存；其它类型漂移会失败或在 `onerror=skip` 下跳过。
- 远程 `TableDirect` 的 Line Protocol 推荐显式给出 measurement 前缀或参数。
- 写入权限至少需要 `readwrite` 角色。

## 相关页面

- [SQL 参考]({{ site.docs_baseurl | default: '/help' }}/sql-reference/)
- [ADO.NET 参考]({{ site.docs_baseurl | default: '/help' }}/ado-net/)
- [开始使用]({{ site.docs_baseurl | default: '/help' }}/getting-started/)
