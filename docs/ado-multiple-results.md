# ADO.NET 多语句 CommandText 与顺序结果读取

GH-Issue #496 统一嵌入式和远程 `SndbCommand.CommandText` 的多语句合同。一个命令可以按顺序包含关系 DDL、关系 DML、SELECT 和事务控制语句。两种连接模式都使用 SQL lexer 与 `SqlParser.ParseScriptWithRanges` 识别顶层边界，因此字符串、双引号标识符、行注释、块注释以及触发器体内的分号不会被错误切开。

命令开始执行前会完整预检脚本语法并冻结参数。脚本最多包含 128 条顶层语句，SQL 文本最多 1,048,576 个 UTF-8 字节。超过限制、参数缺失或后续语句语法无效时，不会执行前缀。

```csharp
using var command = connection.CreateCommand();
command.CommandText =
    "CREATE TABLE items (id INT, value STRING, PRIMARY KEY(id)); "
  + "INSERT INTO items (id, value) VALUES (1, 'first'); "
  + "SELECT id, value FROM items ORDER BY id";
using var reader = command.ExecuteReader();

// 第一组是 INSERT 的零行结果
Assert.False(reader.Read());
Assert.True(reader.NextResult());
while (reader.Read())
    Console.WriteLine($"{reader.GetInt64(0)} {reader.GetString(1)}");
```

## 参数绑定

命令启动时会复制参数值，之后修改参数集合、字节数组或向量不会影响当前脚本。

- 命名占位符先按名称匹配，名称大小写不敏感，`@name` 与 `:name` 等价。
- 命名参数找不到同名项时，按整个脚本的占位符出现序号回退到参数集合顺序。这与嵌入式 Core 的既有 `SqlParameters` 合同一致。
- `?` 始终按整个脚本的出现序号绑定。
- 已匹配的命名占位符仍占用一个全局出现序号，因此后面的缺名回退位置不会因命名占位符而重置。
- 同一个命名参数重复出现时继续使用同名参数值。缺名占位符的每次出现都按其自身序号回退。

## 结果与失败

`NextResult` 和 `NextResultAsync` 释放当前结果后切换到下一条语句。每组都会刷新 `HasRows`、行位置和列元数据。DDL 和 DML 结果组没有数据行，`FieldCount` 为 0，并在当前组的 `RecordsAffected` 中报告影响行数。

`ExecuteNonQuery` 会消费脚本中的所有结果，并返回最后一条语句结果的 `RecordsAffected`。最后一条是 SELECT 时返回 -1。`ExecuteScalar` 返回第一组第一列的值，然后继续消费后续组，因此后续语义错误仍会抛出。`CommandBehavior.SingleResult` 只执行并暴露第一条语句，脚本仍会在第一条执行前完成完整预检。

默认执行按顺序进行。没有显式脚本事务时，前面已经成功的语句会保留，失败后停止后续语句。脚本包含 `BEGIN`、`START TRANSACTION`、`SAVEPOINT`、`ROLLBACK TO`、`RELEASE`、`COMMIT` 或 `ROLLBACK` 时按轻事务规则执行，脚本结束仍有未提交事务会回滚并报错。脚本控制语句不能和 `SndbTransaction` 同时绑定。脚本没有控制语句时，可以把多条命令绑定到同一个 `SndbTransaction`，包括多条 SELECT 和关系 DML。

远程批次通过 `POST /v1/db/{db}/sql/batch` 发送，嵌入式路径使用同一批次边界和结果顺序。远程请求取消、连接断开、超时或响应损坏后，已经发送的脚本结果保持 `UNKNOWN`，客户端不会自动重发。调用方应按业务键、事务会话或审计记录对账。

`DataSet.Load` 与 `DataTable.Load` 可以装载多组文本结果。对已经声明为 STRING、但没有长度上限的列，经典 `GetSchemaTable` 的 `ColumnSize` 返回 `-1`，`GetColumnSchema().ColumnSize` 继续返回 `null`。

## ADO.NET DataAdapter 入口

`SndbDataAdapter` 是标准 `DbDataAdapter` 入口，复用 BCL 的 `Fill`、`FillSchema`、表映射、行状态和 `Update` 实现。`DataSet.Load` 属于调用方直接消费 `DbDataReader` 的入口。适配器可以直接使用查询文本与 `SndbConnection` 构造，也可以通过 `SndbProviderFactory.Instance.CreateDataAdapter()` 创建。包含多个结果组的命令会按顺序填充多个 DataTable，默认源表名后续追加数字后缀。

```csharp
using System.Data;
using SonnetDB.Data;

using var adapter = new SndbDataAdapter(
    "SELECT id, name FROM devices ORDER BY id",
    connection);
using var table = new DataTable("devices");
adapter.Fill(table);
```

适配器不会自动生成 DML 命令。调用 `Update` 前必须显式设置 `InsertCommand`、`UpdateCommand` 和 `DeleteCommand`，并为每个命令参数设置 `SourceColumn`。并发条件需要匹配原始行值时，使用 `SourceVersion=DataRowVersion.Original`。网络断开、超时或进程终止后的提交状态可能是 `UNKNOWN`，DataAdapter 不自动重试或推断提交结果。

`SonnetDB.Data` 的 ADO.NET 数据集层保持 `IsAotCompatible=false`。Native AOT 嵌入式应用的入口选择、单进程目录所有权、多进程访问和恢复范围见[嵌入式部署合同](embedded-deployment-contract.md)。
