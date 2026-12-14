# 时序写入、分区和重复点合同

T1 的默认单 Point WAL 恢复已接入 Tsdb。各字段共享一条 WAL 记录和 LSN，批写入中的不同 Point 各自提交。参见[单 Point WAL v2 合同](time-series-atomic-point-wal-v2.md)和[代码阶段验收](../audits/capability-code-stage-20261112.md)。

## 当前合同与问题

时序默认使用 Unix 毫秒、KeepAll 和全局 TTL。调用方可通过 `TsdbOptions.DuplicateTimestampPolicy` 为打开的数据库指定 KeepFirst 或 KeepLast。该策略按 series、field、timestamp 作用于当前 MemTable 及其 WAL 回放。Flush 保存当前 MemTable 的结果，跨已落盘 Segment 的重复点仍可能存在。参见[策略实现](../../src/SonnetDB.Core/Engine/DuplicateTimestampPolicy.cs)与[回归用例](../../tests/SonnetDB.Core.Tests/Engine/DuplicateTimestampPolicyTests.cs)。

时间分区和 TTL 会改变段发布和删除范围。折叠重复点会改变 COUNT、SUM、MEAN 和 LAST 的结果。变更这些默认行为前需要明确查询、升级和恢复合同。

现有全局 TTL 在生成过期计划时检查 `now - ttl` 的 `Int64` 边界。截止时间溢出会终止本轮计划，后台任务记录维护失败并继续后续轮询。墓碑和段删除只在计划生成成功后执行。 [规划器](../../src/SonnetDB.Core/Engine/Retention/RetentionPlanner.cs) · [边界回归](../../tests/SonnetDB.Core.Tests/Engine/Retention/RetentionPlannerTests.cs)

全局 TTL 按完整毫秒换算，显式 `TtlInTimestampUnits` 优先。部分过期段逐块核对已有墓碑的起点。较晚的块已被删除时，更早的补录块仍会参与过期计算。每轮每个 series 和 field 至多新增一条截止线之前的墓碑。达到墓碑预算后，继续处理整段过期的段。截止线上的点保留。见 [RetentionPlanner](../../src/SonnetDB.Core/Engine/Retention/RetentionPlanner.cs) 和[重开回归](../../tests/SonnetDB.Core.Tests/Engine/Retention/RetentionIntegrationTests.cs)。

### 只读预览保留计划

嵌入式应用调用 `db.PreviewRetention()` 查看当前策略，也可传入候选 `RetentionPolicy` 和取消令牌，在后台清理关闭时评估候选。返回 `RetentionPlan`，列出本轮截止时间、拟整段回收的段及拟新增的墓碑。预览复用实际规划器与同一墓碑预算。禁用策略或没有已发布段时返回截止值 0 和空列表。

预览按一次读快照计算，只覆盖已发布的段和已有墓碑，不主动刷盘。内存中与正在刷盘但未发布的数据不在范围内。预览不会保存策略或执行删除，实际运行时会按当时的时钟和数据重新计算。预检、预览与执行统一按整数换算 TTL。

### 只读预览分区窗口

嵌入式应用可用 `db.PreviewTimePartitions(windowWidth: 3_600_000, candidateTimestamp: 7_200_000)` 评估一小时的固定窗口。宽度为正，单位与库时间戳一致，当前为毫秒。窗口按 Unix 零点对齐并向下取整。此例中候选点属于编号 2 的闭区间 [7200000, 10799999]。边界截到 Int64 范围。负数候选只用于计算归属，`Point.Create` 的写入约束保持不变。

每个已发布段只返回一条记录。非空段给出物理时间范围、首末窗口与 `SpansWindows`，不枚举空白区间。物理范围可能包含被墓碑遮蔽的数据，不含尚未发布的内存表。若提供候选时间且存在非空段，`CandidatePrecedesPublishedMax` 表示候选点是否严格早于全库已发布最大时间戳，其他情况为 null。

