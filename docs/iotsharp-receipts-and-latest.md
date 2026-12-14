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

调用方在独立读取并核对 `batchId`、摘要、条数和每个 `index` 后，可以发送一次确认。

```http
POST /v1/db/metrics/measurements/cpu/json/receipts/00000000-0000-0000-0000-000000000001/ack
X-SonnetDB-Payload-SHA256: <64 位十六进制摘要>
```

确认只记录摘要身份，不改变数据点状态。没有确认的批次、包含 `unknown` 的批次和冲突批次不会被清理。

`GET /v1/db/{db}/json/receipts/capacity` 需要数据库 `admin` 权限，返回 `bytes`、`liveBatches`、`expiredBatches` 和 `complete`。`complete=false` 表示达到扫描预算，调用方不得把该快照当作完整容量结论。

嵌入式 API `Tsdb.PruneAcknowledgedReceipts(retention, maxBatches)` 只处理已确认且达到保留期的活动回执。它先写入带校验和的 `.expired` 身份文件，再删除活动回执和确认标记。相同 ID 的后续写入返回 HTTP 410。不同目标或不同字节的旧 ID 仍按冲突处理。未知、损坏和未对账记录保留原文件。

服务器可以设置 `MaxMeasurementReceiptBytes`、`MaxMeasurementReceiptBatches` 和 `MeasurementReceiptMaxScanEntries`。任一容量限制启用时，扫描达到预算或容量已满会阻止新的批次并返回 `507 receipt_capacity_exceeded`。限制默认关闭。

整库备份包含活动、过期和确认标记文件。按 measurement 选择或排除时序模型的备份不包含库级回执。恢复即使关闭 manifest 预检，也会在 staging 目录逐个验证回执内层格式、批次 ID、分桶路径和摘要。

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

## 本轮验证证据

- Core 回执和备份恢复定向回归通过 40/40。
- Server 最新值、批写和准入定向回归通过 30/30。
- `tests/SonnetDB.Benchmarks` 构建通过，0 警告、0 错误。
- 极小回环探针 `--rounds 1 --points 8 --parallel 2` 通过，realtime/backfill 有 1/1 轮重叠，清理通过。
- 有界探针 `--rounds 8 --points 512 --parallel 2` 通过，realtime/backfill 各 16 批、各 8192 个物理点，8/8 轮重叠。该结果是本机回环合成负载证据，不代表现场或生产验收。
