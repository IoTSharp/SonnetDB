# Server 实例 MQ 的离线快照与恢复

本入口处理 Server `DataRoot/.system/mq` 的整实例队列数据，复用已有 `SonnetMqStore` 快照 manifest v1。它独立于单数据库 `sndb backup`，不备份数据库目录、对象外部卷、`.system/users.json`、Token/grant、Server 配置或其它控制面文件。恢复后的数据库与身份须由各自备份或管理员配置重建；不能仅凭 MQ 文件恢复宣称九模型或整个 Server 已恢复。

## 启动重放与计时

Server 在接收流量前打开 `.system/mq`。启动日志中，`SonnetMqOpenStarted`（5910）与 `SonnetMqOpenCompleted`（5911）分别标记打开开始和成功完成。完成事件给出总耗时、目录段数和这些段打开时的文件总字节数。总耗时包含重建消费状态、打开写入流和初次保留策略检查。旧共享日志不计入目录段统计。段字节数不代表物理磁盘读量。日志不输出主题、消息或数据库名称。单库的打开时限不控制 MQ 重放。

目录段重开仍须串行检查保留的记录、重建稀疏索引和发布去重窗口，并按原顺序应用 ACK、NACK、位点重置和裁剪记录。当前源码按段固定初始长度并在完成或修复尾部之前复核。小消息使用可复用的 256 KiB 顺序窗口，连续大消息缩小预读，避免为正文分配同等大小的缓冲。主题与头部照常验证。只允许按原规则修复最后活跃段的撕裂尾部。取消重放会中止本次打开。队列文件格式、组位点及交付协议未更改。

可在仓库根目录运行以下基准。每轮在独立临时目录生成原生消息段并自动回收。先用两条消息检查流程，再生成 512,000 条 256 字节消息和 800 个累计 ACK，保留全部消息，共三个段。重开一次预热后测量五次 `SonnetMqStore.Open`，每次核对总数、生产与消费位点、待消费首条及最后一条消息。标准模式不驱逐文件缓存，结果只用于同机对照。真实冷盘、消息头分布和数百 GiB 历史需单独验证。

```powershell
dotnet run --project tests/SonnetDB.Benchmarks -c Release -- --mq-replay --smoke
dotnet run --project tests/SonnetDB.Benchmarks -c Release --no-build -- --mq-replay
```

### 2026-12-19 本机对照

Windows x64、Intel Core Ultra 9 185H、.NET SDK 11.0.101、Release、`DOTNET_PROCESSOR_COUNT=2`。两轮均基于 `9f48ac92` 的工作树，旧版已包含本轮多表回执，新版另含启动重放和时序段加载改动。本探针只调用 SonnetMQ。两次生成的段总长均为 160,820,800 字节，无消息头，全部重开核对通过。

| Core 程序集 SHA-256 前 16 位 | 预热 ms | 第 1 至 5 次重开 ms | 中位 ms |
| --- | ---: | --- | ---: |
| 原逐条定位 `8270E3142D8ACA52` | 616.08 | 712.10、417.09、506.54、473.32、399.42 | 473.32 |
| 段内顺序窗口 `1EA9CD7ED5E28871` | 108.48 | 80.16、83.77、83.82、77.62、84.03 | 83.77 |

本负载下重开中位耗时减少 82.30%。测试没有启动 Server 或打开业务数据库，无法由此推断生产实例完整冷启动耗时或各阶段占比。

## 前提与来源

以本机具有源目录读写和目标目录创建权限的运维身份执行。先停止匹配版本 Server 及其它 MQ owner，再显式添加 `--offline`；命令不替用户停止、配置或重启服务，不接受远程 URL 或数据库 Token。数据库 Write grant 不包含这些本机运维动作。

目录模式 MQ 从 `Open` 前的恢复阶段到 `Dispose` 完成持有 `sonnetmq.lock` 生命周期租约，阻止同进程或其它进程同时打开该实例，包括尚未创建消息段的空实例。锁文件不属于快照数据。**旧版本 Server 不持有这一租约，必须由操作者实际停止旧进程；新 CLI 的租约检查不能证明旧版本进程已经停止。** 单文件模式沿用其既有原生 API，本 CLI 首片只维护 Server 的目录模式。

`--server-root` 必须指向真正的 Server DataRoot，不是某个数据库目录或 MQ 叶目录。源 `.system/mq` 必须存在；命令不会建立空队列冒充备份源。所有参数要求绝对路径，拒绝目录联接/符号链接及源、目标、快照目录的相互嵌套。snapshot 输出与 restore 的新 Server DataRoot 必须不存在，不提供 `--overwrite`。

## 命令

在确认 Server 已离线后创建快照：

```powershell
sndb mq snapshot --server-root D:\SonnetDB\data --output D:\SonnetDB\mq-backups\snapshot-20261105 --offline
sndb mq inspect --snapshot D:\SonnetDB\mq-backups\snapshot-20261105
sndb mq restore --snapshot D:\SonnetDB\mq-backups\snapshot-20261105 --server-root D:\SonnetDB\restored-instance-20261105 --offline
```

