# 单批遥测多表回执的离线核验

独立工具 `eng/SonnetDB.ReceiptRecovery` 仅适用于一个已知的 SDBR3 多表遥测批次。工具不注册 Server 路由，不访问 SonnetMQ、IoTSharp 本地账本或外部规则动作。它不能重放队列、移动组位点或确认外部业务效果。任何影响实际数据的操作都需要单独授权。

## 准备与限制

1. 限定实例、数据库、生产版本和原始批次。在停写并确认数据库进程关闭后，保留完整一致性备份，明确回滚时如何保全新增数据。保留队列、消费位点和应用账本的独立证据。不要对仍有在线 owner 的库调用工具。
2. 从受保护的应用账本中取出原始 HTTP 请求字节，保持 UTF-8 字节、字段顺序和数字拼写。复核原 UUID、SHA-256、首条队列位点和总条数。工具只读取本地文件，路径使用绝对路径。不要把请求正文放进命令行或日志。
3. 核验用独立的可写副本。复制时不得把数据库锁、WAL、回执、清单或其他可写文件硬链接到原数据库。若共享只读大段，须在隔离副本中为关库刷新和恢复准备可写空间。普通开库和关库包含 WAL 恢复、清单保存、临时文件清理和必要的最终刷新。核验模式不会主动补点、发布新回执，**会产生正常数据库恢复写入**。命令行标识只能表明操作方已确认副本来源，无法自行证明挂载是隔离副本。
4. 只接受已有非空 v2 catalog、已有 schema、段目录和编号式 WAL。发现旧 `active.SDBWAL`、待完成的发布标记或 measurement 删除意图时拒绝。本工具不承担旧库升级。打开前检查文件与回执，正式开库仍使用引擎进程内所有权和排他文件租约。
5. `--server-defaults` 表示操作者已逐项复核当前 Server 存储配置。只支持默认块窗口 0、默认编码、保留同毫秒全部值、默认 schema/SQL/回执策略、LSM 和无外置对象卷。工具不从 Server 配置文件载入选项。配置差异或无法确认时停止。可使用 `--kv-overlay-entries N` 显式传递 `Kv.MaxSnapshotOverlayEntries`，默认 100000，范围 1 至 50000000。禁止 KV 自动迁移，关闭后台压实、保留、定时刷新、KV 自动检查点和过期清理。可通过 `SONNETDB_RECOVERY_CACHE_ROOT` 指向受信任的外置[时序索引目录](segment-open-index.md)，文件身份改变会回退到原始段读取。

## 构建与核验

在仓库根目录使用相同提交的 .NET SDK 构建，输出目录为 `eng/SonnetDB.ReceiptRecovery/bin/Release/net11.0`。发布时将程序集、运行时配置、依赖清单和依赖程序集一并核对。

```powershell
dotnet build eng/SonnetDB.ReceiptRecovery/SonnetDB.ReceiptRecovery.csproj -c Release
dotnet test eng/SonnetDB.ReceiptRecovery.Tests/SonnetDB.ReceiptRecovery.Tests.csproj -c Release
```

先对离线副本核验。下列大写参数由审核过的实际值替换。首位点为该批次第一条原始消息 offset，前缀为已完整落库的连续点数。只有核验允许使用 `-1` 自动探测前缀。超时秒数为 1 至 14400，身份核对和恢复各自还受引擎预算约束。取消在文件与记录等安全边界生效，包裹进程的外层应另设硬超时并留出关库时间。

```text
dotnet SonnetDB.ReceiptRecovery.dll --offline-copy DB_COPY REQUEST_FILE BATCH_UUID SHA256 __iotsharp_ingestion_key START_OFFSET COUNT -1 7200 --server-defaults --kv-overlay-entries 300000
```

核验范围包括请求原文摘要、回执目标和校验和、1 至 640 个有效无标签点、首位点及连续摄取键 `sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:<offset>`、已有 schema、唯一序列、原毫秒的摄取键与逐字段值。仅处理未归档、无冲突且尚未标记 ACK 的全 U 回执；全 C 只允许核实完整点数。遇到重复、空洞、同毫秒混入其他来源、缺失字段、删除或替换记录、需要改变 schema 的点时应停止并独立排查。核对 `stage=inspect verified_prefix=N`、`total`、`confirmed` 和最终 `completed=true`，仅看到过程日志不能判定成功。

## 显式补写与后验

取得目标批次和确切前缀的补写授权后，确认生产进程仍处于停止状态，指定停写库和原始证据。在 `--offline` 模式下必须同时提供明确前缀与最后的 `--apply`。副本标识与写入标识互斥。禁止根据前缀估算缺失值。

```text
dotnet SonnetDB.ReceiptRecovery.dll --offline DB_ROOT REQUEST_FILE BATCH_UUID SHA256 __iotsharp_ingestion_key START_OFFSET COUNT APPROVED_PREFIX 7200 --server-defaults --kv-overlay-entries 300000 --apply
```

本次只补写原批次中确认缺失的后缀。当 `APPROVED_PREFIX=COUNT` 时无需补点。写入后同步 WAL，重新核对实际数据和原回执，再将同一个 UUID 的状态更新为全 C 并读回。关库成功后使用新的隔离副本按第一条命令核验，将 `-1` 换成 `COUNT`，要求实际前缀等于总数、`confirmed=True`。单独核对数据库、应用账本、队列消费位点和业务动作。

退出码 0 仅表示本次指定动作和关库成功，2 表示参数错误，124 表示取消或超时，1 表示其他失败。未收到完整成功结果、出现 `outcome_unknown=True`、写入阶段异常或关库诊断时，先按最新物理数据复核。已写入的点可能仍处于全 U 回执下。禁止直接重复运行原补写命令、手工改写回执或代替应用确认队列位点。
