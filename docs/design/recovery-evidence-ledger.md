# G1 恢复证据账本

一个账本记录一次执行，关联恢复场景、实际结果和本地回执。适用于 WAL 重放、提交结果未知、catalog/MANIFEST、锁、快照、取消、超时、强杀和重开等验证。

## 校验与复核

在仓库根目录使用 PowerShell 7 执行。第一条命令运行校验器自身的合同测试，第二条读取一份实际账本。

```powershell
pwsh -NoProfile -File eng/test-validate-recovery-evidence-ledger.ps1
pwsh -NoProfile -File eng/validate-recovery-evidence-ledger.ps1 -Path artifacts/g1/ledger.json
# 已有完整九模型 Core TRX 时，可先生成再校验
pwsh -NoProfile -File eng/new-recovery-evidence-ledger.ps1 -TrxPath artifacts/g1/recovery.trx
```

校验器退出码 0 表示账本结构、场景与层级状态、文件和 SHA-256 校验通过。输出会单列本次执行结果。真实失败可以写成合法的 `FAIL` 账本。自动导入器只接收完整通过的指定批次。失败、超时或缺项保留原始回执，禁止用成功子集覆盖。校验器不解释测试断言，也不验证文件签发者。发布或现场资格复核时仍需核对实际运行版本和操作。

### 可重复执行的三组回归

| `-Suite` | 项目 | 当前筛选和证据范围 |
| --- | --- | --- |
| `Reopen`（默认） | SonnetDB.Core.Tests | 每个模型一个重开场景，可开启逐项计量 |
| `Core` | SonnetDB.Core.Tests | 19 项异常路径，覆盖取消、锁超时、未知提交、索引损坏、重建和重试等不同子集 |
| `Crash` | SonnetDB.CrashTests | 每个模型一个进程强杀场景。KV、全文、向量和对象在 API 返回后强杀，再写入并二次重开 |

在 PowerShell 7 中用相同的组名筛选和导入，给每次运行分配空目录。示例以 Reopen 为例，外层命令需要有超时和进程树回收。另两组将项目和组名按表替换，省略计量环境变量和两个 `-RequireMetrics` 参数。

```powershell
$dir = Join-Path $PWD ('artifacts/g1-' + [guid]::NewGuid().ToString('N'))
$filter = & ./eng/new-recovery-evidence-ledger.ps1 -Suite Reopen -FilterOnly
$old = $env:SONNETDB_G1_MEASURE
try {
    $env:SONNETDB_G1_MEASURE = '1'
    dotnet test tests/SonnetDB.Core.Tests/SonnetDB.Core.Tests.csproj -c Release --no-restore -m:1 -nodeReuse:false --filter $filter --logger 'trx;LogFileName=recovery.trx' --results-directory $dir --blame-hang-timeout 45s
    if ($LASTEXITCODE -ne 0) { throw 'Keep the original failed TRX.' }
} finally { $env:SONNETDB_G1_MEASURE = $old }
& ./eng/new-recovery-evidence-ledger.ps1 -Suite Reopen -TrxPath "$dir/recovery.trx" -RequireMetrics
& ./eng/validate-recovery-evidence-ledger.ps1 -Path "$dir/ledger.json" -RequireMetrics
```

在重新构建前导入。导入器核对 testId、executionId、测试方法、程序集路径、机器和时间窗，并记录测试及 Core 二进制的 revision 与 SHA-256。Core 异常组还绑定 Data，Crash 组绑定 Child。相同 Git revision 可能包含不同的本地改动。交接时同时记录工作树摘要。用 `eng/test-new-recovery-fault-ledger.ps1 -ReopenTrx <路径> -CoreTrx <路径> -CrashTrx <路径>` 对三份实际回执执行导入合同测试。

### 资源计量口径

启用计量后，每个用例把 `G1-METRICS-v1` 和四个整数写入自己的 TRX 标准输出。第一项是 100 纳秒计时单位，后面三项以字节计。扫描仅限该用例的独占目录，最多 4,096 项、16 层、5 秒，遇到链接或越界时失败。

| 字段 | 逐项观察 | 账本汇总 |
| --- | --- | --- |
| `recoveryMs` | 从重开前快照完成到用例读回断言通过，包含模型初始化、查询和断言 | 各项相加，可能包含并行时段 |
| `walBytes` | 重开前目录中 `.SDBWAL` 和 `.SDBKVWAL` 的文件长度合计 | 取单项最大值 |
| `temporaryBytes` | 同一时点的 `.tmp` 文件长度合计，不能反映过程中曾出现的临时文件 | 取单项最大值 |
| `peakWorkingSetBytes` | 断言完成时测试宿主进程累计工作集高水位，可能包含同进程其他测试 | 取采样最大值 |

旧账本保留空指标。提供逐项指标时要求每一项都有完整样本并与汇总一致。严格校验 `-RequireMetrics` 还要求自动化层九个模型均重开成功，重新解析同一份已验哈希的 TRX 并逐项比对。该开关仅适用于 Reopen。Core、Crash 的空资源字段保持未知。

