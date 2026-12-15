# SonnetMQ 高层客户端

`SndbMqClient` 在嵌入式和远程模式共用一套高层 producer/consumer builder。高层入口只组合已有的 publish、pull 和 ack 合同，不改变日志格式。

## Producer

```csharp
using var client = new SndbMqClient("Data Source=./demo-data;Mode=Embedded");
await using var producer = client
    .Producer("events")
    .MaxInFlight(4)
    .Build();

long offset = await producer.PublishAsync(new byte[] { 1, 2, 3 });
await producer.DrainAsync();
```

`MaxInFlight` 限制同时进入底层客户端的发布操作数。调用 `DrainAsync` 后不会再接受新的发布，已经取得许可的操作完成后 drain 返回；取消 drain 只取消等待，不回滚已经发送的消息。

## Consumer

```csharp
await using var consumer = client
    .Consumer("events", "workers")
    .EnsureGroup()
    .Prefetch(32)
    .ManualAck()
    .Build();

await foreach (var delivery in consumer.PullAsync(cancellationToken))
{
    await HandleAsync(delivery.Message, cancellationToken);
    await delivery.AckAsync(cancellationToken);
}
```

`PullAsync`、`PushAsync` 和 `ReadAllAsync` 都返回有界 `IAsyncEnumerable<SndbMqDelivery>`；`Prefetch` 是一次拉取并保留在当前枚举器中的消息上限。手动确认必须显式调用 `AckAsync`，确认会沿用消费者组的连续 offset 语义。`AutoAck()` 会在消息交给枚举器前确认，适用于调用方可以接受 at-most-once 交付的场景。一个 consumer 实例同时只允许一个活动枚举器。

`DrainAsync` 会停止新的轮询，已经预取的消息仍会在枚举器继续读取时交付。取消枚举会停止当前读取；未确认消息不会被自动确认。手动模式下可调用 `delivery.NackAsync(reason)` 请求重投；服务端按 `MaxDeliveryAttempts` 达到上限后把消息转入 `<topic>.dlq`，并在消息头保留原 Topic、offset、投递次数和拒绝原因。需要运维回放时，可通过共享客户端 `ResetOffsetAsync` 选择 earliest、latest、UTC ticks 或 explicit offset；目标会裁剪到 retention 边界。带有合法 `message-id` 头的发布可在服务端配置的有界窗口内复用原 offset（默认窗口 100,000，设为 0 可关闭；retention 后旧 ID 不再命中）。该合同仍不提供 exactly-once 或跨节点 rebalance 承诺。

远程模式使用现有 HTTP/Frame `pull` 和 `ack` 请求进行轮询，因此远程持续消费的延迟由 `PollInterval` 与服务端请求期限共同决定。固定硬件、容量和长期稳定性仍需独立现场证据。

## 中断后如何恢复

需要从第一条未确认消息继续处理时，使用手动确认。先为所有需要保留历史的消费组调用 `EnsureConsumerGroupAsync`，或在消费者构建器使用 `EnsureGroup()`。后者在每次枚举的首次拉取前登记，已有位点不变，远程需要写权限。普通只读拉取不登记。新组只能从当时仍保留的第一条开始。时间、大小保留策略及管理员显式裁剪仍然生效。

1. 保存数据库、主题、消费组、位点和业务幂等键。业务处理成功并持久化后再确认。ACK 是累计确认，并行处理时只能提交已经连续完成的前缀。
2. 取消或提前结束枚举后重新读取同一组。客户端会丢弃旧预取，未确认的消息可再次出现。收到 NACK 或确认结果不明时同样重读，旧投递对象不能越过该位置继续确认。对同一对象重复调用已经成功的 ACK 或 NACK 会返回首次结果。
3. ACK 响应丢失时，先查 `GetStatsAsync` 的 `ConsumerOffsets[group]` 和 `GetDiagnosticsAsync` 的保留起点。位点表示下一条待读消息。裁剪和人工重置也会改变位点，必须核对业务凭证。对已完成业务去重后再确认，避免重复产生外部副作用。
4. 达到拒绝上限时，先发布死信并核对来源及正文，再推进原组位点。新的死信 `message-id` 由原主题、消费组和位点确定，原标识保存在 `x-original-message-id`，原组保存在 `x-original-consumer-group`。两个组各保留一份。若发布后、ACK 前中断，同一组在去重窗口内重复转入可复用原死信。窗口关闭、淘汰、裁剪或旧版死信均可能出现重复，业务端仍需去重。

## 发布响应丢失时的对账

发布前为每条消息分配稳定的 `message-id`，保留原始正文和消息头。可用 `await client.GetPublishReceiptAsync(topic, messageId, cancellationToken)` 查询。嵌入式调用 `SonnetMqStore.GetPublishReceipt`。远程 REST 和 Frame 客户端都通过下列只读 POST 查询，要求数据库写权限。

```http
POST /v1/db/metrics/mq/events/publish-receipt
Content-Type: application/json

{"messageId":"reading-123"}
```

请求体最多 2048 字节，只接受一个非空 `messageId`，最多 256 个 UTF-8 字节。命中返回 `topic`、`messageId`、`offset` 和原始正文的 `payloadSha256`。核对前三项身份和本地原始字节的 SHA-256，摘要不含消息头。摘要不同表明 ID 曾用于另一份正文，应隔离核对。既有发布协议只按 ID 去重，混合批次可能返回重复或较小的位点，必须按输入下标关联。

HTTP 200 但没有位点与摘要表示未知。可能原因包括尚未发布、保留期已过、窗口淘汰和去重关闭。超时或存储读取失败时也保留原始凭证，不能据此自动重发。查询不登记消费组、不追加消息、不移动位点。命中表示当前队列中可核对该消息，业务消费结果仍需单独确认。

## Server 配置

| SonnetDBServer 下的设置 | 默认值 | 影响 |
| --- | --- | --- |
| `MqMessageIdDeduplicationWindow` | 100000 | 按主题保留最近带有效 ID 的消息，0 关闭 |
| `MqMaxDeliveryAttempts` | 5 | 按消费组及位点统计 NACK 次数，0 关闭自动死信 |
| `MqSyncOnPublish` | false | 默认刷新至操作系统，开启时消息、ACK、NACK 和重置请求同步落盘 |

目录模式回收旧段前会把消费组位点写入保留段并请求同步。同步写入的实际掉电保证取决于文件系统和存储设备。实例恢复步骤见[恢复手册](sonnetmq-instance-recovery.md)。