默认上限 256 段，`maxSegments` 可设为 1～4096。超限时拒绝整个预览，支持取消并设五秒协作式时限。预览不会改变写入路由、物理段布局或保留规则。

## 待决事项

| 决策 | 具体问题 | 影响与候选边界 |
|---|---|---|
| T1 批次扩展 | 上层是否需要多个 Point 同成同败？ | 当前合同的恢复单位为单个多字段 Point。整批原子性需要独立定义批次预算和失败结果。旧 WAL 保留历史部分提交结果。 |
| T2 分区与保留范围 | 分区是否按 measurement 独立？首个可配置时间窗覆盖小时／天／周中的哪些值？TTL 是否允许 measurement 覆盖全局值？ | 必须先冻结时间边界、乱序／补录进入旧窗的规则、TTL 缩短／延长对已有数据的影响及旧段归属。草案没有选择默认窗，也不改变当前时间戳单位；应与 M50 精度合同协同。 |
| T3 跨段重复点 | 是否允许 measurement 单独指定策略？如何确定跨段、迟到写入和重新打开后的 FIRST/LAST 顺序？ | 需要确定持久提交序号或显式版本的来源。旧段缺少全局序号，历史顺序的推断能力有限。 |

T3 的历史段改写与新写入策略需要分别定义，对聚合结果、备份恢复和回滚的影响各自验收。

## 段内时间窗口

Server 的 `SonnetDBServer:TimeSeriesBlockWindowWidth` 和嵌入式 `TsdbOptions.SegmentWriterOptions.BlockWindowWidth` 使用当前时间戳单位（毫秒）。默认 0 关闭，负数拒绝。设为 3600000 时按 Unix 零点对齐到小时，新刷盘或合并产生的同一序列字段数据块不会跨小时。每块仍受 `MaxPointsPerBlock` 限制。同一窗口可包含多个块，不为空窗口生成块。窗口过窄会增加索引和块头成本。

一次刷盘仍原子发布一个段，段可跨越多个窗口。旧段可以直接读取，未重写的旧块保留原布局。迟到点随当前内存表刷盘，按事件时间切块，不重写旧窗口。新块的时间范围取排序后实际切片的首末时间戳。当前检查点与待发布标记只绑定一个段，多段原子发布和历史迁移须另行设计。

## 启动恢复的预检范围

打开数据库时，先检查整批刷盘标记、检查点与 WAL 覆盖情况。对拟清理的段核对文件、段头编号和压缩替换清单。后续标记损坏、证据冲突或 WAL 不足时，预检失败，保留前面尚未处理的标记与段。全部通过后按现有单段协议逐项执行。执行期间发生 I/O 故障仍需依靠逐项恢复，跨文件事务与物理多段发布另行设计。

## 设计与交付顺序

1. 确定 T2 的分区与 TTL 规则，以及 T3 的跨段顺序、配置范围和历史处理。
2. 冻结 schema／WAL／段元数据的新版本、旧端明确拒绝方式，以及旧目录迁移、备份与降级边界。分片写锁、字段编号与列式 MemTable 必须保持已选的提交及查询顺序合同。
3. 按独立交付实现分区/TTL 与跨段重复点。回归覆盖边界、非法输入、取消、提交未知、强杀重放、乱序、旧目录和恢复。
4. 只有新语义代码和恢复验证完成后，才运行有界吞吐／分配／空间放大基准。固定硬件与长稳另行记录，不由设计文档或单轮测量宣布通过。

## 验证记录

2026-11-12 至 2026-11-13 的确定性强杀覆盖独立 WAL v2 和公共 Tsdb 默认接入，命令和结果见[代码阶段审计](../audits/capability-code-stage-20261112.md)。重复点有定向回归覆盖默认与显式策略，并验证 Flush 后重开。T2、跨段和历史重写、固定硬件与生产验收仍待各自执行。