恢复结果位于新 DataRoot 的 `.system/mq`，保留快照内的全部 Topic：包括多个数据库限定名称、对应死信 Topic 以及无数据库前缀的 legacy Topic。恢复不重命名或重新分配 Topic，也不通过点号猜测其归属。

数据库限定 Topic 仍由 Server/MCP 的当前数据库上下文和 grant 控制。原生实例存储可看到所有 Topic；面向数据库的 MCP/REST 只显示该数据库限定的 Topic，legacy Topic 不自动公开给任意数据库。MQ 文件的恢复不附赠读取其它数据库或写入、确认、运维权限。

每次成功调用向 stdout 输出一个 JSON 回执，包含动作、`instance-mq-only` 作用域、CLI 版本、Server/MQ 路径、manifest SHA-256、manifest 版本、创建时间、文件数量及总字节数。可以将回执保存到独立日志目录，另行记录实际 Server/CLI 源码或发行物身份及停止、启动与验收时间。回执不是 Token/用户配置备份；`inspect` 的 CLI 版本是检查工具的版本，不应冒认为原始 Server 的发行版本。

## 区分单库恢复和实例队列恢复

服务器自动打开各库后，实例级 SonnetMQ 还要重放保留的消息段。单库打开时限只约束前者。服务开始监听之前健康探针可能暂时失败，应结合启动时间、重启和 OOM 状态、进程读字节及下列阶段判断是否仍在推进。

| 启动日志 | 范围 |
| --- | --- |
| `Database open stage=begin` | 开始一次单库打开，阶段计时重置，不输出路径和库名 |
| `catalog-publications` | 读取目录、WAL 打开、处理未完成发布和段清单 |
| `segments` | 段清单选取、已发布段读取、块头核对和初始索引构建。报告活跃段数和复用数 |
| `checkpoint` | 溢写目录清理与独立 WAL 检查点核验 |
| `wal-replay` | 处理墓碑、回放 WAL 并恢复内存表 |
| `finish` | 初始化其他引擎组件并启动后台任务 |
| 事件 5910、5911 | SonnetMQ 实例开始与完成恢复。完成时输出目录段数量、文件总字节和耗时 |

压实替换清单只把本次打开成功且段号匹配的 reader 交给快照。只有路径、段号和当前长度一致才能复用。仍须校验索引 CRC、块头和字段名，未匹配的段按原路径读取，未采用的映射在孤儿清理前释放。此优化不跨重启缓存校验结果，不改变发布清单、检查点和消息段的持久化格式。大目录仍需读取大量历史文件，不能用热缓存基准推断生产冷启动时间。

## 一致性、校验和失败

原生快照在现有实例级写锁内冻结发布、ACK/NACK、offset reset、retention 和 Topic 创建，并锁住已存在的 Topic，完成文件刷盘后复制全部队列数据。消息、headers、consumer offset、retention tombstone、NACK 与死信记录都来自同一冻结点。没有另立一个快照引擎。

快照和恢复先写本次独占的随机 staging 目录，长度及 SHA-256 验证通过后才发布。非覆盖模式只可非递归删除仍为空的兼容目标目录；若并发出现文件，或原子移动遇到新目标，操作失败并保留那些文件。失败清理只针对此次生成的 staging，不能递归删除传入的外部目标。

`inspect` 与 `restore` 拒绝缺少/截断 manifest、不支持版本、不规范/越界路径、缺少文件及长度/hash 不匹配。没有成功回执时保留失败或未知状态，先核对目标和 staging；不要将整个命令盲目重跑到已有目录。进程中断可能留下未发布的 staging 与新 DataRoot 父目录，须按准确路径和任务记录人工确认其归属；命令不会自动删除它们或覆盖目标来恢复。

文件清单预检限制为 100000 个目录项、16 GiB、32 层及 30 秒，路径祖先检查限制 128 段及 5 秒。既有原生同步 `File.Copy`/SHA-256 API 没有取消令牌；此首片没有宣称可硬性中断单次慢 I/O，也没有伪造一个已生效的复制超时选项。需要由调用方给整个进程设置适合数据规模的外部期限并保留 PID/结果，取消后先对账。生产规模、慢盘、满盘、真正复制中断、物理掉电和跨平台矩阵继续单独验收。

## 验收

恢复后，按[高层客户端恢复说明](mq-high-level-client.md#中断后如何恢复)核对已登记的各组下一位点、最早保留位点、重投次数及死信来源。完全裁剪的主题也必须继续使用原有的下一发布位点。新版本按原 ACK 格式在删除旧段前保存组位点，不能自动找回旧版本已删除且没有任何剩余记录的组。日志中的主题与目录不一致将阻止重开，应保留原目录以便核查。

本次源码与本机证据见 [GH-Issue #400 核查](audits/issue-400-20261105.md)。源码测试、实际本机 CLI、跨进程 owner、真实 Kestrel/MCP、正式发行物、WorkBuddy HTTPS 宿主及生产演练分别记录，不能相互代替。
