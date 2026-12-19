---
layout: default
title: IoTSharp 联调接口
description: 逐项批写回执、容量核验和多字段最新值的 SonnetDB 侧接口合同。
permalink: /iotsharp-receipts-and-latest/
---

# IoTSharp 联调接口

本文描述当前源码中的 SonnetDB 侧接口。它对应开发联调用的 ProjectReference，尚未表示公开 NuGet 包、生产部署或现场验收已经完成。

## 逐项批写回执

`POST /v1/db/{db}/measurements/{measurement}/json/receipts/{batchId}` 和原有 `GET` 路径保持不变。请求体上限为 1 MiB，每批 1 至 512 个点，摘要使用原始 UTF-8 请求字节的 SHA-256。`confirmed`、`failed` 和 `unknown` 按原下标返回。

当前源码新增 `POST` 和 `GET /v1/db/{db}/points/receipts/{batchId}` 用于同库多设备稀疏上报。每批 1 至 640 点且不超过 1 MiB，显式使用毫秒精度，逐点携带 `measurement`。每个设备保持独立测量和摄取键，同毫秒不同消息保留不同的原始下标。调用方按可信设备归属隔离租户。两条写入路径共用 UUID 空间、容量、准入及管理入口。多表回执为 SDBR3，产生后不允许直接降级到旧服务端。详见[跨 measurement 逐项回执](bulk-ingest.md#跨-measurement-逐项回执)。

调用方在独立读取并核对 `batchId`、摘要、条数和每个 `index` 后，可以向原路径追加 `/ack` 发送一次确认。

```http
POST /v1/db/metrics/measurements/cpu/json/receipts/00000000-0000-0000-0000-000000000001/ack
X-SonnetDB-Payload-SHA256: <64 位十六进制摘要>
```

确认只记录摘要身份和确认时间，不改变数据点状态。没有确认的批次、包含 `unknown` 的批次和冲突批次不会被清理。未知或冲突确认返回 409。旧版 .ack 仅供审计，须重新核对后确认。旧程序未记录的历史冲突无法自动识别。

数据库管理员可以向 `POST /v1/db/{db}/json/receipts/cleanup` 提交 1 至 128 个不同的 D 格式 UUID 组成的 JSON 数组，最多 8192 字节。默认预览，显式加 `?apply=true` 执行。设置 `SonnetDBServer:MeasurementReceiptRetentionHours` 为 1 至 87600 小时，0 默认关闭远程清理。保留期从首次确认开始。按输入顺序核对 `items` 的 `batchId` 与 `status`（`eligible`、`not_eligible`、`missing`、`expired`），中断后逐项重新查询。过期身份合并到 SDBX1 文件，每桶上限 4096 条，桶满保留原件。使用合并归档后不可回退到旧版继续写入。

容量响应中的 `realtime` 和 `backfill` 分别给出 activeRequests、activeBytes、rejected、requestLimit 和 byteLimit。可按库设置 `MaxRealtimeReceiptBytesPerDatabase` 和 `MaxBackfillReceiptBytesPerDatabase`。默认 0 不限，未知长度预留 1 MiB，超额返回 429。容量按文件逻辑长度计费，临时替换空间、文件系统分配和必须保存的冲突标记需额外留量。

`GET /v1/db/{db}/json/receipts/capacity` 需要数据库 `admin` 权限，返回 `bytes`、`liveBatches`、`expiredBatches` 和 `complete`。`complete=false` 表示达到扫描预算，调用方不得把该快照当作完整容量结论。

嵌入式 API `Tsdb.PruneAcknowledgedReceipts(retention, maxBatches)` 只处理已确认且达到保留期的活动回执。确认与冲突状态保存在单表 SDBR2 或多表 SDBR3 回执中。清理时先把身份写入带校验和的 SDBX1 `.expired` 桶，再删除对应的 `.receipt`。旧的独立 `.receipt.ack` 只作审计，不能用来授权清理。原 ID、目标和字节一致的后续写入返回 HTTP 410。不同目标或不同字节的旧 ID 仍按冲突处理。未知、损坏和未对账记录保留原文件。

服务器可以设置 `MaxMeasurementReceiptBytes`、`MaxMeasurementReceiptBatches` 和 `MeasurementReceiptMaxScanEntries`。任一容量限制启用时，扫描不完整或容量不足会阻止新的批次并返回 `507 receipt_capacity_exceeded`。限制默认关闭。已有批次仍可按原字节重放或确认。首次确认或冲突标记增加 21 字节，计入后续准入。归档身份仍占用空间，清理后应重新读取容量。逻辑额度不能保证磁盘有足够的物理空间。

整库备份包含活动回执及其标记和过期身份。按 measurement 选择或排除时序模型的备份不包含库级回执。恢复即使关闭 manifest 预检，也会在 staging 目录逐个验证回执内层格式、批次 ID、分桶路径和摘要。

## 多字段最新值

`POST /v1/db/{db}/measurements/{measurement}/latest` 需要数据库 `read` 权限，并共享 SQL HTTP 按库准入。请求体示例

```json
{"tags":{"tenant":"A","device":"d"},"fields":["temperature","status"],"from":0,"to":9223372036854775807}
```

`tags` 必须完整匹配一个序列，`fields` 支持 1 至 32 个字段并按请求顺序去重，`from` 和 `to` 是包含端点的 Unix 毫秒范围。响应只包含有值的字段。

```json
{"items":[{"field":"temperature","t":1700000000000,"type":"Float64","value":21.5}]}
```

请求体上限为 64 KiB，响应体上限为 1 MiB，协作式读取超时为 10 秒。未知序列或范围内没有可见点返回空 `items`。这条接口复用 Core `GetLatestPoints` 的共享读视图，不能据此推断现场吞吐、长稳或生产性能。

## 持续未知与补算限速

数据库管理员可向 `POST /v1/db/{db}/json/receipts/review` 发送与清理相同的 UUID 数组，每次 1 至 128 项，最多 8192 字节。该查询不接受参数，清理关闭时也可使用。按请求顺序返回 `items`。每项包含批次 ID、可用的摘要、`status`、`conflict` 和从零开始的 `unknownIndexes`。可见状态包括 `missing`、`expired`、`unknown`、`conflict`、`unacknowledged` 和 `acknowledged`。有冲突时仍保留未知下标。

先从应用侧取出原 ID、原路径、原始字节及来源序号，用原路径 GET 核对各点和摘要。对仍为未知的下标，核对原始设备消息、业务处理凭证和同序列同时间范围内的物理点。相同时间戳或相同数值不能单独证明该次写入成功。证据不足时保留原记录，禁止按整批重新补写。review 不执行确认、补写或清理。MQ 发布和消费对账见[消息回放说明](mq-high-level-client.md)。

`MaxBackfillReceiptPointsPerSecondPerDatabase` 默认 0 关闭。正数按数据库实例和单调时钟补充额度，最多累积一秒。新补算批次在解析后、写入意图前按输入项数扣减，含无效项。后续持久化失败不退还本次额度。已有回执重放不重复扣减，原有并发和请求体字节限制继续适用。暂时不足返回 429 和 `Retry-After: 1`，保留原 ID 及正文。单批超过整秒速率返回 413，此新批未准入，需要缩小批次。容量响应新增 `backfillPointsPerSecond` 与 `backfillRateRejected`。分类由受信调用方声明，WAL 和磁盘仍共享。

## 本轮验证证据

- 满额确认修复后 Core 定向回归通过 54/54，Server 通过 45/45。Kestrel 在保留期结束前一刻和到期时分别验证确认重试、预览、执行、重复执行及重放拒绝。
- `tests/SonnetDB.Benchmarks` 构建通过，0 警告、0 错误。
- 极小回环探针 `--rounds 1 --points 8 --parallel 2` 通过，realtime/backfill 有 1/1 轮重叠，清理通过。
- 2026-12-15 在 DEVPER（Windows 10.0.26300、.NET 11.0.1、DOTNET_PROCESSOR_COUNT=4）使用 `d434f75d` Release 构建运行 `dotnet tests/SonnetDB.Benchmarks/bin/Release/net11.0/SonnetDB.Benchmarks.dll --receipt-load --rounds 64 --points 512 --parallel 4`。该版本已含清理保护，尚未修改满额确认。合成数据按类别使用固定时间轴和递增浮点值。单独实时写入 24,157.92 点/秒，P95 为 92.075 ms。混写两类各 256 批、131,072 点，64/64 轮在途重叠，合计 43,490.69 点/秒，实时和补算 P95 分别为 108.231 和 106.969 ms。吞吐仅按首轮 POST 的并发时间计算，另行验证 GET、重放、冲突、物理点数和清理。这是本机短时回环结果，尚未验证日增一亿点或长期容量。
