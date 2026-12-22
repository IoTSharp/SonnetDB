# SonnetMQ 可靠消费组 v1

范围为目录模式的单实例 SonnetMQ。服务端在 MQ 实例目录的 `.inbox-v1` 管理私有 KV，持久化与消息位点关联的活动窗口。这个目录属于 MQ 快照。业务库的 KV 接口不能访问该目录。单文件模式暂不启用收件箱。

## 协议

使用 `POST /v1/db/{db}/mq/{topic}/inbox`。请求字段为 `consumerGroup`、`action` 及下表列出的参数。JSON 使用小驼峰字段名，字节数组编码为 Base64。消费组须已注册。启用前先停止旧消费者，核实原消费组待消费位点及未决动作，保全一致的实例副本。只有数据库管理员可启用保护与切换落盘格式，其他操作需要写权限。

| action | 输入及语义 |
| --- | --- |
| enable | `offset` 是下一待处理位点，必须精确匹配原组。先建空窗口，再持久化受保护控制记录。可指定同实例的 `receiptDatabase`，绑定后不能更改。 |
| enable_incremental、disable_incremental | 仅管理员，指定精确的 `receiptDatabase` 及当前 `offset`。已绑定组的空窗口在格式 2 和 3 之间切换。读取 `incremental` 核对。 |
| read | 返回 `nextOffset`、`batches`、`lastProof`，新版还提供 `supportsDecideAck`、`supportsIngest` 和 `hasPendingBatches`。先对账，再决定是否发起业务操作。 |
| register | `batchId` 是非空 UUID，`payload` 保存不可变目标请求，`sources` 为按位点递增的 `offset`、`identity` 对。服务端核实真实队列消息并保存摘要。只有 `acquired=true` 的首次登记者能发送这次请求。 |
| ingest | 可选。已绑定多表回执库的全新批次使用与 register 相同的字段，另须传入精确的 `receiptDatabase`。服务端顺序完成登记、原始字节写入和逐项结果持久化。成功返回原多表回执响应。 |
| result | 同一 `batchId` 的 `results` 按原顺序编码。0 未知，1 已确认，2 或 3 明确失败，4 冲突。未知不能覆盖已知，已知结果相互冲突时停止。 |
| decide | `decisions` 逐项带 `offset`、`fingerprint`、`status`、`claimId`。无需执行时用 skipped 和空 GUID。执行前单条 started 加新的认领 UUID，收到 acquired 才执行，完成时以相同指纹及认领 UUID 提交 completed。 |
| verify | 只核验从原组下一位点至 `offset` 含末条的完整成功前缀。 |
| ack | 在同一服务端临界区重新核验，再落盘 MQ 控制记录、归档处理证明，最后释放已全部确认的批次。返回下一待消费位点。 |
| decide_ack | 可选。提交 `offset` 及本次前缀内非空 `decisions`，仅限 `skipped`、空 `claimId` 和原业务指纹。该前缀仍需逐项写入成功且具备完成决定。先持久化新增决定，复核真实回执后再执行原受保护 ACK，返回 `nextOffset`。 |

活动窗口最多 2,048 条来源，单批原请求最多 2 MiB，持久化窗口序列化前后均受 16 MiB 上限约束。客户端还应遵守宿主请求大小和实际业务协议限制。来源允许不连续，同一位点不可重复登记。跨批次重拉时，客户端必须按原始身份、目标和内容核对。不要根据起止范围推断批次成员。

未指定回执库时，写入结果来自授权消费者。指定回执库时，服务端使用格式 2 的私有窗口。每次操作都检查对目标库的写权限。非零结果必须与该库多表 SDBR3 的批次 UUID、原始请求 SHA-256、点数及逐项结果相符，verify 和 ack 再次核验。已过期、摘要冲突及缺失的回执均不能作为成功凭证。该路径执行同一进程内的只读检查，不跟随客户端传入的 URL。时序多表请求本身仍受 640 点及 1 MiB 限制。

## v1 可选加速操作

在受保护组启动时读取能力。字段缺失或未明确为 true 时按原流程处理。旧客户端可调用原有操作。ingest 与 decide_ack 复用当前私有窗口与控制记录格式，均不会自行切换落盘格式。切换前仍需对账，尤其是跨版本重开时已经登记但结果未知的批次。

- `read`、`ack`、`decide_ack` 返回的 `hasPendingBatches` 表示本次操作结束时仍有活动批次。只有明确为 false 且客户端独占当前订阅、没有登记或确认请求在途时，才可对下一新批省去一次读取。此字段不授予首次写入权。失响应、重启、重新分组或字段缺失时执行 read。
- `supportsDecideAck=true` 时，已完成的 `completed` 或 `skipped` 可以不传。不得将 `started` 改为跳过。收到 `nextOffset == offset + 1` 后才完成，重复确认最近一次已经推进的末位点不产生新证明。结果不明时先 read，已推进则不得再执行业务动作，尚未推进时按原决定、原末位点核验重试。
- `SonnetDBServer:EnableMqInboxIngest` 默认关闭。开启后仅绑定回执库且通过权限检查的组在 read 中获得 `supportsIngest=true`。将开关恢复为 false 并重启会停止接受新 ingest。原 read、result、decide、ack 及多表回执查询继续可用。无须迁移历史队列。
- ingest 使用 `X-SonnetDB-Workload: backfill` 或 `realtime`。消息库和目标库均需写权限，必须是已绑定的同实例目标，不接受外部 URL。与普通写入共享每库实时、补算并发、字节和补算点数预算。解码后的 `payload` 最多 1 MiB，`points` 数量须与来源数量一致且不超过 640。不得同时提供任何结果或业务决定。已有 UUID 需查询原回执，不再发送 ingest。
- ingest 正常响应与 `POST /v1/db/{receiptDatabase}/points/receipts/{batchId}` 的 `batchId`、`payloadSha256` 和 `items` 格式一致。客户端仍须核对原 UUID、摘要、逐项下标和状态。HTTP 200 不代表所有项目均成功，也没有执行规则或推进队列。收到错误、超时或断连后，先核对原组和已登记批次。若已登记只能查询原回执并通过 result 补全，禁止自动退回 register 加 POST。