## 一次运行的证据层级

| 层级 | 核对范围 |
| --- | --- |
| `code` | 源码入口和恢复合同 |
| `automated` | 自动化测试或故障注入 |
| `runtime` | 独立 Server 或真实消费者 |
| `release` | 已发布的包、镜像或安装物 |
| `field` | 非现场执法项目、IoTSharp 线上 Demo、内网 IoTSharp 或其他真机的指定运行窗口 |

`environment.tier` 指定本次执行的层级。只有该层可以记录 `PASS`，其余层本次未执行时填 `NOT_RUN`。五层均使用 `PASS`、`FAIL`、`UNKNOWN`、`NOT_RUN`、`BLOCKED`。执行层状态由同一次运行的全部场景按以下顺序汇总。

1. 有失败时保留 `FAIL`。
2. 其余情况依次检查 `UNKNOWN`、`BLOCKED`、`NOT_RUN`，取第一个出现的状态。
3. 只有每个场景均通过才记录 `PASS`。

真机可以直接提供实测证据。应保留脱敏的目标身份、部署版本或镜像摘要、机器、时间窗、负载、故障动作和读回记录。服务健康检查只能证明该检查覆盖的范围。使用旧版程序的现场记录归入对应版本。

## 格式与限制

| 字段 | 校验规则 |
| --- | --- |
| `schemaVersion`、`contractVersion` | 整数 `1` 和字符串 `g1-recovery-1` |
| `sourceCommit` | 40 位非全零十六进制 Git SHA |
| `generatedUtc`、`cases[].startedUtc` | UTC 时间，后缀 `Z` 或 `+00:00`，可带 1 至 7 位小数。开始时间不得晚于账本生成时间 |
| `environment` | `name`、`tier`、`machine`、`os`、`runtime` 均为非空字符串 |
| `scope` | 1 至 100 条。每条记录模型、资源名称和 `database` 或 `instance` 恢复域 |
| `cases` | 1 至 100 条。每条包含唯一 `caseId`、`model`、`phase`、`outcome`、`startedUtc` 和非负有限 `durationMs`。阶段名含 `reopen` 且结果为 `PASS` 时要求布尔值 `reopened=true` 和 `readback=matched` |
| `artifacts` | 1 至 32 份非空本地文件，共计最多 256 MiB。每份给出 `kind`、相对账本目录的 `path` 和完整 SHA-256。路径最多 16 级，拒绝绝对路径、父目录、链接和账本自身 |
| `resourceMetrics` | `recoveryMs`、`walBytes`、`temporaryBytes`、`peakWorkingSetBytes` 均需提供。未知时填 `null`，已知时填非负有限数值 |
| `evidenceLayers` | 上述五个层级各填一个状态 |

模型 ID 使用 `timeseries`、`relational`、`kv`、`document`、`fulltext`、`vector`、`object`、`mq`、`graph`。场景与范围的模型集合必须相同。这里核对的是模型覆盖，具体资源通过用例与回执复核。账本最大 4 MiB，每个受检对象最多 64 个字段。校验器在条目间和文件哈希前后检查 30 秒执行预算。

## 单个 KV 重开场景示例

以下为格式示意。使用时需替换源码 SHA、时间和实际运行信息，把真实回执放在账本旁，并用 `Get-FileHash -Algorithm SHA256` 计算其摘要。占位符无法通过校验。

```json
{
  "schemaVersion": 1,
  "contractVersion": "g1-recovery-1",
  "sourceCommit": "<source commit>",
  "generatedUtc": "2026-12-13T00:00:02Z",
  "environment": {
    "name": "local-reopen",
    "tier": "automated",
    "machine": "runner-01",
    "os": "Windows 11",
    "runtime": ".NET 10"
  },
  "scope": [
    { "model": "kv", "resource": "keyspace:devices", "persistenceScope": "database" }
  ],
  "cases": [
    {
      "caseId": "kv-reopen",
      "model": "kv",
      "phase": "reopen",
      "outcome": "PASS",
      "startedUtc": "2026-12-13T00:00:00Z",
      "durationMs": 1200,
      "reopened": true,
      "readback": "matched"
    }
  ],
  "artifacts": [
    { "kind": "trx", "path": "recovery.trx", "sha256": "<receipt digest>" }
  ],
  "resourceMetrics": {
    "recoveryMs": null,
    "walBytes": null,
    "temporaryBytes": null,
    "peakWorkingSetBytes": null
  },
  "evidenceLayers": {
    "code": "NOT_RUN",
    "automated": "PASS",
    "runtime": "NOT_RUN",
    "release": "NOT_RUN",
    "field": "NOT_RUN"
  }
}
```

## G1 后续覆盖范围

每种模型按实际适用性核对正常提交与重开、空数据、非法输入或损坏尾部、取消、超时、提交结果未知、进程强杀、格式版本屏障、恢复后二次写入、索引和权限。单次账本可只记录其中一项。Server SonnetMQ 使用实例级恢复域，单库备份无法覆盖它。外置对象卷、身份授权和派生索引的恢复也需分别标明范围，保留独立回执。
