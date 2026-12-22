# SonnetMQ 可靠消费组 v1

范围为目录模式的单实例 SonnetMQ。服务端在 MQ 实例目录的 `.inbox-v1` 管理私有 KV，持久化与消息位点关联的活动窗口。这个目录属于 MQ 快照。业务库的 KV 接口不能访问该目录。单文件模式暂不启用收件箱。

## 协议

使用 `POST /v1/db/{db}/mq/{topic}/inbox`。请求字段为 `consumerGroup`、`action` 及下表列出的参数。JSON 使用小驼峰字段名，字节数组编码为 Base64。消费组须已注册。启用前先停止旧消费者，核实原消费组待消费位点及未决动作，保全一致的实例副本。只有数据库管理员可启用，其他操作需要写权限。

| action | 输入及语义 |
| --- | --- |
| enable | `offset` 是下一待处理位点，必须精确匹配原组。先建空窗口，再持久化受保护控制记录。可指定同实例的 `receiptDatabase`，绑定后不能更改。 |
| read | 返回 `nextOffset`、`batches`、`lastProof`。先对账，再决定是否发起业务操作。 |
| register | `batchId` 是非空 UUID，`payload` 保存不可变目标请求，`sources` 为按位点递增的 `offset`、`identity` 对。服务端核实真实队列消息并保存摘要。只有 `acquired=true` 的首次登记者能发送这次请求。 |
| result | 同一 `batchId` 的 `results` 按原顺序编码。0 未知，1 已确认，2 或 3 明确失败，4 冲突。未知不能覆盖已知，已知结果相互冲突时停止。 |
| decide | `decisions` 逐项带 `offset`、`fingerprint`、`status`、`claimId`。无需执行时用 skipped 和空 GUID。执行前单条 started 加新的认领 UUID，收到 acquired 才执行，完成时以相同指纹及认领 UUID 提交 completed。 |
| verify | 只核验从原组下一位点至 `offset` 含末条的完整成功前缀。 |
| ack | 在同一服务端临界区重新核验，再落盘 MQ 控制记录、归档处理证明，最后释放已全部确认的批次。返回下一待消费位点。 |

活动窗口最多 2,048 条来源，单批原请求最多 2 MiB，持久化窗口序列化前后均受 16 MiB 上限约束。客户端还应遵守宿主请求大小和实际业务协议限制。来源允许不连续，同一位点不可重复登记。跨批次重拉时，客户端必须按原始身份、目标和内容核对。不要根据起止范围推断批次成员。

未指定回执库时，写入结果来自授权消费者。指定回执库时，服务端使用格式 2 的私有窗口。每次操作都检查对目标库的写权限。非零结果必须与该库多表 SDBR3 的批次 UUID、原始请求 SHA-256、点数及逐项结果相符，verify 和 ack 再次核验。已过期、摘要冲突及缺失的回执均不能作为成功凭证。该路径执行同一进程内的只读检查，不跟随客户端传入的 URL。时序多表请求本身仍受 640 点及 1 MiB 限制。

## 故障与恢复

- 登记响应未知时按原组 read。已经登记的请求只按原请求 ID 查询目标。若服务端尚无目标结果，保留未知，不生成新批次覆盖。
- 写入回执、业务决定、消息确认分别验证。普通消费组沿用旧接口，受保护组的普通 ACK、NACK、位点重置和越界裁剪受 Core 拦截。缺口、失败、未知或 started 均阻止越过该条。
- 业务处理器对外部动作的真实结果负责。started 不能通过超时接管。业务处理器须在下游使用稳定动作标识，保留独立执行回执。
- ACK 响应丢失时读取同组。若控制记录已落盘而归档还未完成，恢复使用旧窗口的连续完成证明和同一末位点补记。若组位置回退、私有状态缺失、摘要不符或归档冲突则停止，禁止重建空窗口。
- 启用可靠组后首次写入 v2 消息日志的 type 6 控制记录。旧版本无法读取该记录。禁止单独降级程序、移除保护标记或用旧备份覆盖新产生的数据。恢复须一起保全主题段、位点、私有收件箱、数据库回执与业务证据，先在隔离副本验证。备份仅含数据库目录时不覆盖实例级 MQ。
- 保留策略会受最慢受保护组限制。关注未决位点、最早保留位点、磁盘余量、业务完成速率、死信变化和服务端错误。当前没有自动清理历史证明或自动跳过坏消息的机制。

## 设计参考

[Kafka 消费者](https://github.com/apache/kafka/blob/trunk/clients/src/main/java/org/apache/kafka/clients/consumer/KafkaConsumer.java)定义提交的下一消费位点。[CAP 接收登记](https://github.com/dotnetcore/CAP/blob/master/src/DotNetCore.CAP/Internal/IConsumerRegister.Default.cs)将接收和处理分阶段。[NATS JetStream 消费者](https://github.com/nats-io/nats-server/blob/main/server/consumer.go)维护连续确认进度。这里对原生组另加了逐条处理证明检查。