## 可选的格式 3

格式 3 仅在管理员显式提交 `enable_incremental` 后启用。它独立于 ingest 开关。新建组仍使用原格式。旧服务端遇到绑定组内的 `Format=3` 会拒绝处理，避免把只含状态的窗口当成完整批次。旧客户端仅在能够忽略新增响应字段时可继续使用新版服务。

1. 停止并排空当前消费组，保留同一时点的实例快照、回执库和业务证据。核实消息保留范围、原组下一待消费位点、没有未决动作或在途请求。read 须返回已绑定回执库、精确位点及空的 batches。
2. 使用有权管理消息库且有权写入绑定回执库的身份，向原 inbox 端点提交 `{"action":"enable_incremental","consumerGroup":"workers","receiptDatabase":"telemetry","offset":42}`。组、回执库和位点须替换为本次实际值。请求中断后先 read，不直接二次提交。
3. 核实 `incremental=true`、原组位点不变、最近归档证明一致，再恢复消费。登记原批时在同一私有 KV 的一个条件 WAL 批次内写入不可变正文、来源和活动窗口引用。结果、决定及部分确认只更新窗口，并保留原始下标。读取按 UUID 和摘要校验原文，缺失、损坏或指向错误批次均停止。所有活动块与窗口仍受总大小限制。
4. 先保存决定，再提交受保护控制记录和归档证明。完整批次归档后，窗口前移和不可变块清除共用一个带版本条件的 WAL 批次。中断时根据原组水位、旧窗口和同一归档证明补记。不可变块包含在 MQ 的实例快照内，禁止单独删除块或移除版本字段。
5. 退回格式 2 须在新版服务端重新停写且批次已全部完成后，以当前位点提交 `disable_incremental` 并回读 `incremental=false`。不要仅回退服务端程序。回退不解除受保护消费组，恢复旧程序前仍需独立核对其他持久化格式的兼容性。

## 性能诊断

通过 `SonnetDB.Core` Meter 采集 `sonnetdb.mq.inbox.duration`（毫秒）。`stage` 的固定值包括 `decode`、`register_sources`、`result`、`encode`、`save`、`verify_receipts`、`ack_control` 和 `archive`。result 包含可能发生的编码和保存，不能与其子项累加。可同时观察 `sonnetdb.wal.fsync.duration`、`sonnetdb.compaction.duration` 和 `sonnetdb.lock.wait.duration`，按相同窗口核对长尾。

`sonnetdb.mq.inbox.acknowledged` 计入受保护控制记录实际推进的消息数，`sonnetdb.mq.inbox.window.bytes` 和 `sonnetdb.mq.inbox.immutable.bytes` 分别统计压缩窗口与首次登记的不可变块字节，不包含归档记录和底层写放大。格式 3 的 `load_immutable` 时间包括读取、验证和解码。各项按进程统计，不含主题和租户标签。个别消费组仍以服务端下一位点计算积压与速度。

## 故障与恢复

- 登记响应未知时按原组 read。已经登记的请求只按原请求 ID 查询目标。若服务端尚无目标结果，保留未知，不生成新批次覆盖。
- 写入回执、业务决定、消息确认分别验证。普通消费组沿用旧接口，受保护组的普通 ACK、NACK、位点重置和越界裁剪受 Core 拦截。缺口、失败、未知或 started 均阻止越过该条。
- 业务处理器对外部动作的真实结果负责。started 不能通过超时接管。业务处理器须在下游使用稳定动作标识，保留独立执行回执。
- ACK 响应丢失时读取同组。若控制记录已落盘而归档还未完成，恢复使用旧窗口的连续完成证明和同一末位点补记。若组位置回退、私有状态缺失、摘要不符或归档冲突则停止，禁止重建空窗口。
- 启用可靠组后首次写入 v2 消息日志的 type 6 控制记录。旧版本无法读取该记录。禁止单独降级程序、移除保护标记或用旧备份覆盖新产生的数据。恢复须一起保全主题段、位点、私有收件箱、数据库回执与业务证据，先在隔离副本验证。备份仅含数据库目录时不覆盖实例级 MQ。
- 保留策略会受最慢受保护组限制。关注未决位点、最早保留位点、磁盘余量、业务完成速率、死信变化和服务端错误。当前没有自动清理历史证明或自动跳过坏消息的机制。

## 设计参考

[Kafka 消费者](https://github.com/apache/kafka/blob/trunk/clients/src/main/java/org/apache/kafka/clients/consumer/KafkaConsumer.java)定义提交的下一消费位点。[CAP 接收登记](https://github.com/dotnetcore/CAP/blob/master/src/DotNetCore.CAP/Internal/IConsumerRegister.Default.cs)将接收和处理分阶段。[NATS JetStream 消费者](https://github.com/nats-io/nats-server/blob/main/server/consumer.go)维护连续确认进度。这里对原生组另加了逐条处理证明检查。
