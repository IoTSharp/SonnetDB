using System.Globalization;
using System.Numerics;
using System.Text;
using SonnetDB.Documents;
using SonnetDB.Engine;
using SonnetDB.Exceptions;
using SonnetDB.Kv;
using SonnetDB.Modbus;
using SonnetDB.Query.Functions;
using SonnetDB.Routines;
using SonnetDB.Sql.Ast;
using SonnetDB.Tables;

namespace SonnetDB.Sql.Execution;

/// <summary>
/// 关系表 MVP 的 SQL 执行辅助。表数据存放在 <see cref="TableStore"/> 的 KV-backed rowstore 中。
/// </summary>
internal static partial class TableSqlExecutor
{
    private static TableObjectName RelationName(SqlQualifiedObjectName? qualifiedName, string name)
        => qualifiedName?.ObjectName ?? new TableObjectName(name);

    private const int MaxIndexUnionBranches = 32;
    private const int MaxIndexUnionCandidates = 65_536;
    // 范围等值组只需要保存列值；主键已经包含在 Values 中，无需在 spill 文件中重复一份编码键。
    private static readonly SqlSpillCodec<TableRow> _tableRowSpillCodec = new(
        static row => row.Values as object?[] ?? row.Values.ToArray(),
        static values => new TableRow(values),
        static row => SqlSpillRowCodec.EstimateRowBytes(row.Values));
    private static readonly IReadOnlyList<string> _nameColumns =
        new List<string>(1) { "name" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _describeTableColumns =
        new List<string>(7)
        {
            "column_name", "data_type", "is_nullable", "is_primary_key", "ordinal", "column_default", "is_auto_increment"
        }.AsReadOnly();
    private static readonly IReadOnlyList<string> _showIndexColumns =
        new List<string>(4) { "index_name", "is_unique", "columns", "created_utc" }.AsReadOnly();
    private static readonly IReadOnlyList<string> _analyzeColumns =
        new List<string>(10)
        {
            "table_name", "row_count", "logical_page_count", "average_row_width",
            "sampled_rows", "sample_rate", "is_complete", "refreshed_utc", "source_sequence", "index_count"
        }.AsReadOnly();

    /// <summary>
    /// 创建关系表；带 Modbus 映射时在数据库级 schema 锁内串行提交表与绑定。
    /// </summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="statement">CREATE TABLE 语句。</param>
    /// <returns>创建或已存在的关系表 schema。</returns>
    public static TableSchema ExecuteCreateTable(Tsdb tsdb, CreateTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        statement = (CreateTableStatement)SqlNameBinder.Bind(tsdb, statement);
        SqlDateTimeOffsetContract.Validate(tsdb, statement);

        return tsdb.ExecuteSchemaMutation(() => ExecuteCreateTableLocked(tsdb, statement));
    }

    /// <summary>在数据库级 schema 锁内执行关系表创建和可选 Modbus 绑定提交。</summary>
    private static TableSchema ExecuteCreateTableLocked(Tsdb tsdb, CreateTableStatement statement)
    {
        TableObjectName objectName = RelationName(statement.QualifiedName, statement.Name);
        if (objectName.IsDefaultSchema)
            SqlExecutor.EnsureNameDoesNotBelongToView(tsdb, statement.Name, "table");

        if (statement.IfNotExists)
        {
            var existing = tsdb.Tables.Catalog.TryGet(objectName);
            if (existing is not null)
            {
                if (statement.ModbusBinding is not null
                    && tsdb.Modbus.Catalog.TryGetBinding(statement.Name) is null)
                {
                    throw new InvalidDataException(
                        $"table '{statement.Name}' 已存在但缺少 MODBUS 绑定；"
                        + "不能把 CREATE TABLE IF NOT EXISTS 视为成功，请先修复或删除该不完整表。");
                }

                return existing;
            }
        }

        var columns = new List<(string Name, TableColumnType DataType, bool IsNullable)>(statement.Columns.Count);
        var columnDefaults = new Dictionary<string, string?>(StringComparer.Ordinal);
        var autoIncrementColumns = new HashSet<string>(StringComparer.Ordinal);
        var decimalDefinitions = new Dictionary<string, (byte Precision, byte Scale)>(StringComparer.Ordinal);
        var explicitDecimalDeclarations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in statement.Columns)
        {
            var dataType = MapTableColumnType(column.DataType);
            if (dataType == TableColumnType.Decimal)
                decimalDefinitions[column.Name] = (column.DecimalPrecision, column.DecimalScale);
            if (dataType == TableColumnType.Decimal && column.HasExplicitDecimalDeclaration)
                explicitDecimalDeclarations.Add(column.Name);
            var isPrimaryKey = statement.PrimaryKey.Contains(column.Name, StringComparer.Ordinal);
            var isAutoIncrement = column.IsAutoIncrement;
            var isNullable = column.Nullability != ColumnNullability.NotNull && !isPrimaryKey && !isAutoIncrement;
            if (isAutoIncrement)
                autoIncrementColumns.Add(column.Name);
            if (column.DefaultExpression is not null)
            {
                if (column.IsRowVersion)
                    throw new InvalidOperationException("ROWVERSION 列不允许声明 DEFAULT。");
                if (column.IsAutoIncrement)
                    throw new InvalidOperationException("AUTO_INCREMENT 列不允许声明 DEFAULT。");
                var tempColumn = new TableColumn(
                    column.Name,
                    dataType,
                    IsPrimaryKey: false,
                    isNullable,
                    Ordinal: 0)
                {
                    DecimalPrecision = column.DecimalPrecision,
                    DecimalScale = column.DecimalScale,
                    HasExplicitDecimalDeclaration = column.HasExplicitDecimalDeclaration,
                    StringLength = column.StringLength,
                };
                var defaultSql = ValidateAndFormatDefault(column.DefaultExpression, tempColumn, tempColumn.HasExplicitDecimalDeclaration);
                columnDefaults.Add(column.Name, defaultSql);
            }

            columns.Add((
                column.Name,
                dataType,
                isNullable));
        }

        var foreignKeys = statement.ForeignKeyClauses
            .Select(static fk => new TableForeignKeyDefinition(
                Name: fk.Name ?? string.Empty,
                fk.Columns,
                fk.PrincipalTable,
                fk.PrincipalColumns,
                fk.OnDelete)
            {
                PrincipalSchemaName = fk.PrincipalQualifiedName?.SchemaName
                    ?? TableObjectName.DefaultSchemaName,
            })
            .ToArray();
        var rowVersionColumns = statement.Columns
            .Where(static c => c.IsRowVersion)
            .Select(static c => c.Name)
            .ToHashSet(StringComparer.Ordinal);
        var checkConstraints = statement.CheckConstraintClauses
            .Select(static constraint => new TableCheckConstraintDefinition(
                constraint.Name ?? string.Empty,
                constraint.ExpressionSql))
            .ToArray();
        var schema = TableSchema.CreateWithDefaults(
            statement.Name,
            columns,
            statement.PrimaryKey,
            indexes: null,
            foreignKeys: foreignKeys,
            rowVersionColumns: rowVersionColumns,
            createdAtUtcTicks: 0,
            checkConstraints: checkConstraints,
            columnDefaults: columnDefaults,
            autoIncrementColumns: autoIncrementColumns,
            decimalDefinitions: decimalDefinitions,
            explicitDecimalDeclarations: explicitDecimalDeclarations)
            .WithObjectName(objectName);
        if (statement.PrimaryKeyConstraintName is not null)
            schema = schema.WithPrimaryKeyConstraintName(statement.PrimaryKeyConstraintName);
        foreach (var column in statement.Columns)
            if (column.StringLength is { } length)
                schema = schema.WithColumnLength(column.Name, length);
        ModbusTableBinding? modbusBinding = ModbusSqlExecutor.ResolveTableBinding(tsdb, statement, schema);
        tsdb.Tables.Create(schema);
        if (modbusBinding is null)
            return schema;

        try
        {
            // 两份独立 catalog 按“先表、后绑定”发布；绑定落盘失败时撤销刚创建的表。
            tsdb.Modbus.CreateBinding(modbusBinding);
        }
        catch (Exception bindingException)
        {
            try
            {
                _ = tsdb.Tables.Drop(schema.ObjectName);
            }
            catch (Exception rollbackException)
            {
                throw new InvalidOperationException(
                    $"table '{schema.Name}' 的 MODBUS 绑定创建失败，且关系表回滚失败。",
                    new AggregateException(bindingException, rollbackException));
            }

            throw;
        }

        return schema;
    }

    public static TableIndex ExecuteCreateIndex(Tsdb tsdb, CreateTableIndexStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        TableObjectName objectName = RelationName(statement.TableQualifiedName, statement.TableName);
        var schema = tsdb.Tables.Catalog.TryGet(objectName)
            ?? throw new InvalidOperationException($"table '{statement.TableName}' 不存在。");
        if (statement.IfNotExists && schema.TryGetIndex(statement.IndexName) is { } existing)
            return existing;

        return tsdb.Tables.CreateIndex(
            objectName,
            new TableIndexDefinition(statement.IndexName, statement.Columns, statement.IsUnique) { Descending = statement.Descending, IncludedColumns = statement.IncludedColumns });
    }

    /// <summary>
    /// 推进普通非唯一关系表的在线索引构建；未完成时只保存断点并返回 pending，不能把半成品发布给查询规划器。
    /// </summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="statement">带 ONLINE 修饰的 CREATE INDEX 语句。</param>
    /// <returns>在线构建的有界进度结果。</returns>
    public static RowsAffectedExecutionResult ExecuteCreateIndexOnline(Tsdb tsdb, CreateTableIndexStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        if (statement.IsUnique || statement.DocumentOptions is not null
            || statement.Columns.Any(static column => column.StartsWith('$')))
        {
            throw new NotSupportedException(
                "ONLINE 目前仅支持普通非唯一关系表索引，不支持 UNIQUE、JSON path、SPARSE、TTL 或 partial 选项。");
        }

        var definition = new TableIndexDefinition(statement.IndexName, statement.Columns, IsUnique: false) { Descending = statement.Descending, IncludedColumns = statement.IncludedColumns };
        var progress = tsdb.Tables.CreateIndexOnline(
            RelationName(statement.TableQualifiedName, statement.TableName),
            definition,
            SqlQueryResources.Current?.CancellationToken ?? default);
        return new RowsAffectedExecutionResult(
            statement.TableName,
            progress.Completed ? 1 : 0,
            progress.Completed ? "create_index_online_complete" : "create_index_online_pending");
    }

    public static TableIndex ExecuteCreateJsonPathIndex(Tsdb tsdb, CreateTableJsonPathIndexStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        var schema = tsdb.Tables.Catalog.TryGet(statement.TableName)
            ?? throw new InvalidOperationException($"table '{statement.TableName}' 不存在。");
        if (statement.IfNotExists && schema.TryGetIndex(statement.IndexName) is { } existing)
            return existing;

        var column = schema.TryGetColumn(statement.JsonColumnName)
            ?? throw new InvalidOperationException($"table '{statement.TableName}' 中不存在列 '{statement.JsonColumnName}'。");
        if (column.DataType != TableColumnType.Json)
            throw new InvalidOperationException($"JSON path 索引列 '{statement.JsonColumnName}' 必须是 JSON 类型。");

        var path = JsonPath.Parse(statement.Path);
        return tsdb.Tables.CreateIndex(
            statement.TableName,
            new TableIndexDefinition(statement.IndexName, [statement.JsonColumnName], IsUnique: false, JsonPath: path.Text));
    }

    public static RowsAffectedExecutionResult ExecuteDropTable(Tsdb tsdb, DropTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.Name, "DROP TABLE");

        bool removed = tsdb.Tables.Drop(RelationName(statement.QualifiedName, statement.Name));
        if (!removed && !statement.IfExists)
            throw new InvalidOperationException($"table '{statement.Name}' 不存在。");

        return new RowsAffectedExecutionResult(statement.Name, removed ? 1 : 0, "drop_table");
    }

    public static RowsAffectedExecutionResult ExecuteDropIndex(Tsdb tsdb, DropTableIndexStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        bool removed = tsdb.Tables.DropIndex(
            RelationName(statement.TableQualifiedName, statement.TableName), statement.IndexName);
        return new RowsAffectedExecutionResult(statement.TableName, removed ? 1 : 0, "drop_index");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableAddColumn(Tsdb tsdb, AlterTableAddColumnStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");

        var dataType = MapTableColumnType(statement.DataType);
        var isNullable = statement.Nullability != ColumnNullability.NotNull
            && !statement.IsRowVersion && !statement.IsAutoIncrement;
        object? defaultValue = null;
        string? defaultExpressionSql = null;
        if (SqlSequenceRuntime.Contains(statement.DefaultExpression))
            throw SqlSequenceRuntime.Invalid("ALTER TABLE ADD COLUMN 暂不支持序列 DEFAULT 回填；先添加列，再设置 DEFAULT。");
        if (statement.DefaultExpression is not null)
        {
            var tempColumn = new TableColumn(statement.ColumnName, dataType, IsPrimaryKey: false, isNullable, Ordinal: 0)
            {
                DecimalPrecision = dataType == TableColumnType.Decimal ? statement.DecimalPrecision ?? 38 : (byte)0,
                DecimalScale = dataType == TableColumnType.Decimal ? statement.DecimalScale ?? 28 : (byte)0,
                HasExplicitDecimalDeclaration = dataType == TableColumnType.Decimal && statement.DecimalPrecision is not null,
                StringLength = statement.StringLength,
            };
            defaultValue = EvaluateAndConvertSchemaDefault(statement.DefaultExpression, tempColumn);
            StringLengthValidator.Validate(tempColumn, defaultValue, statement.TableName);
            if (statement.DecimalPrecision is not null && defaultValue is decimal decimalDefault)
                DecimalDeclarationValidator.Validate(decimalDefault, tempColumn.DecimalPrecision, tempColumn.DecimalScale, tempColumn.Name);
            if (!isNullable && defaultValue is null)
                throw new InvalidOperationException($"NOT NULL 列 '{tempColumn.Name}' 的 DEFAULT 不能是 NULL。");
            defaultExpressionSql = SqlExpressionFormatter.Format(statement.DefaultExpression);
        }
        else if (!isNullable && !statement.IsRowVersion && !statement.IsAutoIncrement)
        {
            throw new InvalidOperationException("ALTER TABLE ADD COLUMN 添加 NOT NULL 列时必须提供 DEFAULT。");
        }

        tsdb.Tables.AlterTableAddColumn(
            statement.TableName,
            statement.ColumnName,
            dataType,
            isNullable,
            defaultValue,
            defaultExpressionSql,
            statement.IsRowVersion,
            statement.IsAutoIncrement,
            statement.DecimalPrecision,
            statement.DecimalScale,
            statement.StringLength);
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_add_column");
    }

    /// <summary>设置或清除持久化关系表或列注释。</summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="statement">已绑定名称的注释语句。</param>
    /// <returns>注释变更结果。</returns>
    public static RowsAffectedExecutionResult ExecuteComment(Tsdb tsdb, CommentOnTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        tsdb.Tables.SetComment(statement.TableName, statement.ColumnName, statement.Comment);
        return new RowsAffectedExecutionResult(statement.TableName, 1, "comment");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTablePrimaryKey(
        Tsdb tsdb,
        AlterTableAlterPrimaryKeyStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");
        tsdb.Tables.AlterTablePrimaryKey(
            statement.TableName, statement.Columns, statement.ConstraintName);
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_alter_primary_key");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableAlterColumn(
        Tsdb tsdb,
        AlterTableAlterColumnStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");

        var schema = tsdb.Tables.Catalog.TryGet(statement.TableName)
            ?? throw new InvalidOperationException($"table '{statement.TableName}' 不存在。");
        var currentColumn = schema.TryGetColumn(statement.ColumnName)
            ?? throw new InvalidOperationException(
                $"table '{statement.TableName}' 中不存在列 '{statement.ColumnName}'。");
        if (currentColumn.IsRowVersion)
        {
            throw new InvalidOperationException(
                "ALTER TABLE ALTER COLUMN 当前不支持修改 ROWVERSION 列定义。");
        }

        var targetType = statement.DataType is null
            ? currentColumn.DataType
            : MapTableColumnType(statement.DataType.Value);
        var targetNullable = statement.Nullability switch
        {
            ColumnNullability.Unspecified => currentColumn.IsNullable,
            ColumnNullability.Nullable => true,
            ColumnNullability.NotNull => false,
            _ => throw new ArgumentOutOfRangeException(nameof(statement)),
        };
        var targetColumn = currentColumn with
        {
            DataType = targetType,
            IsNullable = targetNullable,
            StringLength = targetType != TableColumnType.String ? null
                : statement.DataType is null ? currentColumn.StringLength : statement.StringLength,
            DecimalPrecision = targetType != TableColumnType.Decimal ? (byte)0
                : statement.DataType is null ? currentColumn.DecimalPrecision : statement.DecimalPrecision ?? 38,
            DecimalScale = targetType != TableColumnType.Decimal ? (byte)0
                : statement.DataType is null ? currentColumn.DecimalScale : statement.DecimalScale ?? 28,
            HasExplicitDecimalDeclaration = targetType == TableColumnType.Decimal
                && (statement.DataType is null ? currentColumn.HasExplicitDecimalDeclaration : statement.DecimalPrecision is not null),
        };
        bool validateDecimalDefault = targetColumn.HasExplicitDecimalDeclaration;

        string? targetDefaultSql = statement.DefaultAction switch
        {
            ColumnDefaultAction.Unchanged => currentColumn.DefaultExpressionSql,
            ColumnDefaultAction.Drop => null,
            ColumnDefaultAction.Set when statement.DefaultExpression is not null =>
                ValidateAndFormatDefault(statement.DefaultExpression, targetColumn, validateDecimalDefault),
            ColumnDefaultAction.Set => throw new InvalidOperationException("ALTER COLUMN SET DEFAULT 缺少默认表达式。"),
            _ => throw new ArgumentOutOfRangeException(nameof(statement)),
        };

        if (statement.DefaultAction == ColumnDefaultAction.Unchanged
            && targetDefaultSql is not null)
        {
            var parsedDefault = SqlParser.ParsePredicate(targetDefaultSql);
            var defaultValue = SqlSequenceRuntime.ValidateDefault(parsedDefault, targetColumn)
                ? 0L : EvaluateAndConvertSchemaDefault(parsedDefault, targetColumn);
            StringLengthValidator.Validate(targetColumn, defaultValue, statement.TableName);
            if (validateDecimalDefault && defaultValue is decimal decimalDefault)
                DecimalDeclarationValidator.Validate(decimalDefault, targetColumn.DecimalPrecision, targetColumn.DecimalScale, targetColumn.Name);
        }

        if (!targetNullable && targetDefaultSql is not null)
        {
            var parsedDefault = SqlParser.ParsePredicate(targetDefaultSql);
            var defaultValue = SqlSequenceRuntime.ValidateDefault(parsedDefault, targetColumn)
                ? 0L : EvaluateAndConvertSchemaDefault(parsedDefault, targetColumn);
            if (defaultValue is null)
            {
                throw new InvalidOperationException(
                    $"NOT NULL 列 '{statement.ColumnName}' 的 DEFAULT 不能是 NULL。");
            }
        }

        tsdb.Tables.AlterTableAlterColumn(
            statement.TableName,
            statement.ColumnName,
            targetType,
            targetNullable,
            targetDefaultSql,
            value => ConvertTableValueForSchemaChange(value, targetColumn),
            targetType == TableColumnType.Decimal ? targetColumn.DecimalPrecision : null,
            targetType == TableColumnType.Decimal ? targetColumn.DecimalScale : null,
            statement.DecimalPrecision is null ? null : (_, values) =>
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (values[targetColumn.Ordinal] is { } value)
                    DecimalDeclarationValidator.Validate(
                        DecimalDeclarationValidator.ConvertExact(value, targetColumn.Name),
                        targetColumn.DecimalPrecision, targetColumn.DecimalScale, targetColumn.Name);
            }, hasExplicitDecimalDeclaration: targetColumn.HasExplicitDecimalDeclaration,
            stringLength: targetColumn.StringLength, changeStringLength: statement.DataType is not null);
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_alter_column");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableAddForeignKey(Tsdb tsdb, AlterTableAddForeignKeyStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");

        tsdb.Tables.AddForeignKey(
            statement.TableName,
            new TableForeignKeyDefinition(
                statement.ConstraintName ?? string.Empty,
                statement.Columns,
                statement.PrincipalTable,
                statement.PrincipalColumns,
                statement.OnDelete));
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_add_foreign_key");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableAddCheckConstraint(
        Tsdb tsdb,
        AlterTableAddCheckConstraintStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");

        tsdb.Tables.AddCheckConstraint(
            statement.TableName,
            new TableCheckConstraintDefinition(
                statement.ConstraintName ?? string.Empty,
                statement.ExpressionSql));
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_add_check_constraint");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableDropColumn(Tsdb tsdb, AlterTableDropColumnStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");

        if (statement.IfExists)
        {
            var schema = tsdb.Tables.Catalog.TryGet(statement.TableName)
                ?? throw new InvalidOperationException($"table '{statement.TableName}' 不存在。");
            if (schema.TryGetColumn(statement.ColumnName) is null)
                return new RowsAffectedExecutionResult(statement.TableName, 0, "alter_table_drop_column");
        }

        tsdb.Tables.AlterTableDropColumn(statement.TableName, statement.ColumnName);
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_drop_column");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableDropConstraint(Tsdb tsdb, AlterTableDropConstraintStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");

        TableObjectName objectName = RelationName(statement.QualifiedName, statement.TableName);
        bool removed = tsdb.Tables.DropConstraint(objectName, statement.ConstraintName);
        return new RowsAffectedExecutionResult(statement.TableName, removed ? 1 : 0, "alter_table_drop_constraint");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableRenameColumn(Tsdb tsdb, AlterTableRenameColumnStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.TableName, "ALTER TABLE");

        tsdb.Tables.AlterTableRenameColumn(statement.TableName, statement.OldColumnName, statement.NewColumnName);
        return new RowsAffectedExecutionResult(statement.TableName, 1, "alter_table_rename_column");
    }

    public static RowsAffectedExecutionResult ExecuteAlterTableRenameTable(Tsdb tsdb, AlterTableRenameTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        SqlExecutor.EnsureNoViewDependents(tsdb, statement.OldTableName, "ALTER TABLE RENAME");

        tsdb.Tables.RenameTable(statement.OldTableName, statement.NewTableName);
        return new RowsAffectedExecutionResult(statement.NewTableName, 1, "alter_table_rename_table");
    }

    public static InsertExecutionResult ExecuteInsert(Tsdb tsdb, InsertStatement statement, TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);
        statement = (InsertStatement)SqlNameBinder.Bind(tsdb, statement);
        SqlDateTimeOffsetContract.Validate(tsdb, statement);

        var bindings = BindInsertColumns(statement, schema);
        var defaults = BindInsertDefaults(schema, bindings);
        var returningColumns = BindReturningColumns(statement, schema);

        var valuesRows = new List<object?[]>(statement.Rows.Count);
        foreach (var row in statement.Rows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var values = new object?[schema.Columns.Count];
            for (int i = 0; i < bindings.Length; i++)
            {
                var column = bindings[i];
                values[column.Ordinal] = ConvertInsertValue(row[i], column, schema);
            }

            ApplyInsertDefaults(defaults, values);
            ApplyInsertRowVersion(schema, values);
            ValidateRequiredColumns(schema, values);
            valuesRows.Add(values);
        }

        if (statement.OnConflict is not null)
        {
            if (statement.Query is not null || statement.IsDefaultValues && statement.Rows.Count == 0)
                throw new InvalidOperationException("ON CONFLICT 当前仅支持 VALUES 形式的关系表 INSERT。");

            if (statement.OnConflict.Action == SqlOnConflictAction.DoSelect && returningColumns.Length == 0)
                throw new InvalidOperationException("ON CONFLICT DO SELECT 必须指定 RETURNING。");
            if (statement.OnConflict.Action == SqlOnConflictAction.DoSelect
                && statement.OnConflict.TargetColumns.Count == 0)
                throw new InvalidOperationException("ON CONFLICT DO SELECT 必须指定主键或唯一索引目标列。");

            ValidateConflictTarget(schema, statement.OnConflict.TargetColumns);

            // 冲突检测前先分配数据库生成键；即使跳过冲突行，序列也保持单调递增。
            if (schema.AutoIncrementColumn is not null)
                tsdb.Tables.Open(schema.ObjectName).ApplyAutoIncrement(valuesRows);

            return tsdb.Tables.ExecuteLocked(() =>
                ExecuteInsertOnConflict(tsdb, schema, statement.OnConflict, valuesRows, returningColumns));
        }

        foreach (object?[] values in valuesRows)
            SqlRowRetentionBudget.RetainForExecution(values);
        var mutations = valuesRows
            .Select(static values => new TableRowMutation(PrimaryKeyValues: null, values))
            .ToList();

        int inserted = tsdb.Tables.ApplySqlInsert(schema, mutations, tsdb.Routines,
            returningColumns.Length != 0, out var finalRowsByTable);
        if (returningColumns.Length == 0)
            return new InsertExecutionResult(schema.Name, inserted);

        if (!finalRowsByTable.TryGetValue(schema.ObjectName, out var finalRows))
            throw new InvalidOperationException($"table '{schema.Name}' 的 INSERT 提交结果缺少最终行。");

        var insertedRows = finalRows
            .Select(static row => row.Values.ToArray())
            .ToArray();
        return CreateInsertResult(schema.Name, inserted, returningColumns, insertedRows);
    }

    private static InsertExecutionResult ExecuteInsertOnConflict(
        Tsdb tsdb,
        TableSchema schema,
        SqlOnConflictClause clause,
        IReadOnlyList<object?[]> valuesRows,
        IReadOnlyList<TableColumn> returningColumns)
    {
        ValidateConflictTarget(schema, clause.TargetColumns);
        var store = tsdb.Tables.Open(schema.ObjectName);
        var primary = LoadPrimaryConflicts(store, schema, clause, valuesRows, []);
        List<TableRow> visibleRows = primary is null ? store.Scan().ToList() : [];
        var assignments = clause.Action == SqlOnConflictAction.DoUpdate
            ? BindConflictAssignments(clause, schema)
            : [];
        ValidateConflictUpdateWhere(clause, schema);
        ValidateConflictSelectWhere(clause, schema);
        _ = AcquireDoSelectLocks(tsdb, store, schema, clause, valuesRows, visibleRows, transaction: null);
        var seenDoUpdatePrimaryKeys = clause.Action == SqlOnConflictAction.DoUpdate
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;
        var mutations = new List<TableRowMutation>(valuesRows.Count);
        var returningRows = new List<object?[]>(valuesRows.Count);
        foreach (var values in valuesRows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var conflict = primary is null
                ? FindConflictRow(schema, clause.TargetColumns, values, visibleRows)
                : primary.Find(values);
            if (conflict is null)
            {
                if (seenDoUpdatePrimaryKeys is not null)
                {
                    EnsureUniqueDoUpdateTarget(
                        seenDoUpdatePrimaryKeys,
                        TableKeyCodec.EncodePrimaryKey(schema, values));
                }
                ValidateRequiredColumns(schema, values);
                SqlRowRetentionBudget.RetainForExecution(values);
                var insertedValues = values.ToArray();
                mutations.Add(new TableRowMutation(PrimaryKeyValues: null, insertedValues));
                var insertedRow = new TableRow(insertedValues, TableKeyCodec.EncodePrimaryKey(schema, insertedValues));
                if (primary is null)
                    visibleRows.Add(insertedRow);
                else
                    primary.Set(values, insertedRow);
                returningRows.Add(insertedValues);
                continue;
            }

            if (clause.Action == SqlOnConflictAction.DoNothing)
                continue;

            if (clause.Action == SqlOnConflictAction.DoSelect)
            {
                if (ConflictSelectWhereMatches(clause, schema, conflict, values))
                {
                    SqlRowRetentionBudget.RetainForExecution(conflict.Values);
                    returningRows.Add(conflict.Values.ToArray());
                }
                continue;
            }

            if (!ConflictUpdateWhereMatches(clause, schema, conflict, values))
                continue;

            EnsureUniqueDoUpdateTarget(seenDoUpdatePrimaryKeys, conflict.PrimaryKey.Span);
            var updatedValues = BuildConflictUpdateValues(
                schema,
                conflict,
                values,
                assignments);
            var expectedRowVersion = ExtractRowVersion(schema, conflict.Values);
            ApplyUpdateRowVersion(schema, updatedValues, expectedRowVersion);
            ValidateRequiredColumns(schema, updatedValues);
            SqlRowRetentionBudget.RetainForExecution(updatedValues);
            mutations.Add(new TableRowMutation(
                ExtractPrimaryKeyValues(schema, conflict.Values),
                updatedValues,
                expectedRowVersion)
            {
                ExpectedRowState = TableRowCodec.Encode(schema, conflict.Values),
            });
            var updatedRow = new TableRow(updatedValues, conflict.PrimaryKey);
            if (primary is null)
                visibleRows[visibleRows.IndexOf(conflict)] = updatedRow;
            else
                primary.Set(values, updatedRow);
            returningRows.Add(updatedValues);
        }

        if (mutations.Count == 0)
            return CreateInsertResult(
                schema.Name,
                clause.Action == SqlOnConflictAction.DoSelect ? returningRows.Count : 0,
                returningColumns,
                returningRows);

        int inserted = tsdb.Tables.ApplyTransaction(
            new Dictionary<TableObjectName, IReadOnlyList<TableRowMutation>>(TableObjectName.ExactComparer)
            {
                [schema.ObjectName] = mutations,
            });
        return CreateInsertResult(
            schema.Name,
            clause.Action == SqlOnConflictAction.DoSelect ? returningRows.Count : inserted,
            returningColumns,
            returningRows);
    }

    private static BoundAssignment[] BindConflictAssignments(
        SqlOnConflictClause clause,
        TableSchema schema)
    {
        if (clause.Action != SqlOnConflictAction.DoUpdate)
        {
            if (clause.UpdateAssignments.Count != 0)
                throw new InvalidOperationException("ON CONFLICT DO NOTHING 不允许 SET 赋值。");
            return [];
        }

        if (clause.UpdateAssignments.Count == 0)
            throw new InvalidOperationException("ON CONFLICT DO UPDATE 至少需要一项 SET 赋值。");

        var assignments = new List<BoundAssignment>(clause.UpdateAssignments.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assignment in clause.UpdateAssignments)
        {
            if (!seen.Add(assignment.ColumnName))
                throw new InvalidOperationException(
                    $"ON CONFLICT DO UPDATE SET 中列 '{assignment.ColumnName}' 重复。");

            var column = schema.TryGetColumn(assignment.ColumnName)
                ?? throw new InvalidOperationException(
                    $"table '{schema.Name}' 中不存在列 '{assignment.ColumnName}'。");
            if (column.IsPrimaryKey)
                throw new InvalidOperationException("ON CONFLICT DO UPDATE 不支持更新 PRIMARY KEY 列。");
            if (column.IsRowVersion)
                throw new InvalidOperationException(
                    $"ROWVERSION 列 '{column.Name}' 由数据库自动维护，不允许显式赋值。");
            if (column.IsAutoIncrement)
                throw new InvalidOperationException(
                    $"AUTO_INCREMENT 列 '{column.Name}' 由数据库自动维护，不允许显式赋值。");

            if (assignment.Value is not DefaultValueExpression)
            {
                ValidateConflictExpressionQualifiers(assignment.Value, schema, "ON CONFLICT DO UPDATE SET");
                ValidateTableValueExpression(assignment.Value, schema, "ON CONFLICT DO UPDATE SET");
            }

            assignments.Add(new BoundAssignment(
                column,
                assignment.Value,
                UsesDefault: assignment.Value is DefaultValueExpression));
        }

        return [.. assignments];
    }

    private static void ValidateConflictUpdateWhere(SqlOnConflictClause clause, TableSchema schema)
    {
        if (clause.UpdateWhere is not { } where)
            return;
        if (clause.Action != SqlOnConflictAction.DoUpdate)
            throw new InvalidOperationException("ON CONFLICT DO NOTHING 不允许 WHERE 条件。");
        ValidateConflictExpressionQualifiers(where, schema, "ON CONFLICT DO UPDATE");
        ValidateTablePredicate(where, schema, "ON CONFLICT DO UPDATE WHERE");
    }

    private static void ValidateConflictSelectWhere(SqlOnConflictClause clause, TableSchema schema)
    {
        if (clause.Action != SqlOnConflictAction.DoSelect)
        {
            if (clause.SelectWhere is not null || clause.SelectForUpdate)
                throw new InvalidOperationException("ON CONFLICT DO NOTHING/DO UPDATE 不允许 DO SELECT 修饰词。");
            return;
        }

        if (clause.SelectWhere is not { } where)
            return;
        ValidateConflictExpressionQualifiers(where, schema, "ON CONFLICT DO SELECT");
        ValidateTablePredicate(where, schema, "ON CONFLICT DO SELECT WHERE");
    }

    private static bool ConflictUpdateWhereMatches(
        SqlOnConflictClause clause,
        TableSchema schema,
        TableRow conflict,
        object?[] excludedValues)
        => clause.UpdateWhere is null
            || EvaluateWhere(
                BindExcludedReferences(clause.UpdateWhere, schema, excludedValues),
                schema,
                conflict.Values);

    private static bool ConflictSelectWhereMatches(
        SqlOnConflictClause clause,
        TableSchema schema,
        TableRow conflict,
        object?[] excludedValues)
        => clause.SelectWhere is null
            || EvaluateWhere(
                BindExcludedReferences(clause.SelectWhere, schema, excludedValues),
                schema,
                conflict.Values);

    private static TableRowLockManager.Lease? AcquireDoSelectLocks(
        Tsdb tsdb,
        TableStore store,
        TableSchema schema,
        SqlOnConflictClause clause,
        IReadOnlyList<object?[]> valuesRows,
        IReadOnlyList<TableRow> visibleRows,
        SqlTransactionContext? transaction)
    {
        if (!clause.SelectForUpdate)
            return null;

        var options = RoutineExecutionContext.Current?.Options ?? SqlExecutionOptions.Default;
        if (!options.CanWrite)
            throw new SqlRowLockException("forbidden", "ON CONFLICT DO SELECT FOR UPDATE 需要数据库写权限。");

        var initialKeys = visibleRows
            .Select(static row => Convert.ToHexString(row.PrimaryKey.Span))
            .ToHashSet(StringComparer.Ordinal);
        var simulatedRows = visibleRows.ToList();
        var conflictRows = new List<TableRow>();
        var conflictKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var values in valuesRows)
        {
            TableRow? conflict = FindConflictRow(schema, clause.TargetColumns, values, simulatedRows);
            if (conflict is null)
            {
                simulatedRows.Add(new TableRow(
                    values,
                    TableKeyCodec.EncodePrimaryKey(schema, values)));
                continue;
            }

            string key = Convert.ToHexString(conflict.PrimaryKey.Span);
            if (initialKeys.Contains(key) && conflictKeys.Add(key))
                conflictRows.Add(conflict);
        }

        if (conflictRows.Count == 0)
            return null;

        var resources = conflictRows
            .Select(row => TableRowLockManager.Resource.Row(store.RowLockIdentity, row.PrimaryKey.Span))
            .ToArray();
        if (transaction is null)
        {
            TableLockOperation.Require(tsdb.Tables.RowLocks, resources, retain: true);
            return null;
        }

        var owner = transaction.GetRowLockOwner(tsdb.Tables.RowLocks);
        TimeSpan timeout = TimeSpan.FromMilliseconds(options.TransactionCommitTimeoutMilliseconds);
        return tsdb.Tables.RowLocks.Acquire(
            owner,
            resources,
            noWait: false,
            timeout,
            options.CancellationToken);
    }

    private static object?[] BuildConflictUpdateValues(
        TableSchema schema,
        TableRow conflict,
        object?[] excludedValues,
        IReadOnlyList<BoundAssignment> assignments)
    {
        var updatedValues = conflict.Values.ToArray();
        foreach (var assignment in assignments)
        {
            var expression = BindExcludedReferences(assignment.Value, schema, excludedValues);
            updatedValues[assignment.Column.Ordinal] = EvaluateAssignment(
                assignment with { Value = expression },
                schema,
                conflict.Values);
        }

        return updatedValues;
    }

    private static SqlExpression BindExcludedReferences(
        SqlExpression expression,
        TableSchema schema,
        IReadOnlyList<object?> excludedValues)
        => expression switch
        {
            IdentifierExpression identifier
                when string.Equals(identifier.Qualifier, "excluded", StringComparison.Ordinal)
                    => new MaterializedSubqueryValueExpression(
                        excludedValues[(schema.TryGetColumn(identifier.Name)
                            ?? throw new InvalidOperationException(
                                $"ON CONFLICT DO UPDATE 引用了未知列 '{identifier.Name}'。"))
                            .Ordinal]),
            CastExpression cast => cast with
            {
                Operand = BindExcludedReferences(cast.Operand, schema, excludedValues),
            },
            UnaryExpression unary => unary with
            {
                Operand = BindExcludedReferences(unary.Operand, schema, excludedValues),
            },
            BinaryExpression binary => binary with
            {
                Left = BindExcludedReferences(binary.Left, schema, excludedValues),
                Right = BindExcludedReferences(binary.Right, schema, excludedValues),
            },
            IsNullExpression isNull => isNull with
            {
                Operand = BindExcludedReferences(isNull.Operand, schema, excludedValues),
            },
            InExpression @in => @in with
            {
                Value = BindExcludedReferences(@in.Value, schema, excludedValues),
                Values = @in.Values
                    .Select(value => BindExcludedReferences(value, schema, excludedValues))
                    .ToArray(),
            },
            CaseExpression @case => @case with
            {
                WhenClauses = @case.WhenClauses
                    .Select(clause => clause with
                    {
                        Condition = BindExcludedReferences(clause.Condition, schema, excludedValues),
                        Result = BindExcludedReferences(clause.Result, schema, excludedValues),
                    })
                    .ToArray(),
                Else = @case.Else is null
                    ? null
                    : BindExcludedReferences(@case.Else, schema, excludedValues),
            },
            FunctionCallExpression function => function with
            {
                Arguments = function.Arguments
                    .Select(argument => BindExcludedReferences(argument, schema, excludedValues))
                    .ToArray(),
            },
            NamedArgumentExpression named => named with
            {
                Value = BindExcludedReferences(named.Value, schema, excludedValues),
            },
            _ => expression,
        };

    private static void ValidateConflictExpressionQualifiers(
        SqlExpression expression,
        TableSchema schema,
        string operation)
    {
        foreach (var identifier in EnumerateConflictIdentifiers(expression))
        {
            if (identifier.Qualifier is not null
                && !string.Equals(identifier.Qualifier, "excluded", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{operation} 只允许无限定目标列或 excluded.column，实际为 '{identifier.Qualifier}.{identifier.Name}'。");
            }

            _ = schema.TryGetColumn(identifier.Name)
                ?? throw new InvalidOperationException(
                    $"{operation} 引用了未知列 '{identifier.Name}'。");
        }
    }

    private static IEnumerable<IdentifierExpression> EnumerateConflictIdentifiers(SqlExpression expression)
    {
        switch (expression)
        {
            case IdentifierExpression identifier:
                yield return identifier;
                yield break;
            case CastExpression cast:
                foreach (var identifier in EnumerateConflictIdentifiers(cast.Operand))
                    yield return identifier;
                yield break;
            case UnaryExpression unary:
                foreach (var identifier in EnumerateConflictIdentifiers(unary.Operand))
                    yield return identifier;
                yield break;
            case BinaryExpression binary:
                foreach (var identifier in EnumerateConflictIdentifiers(binary.Left))
                    yield return identifier;
                foreach (var identifier in EnumerateConflictIdentifiers(binary.Right))
                    yield return identifier;
                yield break;
            case IsNullExpression isNull:
                foreach (var identifier in EnumerateConflictIdentifiers(isNull.Operand))
                    yield return identifier;
                yield break;
            case InExpression @in:
                foreach (var identifier in EnumerateConflictIdentifiers(@in.Value))
                    yield return identifier;
                foreach (var value in @in.Values)
                    foreach (var identifier in EnumerateConflictIdentifiers(value))
                        yield return identifier;
                yield break;
            case CaseExpression @case:
                foreach (var clause in @case.WhenClauses)
                {
                    foreach (var identifier in EnumerateConflictIdentifiers(clause.Condition))
                        yield return identifier;
                    foreach (var identifier in EnumerateConflictIdentifiers(clause.Result))
                        yield return identifier;
                }
                if (@case.Else is not null)
                    foreach (var identifier in EnumerateConflictIdentifiers(@case.Else))
                        yield return identifier;
                yield break;
            case FunctionCallExpression function:
                foreach (var argument in function.Arguments)
                    foreach (var identifier in EnumerateConflictIdentifiers(argument))
                        yield return identifier;
                yield break;
            case NamedArgumentExpression named:
                foreach (var identifier in EnumerateConflictIdentifiers(named.Value))
                    yield return identifier;
                yield break;
        }
    }

    private static void ValidateConflictTarget(TableSchema schema, IReadOnlyList<string> targetColumns)
    {
        if (schema.PrimaryKey.Count == 0)
            throw new NotSupportedException("无主键关系表首版不支持 ON CONFLICT；请使用普通 INSERT 或 WHERE UPDATE。");
        if (targetColumns.Count == 0)
            return;

        bool primaryKeyMatch = schema.PrimaryKey.SequenceEqual(targetColumns, StringComparer.Ordinal);
        bool uniqueIndexMatch = schema.Indexes.Any(index =>
            index.IsUnique
            && string.IsNullOrWhiteSpace(index.JsonPath)
            && index.Columns.SequenceEqual(targetColumns, StringComparer.Ordinal));
        if (!primaryKeyMatch && !uniqueIndexMatch)
        {
            throw new InvalidOperationException(
                $"ON CONFLICT 目标列 ({string.Join(", ", targetColumns)}) 必须对应主键或唯一索引。 ");
        }
    }

    private static TableRow? FindConflictRow(
        TableSchema schema,
        IReadOnlyList<string> targetColumns,
        object?[] values,
        IReadOnlyList<TableRow> rows)
    {
        if (targetColumns.Count != 0)
        {
            return rows.FirstOrDefault(row => ValuesMatch(schema, targetColumns, values, row.Values));
        }

        var primary = rows.FirstOrDefault(row => ValuesMatch(schema, schema.PrimaryKey, values, row.Values));
        if (primary is not null)
            return primary;

        foreach (var index in schema.Indexes.Where(static index => index.IsUnique && string.IsNullOrWhiteSpace(index.JsonPath)))
        {
            var conflict = rows.FirstOrDefault(row => ValuesMatch(schema, index.Columns, values, row.Values));
            if (conflict is not null)
                return conflict;
        }

        return null;
    }

    private static bool ValuesMatch(
        TableSchema schema,
        IReadOnlyList<string> columns,
        IReadOnlyList<object?> candidate,
        IReadOnlyList<object?> existing)
    {
        if (columns.Count == 0)
            return false;

        foreach (var columnName in columns)
        {
            var column = schema.TryGetColumn(columnName)
                ?? throw new InvalidOperationException(
                    $"关系表 '{schema.Name}' 不存在冲突目标列 '{columnName}'。");
            object? candidateValue = candidate[column.Ordinal];
            object? existingValue = existing[column.Ordinal];
            if (candidateValue is null || existingValue is null
                || !SqlScalarComparer.ValuesEqual(candidateValue, existingValue))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasConflict(
        TableSchema schema,
        IReadOnlyList<string> targetColumns,
        object?[] values,
        IReadOnlyList<TableRow> committedRows,
        IReadOnlyList<object?[]> acceptedRows)
    {
        var rows = new List<object?[]>(committedRows.Count + acceptedRows.Count);
        rows.AddRange(committedRows.Select(static row => row.Values.ToArray()));
        rows.AddRange(acceptedRows);
        IEnumerable<object?[]> rowViews = rows;
        if (targetColumns.Count != 0)
        {
            foreach (object?[] row in rowViews)
            {
                if (ValuesMatch(schema, targetColumns, values, new[] { row }))
                    return true;
            }

            return false;
        }

        if (ValuesMatch(schema, schema.PrimaryKey, values, rowViews))
            return true;
        foreach (var index in schema.Indexes.Where(static index => index.IsUnique && string.IsNullOrWhiteSpace(index.JsonPath)))
        {
            if (ValuesMatch(schema, index.Columns, values, rowViews))
                return true;
        }

        return false;

        static bool ValuesMatch(
            TableSchema schema,
            IReadOnlyList<string> columns,
            object?[] candidate,
            System.Collections.IEnumerable rows)
        {
            if (columns.Count == 0)
                return false;
            var ordinals = columns.Select(name =>
                schema.TryGetColumn(name)?.Ordinal
                ?? throw new InvalidOperationException($"关系表 '{schema.Name}' 不存在冲突目标列 '{name}'。"))
                .ToArray();
            if (ordinals.Any(ordinal => candidate[ordinal] is null))
                return false;
            foreach (object?[] row in rows)
            {
                bool match = true;
                for (int i = 0; i < ordinals.Length; i++)
                {
                    object? actual = row[ordinals[i]];
                    if (actual is null || !SqlScalarComparer.ValuesEqual(candidate[ordinals[i]], actual))
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                    return true;
            }

            return false;
        }
    }

    private static List<object?[]> FilterConflictRows(
        TableSchema schema,
        SqlOnConflictClause clause,
        IReadOnlyList<TableRow> committedRows,
        IReadOnlyList<object?[]> valuesRows)
    {
        ValidateConflictTarget(schema, clause.TargetColumns);
        var accepted = new List<object?[]>(valuesRows.Count);
        foreach (var values in valuesRows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            ValidateRequiredColumns(schema, values);
            if (!HasConflict(schema, clause.TargetColumns, values, committedRows, accepted))
                accepted.Add(values);
        }

        return accepted;
    }

    public static InsertExecutionResult QueueInsert(SqlTransactionContext transaction, InsertStatement statement, TableSchema schema)
        => QueueInsertCore(
            tsdb: null,
            transaction,
            statement,
            schema,
            out _);

    internal static InsertExecutionResult QueueInsert(
        Tsdb tsdb,
        SqlTransactionContext transaction,
        InsertStatement statement,
        TableSchema schema,
        out IReadOnlyList<TableRowChange> changes,
        IReadOnlyList<TriggerDefinition>? triggers = null, TriggerTransitionBudget? transitionBudget = null)
        => QueueInsertCore(tsdb, transaction, statement, schema, out changes, triggers, transitionBudget);

    private static InsertExecutionResult QueueInsertCore(
        Tsdb? tsdb,
        SqlTransactionContext transaction,
        InsertStatement statement,
        TableSchema schema,
        out IReadOnlyList<TableRowChange> changes,
        IReadOnlyList<TriggerDefinition>? triggers = null, TriggerTransitionBudget? transitionBudget = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);
        if (tsdb is null && statement.OnConflict is not null)
        {
            throw new NotSupportedException(
                "事务队列中的 ON CONFLICT 需要数据库上下文来读取冲突行。");
        }

        transitionBudget?.CheckRowCapacity(statement.Rows.Count);

        var bindings = BindInsertColumns(statement, schema);
        var defaults = BindInsertDefaults(schema, bindings);
        var returningColumns = BindReturningColumns(statement, schema);
        if (statement.OnConflict?.Action == SqlOnConflictAction.DoSelect && returningColumns.Length == 0)
            throw new InvalidOperationException("ON CONFLICT DO SELECT 必须指定 RETURNING。");
        var valuesRows = new List<object?[]>(statement.Rows.Count);
        foreach (var row in statement.Rows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var values = new object?[schema.Columns.Count];
            for (int i = 0; i < bindings.Length; i++)
            {
                var column = bindings[i];
                values[column.Ordinal] = ConvertInsertValue(row[i], column, schema);
            }

            ApplyInsertDefaults(defaults, values);
            // ON CONFLICT 的 excluded 行必须与直接执行路径一样包含数据库生成列，
            // 并在冲突判断前完成候选行的约束校验。
            ApplyInsertRowVersion(schema, values);
            if (statement.OnConflict is not null)
                ValidateRequiredColumns(schema, values);
            valuesRows.Add(values);
        }

        BoundAssignment[] conflictAssignments = [];
        if (statement.OnConflict is { } conflictClause)
        {
            if (conflictClause.Action == SqlOnConflictAction.DoSelect
                && conflictClause.TargetColumns.Count == 0)
                throw new InvalidOperationException("ON CONFLICT DO SELECT 必须指定主键或唯一索引目标列。");
            ValidateConflictTarget(schema, conflictClause.TargetColumns);
            conflictAssignments = BindConflictAssignments(conflictClause, schema);
            ValidateConflictUpdateWhere(conflictClause, schema);
            ValidateConflictSelectWhere(conflictClause, schema);
        }

        if (tsdb is not null && schema.AutoIncrementColumn is { } autoIncrementColumn)
        {
            bool reservedGeneratedValue = valuesRows.Any(
                values => values[autoIncrementColumn.Ordinal] is null);
            long generation = tsdb.Tables.Open(schema.ObjectName).ApplyAutoIncrement(valuesRows);
            if (reservedGeneratedValue)
                transaction.RecordAutoIncrementReservation(schema.Name, generation);
        }

        var store = tsdb is null ? null : tsdb.Tables.Open(schema.ObjectName);
        if (schema.PrimaryKey.Count == 0 && store is not null)
            transaction.RecordAutoIncrementReservation(schema.Name, store.ReserveRowIdentityGeneration());
        List<TableRow> visibleRows = [];
        PrimaryConflictIndex? primary = null;
        if (statement.OnConflict is { } conflictTarget)
        {
            bool hasBuffered = transaction.TryGetBufferedMutations(schema, out var buffered);
            if (triggers is not { Count: > 0 })
                primary = LoadPrimaryConflicts(store!, schema, conflictTarget, valuesRows, buffered);
            if (primary is null)
                visibleRows = hasBuffered
                    ? ApplyMutationOverlay(schema, store!.Scan(), buffered).ToList()
                    : store!.Scan().ToList();
        }
        using var doSelectLease = statement.OnConflict is { } doSelectClause
            ? AcquireDoSelectLocks(tsdb!, store!, schema, doSelectClause, valuesRows, visibleRows, transaction)
            : null;
        var mutations = new List<TableRowMutation>(valuesRows.Count);
        var rowChanges = new List<TableRowChange>(valuesRows.Count);
        var returningRows = new List<object?[]>(valuesRows.Count);
        var seenDoUpdatePrimaryKeys = statement.OnConflict?.Action == SqlOnConflictAction.DoUpdate
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;
        foreach (var values in valuesRows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            TableRow? conflict = statement.OnConflict is null
                ? null
                : primary is null
                    ? FindConflictRow(schema, statement.OnConflict.TargetColumns, values, visibleRows)
                    : primary.Find(values);
            if (conflict is null)
            {
                if (seenDoUpdatePrimaryKeys is not null)
                {
                    EnsureUniqueDoUpdateTarget(
                        seenDoUpdatePrimaryKeys,
                        TableKeyCodec.EncodePrimaryKey(schema, values));
                }
                // 在触发器或事务缓冲之前计入 mutation 行；超限时整条 INSERT 仍未产生可见写入。
                SqlRowRetentionBudget.RetainForExecution(values);
                if (tsdb is not null && triggers is not null)
                    SqlRoutineRuntime.FireBeforeTriggers(tsdb, triggers, schema, null, values, transaction);
                ValidateRequiredColumns(schema, values);
                transitionBudget?.Add(null, values);
                var insertedValues = values.ToArray();
                mutations.Add(new TableRowMutation(PrimaryKeyValues: null, insertedValues));
                rowChanges.Add(new TableRowChange(schema, OldValues: null, insertedValues));
                returningRows.Add(insertedValues);
                if (statement.OnConflict is not null)
                {
                    var insertedRow = new TableRow(insertedValues, TableKeyCodec.EncodePrimaryKey(schema, insertedValues));
                    if (primary is null)
                        visibleRows.Add(insertedRow);
                    else
                        primary.Set(values, insertedRow);
                }
                continue;
            }

            if (statement.OnConflict!.Action == SqlOnConflictAction.DoNothing)
                continue;

            if (statement.OnConflict.Action == SqlOnConflictAction.DoSelect)
            {
                if (ConflictSelectWhereMatches(statement.OnConflict, schema, conflict, values))
                {
                    SqlRowRetentionBudget.RetainForExecution(conflict.Values);
                    returningRows.Add(conflict.Values.ToArray());
                }
                continue;
            }

            if (!ConflictUpdateWhereMatches(statement.OnConflict, schema, conflict, values))
                continue;

            EnsureUniqueDoUpdateTarget(seenDoUpdatePrimaryKeys, conflict.PrimaryKey.Span);
            var updatedValues = BuildConflictUpdateValues(
                schema,
                conflict,
                values,
                conflictAssignments);
            // ON CONFLICT DO UPDATE 也会保留一行新的 mutation，和普通 UPDATE 使用同一预算。
            SqlRowRetentionBudget.RetainForExecution(updatedValues);
            if (tsdb is not null && triggers is not null)
                SqlRoutineRuntime.FireBeforeTriggers(tsdb, triggers, schema, conflict.Values, updatedValues, transaction);
            var expectedRowVersion = ExtractRowVersion(schema, conflict.Values);
            ApplyUpdateRowVersion(schema, updatedValues, expectedRowVersion);
            ValidateRequiredColumns(schema, updatedValues);
            transitionBudget?.Add(conflict.Values, updatedValues);
            mutations.Add(new TableRowMutation(
                ExtractPrimaryKeyValues(schema, conflict.Values),
                updatedValues,
                expectedRowVersion)
            {
                ExpectedRowState = TableRowCodec.Encode(schema, conflict.Values),
            });
            rowChanges.Add(new TableRowChange(schema, conflict.Values, updatedValues));
            returningRows.Add(updatedValues);
            var updatedRow = new TableRow(updatedValues, conflict.PrimaryKey);
            if (primary is null)
                visibleRows[visibleRows.IndexOf(conflict)] = updatedRow;
            else
                primary.Set(values, updatedRow);
        }

        // 整条 INSERT 的所有行都转换、校验成功后再写缓冲，避免后续行失败留下部分插入。
        foreach (var mutation in mutations)
            transaction.AddOrMergeTableMutation(schema, mutation);

        changes = rowChanges;
        doSelectLease?.Retain();
        return CreateInsertResult(
            schema.Name,
            statement.OnConflict?.Action == SqlOnConflictAction.DoSelect ? returningRows.Count : mutations.Count,
            returningColumns,
            returningRows);
    }

    private static void EnsureUniqueDoUpdateTarget(
        HashSet<string>? seenPrimaryKeys,
        ReadOnlySpan<byte> primaryKey)
    {
        if (seenPrimaryKeys is null || seenPrimaryKeys.Add(Convert.ToHexString(primaryKey)))
            return;

        throw new InvalidOperationException(
            "ON CONFLICT DO UPDATE 同一语句内不能重复命中同一主键。");
    }

    private static TableColumn[] BindReturningColumns(InsertStatement statement, TableSchema schema)
        => BindReturningColumns(statement.ReturningColumns, schema);

    private static TableColumn[] BindReturningColumns(IReadOnlyList<string> requestedColumns, TableSchema schema)
    {
        if (requestedColumns.Count == 0)
            return [];

        if (requestedColumns.Count == 1 && requestedColumns[0] == "*")
        {
            SqlDurationResultContract.ValidateReturning(schema.Columns);
            return [.. schema.Columns];
        }

        var columns = new TableColumn[requestedColumns.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            string name = requestedColumns[i];
            columns[i] = schema.TryGetColumn(name)
                ?? throw new InvalidOperationException(
                    $"table '{schema.Name}' 的 RETURNING 中不存在列 '{name}'。");
        }

        SqlDurationResultContract.ValidateReturning(columns);
        return columns;
    }

    private static InsertExecutionResult CreateInsertResult(
        string tableName,
        int rowsInserted,
        IReadOnlyList<TableColumn> returningColumns,
        IReadOnlyList<object?[]> insertedRows)
    {
        var result = new InsertExecutionResult(tableName, rowsInserted);
        if (returningColumns.Count == 0)
            return result;

        var columns = returningColumns.Select(static column => column.Name).ToArray();
        var rows = new IReadOnlyList<object?>[insertedRows.Count];
        for (int r = 0; r < insertedRows.Count; r++)
        {
            var row = new object?[returningColumns.Count];
            for (int c = 0; c < returningColumns.Count; c++)
                row[c] = insertedRows[r][returningColumns[c].Ordinal];
            rows[r] = row;
        }

        return result with
        {
            Returning = new SelectExecutionResult(columns, rows)
            {
                ColumnSchema = returningColumns.ToArray(),
            },
        };
    }

    private static RowsAffectedExecutionResult CreateRowsAffectedResult(
        string tableName,
        int rowsAffected,
        string operation,
        IReadOnlyList<TableColumn> returningColumns,
        IReadOnlyList<object?[]> returningRows)
    {
        var result = new RowsAffectedExecutionResult(tableName, rowsAffected, operation);
        if (returningColumns.Count == 0)
            return result;

        var columns = returningColumns.Select(static column => column.Name).ToArray();
        var rows = new IReadOnlyList<object?>[returningRows.Count];
        for (int rowIndex = 0; rowIndex < returningRows.Count; rowIndex++)
        {
            var projected = new object?[returningColumns.Count];
            for (int columnIndex = 0; columnIndex < returningColumns.Count; columnIndex++)
                projected[columnIndex] = returningRows[rowIndex][returningColumns[columnIndex].Ordinal];
            rows[rowIndex] = projected;
        }

        return result with
        {
            Returning = new SelectExecutionResult(columns, rows)
            {
                ColumnSchema = returningColumns.ToArray(),
            },
        };
    }

    public static SelectExecutionResult ExecuteSelect(
        Tsdb tsdb,
        SelectStatement statement,
        TableSchema schema,
        int? previewMaxRows = null,
        long? previewMaxBytes = null)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);
        statement = SqlNameBinder.BindSelect(tsdb, statement);

        ValidateTableAliasReferences(statement);
        SqlDateTimeOffsetContract.Validate(tsdb, statement);
        if (statement.TableValuedFunction is not null)
            throw new InvalidOperationException("关系表 SELECT 不支持 FROM 表值函数。");
        if (statement.GroupBy.Count != 0)
            throw new InvalidOperationException("关系表 MVP 暂不支持 GROUP BY。");

        bool streamingPreview = previewMaxRows is not null
            && !SqlRowRetentionBudget.HasExecutionBudget
            && !statement.Distinct
            && statement.OrderByList.Count == 0
            && statement.FromSubquery is null
            && statement.JoinClauses.Count == 0
            && (statement.Where is null
                || (!ContainsDisjunctionOrIn(statement.Where)
                    && !ContainsPreviewFunction(statement.Where)))
            && !statement.Projections.Any(projection => ContainsPreviewFunction(projection.Expression))
            && (SqlTransactionContext.Current is not { } transaction
                || !transaction.TryGetBufferedMutations(schema, out _));
        var projections = BuildProjections(statement.Projections, schema);
        if (statement.Pagination?.Fetch == 0)
            return new SelectExecutionResult(projections.Select(static projection => projection.ColumnName).ToArray(), [])
            {
                ColumnInfo = projections.Select(projection => ResolveProjectionColumnInfo(projection, schema)).ToArray(),
            };
        var hiddenOrderColumns = ResolveHiddenOrderColumns(projections, statement.OrderByList, schema);
        var (rows, rangeOrderSatisfied) = LoadSelectCandidateRowsForStatement(
            tsdb.Tables.Open(schema.ObjectName),
            schema,
            statement,
            projections);

        IEnumerable<IReadOnlyList<object?>> ProjectMatchingRows()
        {
            foreach (var row in rows)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (!EvaluateWhere(statement.Where, schema, row.Values))
                    continue;

                var output = new object?[projections.Length + hiddenOrderColumns.Length];
                for (int i = 0; i < projections.Length; i++)
                    output[i] = EvaluateProjection(projections[i], schema, row.Values);
                for (int i = 0; i < hiddenOrderColumns.Length; i++)
                    output[projections.Length + i] = row.Values[hiddenOrderColumns[i].Ordinal];
                yield return output;
            }
        }

        var columns = projections.Select(static projection => projection.ColumnName)
            .Concat(hiddenOrderColumns.Select(static column => column.Name))
            .ToArray();
        var projected = statement.Distinct
            ? DistinctRows(ProjectMatchingRows())
            : ProjectMatchingRows();
        var ordered = streamingPreview
            ? ApplyPreviewPagination(columns, projected, statement.Pagination,
                previewMaxRows!.Value, previewMaxBytes ?? long.MaxValue)
            : rangeOrderSatisfied
            ? ApplyPagination(columns, projected, statement.Pagination)
            : statement.OrderByList.Count == 0
                ? ApplyPagination(columns, projected, statement.Pagination)
                : ApplyOrderByAndPagination(columns, projected, statement.OrderByList, statement.Pagination);
        var visible = hiddenOrderColumns.Length == 0
            ? ordered
            : RemoveHiddenOrderColumns(ordered, projections.Length);
        return visible with
        {
            ColumnInfo = projections.Select(projection => ResolveProjectionColumnInfo(projection, schema)).ToArray(),
        };
    }

    internal static OrderedSelectStream? TryExecuteOrderedTableStream(
        Tsdb tsdb,
        SelectStatement statement,
        TableSchema schema,
        SqlQueryResources resources)
    {
        if (statement.Pagination?.Fetch is not null
            || statement.Projections.Any(item => item.Expression is not (IdentifierExpression or StarExpression))
            || statement.OrderByList.Any(item => item.Expression is not IdentifierExpression)
            || statement.Where is { } where && (schema.Indexes.Count != 0
                || ContainsPreviewFunction(where)
                || TryExtractPrimaryKeyValues(schema, where, allowExtraPredicates: true, out _,
                    allowNonEqualityExtraPredicates: true)
                || TryChooseInAccessPlan(schema, where, out _)))
        {
            return null;
        }

        ValidateTableAliasReferences(statement);
        var store = tsdb.Tables.Open(schema.ObjectName);
        TableReadSnapshot snapshot = store.AcquireTableReadSnapshot();
        bool transferred = false;
        try
        {
            schema = snapshot.Schema;
            var projections = BuildProjections(statement.Projections, schema);
            var hiddenColumns = ResolveHiddenOrderColumns(projections, statement.OrderByList, schema);
            string[] columns = projections.Select(static projection => projection.ColumnName).ToArray();
            string[] sortColumns = [.. columns, .. hiddenColumns.Select(static column => column.Name)];
            var comparer = new ResultRowSortComparer(ResolveSortItems(sortColumns, statement.OrderByList));
            var columnInfo = projections.Select(projection => ResolveProjectionColumnInfo(projection, schema)).ToArray();
            var result = new OrderedSelectStream(columns, columnInfo, ReadRows(), snapshot);
            transferred = true;
            return result;

            IEnumerable<IReadOnlyList<object?>> ReadRows()
            {
                long skip = Math.Max(statement.Pagination?.Offset ?? 0, 0);
                var orderedRows = SqlSpillSorter.Order(ProjectRows(), comparer, SqlSpillCodecs.ReadOnlyRows);
                foreach (var row in orderedRows)
                {
                    resources.ThrowIfCancellationRequested();
                    if (skip > 0)
                    {
                        skip--;
                        continue;
                    }

                    yield return hiddenColumns.Length == 0 ? row : row.Take(projections.Length).ToArray();
                }
            }

            IEnumerable<IReadOnlyList<object?>> ProjectRows()
            {
                var rows = ObserveCandidateRows(store.EnumerateScan(snapshot.Snapshot, schema),
                    "table_scan", indexName: null, fallbackReason: null);
                foreach (var row in rows)
                {
                    resources.ThrowIfCancellationRequested();
                    if (!EvaluateWhere(statement.Where, schema, row.Values))
                        continue;

                    var output = new object?[sortColumns.Length];
                    for (int i = 0; i < projections.Length; i++)
                        output[i] = EvaluateProjection(projections[i], schema, row.Values);
                    for (int i = 0; i < hiddenColumns.Length; i++)
                        output[projections.Length + i] = row.Values[hiddenColumns[i].Ordinal];
                    yield return output;
                }
            }
        }
        finally
        {
            if (!transferred)
                snapshot.Dispose();
        }
    }

    /// <summary>
    /// 判断单表 DISTINCT 是否能在表扫描阶段安全完成去重并下推分页。
    /// </summary>
    internal static bool CanStreamDistinct(SelectStatement statement, TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);
        if (!statement.Distinct
            || statement.FromSubquery is not null
            || statement.JoinClauses.Count != 0
            || statement.GroupBy.Count != 0
            || statement.Having is not null)
        {
            return false;
        }

        var projections = BuildProjections(statement.Projections, schema);
        return ResolveHiddenOrderColumns(projections, statement.OrderByList, schema).Length == 0;
    }

    /// <summary>
    /// 按逐列 SQL 相等语义去重惰性投影行，首个出现的行保留其输入顺序。
    /// </summary>
    private static IEnumerable<IReadOnlyList<object?>> DistinctRows(
        IEnumerable<IReadOnlyList<object?>> rows)
        => SqlBlockingOperators.DistinctRows(rows, SqlExecutor.DistinctRowComparer.Instance);

    internal static IReadOnlyList<string> ResolveProjectionColumnNames(
        SelectStatement statement,
        TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);
        return BuildProjections(statement.Projections, schema)
            .Select(static projection => projection.ColumnName)
            .ToArray();
    }

    public static RowsAffectedExecutionResult ExecuteDelete(Tsdb tsdb, DeleteStatement statement, TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);
        statement = (DeleteStatement)SqlNameBinder.Bind(tsdb, statement);
        SqlDateTimeOffsetContract.Validate(tsdb, statement);

        long? rowLimit = ResolveDeleteRowLimit(statement);
        var returningColumns = BindReturningColumns(statement.ReturningColumns, schema);
        if (rowLimit == 0)
            return CreateRowsAffectedResult(schema.Name, 0, "delete", returningColumns, []);
        var where = TableInSubqueryExecutor.Materialize(tsdb, statement.Where, schema);
        if (rowLimit is null
            && !SqlRowRetentionBudget.HasExecutionBudget
            && schema.AutoIncrementColumn is null
            && returningColumns.Length == 0
            && where is LiteralExpression { Kind: SqlLiteralKind.Boolean, BooleanValue: true }
            && tsdb.Tables.TryTruncateFast(schema.Name, out int truncated))
        {
            return new RowsAffectedExecutionResult(schema.Name, truncated, "delete_generation");
        }

        // 用户函数可能回入 SQL；此路径在锁外求值，提交时依赖行状态校验。
        bool hasUserFunction = ContainsUserScalarFunction(tsdb.Functions, where);
        bool exactKey = TryExtractPrimaryKeyValues(schema, where, allowExtraPredicates: false, out var keyValues);
        TableStore.MutationRead? prepared = exactKey && !hasUserFunction
            ? PrepareMutationRead(tsdb, schema, tsdb.Tables.Open(schema.ObjectName), keyValues, SqlTriggerEvent.Delete)
            : null;
        return hasUserFunction ? ExecuteBoundDelete() : tsdb.Tables.ExecuteLocked(ExecuteBoundDelete);

        RowsAffectedExecutionResult ExecuteBoundDelete()
        {
            var returningRows = new List<object?[]>();
            var store = prepared?.Store ?? tsdb.Tables.Open(schema.ObjectName);
            if (exactKey)
            {
                var row = prepared is { } read
                    ? ResolveMutationRead(tsdb, schema, read)
                    : store.GetByPrimaryKey(keyValues);
                if (row is null)
                    return CreateRowsAffectedResult(schema.Name, 0, "delete", returningColumns, returningRows);
                SqlRowRetentionBudget.RetainForExecution(row.Values);
                var mutation = new TableRowMutation(keyValues, NewValues: null, ExtractRowVersion(schema, row.Values))
                { ExpectedRowState = TableRowCodec.Encode(schema, row.Values), EncodedRowIdentity = schema.PrimaryKey.Count == 0 ? row.PrimaryKey.ToArray() : null };
                if (returningColumns.Length != 0)
                    returningRows.Add(row.Values.ToArray());
                _ = tsdb.Tables.ApplyTransaction(
                    new Dictionary<string, IReadOnlyList<TableRowMutation>>(StringComparer.Ordinal)
                    {
                        [schema.Name] = [mutation],
                    });
                return CreateRowsAffectedResult(schema.Name, 1, "delete", returningColumns, returningRows);
            }

            var mutations = new List<TableRowMutation>();
            var candidateRows = LoadMutationCandidateRows(store, schema, where, out bool predicateSatisfied);
            RecordMutationCandidateRows(store, schema, where, candidateRows.Count);
            foreach (var row in candidateRows)
            {
                if (rowLimit is { } maximumRows && mutations.Count >= maximumRows)
                    break;
                SqlExecutor.ThrowIfCancellationRequested();
                if (!predicateSatisfied && !EvaluateWhere(where, schema, row.Values))
                    continue;

                var primaryKeyValues = ExtractPrimaryKeyValues(schema, row.Values);
                SqlRowRetentionBudget.RetainForExecution(row.Values);
                mutations.Add(new TableRowMutation(primaryKeyValues, NewValues: null, ExtractRowVersion(schema, row.Values))
                { ExpectedRowState = TableRowCodec.Encode(schema, row.Values), EncodedRowIdentity = schema.PrimaryKey.Count == 0 ? row.PrimaryKey.ToArray() : null });
                if (returningColumns.Length != 0)
                    returningRows.Add(row.Values.ToArray());
            }

            _ = tsdb.Tables.ApplyTransaction(
                new Dictionary<string, IReadOnlyList<TableRowMutation>>(StringComparer.Ordinal)
                {
                    [schema.Name] = mutations,
                });
            return CreateRowsAffectedResult(schema.Name, mutations.Count, "delete", returningColumns, returningRows);
        }
    }

    private static long? ResolveDeleteRowLimit(DeleteStatement statement)
        => statement.RowLimit switch
        {
            null => null,
            LiteralExpression { Kind: SqlLiteralKind.Integer, IntegerValue: >= 0 } value => value.IntegerValue,
            _ => throw new InvalidOperationException("DELETE LIMIT 必须是非负 Int64 整数字面量或整数参数，不能为 NULL、浮点或字符串。"),
        };

    public static RowsAffectedExecutionResult ExecuteUpdate(Tsdb tsdb, UpdateStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        statement = (UpdateStatement)SqlNameBinder.Bind(tsdb, statement);
        SqlDateTimeOffsetContract.Validate(tsdb, statement);

        var schema = tsdb.Tables.Catalog.TryGet(RelationName(statement.QualifiedName, statement.TableName))
            ?? throw new InvalidOperationException($"table '{statement.TableName}' 不存在。");
        MutationAliasValidator.Validate(statement);
        if (statement.FromClauses.Count != 0)
        {
            // UPDATE ... JOIN/FROM 使用统一关系快照执行；重复来源匹配在执行器中按目标主键去重。
            return tsdb.Tables.ExecuteLocked(() => ExecuteJoinUpdate(
                tsdb,
                statement,
                schema,
                triggers: null,
                transitionBudget: null,
                transaction: null,
                out _));
        }
        var store = tsdb.Tables.Open(schema.ObjectName);
        var assignments = BindAssignments(statement, schema);
        ValidatePrimaryKeyAssignments(tsdb, schema, assignments);
        var returningColumns = BindReturningColumns(statement.ReturningColumns, schema);
        // IN 子查询可能间接执行用户代码，必须在表管理锁之外完成物化；赋值表达式仍在锁内按最新行求值。
        var where = TableInSubqueryExecutor.Materialize(
            tsdb,
            statement.Where,
            schema,
            statement.TableAlias ?? schema.Name);

        // UDF 是任意用户回调，可能等待另一个 SQL 线程，不能在全局表管理锁内执行。
        if (ContainsUserScalarFunction(tsdb.Functions, where)
            || assignments.Any(assignment => ContainsUserScalarFunction(tsdb.Functions, assignment.Value)))
        {
            return ExecuteBoundUpdate(tsdb, schema, store, assignments, where, returningColumns);
        }

        // 仅提前读取持久表的完整主键等值候选。临时表、事务、联接、触发器和 UDF 沿用原路径。
        TableStore.MutationRead? prepared = TryExtractPrimaryKeyValues(schema, where, allowExtraPredicates: false, out var keyValues)
            ? PrepareMutationRead(tsdb, schema, store, keyValues, SqlTriggerEvent.Update)
            : null;

        // 普通自动提交 UPDATE 共享按库等待限额。存储层确定行身份后再检查单行限额。
        var options = RoutineExecutionContext.Current?.Options ?? SqlExecutionOptions.Default;
        return tsdb.Tables.ExecuteLocked(() =>
            ExecuteBoundUpdate(tsdb, schema, store, assignments, where, returningColumns, prepared),
            options.MaxWaitersPerRow, options.MaxUpdateLockWaitersPerDatabase);
    }

    private static TableStore.MutationRead? PrepareMutationRead(
        Tsdb tsdb, TableSchema schema, TableStore store, IReadOnlyList<object?> keyValues, SqlTriggerEvent operation)
    {
        if (SqlTransactionContext.Current is not null || !ReferenceEquals(store.RowLocks, tsdb.Tables.RowLocks))
            return null;
        SqlExecutor.ThrowIfCancellationRequested();
        return store.PrepareMutationRead(schema, keyValues, operation);
    }

    // 行锁等待后的重新执行也经过这一步，不能按同名新表或旧行值写入。
    private static TableRow? ResolveMutationRead(Tsdb tsdb, TableSchema schema, TableStore.MutationRead read)
    {
        SqlExecutor.ThrowIfCancellationRequested();
        if (!ReferenceEquals(tsdb.Tables.TryGetOpened(schema.ObjectName), read.Store)
            || !ReferenceEquals(tsdb.Tables.Catalog.TryGet(schema.ObjectName), schema)
            || tsdb.Routines.FindTriggers(schema.Name, read.Operation).Count != 0)
            throw TableStore.MutationTargetChanged(schema, read.Operation);
        return read.Store.ResolveMutationRead(schema, read);
    }

    /// <summary>
    /// 对已绑定的关系表 UPDATE 扫描候选行、按原行快照计算全部右值并统一提交。
    /// </summary>
    private static RowsAffectedExecutionResult ExecuteBoundUpdate(
        Tsdb tsdb,
        TableSchema schema,
        TableStore store,
        IReadOnlyList<BoundAssignment> assignments,
        SqlExpression where,
        IReadOnlyList<TableColumn> returningColumns,
        TableStore.MutationRead? prepared = null)
    {
        var mutations = new List<TableRowMutation>();
        var returningRows = new List<object?[]>();
        bool predicateSatisfied = false;
        IReadOnlyList<TableRow> candidateRows = prepared is { } read
            ? ResolveMutationRead(tsdb, schema, read) is { } candidate ? [candidate] : []
            : LoadMutationCandidateRows(store, schema, where, out predicateSatisfied);
        RecordMutationCandidateRows(store, schema, where, candidateRows.Count);
        foreach (var row in candidateRows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            if (!predicateSatisfied && !EvaluateWhere(where, schema, row.Values))
                continue;

            var values = row.Values.ToArray();
            foreach (var assignment in assignments)
            {
                // 同一 SET 子句中的所有右值都读取更新前的原行，保证 SET a=b, b=a 可正确交换。
                values[assignment.Column.Ordinal] = EvaluateAssignment(assignment, schema, row.Values);
            }

            ValidateRequiredColumns(schema, values);
            var expectedRowVersion = ExtractRowVersion(schema, row.Values);
            ApplyUpdateRowVersion(schema, values, expectedRowVersion);
            SqlRowRetentionBudget.RetainForExecution(values);
            mutations.Add(new TableRowMutation(
                ExtractPrimaryKeyValues(schema, row.Values), values, expectedRowVersion)
            { ExpectedRowState = TableRowCodec.Encode(schema, row.Values), EncodedRowIdentity = schema.PrimaryKey.Count == 0 ? row.PrimaryKey.ToArray() : null });
            if (returningColumns.Count != 0)
                returningRows.Add(values);
        }

        ThrowIfStaleRowVersionPredicate(schema, store, where, mutations.Count);

        int updated = tsdb.Tables.ApplyTransaction(
            new Dictionary<TableObjectName, IReadOnlyList<TableRowMutation>>(TableObjectName.ExactComparer)
            {
                [schema.ObjectName] = mutations,
            });
        return CreateRowsAffectedResult(schema.Name, updated, "update", returningColumns, returningRows);
    }

    /// <summary>
    /// 递归判断表达式是否调用当前数据库注册的用户标量函数，供 UPDATE 选择锁外回调路径。
    /// </summary>
    private static bool ContainsUserScalarFunction(
        UserFunctionRegistry functions,
        SqlExpression expression)
    {
        switch (expression)
        {
            case FunctionCallExpression function:
                if (functions.TryGetScalar(function.Name, out _))
                    return true;
                return function.Arguments.Any(argument => ContainsUserScalarFunction(functions, argument));
            case UnaryExpression unary:
                return ContainsUserScalarFunction(functions, unary.Operand);
            case CastExpression cast:
                return ContainsUserScalarFunction(functions, cast.Operand);
            case BinaryExpression binary:
                return ContainsUserScalarFunction(functions, binary.Left)
                    || ContainsUserScalarFunction(functions, binary.Right);
            case CaseExpression caseExpression:
                return caseExpression.WhenClauses.Any(clause =>
                        ContainsUserScalarFunction(functions, clause.Condition)
                        || ContainsUserScalarFunction(functions, clause.Result))
                    || (caseExpression.Else is not null
                        && ContainsUserScalarFunction(functions, caseExpression.Else));
            case IsNullExpression isNull:
                return ContainsUserScalarFunction(functions, isNull.Operand);
            case InExpression inExpression:
                return ContainsUserScalarFunction(functions, inExpression.Value)
                    || inExpression.Values.Any(value => ContainsUserScalarFunction(functions, value));
            default:
                return false;
        }
    }

    public static RowsAffectedExecutionResult QueueUpdate(SqlTransactionContext transaction, Tsdb tsdb, UpdateStatement statement)
        => QueueUpdate(transaction, tsdb, statement, out _);

    internal static RowsAffectedExecutionResult QueueUpdate(
        SqlTransactionContext transaction,
        Tsdb tsdb,
        UpdateStatement statement,
        out IReadOnlyList<TableRowChange> changes,
        IReadOnlyList<TriggerDefinition>? triggers = null, TriggerTransitionBudget? transitionBudget = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        var schema = tsdb.Tables.Catalog.TryGet(RelationName(statement.QualifiedName, statement.TableName))
            ?? throw new InvalidOperationException($"table '{statement.TableName}' 不存在。");
        MutationAliasValidator.Validate(statement);
        if (statement.FromClauses.Count != 0)
        {
            return ExecuteJoinUpdate(
                tsdb,
                statement,
                schema,
                triggers,
                transitionBudget,
                transaction,
                out changes);
        }
        ThrowIfBufferedTargetMakesSubqueryViewInconsistent(transaction, schema, statement.Where);
        var store = tsdb.Tables.Open(schema.ObjectName);
        var assignments = BindAssignments(statement, schema);
        ValidatePrimaryKeyAssignments(tsdb, schema, assignments);
        var returningColumns = BindReturningColumns(statement.ReturningColumns, schema);
        var where = TableInSubqueryExecutor.Materialize(
            tsdb,
            statement.Where,
            schema,
            statement.TableAlias ?? schema.Name);

        var mutations = new List<TableRowMutation>();
        var rowChanges = new List<TableRowChange>();
        var returningRows = new List<object?[]>();
        IReadOnlyList<TableRow> candidateRows;
        bool predicateSatisfied;
        if (transaction.TryGetBufferedMutations(schema, out var buffered))
        {
            candidateRows = TryLoadPrimaryKeyCandidateRowsWithOverlay(
                store,
                schema,
                where,
                buffered,
                out var primaryKeyRows)
                ? primaryKeyRows
                : ApplyMutationOverlay(schema, store.Scan(), buffered);
            predicateSatisfied = false;
        }
        else
        {
            candidateRows = LoadMutationCandidateRows(store, schema, where, out predicateSatisfied);
        }
        RecordMutationCandidateRows(store, schema, where, candidateRows.Count);
        foreach (var row in candidateRows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            if (!predicateSatisfied && !EvaluateWhere(where, schema, row.Values))
                continue;

            var values = row.Values.ToArray();
            foreach (var assignment in assignments)
            {
                // 事务缓冲路径同样使用原行快照，避免赋值顺序改变 SQL 语义。
                values[assignment.Column.Ordinal] = EvaluateAssignment(assignment, schema, row.Values);
            }

            if (triggers is not null)
                SqlRoutineRuntime.FireBeforeTriggers(tsdb, triggers, schema, row.Values, values, transaction);
            ValidateRequiredColumns(schema, values);
            var expectedRowVersion = ExtractRowVersion(schema, row.Values);
            ApplyUpdateRowVersion(schema, values, expectedRowVersion);
            SqlRowRetentionBudget.RetainForExecution(values);
            mutations.Add(new TableRowMutation(
                ExtractPrimaryKeyValues(schema, row.Values), values, expectedRowVersion)
            { ExpectedRowState = TableRowCodec.Encode(schema, row.Values), EncodedRowIdentity = schema.PrimaryKey.Count == 0 ? row.PrimaryKey.ToArray() : null });
            transitionBudget?.Add(row.Values, values);
            rowChanges.Add(new TableRowChange(schema, row.Values, values));
            if (returningColumns.Length != 0)
                returningRows.Add(values);
        }

        ThrowIfStaleRowVersionPredicate(schema, store, where, mutations.Count);

        // 整条语句全部求值成功后才写入事务缓冲，避免后续行失败时残留部分 UPDATE。
        ValidatePrimaryKeyUpdateTargets(store, schema, mutations, buffered);
        foreach (var mutation in mutations)
            transaction.AddOrMergeTableMutation(schema, mutation);

        changes = rowChanges;
        return CreateRowsAffectedResult(schema.Name, mutations.Count, "update", returningColumns, returningRows);
    }

    /// <summary>
    /// 执行关系表联接 UPDATE。关系结果按声明顺序产生；同一目标主键的重复来源匹配只采用首行，
    /// 因而 RowsAffected 与 RETURNING 均按目标行计数。
    /// </summary>
    private static RowsAffectedExecutionResult ExecuteJoinUpdate(
        Tsdb tsdb,
        UpdateStatement statement,
        TableSchema schema,
        IReadOnlyList<TriggerDefinition>? triggers,
        TriggerTransitionBudget? transitionBudget,
        SqlTransactionContext? transaction,
        out IReadOnlyList<TableRowChange> changes)
    {
        if (schema.PrimaryKey.Count == 0)
            throw new NotSupportedException("无主键关系表暂不支持 JOIN/FROM UPDATE；请使用单表 WHERE UPDATE。");
        ValidateJoinUpdate(statement, tsdb, schema);
        var assignments = BindJoinAssignments(statement, schema);
        var returningColumns = BindReturningColumns(statement.ReturningColumns, schema);
        var targetAlias = statement.TableAlias ?? statement.TableName;
        var projections = new List<SelectItem>(schema.Columns.Count + assignments.Length);
        foreach (var column in schema.Columns)
        {
            projections.Add(new SelectItem(
                new IdentifierExpression(column.Name, targetAlias),
                column.Name));
        }

        for (int index = 0; index < assignments.Length; index++)
        {
            SqlExpression value = assignments[index].UsesDefault
                ? LiteralExpression.Null()
                : assignments[index].Value;
            projections.Add(new SelectItem(value, $"__update_value_{index}"));
        }

        var select = new SelectStatement(
            projections,
            schema.Name,
            statement.Where,
            Array.Empty<SqlExpression>(),
            TableAlias: targetAlias,
            Joins: statement.FromClauses);
        var selected = RelationalSelectExecutor.ExecutePreservingJoinOrder(tsdb, select);
        var store = tsdb.Tables.Open(schema.ObjectName);
        var mutations = new List<TableRowMutation>();
        var rowChanges = new List<TableRowChange>();
        var returningRows = new List<object?[]>();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        int targetColumnCount = schema.Columns.Count;

        foreach (IReadOnlyList<object?> resultRow in selected.Rows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var oldValues = resultRow.Take(targetColumnCount).ToArray();
            string key = Convert.ToHexString(TableKeyCodec.EncodePrimaryKey(schema, oldValues));
            if (!seenTargets.Add(key))
                continue;

            var newValues = oldValues.ToArray();
            for (int index = 0; index < assignments.Length; index++)
            {
                var assignment = assignments[index];
                object? value;
                if (assignment.UsesDefault)
                {
                    value = TryEvaluateColumnDefault(assignment.Column, out var defaultValue)
                        ? defaultValue
                        : null;
                }
                else
                {
                    value = resultRow[targetColumnCount + index];
                }

                newValues[assignment.Column.Ordinal] = ConvertTableValue(value, assignment.Column);
            }

            if (triggers is not null)
            {
                ArgumentNullException.ThrowIfNull(transaction);
                SqlRoutineRuntime.FireBeforeTriggers(tsdb, triggers, schema, oldValues, newValues, transaction);
            }
            ValidateRequiredColumns(schema, newValues);
            var expectedRowVersion = ExtractRowVersion(schema, oldValues);
            ApplyUpdateRowVersion(schema, newValues, expectedRowVersion);
            SqlRowRetentionBudget.RetainForExecution(newValues);
            var mutation = new TableRowMutation(
                ExtractPrimaryKeyValues(schema, oldValues),
                newValues,
                expectedRowVersion)
            {
                ExpectedRowState = TableRowCodec.Encode(schema, oldValues),
            };
            mutations.Add(mutation);
            transitionBudget?.Add(oldValues, newValues);
            rowChanges.Add(new TableRowChange(schema, oldValues, newValues));
            if (returningColumns.Length != 0)
                returningRows.Add(newValues);
        }

        // 联接更新沿用普通 UPDATE 的 ROWVERSION 乐观并发合同：
        // 若主键存在但版本谓词已过期，即使联接结果为空也必须报告冲突。
        ThrowIfStaleRowVersionPredicate(schema, store, statement.Where, mutations.Count);

        if (transaction is null)
        {
            _ = tsdb.Tables.ApplyTransaction(
                new Dictionary<TableObjectName, IReadOnlyList<TableRowMutation>>(TableObjectName.ExactComparer)
                {
                    [schema.ObjectName] = mutations,
                });
        }
        else
        {
            foreach (var mutation in mutations)
                transaction.AddOrMergeTableMutation(schema, mutation);
        }

        changes = rowChanges;
        return CreateRowsAffectedResult(schema.Name, mutations.Count, "update", returningColumns, returningRows);
    }

    private static void ValidateJoinUpdate(UpdateStatement statement, Tsdb tsdb, TableSchema targetSchema)
    {
        if (statement.FromClauses.Count == 0)
            throw new InvalidOperationException("UPDATE 联接更新至少需要一个 FROM/JOIN 来源。");

        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { statement.TableAlias ?? statement.TableName };
        foreach (var from in statement.FromClauses)
        {
            if (from.Kind is JoinKind.Right or JoinKind.Full or JoinKind.Cross)
                throw new NotSupportedException("UPDATE ... JOIN/FROM 仅支持 INNER JOIN 与 LEFT JOIN。");
            if (from.Subquery is null && from.ValuesRows is null && tsdb.Tables.Catalog.TryGet(from.TableName) is null)
                throw new NotSupportedException($"UPDATE ... JOIN/FROM 来源 '{from.TableName}' 必须是关系表。");
            if (!aliases.Add(from.Alias))
                throw new InvalidOperationException($"UPDATE 联接别名 '{from.Alias}' 重复。");
        }
    }

    private static JoinBoundAssignment[] BindJoinAssignments(UpdateStatement statement, TableSchema schema)
    {
        var assignments = new List<JoinBoundAssignment>(statement.Assignments.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assignment in statement.Assignments)
        {
            if (!seen.Add(assignment.ColumnName))
                throw new InvalidOperationException($"UPDATE SET 中列 '{assignment.ColumnName}' 重复。");
            var column = schema.TryGetColumn(assignment.ColumnName)
                ?? throw new InvalidOperationException($"table '{schema.Name}' 中不存在列 '{assignment.ColumnName}'。");
            if (column.IsPrimaryKey)
                throw new InvalidOperationException("关系表联接 UPDATE 不支持更新 PRIMARY KEY 列。");
            if (column.IsRowVersion)
                throw new InvalidOperationException($"ROWVERSION 列 '{column.Name}' 由数据库自动维护，不允许显式赋值。");
            if (column.IsAutoIncrement)
                throw new InvalidOperationException($"AUTO_INCREMENT 列 '{column.Name}' 由数据库自动维护，不允许 UPDATE 显式赋值。");
            assignments.Add(new JoinBoundAssignment(
                column,
                assignment.Value,
                assignment.Value is DefaultValueExpression));
        }
        return [.. assignments];
    }

    public static RowsAffectedExecutionResult QueueDelete(SqlTransactionContext transaction, Tsdb tsdb, DeleteStatement statement, TableSchema schema)
        => QueueDelete(transaction, tsdb, statement, schema, out _);

    internal static RowsAffectedExecutionResult QueueDelete(
        SqlTransactionContext transaction,
        Tsdb tsdb,
        DeleteStatement statement,
        TableSchema schema,
        out IReadOnlyList<TableRowChange> changes, TriggerTransitionBudget? transitionBudget = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(schema);

        long? rowLimit = ResolveDeleteRowLimit(statement);
        var returningColumns = BindReturningColumns(statement.ReturningColumns, schema);
        if (rowLimit == 0)
        {
            changes = [];
            return CreateRowsAffectedResult(schema.Name, 0, "delete", returningColumns, []);
        }
        ThrowIfBufferedTargetMakesSubqueryViewInconsistent(transaction, schema, statement.Where);
        var where = TableInSubqueryExecutor.Materialize(tsdb, statement.Where, schema);
        var store = tsdb.Tables.Open(schema.ObjectName);
        var mutations = new List<TableRowMutation>();
        var rowChanges = new List<TableRowChange>();
        var returningRows = new List<object?[]>();
        IReadOnlyList<TableRow> candidateRows;
        bool predicateSatisfied;
        if (transaction.TryGetBufferedMutations(schema, out var buffered))
        {
            // 完整主键条件只需合并目标键；其他条件仍扫描叠加，避免漏掉事务内新增或改键行。
            candidateRows = TryLoadPrimaryKeyCandidateRowsWithOverlay(
                store,
                schema,
                where,
                buffered,
                out var primaryKeyRows)
                ? primaryKeyRows
                : ApplyMutationOverlay(schema, store.Scan(), buffered);
            predicateSatisfied = false;
        }
        else
        {
            candidateRows = LoadMutationCandidateRows(store, schema, where, out predicateSatisfied);
        }
        RecordMutationCandidateRows(store, schema, where, candidateRows.Count);

        foreach (var row in candidateRows)
        {
            if (rowLimit is { } maximumRows && mutations.Count >= maximumRows)
                break;
            SqlExecutor.ThrowIfCancellationRequested();
            if (!predicateSatisfied && !EvaluateWhere(where, schema, row.Values))
                continue;

            SqlRowRetentionBudget.RetainForExecution(row.Values);
            mutations.Add(new TableRowMutation(
                ExtractPrimaryKeyValues(schema, row.Values), NewValues: null, ExtractRowVersion(schema, row.Values))
            { ExpectedRowState = TableRowCodec.Encode(schema, row.Values), EncodedRowIdentity = schema.PrimaryKey.Count == 0 ? row.PrimaryKey.ToArray() : null });
            transitionBudget?.Add(row.Values, null);
            rowChanges.Add(new TableRowChange(schema, row.Values, NewValues: null));
            if (returningColumns.Length != 0)
                returningRows.Add(row.Values.ToArray());
        }

        // WHERE 对全部候选行求值成功后再合并，保证一条 DELETE 在事务缓冲中也是语句原子的。
        foreach (var mutation in mutations)
            transaction.AddOrMergeTableMutation(schema, mutation);

        changes = rowChanges;
        return CreateRowsAffectedResult(schema.Name, mutations.Count, "delete", returningColumns, returningRows);
    }

    private static void ThrowIfBufferedTargetMakesSubqueryViewInconsistent(
        SqlTransactionContext transaction,
        TableSchema schema,
        SqlExpression where)
    {
        if (TableInSubqueryExecutor.ContainsInSubquery(where)
            && transaction.TryGetBufferedMutations(schema, out _))
        {
            throw new NotSupportedException(
                $"轻事务中 table '{schema.Name}' 已有缓冲写时，不支持对该表执行带 IN 子查询的 UPDATE/DELETE。");
        }
    }

    public static RowsAffectedExecutionResult CommitTransaction(Tsdb tsdb, SqlTransactionContext transaction)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(transaction);

        transaction.ThrowIfCompleted();
        using var routineScope = RoutineExecutionContext.EnterRoot(SqlExecutionOptions.Default);
        using var transactionScope = SqlTransactionContext.EnterScope(transaction);
        int affected;
        try
        {
            transaction.BeginCommit();
            if (transaction.DeferredTriggerCount != 0 && RoutineExecutionContext.Current?.Options.CanWrite == false)
                throw new SonnetDB.Exceptions.RoutineExecutionException(
                    SonnetDB.Exceptions.RoutineErrorCodes.Forbidden, "提交延迟触发器需要数据库写权限。");

            if (transaction.HasDdlWorkspace)
            {
                SqlDdlTransactionWorkspace workspace = transaction.DetachDdlWorkspaceForCommit();
                try
                {
                    transaction.ValidateMutationSchemas(workspace.Tables.Catalog);
                    IReadOnlyDictionary<TableObjectName, IReadOnlyList<TableRowMutation>> mutations =
                        transaction.SnapshotTableMutations();
                    transaction.CheckCommitDeadline();
                    int workspaceAffected = mutations.Count == 0
                        ? 0
                        : workspace.Tables.ApplyTransaction(mutations);
                    transaction.EndDeferredExecution();
                    workspace.SourceDatabase.Tables.CommitDdlWorkspace(
                        workspace,
                        transaction.CommitContext?.Options.CancellationToken ?? CancellationToken.None);
                    transaction.WasCommitted = true;
                    workspace.Dispose();
                    transaction.ResolveRoutineInvocations(tsdb.Routines.Diagnostics, committed: true);
                    transaction.MarkCompleted();
                    return new RowsAffectedExecutionResult("*", workspaceAffected, "commit");
                }
                catch
                {
                    string journalPath = Path.GetFullPath(Path.Combine(
                        Path.GetDirectoryName(workspace.SourceDatabase.Tables.SchemaPath)!,
                        TableDdlTransactionJournal.FileName));
                    if (File.Exists(journalPath))
                        workspace.PreserveForRecovery();
                    else
                        workspace.DiscardAfterDetachedFailure();
                    throw;
                }
            }

            int CommitLocked()
            {
                transaction.ValidateMutationSchemas(tsdb.Tables.Catalog);
                // 延迟约束触发器与最终 mutation 快照共享 TableManager 锁，避免跨事务
                // 的最终状态检查发生 write skew；触发器产生的 mutation 也纳入本次提交。
                if (transaction.IsolationLevel == SqlTransactionIsolationLevel.Serializable)
                    tsdb.Tables.ExpandSerializableCascades(transaction);
                else
                    transaction.ExpandDeferredCascades(tsdb.Tables);
                SqlRoutineRuntime.ExecuteDeferredTriggers(tsdb, transaction);
                if (transaction.IsolationLevel == SqlTransactionIsolationLevel.Serializable)
                    tsdb.Tables.ExpandSerializableCascades(transaction);
                transaction.ValidateMutationSchemas(tsdb.Tables.Catalog);
                var mutations = transaction.SnapshotTableMutations();
                var reservationGenerations = transaction.SnapshotAutoIncrementReservationGenerations();
                foreach (var (tableName, expectedGeneration) in reservationGenerations)
                {
                    transaction.CheckCommitDeadline();
                    if (transaction.IsolationLevel == SqlTransactionIsolationLevel.Serializable)
                        continue; // 首次 reservation token 在全部依赖表锁内校验，返回统一序列化冲突。
                    long actualGeneration = tsdb.Tables.Open(tableName).Generation;
                    if (actualGeneration != expectedGeneration)
                    {
                        throw new InvalidOperationException(
                            $"table '{tableName}' 在 AUTO_INCREMENT 值预留后执行了 TRUNCATE；"
                            + $"预留 generation={expectedGeneration}，当前 generation={actualGeneration}，事务已拒绝提交。");
                    }
                }

                transaction.CheckCommitDeadline();
                if (transaction.IsolationLevel == SqlTransactionIsolationLevel.Serializable)
                    return tsdb.Tables.ApplySerializableTransaction(transaction, mutations);
                transaction.EndDeferredExecution();
                return tsdb.Tables.ApplyTransaction(mutations);
            }

            affected = tsdb.Tables.ExecuteCommitLocked(CommitLocked, transaction.CheckCommitDeadline);
        }
        catch (Exception exception)
        {
            string errorCode = SqlRoutineRuntime.GetErrorCode(exception);
            transaction.ResolveRoutineInvocations(tsdb.Routines.Diagnostics, committed: false,
                errorCode);
            transaction.MarkCompleted(commitOutcomeUnknown: errorCode == RoutineErrorCodes.CommitUnknown);
            throw;
        }

        transaction.WasCommitted = true;
        transaction.ResolveRoutineInvocations(tsdb.Routines.Diagnostics, committed: true);
        transaction.MarkCompleted();
        return new RowsAffectedExecutionResult("*", affected, "commit");
    }

    public static SelectExecutionResult ShowTables(Tsdb tsdb)
    {
        ArgumentNullException.ThrowIfNull(tsdb);

        var snapshot = tsdb.Tables.Catalog.Snapshot();
        var rows = new List<IReadOnlyList<object?>>(snapshot.Count);
        foreach (var schema in snapshot)
            rows.Add(new object?[] { schema.Name });
        return new SelectExecutionResult(_nameColumns, rows);
    }

    public static SelectExecutionResult DescribeTable(Tsdb tsdb, string name)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var schema = tsdb.Tables.Catalog.TryGet(name)
            ?? throw new InvalidOperationException($"table '{name}' 不存在。");
        var rows = new List<IReadOnlyList<object?>>(schema.Columns.Count);
        foreach (var column in schema.Columns)
        {
            rows.Add(new object?[]
            {
                column.Name,
                FormatTableColumnType(column.DataType),
                column.IsNullable,
                column.IsPrimaryKey,
                (long)column.Ordinal,
                column.DefaultExpressionSql,
                column.IsAutoIncrement,
            });
        }

        return new SelectExecutionResult(_describeTableColumns, rows);
    }

    /// <summary>执行 <c>ANALYZE TABLE</c> 并返回本次统计摘要。</summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="statement">ANALYZE 语句。</param>
    /// <returns>统计快照的摘要行。</returns>
    public static SelectExecutionResult ExecuteAnalyze(Tsdb tsdb, AnalyzeTableStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        TableStore store = tsdb.Tables.Open(statement.TableName);
        TableStatistics statistics = store.RefreshStatistics(
            cancellationToken: SqlQueryResources.Current?.CancellationToken ?? default);
        return new SelectExecutionResult(
            _analyzeColumns,
            [new object?[]
            {
                statement.TableName,
                statistics.RowCount,
                statistics.LogicalPageCount,
                statistics.AverageRowWidth,
                statistics.SampledRows,
                statistics.SampleRate,
                statistics.IsComplete,
                statistics.RefreshedAtUtc,
                statistics.SourceSequence,
                statistics.Indexes.Count,
            }]);
    }

    public static SelectExecutionResult ShowIndexes(Tsdb tsdb, string tableName)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var schema = tsdb.Tables.Catalog.TryGet(tableName)
            ?? throw new InvalidOperationException($"table '{tableName}' 不存在。");
        var rows = new List<IReadOnlyList<object?>>(schema.Indexes.Count);
        foreach (var index in schema.Indexes.OrderBy(static i => i.Name, StringComparer.Ordinal))
        {
            rows.Add(new object?[]
            {
                index.Name,
                index.IsUnique,
                FormatIndexColumns(index),
                new DateTime(index.CreatedAtUtcTicks, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture),
            });
        }

        return new SelectExecutionResult(_showIndexColumns, rows);
    }

    public static object? ConvertLiteralForIndex(TableSchema schema, string columnName, SqlExpression expression)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(expression);

        var column = schema.TryGetColumn(columnName)
            ?? throw new InvalidOperationException($"table '{schema.Name}' 中不存在列 '{columnName}'。");
        return ConvertTableValue(expression, column);
    }

    private static TableColumn[] BindInsertColumns(InsertStatement statement, TableSchema schema)
    {
        if (statement.ColumnRoleHints.Any(static role => role is not null))
            throw new InvalidOperationException("INSERT 的 TAG / FIELD 列角色提示仅适用于 measurement。");

        if (statement.IsDefaultValues)
        {
            if (statement.Columns.Count != 0
                || statement.Rows.Count != 1
                || statement.Rows[0].Count != 0)
            {
                throw new InvalidOperationException("INSERT DEFAULT VALUES AST 的列和值必须为空。");
            }
        }

        var bindings = new TableColumn[statement.Columns.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < statement.Columns.Count; i++)
        {
            var name = statement.Columns[i];
            if (!seen.Add(name))
                throw new InvalidOperationException($"INSERT 列列表中列 '{name}' 重复。");

            bindings[i] = schema.TryGetColumn(name)
                ?? throw new InvalidOperationException($"table '{schema.Name}' 中不存在列 '{name}'。");
        }

        return bindings;
    }

    private static object? ConvertInsertValue(SqlExpression expression, TableColumn column, TableSchema schema)
    {
        if (expression is not DefaultValueExpression)
        {
            bool decimalContext = column.DataType == TableColumnType.Decimal;
            var bound = BindInsertValueExpression(expression, decimalContext, column.Name);
            if (decimalContext)
                bound = SqlScalarOperations.InDecimalContext(bound);
            // 绑定阶段已遍历全部分支并拒绝列引用；求值器不会读取这个空行。
            return ConvertTableValue(EvaluateScalar(bound, schema, Array.Empty<object?>()), column);
        }

        return TryEvaluateColumnDefault(column, out var defaultValue)
            ? defaultValue
            : null;
    }

    /// <summary>
    /// 校验 INSERT VALUES 的无行标量表达式；不执行函数或常量运算，并延后分支中的精确 Decimal 解析。
    /// </summary>
    private static SqlExpression BindInsertValueExpression(SqlExpression expression, bool decimalContext, string columnName)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int visited = 0;
        return Bind(expression, decimalContext, 0);

        SqlExpression Bind(SqlExpression node, bool exactDecimal, int depth)
        {
            if (++visited > 4096 || depth > 64 || System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds > 1)
                throw new InvalidOperationException("INSERT VALUES 表达式超出有界校验预算。");
            SqlExecutor.ThrowIfCancellationRequested();
            switch (node)
            {
                case LiteralExpression { Kind: SqlLiteralKind.Float, NumericText: not null } literal when exactDecimal:
                    // CAST 复用现有原数值文本解析，只有实际选中的 CASE/COALESCE 分支才执行。
                    return new CastExpression(literal, SqlDataType.Decimal);
                case LiteralExpression or DurationLiteralExpression or MaterializedSubqueryValueExpression:
                    return node;
                case CastExpression cast:
                    if (cast.TargetType is SqlDataType.Vector or SqlDataType.GeoPoint)
                        throw new NotSupportedException($"CAST 当前不支持目标类型 {cast.TargetType}。");
                    return cast with { Operand = Bind(cast.Operand, cast.TargetType == SqlDataType.Decimal, depth + 1) };
                case UnaryExpression unary when unary.Operator is SqlUnaryOperator.Negate or SqlUnaryOperator.Not:
                    return unary with { Operand = Bind(unary.Operand, exactDecimal && unary.Operator == SqlUnaryOperator.Negate, depth + 1) };
                case BinaryExpression binary when IsArithmeticOperator(binary.Operator)
                    || binary.Operator is SqlBinaryOperator.And or SqlBinaryOperator.Or || IsComparisonOperator(binary.Operator):
                    bool arithmeticDecimal = exactDecimal && IsArithmeticOperator(binary.Operator);
                    return binary with
                    {
                        Left = Bind(binary.Left, arithmeticDecimal, depth + 1),
                        Right = Bind(binary.Right, arithmeticDecimal, depth + 1),
                    };
                case IsNullExpression isNull:
                    return isNull with { Operand = Bind(isNull.Operand, false, depth + 1) };
                case InExpression { Subquery: null } inExpression:
                    if (inExpression.Values.Count > 4096)
                        throw new InvalidOperationException("INSERT VALUES 的 IN 列表超出校验预算。");
                    return inExpression with
                    {
                        Value = Bind(inExpression.Value, false, depth + 1),
                        Values = inExpression.Values.Select(value => Bind(value, false, depth + 1)).ToArray(),
                    };
                case CaseExpression caseExpression:
                    if (caseExpression.WhenClauses.Count > 2048)
                        throw new InvalidOperationException("INSERT VALUES 的 CASE 分支超出校验预算。");
                    return caseExpression with
                    {
                        WhenClauses = caseExpression.WhenClauses.Select(clause => new CaseWhenClause(
                            Bind(clause.Condition, false, depth + 1), Bind(clause.Result, exactDecimal, depth + 1))).ToArray(),
                        Else = caseExpression.Else is null ? null : Bind(caseExpression.Else, exactDecimal, depth + 1),
                    };
                case FunctionCallExpression function:
                    if (function.IsStar || function.IsDistinct || function.Over is not null
                        || FunctionRegistry.TryGetAggregate(function.Name, out _)
                        || FunctionRegistry.TryGetWindow(function.Name, out _))
                        throw new InvalidOperationException($"INSERT VALUES 不支持标量函数 '{function.Name}' 的调用形式。");
                    if (FunctionRegistry.TryGetScalar(function.Name, out var scalarFunction))
                        ValidateScalarFunctionArgumentCount(function, scalarFunction);
                    else
                        throw new InvalidOperationException($"INSERT VALUES 不支持标量函数 '{function.Name}'。");
                    if (function.Arguments.Count > 4096)
                        throw new InvalidOperationException("INSERT VALUES 的函数参数超出校验预算。");
                    bool coalesceDecimal = exactDecimal && string.Equals(function.Name, "coalesce", StringComparison.OrdinalIgnoreCase);
                    return function with { Arguments = function.Arguments.Select(argument => Bind(argument, coalesceDecimal, depth + 1)).ToArray() };
                case IdentifierExpression identifier:
                    throw new InvalidOperationException($"INSERT VALUES 中不能引用列 '{identifier.Name}'。");
                default:
                    throw new InvalidOperationException($"列 '{columnName}' 的 INSERT VALUES 不支持表达式 '{node.GetType().Name}'。");
            }
        }
    }

    private static BoundColumnDefault[] BindInsertDefaults(
        TableSchema schema,
        IReadOnlyList<TableColumn> bindings)
    {
        var assignedOrdinals = bindings
            .Select(static column => column.Ordinal)
            .ToHashSet();
        return schema.Columns
            .Where(column => column.DefaultExpressionSql is not null
                && !assignedOrdinals.Contains(column.Ordinal))
            .Select(static column => new BoundColumnDefault(
                column,
                SqlParser.ParsePredicate(column.DefaultExpressionSql!)))
            .ToArray();
    }

    private static void ApplyInsertDefaults(
        IReadOnlyList<BoundColumnDefault> defaults,
        object?[] values)
    {
        foreach (var binding in defaults)
            values[binding.Column.Ordinal] = EvaluateAndConvertDefault(binding.Expression, binding.Column);
    }

    internal static bool TryEvaluateColumnDefault(TableColumn column, out object? value)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (column.DefaultExpressionSql is null)
        {
            value = null;
            return false;
        }

        value = EvaluateAndConvertDefault(
            SqlParser.ParsePredicate(column.DefaultExpressionSql),
            column);
        return true;
    }

    private static BoundAssignment[] BindAssignments(UpdateStatement statement, TableSchema schema)
    {
        var assignments = new List<BoundAssignment>(statement.Assignments.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assignment in statement.Assignments)
        {
            if (!seen.Add(assignment.ColumnName))
                throw new InvalidOperationException($"UPDATE SET 中列 '{assignment.ColumnName}' 重复。");

            var column = schema.TryGetColumn(assignment.ColumnName)
                ?? throw new InvalidOperationException($"table '{schema.Name}' 中不存在列 '{assignment.ColumnName}'。");
            if (column.IsPrimaryKey && (schema.PrimaryKey.Count != 1 || column.DataType != TableColumnType.Int64))
                throw new NotSupportedException("UPDATE PRIMARY KEY 仅支持普通单列 INT 主键。");
            if (column.IsRowVersion)
                throw new InvalidOperationException($"ROWVERSION 列 '{column.Name}' 由数据库自动维护，不允许显式赋值。");
            if (column.IsAutoIncrement)
                throw new InvalidOperationException($"AUTO_INCREMENT 列 '{column.Name}' 由数据库自动维护，不允许 UPDATE 显式赋值。");

            if (assignment.Value is DefaultValueExpression)
            {
                assignments.Add(new BoundAssignment(column, assignment.Value, UsesDefault: true));
                continue;
            }

            ValidateTableValueExpression(assignment.Value, schema, "UPDATE SET");

            assignments.Add(new BoundAssignment(column, assignment.Value, UsesDefault: false));
        }

        return [.. assignments];
    }

    private static void ValidatePrimaryKeyAssignments(
        Tsdb tsdb, TableSchema schema, IReadOnlyList<BoundAssignment> assignments)
    {
        if (assignments.Any(static assignment => assignment.Column.IsPrimaryKey))
            tsdb.Tables.ValidatePrimaryKeyUpdate(schema.Name);
    }

    private static void ValidatePrimaryKeyUpdateTargets(
        TableStore store, TableSchema schema, IReadOnlyList<TableRowMutation> mutations,
        IReadOnlyList<TableRowMutation>? buffered)
    {
        if (schema.PrimaryKey.Count == 0)
            return;
        var targets = new HashSet<byte[]>(SonnetDB.Kv.KvKeyComparer.Instance);
        foreach (var mutation in mutations)
        {
            byte[] oldKey = TableKeyCodec.EncodePrimaryKeyValues(schema, mutation.PrimaryKeyValues!);
            byte[] newKey = TableKeyCodec.EncodePrimaryKey(schema, mutation.NewValues!);
            if (oldKey.AsSpan().SequenceEqual(newKey))
                continue;
            if (!targets.Add(newKey)
                || store.GetByPrimaryKey(ExtractPrimaryKeyValues(schema, mutation.NewValues!)) is not null
                || (buffered is not null && buffered.Any(previous => previous.NewValues is not null
                    && TableKeyCodec.EncodePrimaryKey(schema, previous.NewValues).AsSpan().SequenceEqual(newKey))))
                throw new TableConstraintException(TableConstraintException.UniqueViolation,
                    schema.Name, "PRIMARY KEY", $"table '{schema.Name}' 中目标主键已存在；不支持在同一事务中复用仍已持久化的主键。");
        }
    }

    private static object? EvaluateAssignment(
        BoundAssignment assignment,
        TableSchema schema,
        IReadOnlyList<object?> row)
    {
        if (assignment.UsesDefault)
        {
            return TryEvaluateColumnDefault(assignment.Column, out var defaultValue)
                ? defaultValue
                : null;
        }

        var evaluated = EvaluateScalar(assignment.Column.DataType == TableColumnType.Decimal
            ? SqlScalarOperations.InDecimalContext(assignment.Value) : assignment.Value, schema, row);
        return ConvertTableValue(evaluated, assignment.Column);
    }

    /// <summary>
    /// 在扫描行之前校验关系表值表达式，确保空结果也会报告未知列、错误参数或常量运算错误。
    /// </summary>
    private static void ValidateTableValueExpression(
        SqlExpression expression,
        TableSchema schema,
        string context)
    {
        switch (expression)
        {
            case LiteralExpression or DurationLiteralExpression:
                return;
            case CastExpression cast:
                ValidateTableValueExpression(cast.Operand, schema, context);
                if (IsConstantArithmeticExpression(cast.Operand))
                    _ = SqlCastOperations.Convert(EvaluateScalar(cast.Operand, schema, Array.Empty<object?>()), cast.TargetType);
                return;
            case IdentifierExpression identifier:
                _ = schema.TryGetColumn(identifier.Name)
                    ?? throw new InvalidOperationException($"{context} 中引用了未知列 '{identifier.Name}'。");
                return;
            case UnaryExpression { Operator: SqlUnaryOperator.Negate } unary:
                ValidateTableValueExpression(unary.Operand, schema, context);
                ValidateConstantArithmeticExpression(unary, schema);
                return;
            case BinaryExpression binary when IsArithmeticOperator(binary.Operator):
                ValidateTableValueExpression(binary.Left, schema, context);
                ValidateTableValueExpression(binary.Right, schema, context);
                ValidateConstantArithmeticExpression(binary, schema);
                return;
            case BinaryExpression binary when binary.Operator is SqlBinaryOperator.And or SqlBinaryOperator.Or
                || IsComparisonOperator(binary.Operator):
                ValidateTablePredicate(binary, schema, context);
                return;
            case UnaryExpression { Operator: SqlUnaryOperator.Not } unary:
                ValidateTablePredicate(unary, schema, context);
                return;
            case IsNullExpression isNull:
                ValidateTablePredicate(isNull, schema, context);
                return;
            case InExpression inExpression:
                ValidateTablePredicate(inExpression, schema, context);
                return;
            case CaseExpression caseExpression:
                foreach (var when in caseExpression.WhenClauses)
                {
                    ValidateTablePredicate(when.Condition, schema, context);
                    ValidateTableValueExpression(when.Result, schema, context);
                }
                if (caseExpression.Else is not null)
                    ValidateTableValueExpression(caseExpression.Else, schema, context);
                return;
            case FunctionCallExpression function
                when string.Equals(function.Name, "json_value", StringComparison.OrdinalIgnoreCase):
                ValidateJsonValueFunction(function, schema, context);
                return;
            case FunctionCallExpression function when !function.IsStar
                && FunctionRegistry.TryGetScalar(function.Name, out var scalarFunction):
                ValidateScalarFunctionArgumentCount(function, scalarFunction);
                foreach (var argument in function.Arguments)
                    ValidateTableValueExpression(argument, schema, context);
                return;
            default:
                throw new InvalidOperationException(
                    $"{context} 暂不支持表达式 '{expression.GetType().Name}'。");
        }
    }

    /// <summary>
    /// 校验关系表 CASE WHEN 中使用的布尔谓词及其标量叶子节点。
    /// </summary>
    private static void ValidateTablePredicate(
        SqlExpression expression,
        TableSchema schema,
        string context)
    {
        switch (expression)
        {
            case BinaryExpression binary when binary.Operator is SqlBinaryOperator.And or SqlBinaryOperator.Or
                || IsComparisonOperator(binary.Operator):
                ValidateTablePredicate(binary.Left, schema, context);
                ValidateTablePredicate(binary.Right, schema, context);
                return;
            case UnaryExpression { Operator: SqlUnaryOperator.Not } unary:
                ValidateTablePredicate(unary.Operand, schema, context);
                return;
            case IsNullExpression isNull:
                ValidateTableValueExpression(isNull.Operand, schema, context);
                return;
            case InExpression { Subquery: null } inExpression:
                ValidateTableValueExpression(inExpression.Value, schema, context);
                foreach (var item in inExpression.Values)
                    ValidateTableValueExpression(item, schema, context);
                return;
            case InExpression:
                throw new InvalidOperationException($"{context} 的 CASE 条件暂不支持 IN 子查询。");
            default:
                ValidateTableValueExpression(expression, schema, context);
                return;
        }
    }

    /// <summary>
    /// 校验关系表 json_value 的参数形状，并递归校验 JSON 来源与逐行路径表达式。
    /// </summary>
    private static void ValidateJsonValueFunction(
        FunctionCallExpression function,
        TableSchema schema,
        string context)
    {
        if (function.IsStar || function.IsDistinct || function.Over is not null
            || function.Arguments.Count != 2)
        {
            throw new InvalidOperationException("json_value 需要两个标量参数：JSON 文本和 JSON path。");
        }

        ValidateTableValueExpression(function.Arguments[0], schema, context);
        ValidateTableValueExpression(function.Arguments[1], schema, context);
    }

    /// <summary>
    /// 对不含列和函数的常量算术子树立即求值，使类型、除零和溢出错误不依赖是否扫描到行。
    /// </summary>
    private static void ValidateConstantArithmeticExpression(
        SqlExpression expression,
        TableSchema schema)
    {
        if (IsConstantArithmeticExpression(expression))
            _ = EvaluateScalar(expression, schema, Array.Empty<object?>());
    }

    /// <summary>
    /// 判断表达式是否只由字面量、duration、一元负号和基础算术构成。
    /// </summary>
    private static bool IsConstantArithmeticExpression(SqlExpression expression)
        => expression switch
        {
            LiteralExpression or DurationLiteralExpression => true,
            CastExpression cast => IsConstantArithmeticExpression(cast.Operand),
            UnaryExpression { Operator: SqlUnaryOperator.Negate } unary =>
                IsConstantArithmeticExpression(unary.Operand),
            BinaryExpression binary when IsArithmeticOperator(binary.Operator) =>
                IsConstantArithmeticExpression(binary.Left)
                && IsConstantArithmeticExpression(binary.Right),
            _ => false,
        };

    /// <summary>
    /// 在扫描关系表前校验标量函数参数个数，保证空结果语句也能报告调用错误。
    /// </summary>
    private static void ValidateScalarFunctionArgumentCount(
        FunctionCallExpression function,
        IScalarFunction scalarFunction)
    {
        if (function.Arguments.Count < scalarFunction.MinArgumentCount
            || function.Arguments.Count > scalarFunction.MaxArgumentCount)
        {
            string expected = scalarFunction.MinArgumentCount == scalarFunction.MaxArgumentCount
                ? scalarFunction.MinArgumentCount.ToString(CultureInfo.InvariantCulture)
                : $"{scalarFunction.MinArgumentCount}~{scalarFunction.MaxArgumentCount}";
            throw new InvalidOperationException(
                $"函数 {function.Name} 需要 {expected} 个参数，实际为 {function.Arguments.Count}。");
        }
    }

    internal static void AssignTriggerNew(TableSchema schema, object?[] values, string columnName, object? value)
    {
        var column = schema.TryGetColumn(columnName)
            ?? throw new InvalidOperationException($"BEFORE 引用了未知列 '{columnName}'。");
        if (column.IsRowVersion || column.IsAutoIncrement)
            throw new InvalidOperationException("BEFORE 不允许改写引擎生成列。");
        values[column.Ordinal] = ConvertTableValue(value, column);
    }

    private static void ValidateRequiredColumns(TableSchema schema, IReadOnlyList<object?> values)
    {
        DecimalDeclarationValidator.ValidateForWrite(schema, values);
        if (values.Count != schema.Columns.Count)
            throw new InvalidOperationException("内部错误：行值数量与 schema 列数量不一致。");

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            var column = schema.Columns[i];
            if (values[i] is null && !column.IsNullable && !column.IsAutoIncrement)
                throw new InvalidOperationException($"列 '{column.Name}' 不允许为 NULL。");
        }
    }

    private static void ApplyInsertRowVersion(TableSchema schema, object?[] values)
    {
        if (schema.RowVersionColumn is { } column)
            values[column.Ordinal] = 1L;
    }

    private static void ApplyUpdateRowVersion(TableSchema schema, object?[] values, long? expectedRowVersion)
    {
        if (schema.RowVersionColumn is not { } column)
            return;

        values[column.Ordinal] = checked((expectedRowVersion ?? 0L) + 1L);
    }

    private static long? ExtractRowVersion(TableSchema schema, IReadOnlyList<object?> values)
    {
        if (schema.RowVersionColumn is not { } column)
            return null;

        return values[column.Ordinal] is null
            ? 0L
            : Convert.ToInt64(values[column.Ordinal], CultureInfo.InvariantCulture);
    }

    private static void ThrowIfStaleRowVersionPredicate(
        TableSchema schema,
        TableStore store,
        SqlExpression where,
        int matchedRows)
    {
        if (matchedRows != 0 || schema.RowVersionColumn is not { } rowVersionColumn)
            return;
        if (!TryExtractPrimaryKeyValues(schema, where, allowExtraPredicates: true, out var keyValues))
            return;
        if (!TryCollectEqualityExpressions(where, allowNonEquality: true, out var equalityByColumn))
            return;
        if (!equalityByColumn.TryGetValue(rowVersionColumn.Name, out var expectedExpression))
            return;

        var existing = store.GetByPrimaryKey(keyValues);
        if (existing is null)
            return;

        var expected = ConvertTableValue(expectedExpression, rowVersionColumn);
        var actual = existing.Values[rowVersionColumn.Ordinal];
        if (!ValuesEqual(expected, actual))
        {
            throw new TableConstraintException(
                TableConstraintException.ConcurrencyConflict,
                schema.Name,
                rowVersionColumn.Name,
                $"table '{schema.Name}' 乐观并发冲突：列 '{rowVersionColumn.Name}' 当前版本已变化。");
        }
    }

    internal static IReadOnlyList<TableRow> LoadCandidateRows(
        TableStore store,
        TableSchema schema,
        SqlExpression? where)
    {
        if (TryExtractPrimaryKeyValues(
            schema,
            where,
            allowExtraPredicates: true,
            out var keyValues,
            allowNonEqualityExtraPredicates: true))
        {
            var row = store.GetByPrimaryKey(keyValues);
            return row is null ? Array.Empty<TableRow>() : [row];
        }

        // 现场批量合成查询通常是单列主键 IN；批量点读可避免读取包含图片的大量无关行。
        if (TryLoadInCandidateRows(store, schema, where, out var inRows))
            return inRows;

        if (ChooseBestIndexAccessPlan(store, schema, where) is { } plan)
        {
            if (plan.Range is not null)
                return store.GetByIndexRange(plan.Index, plan.EqualityPrefixValues, plan.Range);

            return plan.IsFullEquality
                ? store.GetByIndex(plan.Index, plan.EqualityPrefixValues)
                : store.GetByIndexPrefix(plan.Index, plan.EqualityPrefixValues);
        }

        if (TryChooseIndexUnionPlan(schema, where, out var unionPlan, out _)
            && TryLoadIndexUnionRows(store, schema, unionPlan, out var unionRows, out _))
        {
            return unionRows;
        }

        return store.Scan();
    }

    /// <summary>按安全的主键或复合索引正向 IN 形状加载候选行，失败时返回 false 交给既有规划器。</summary>
    private static bool TryLoadInCandidateRows(
        TableStore store,
        TableSchema schema,
        SqlExpression? where,
        out IReadOnlyList<TableRow> rows)
    {
        rows = Array.Empty<TableRow>();
        if (!TryChooseInAccessPlan(schema, where, out var plan))
            return false;

        rows = plan.UsesPrimaryKey
            ? store.GetByEncodedPrimaryKeys(schema, plan.LookupKeys)
            : store.GetByEncodedIndexPrefixes(
                plan.Index!,
                plan.LookupKeys,
                IsUniqueInPointLookup(plan));
        return true;
    }

    /// <summary>识别完整主键批量点查或二级索引的连续等值前缀加下一列 IN，并完成键值转换。</summary>
    internal static bool TryChooseInAccessPlan(
        TableSchema schema,
        SqlExpression? where,
        out TableInAccessPlan plan)
        => TryChooseInAccessPlan(schema, where, equalityCollectionTestHook: null, out plan);

    /// <summary>识别 IN 批量访问计划，并允许测试观察复合索引等值前缀的收集动作。</summary>
    /// <param name="schema">目标表结构。</param>
    /// <param name="where">待规划的 WHERE 谓词。</param>
    /// <param name="equalityCollectionTestHook">开始收集等值前缀时触发的测试钩子；生产调用传空。</param>
    /// <param name="plan">成功选择的 IN 批量访问计划。</param>
    internal static bool TryChooseInAccessPlan(
        TableSchema schema,
        SqlExpression? where,
        Action? equalityCollectionTestHook,
        out TableInAccessPlan plan)
    {
        plan = null!;
        if (where is null)
            return false;

        InExpression? inExpression = null;
        foreach (var leaf in FlattenAnd(where))
        {
            if (leaf is not InExpression { Negated: false, Subquery: null } candidate)
                continue;
            if (inExpression is not null)
                return false;
            inExpression = candidate;
        }

        if (inExpression?.Value is not IdentifierExpression identifier)
        {
            return false;
        }

        TableColumn? column = schema.TryGetColumn(identifier.Name);
        if (column is null)
            return false;

        TableIndex? index = null;
        IReadOnlyList<object?> equalityPrefixValues = [];
        bool usesPrimaryKey = schema.PrimaryKey.Count == 1
            && string.Equals(schema.PrimaryKey[0], column.Name, StringComparison.Ordinal);
        Dictionary<string, SqlExpression>? equalityByColumn = null;
        // 仅当末列为 IN 且其余主键列全部精确绑定时，每个候选值才对应一个完整物理键。
        if (schema.PrimaryKey.Count > 1
            && string.Equals(schema.PrimaryKey[^1], column.Name, StringComparison.Ordinal))
        {
            equalityCollectionTestHook?.Invoke();
            if (!TryCollectEqualityExpressions(where, allowNonEquality: true, out equalityByColumn))
                equalityByColumn.Clear();
            usesPrimaryKey = TryBindPrimaryKeyPrefix(
                schema, equalityByColumn, schema.PrimaryKey.Count - 1, out equalityPrefixValues);
        }
        if (!usesPrimaryKey)
        {
            int bestMatchedColumns = 0;
            bool hasPrefixedIndexCandidate = false;

            // 单列及 IN 位于首列的索引无需解析其他谓词，先走零前缀选择以保留低分配快路。
            foreach (TableIndex candidate in schema.Indexes)
            {
                if (!string.IsNullOrWhiteSpace(candidate.JsonPath))
                    continue;

                int inColumnOrdinal = FindIndexColumnOrdinal(candidate, column.Name);
                if (inColumnOrdinal < 0)
                    continue;
                if (inColumnOrdinal > 0)
                {
                    hasPrefixedIndexCandidate = true;
                    continue;
                }

                const int matchedColumns = 1;
                if (candidate.IsUnique
                    && matchedColumns < candidate.Columns.Count
                    && HasNullableUnmatchedIndexColumn(schema, candidate, matchedColumns))
                {
                    continue;
                }

                if (IsPreferredInIndexCandidate(candidate, matchedColumns, index, bestMatchedColumns))
                {
                    index = candidate;
                    bestMatchedColumns = matchedColumns;
                }
            }

            if (hasPrefixedIndexCandidate)
            {
                if (equalityByColumn is null)
                {
                    equalityCollectionTestHook?.Invoke();
                    if (!TryCollectEqualityExpressions(where, allowNonEquality: true, out equalityByColumn))
                        equalityByColumn.Clear();
                }

                foreach (TableIndex candidate in schema.Indexes)
                {
                    if (!string.IsNullOrWhiteSpace(candidate.JsonPath))
                        continue;

                    int inColumnOrdinal = FindIndexColumnOrdinal(candidate, column.Name);
                    if (inColumnOrdinal <= 0)
                        continue;

                    var prefix = new List<object?>(inColumnOrdinal);
                    bool prefixBound = true;
                    for (int ordinal = 0; ordinal < inColumnOrdinal; ordinal++)
                    {
                        string prefixColumnName = candidate.Columns[ordinal];
                        if (!equalityByColumn.TryGetValue(prefixColumnName, out SqlExpression? expression))
                        {
                            prefixBound = false;
                            break;
                        }

                        TableColumn prefixColumn = schema.TryGetColumn(prefixColumnName)
                            ?? throw new InvalidOperationException(
                                $"索引 '{candidate.Name}' 引用了未知列 '{prefixColumnName}'。");
                        if (!CanUseIndexEqualityLookup(prefixColumn, expression))
                        {
                            prefixBound = false;
                            break;
                        }
                        try
                        {
                            prefix.Add(ConvertTableValue(expression, prefixColumn));
                        }
                        catch (Exception exception) when (exception is InvalidOperationException
                            or ArgumentOutOfRangeException
                            or InvalidCastException
                            or FormatException
                            or OverflowException)
                        {
                            prefixBound = false;
                            break;
                        }
                    }
                    if (!prefixBound)
                        continue;

                    int matchedColumns = inColumnOrdinal + 1;
                    if (candidate.IsUnique
                        && matchedColumns < candidate.Columns.Count
                        && HasNullableUnmatchedIndexColumn(schema, candidate, matchedColumns))
                    {
                        continue;
                    }

                    if (IsPreferredInIndexCandidate(candidate, matchedColumns, index, bestMatchedColumns))
                    {
                        index = candidate;
                        bestMatchedColumns = matchedColumns;
                        equalityPrefixValues = prefix;
                    }
                }
            }

            if (index is null)
                return false;
        }

        var lookupKeys = new List<byte[]>(inExpression.Values.Count);
        var seen = new HashSet<byte[]>(inExpression.Values.Count, KvKeyComparer.Instance);
        foreach (var expression in inExpression.Values)
        {
            object? value;
            try
            {
                var valueExpression = column.DataType == TableColumnType.Decimal
                    ? SqlScalarOperations.InDecimalContext(expression) : expression;
                value = valueExpression switch
                {
                    LiteralExpression literal => EvaluateLiteral(literal),
                    UnaryExpression
                    {
                        Operator: SqlUnaryOperator.Negate,
                        Operand: LiteralExpression negatedLiteral,
                    } => NegateLiteral(negatedLiteral),
                    DurationLiteralExpression duration => duration.Milliseconds,
                    MaterializedSubqueryValueExpression materialized => materialized.Value,
                    _ => throw new InvalidOperationException("IN 值不是可直接绑定的字面量。"),
                };
                if (value is null)
                    continue;
                if (!CanUsePrimaryKeyPointLookup(column.DataType, value))
                    return false;
                value = ConvertTableValue(value, column);
                if (value is null)
                    continue;
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or ArgumentOutOfRangeException
                or InvalidCastException
                or FormatException
                or OverflowException)
            {
                return false;
            }

            byte[] encoded = EncodeInLookupKey(
                schema,
                index,
                usesPrimaryKey,
                equalityPrefixValues,
                value);
            if (seen.Add(encoded))
                lookupKeys.Add(encoded);
        }

        // 规划阶段产生的物理键会直接交给单快照 MultiGet，避免执行阶段按每个 IN 值再次分配和编码。
        plan = new TableInAccessPlan(index, usesPrimaryKey, equalityPrefixValues, lookupKeys);
        return true;
    }

    /// <summary>返回目标列在索引中的序号；索引不包含该列时返回 -1。</summary>
    private static int FindIndexColumnOrdinal(TableIndex index, string columnName)
    {
        for (int ordinal = 0; ordinal < index.Columns.Count; ordinal++)
        {
            if (string.Equals(index.Columns[ordinal], columnName, StringComparison.Ordinal))
                return ordinal;
        }

        return -1;
    }

    /// <summary>按唯一点读、匹配列数和完整前缀的既有顺序比较 IN 索引候选。</summary>
    private static bool IsPreferredInIndexCandidate(
        TableIndex candidate,
        int candidateMatchedColumns,
        TableIndex? current,
        int currentMatchedColumns)
    {
        if (current is null)
            return true;

        bool candidateIsUniquePoint = candidate.IsUnique
            && candidateMatchedColumns == candidate.Columns.Count;
        bool currentIsUniquePoint = current.IsUnique
            && currentMatchedColumns == current.Columns.Count;
        if (candidateIsUniquePoint != currentIsUniquePoint)
            return candidateIsUniquePoint;
        if (candidateMatchedColumns != currentMatchedColumns)
            return candidateMatchedColumns > currentMatchedColumns;

        bool candidateIsFullPrefix = candidateMatchedColumns == candidate.Columns.Count;
        bool currentIsFullPrefix = currentMatchedColumns == current.Columns.Count;
        return candidateIsFullPrefix && !currentIsFullPrefix;
    }

    /// <summary>为主键或二级索引点查生成稳定去重键。</summary>
    private static byte[] EncodeInLookupKey(
        TableSchema schema,
        TableIndex? index,
        bool usesPrimaryKey,
        IReadOnlyList<object?> equalityPrefixValues,
        object value)
    {
        object?[] lookupValues = BuildInLookupValues(equalityPrefixValues, value);
        return usesPrimaryKey
            ? TableKeyCodec.EncodePrimaryKeyValues(schema, lookupValues)
            : TableIndexCodec.EncodeLookupPrefix(index!, lookupValues, schema)!;
    }

    /// <summary>把已绑定的索引等值前缀和一个 IN 值组合为连续物理查找键。</summary>
    private static object?[] BuildInLookupValues(
        IReadOnlyList<object?> equalityPrefixValues,
        object value)
    {
        var lookupValues = new object?[equalityPrefixValues.Count + 1];
        for (int prefixIndex = 0; prefixIndex < equalityPrefixValues.Count; prefixIndex++)
            lookupValues[prefixIndex] = equalityPrefixValues[prefixIndex];
        lookupValues[^1] = value;
        return lookupValues;
    }

    /// <summary>
    /// A materialized positive IN over a single-column primary key can use point reads. This is
    /// especially important for cleanup queries whose rows contain large image/video values.
    /// </summary>
    private static IReadOnlyList<TableRow> LoadMutationCandidateRows(
        TableStore store,
        TableSchema schema,
        SqlExpression where,
        out bool predicateSatisfied)
    {
        predicateSatisfied = false;
        if (schema.PrimaryKey.Count != 1
            || where is not InExpression
            {
                Negated: false,
                Subquery: null,
                Value: IdentifierExpression identifier,
            } inExpression
            || !string.Equals(identifier.Name, schema.PrimaryKey[0], StringComparison.Ordinal)
            || (identifier.Qualifier is not null
                && !string.Equals(identifier.Qualifier, schema.Name, StringComparison.Ordinal))
            || inExpression.Values.Any(static value => value is not MaterializedSubqueryValueExpression))
        {
            return LoadCandidateRows(store, schema, where);
        }

        var primaryKeyColumn = schema.TryGetColumn(schema.PrimaryKey[0])!;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<TableRow>(inExpression.Values.Count);
        foreach (var expression in inExpression.Values.Cast<MaterializedSubqueryValueExpression>())
        {
            if (expression.Value is null)
                continue;
            if (!CanUsePrimaryKeyPointLookup(primaryKeyColumn.DataType, expression.Value))
                return LoadCandidateRows(store, schema, where);

            object? keyValue;
            try
            {
                keyValue = ConvertTableValue(expression.Value, primaryKeyColumn);
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or ArgumentOutOfRangeException
                or InvalidCastException
                or FormatException
                or OverflowException)
            {
                // Cross-type SQL equality can be broader than physical key encoding; preserve
                // semantics by falling back to the normal predicate scan when a value cannot bind.
                return LoadCandidateRows(store, schema, where);
            }

            byte[] encoded = TableKeyCodec.EncodePrimaryKeyValues(schema, [keyValue]);
            if (!seen.Add(Convert.ToHexString(encoded)))
                continue;
            var row = store.GetByPrimaryKey([keyValue]);
            if (row is not null)
                rows.Add(row);
        }

        predicateSatisfied = true;
        return rows;
    }

    /// <summary>把关系 UPDATE/DELETE 的实际候选访问路径归属到当前 SQL 指标。</summary>
    private static void RecordMutationCandidateRows(
        TableStore store,
        TableSchema schema,
        SqlExpression where,
        int candidateRows)
    {
        if (!SqlExecutionTelemetry.IsEnabled)
            return;

        TableExistsAccessPlan plan = PlanExistsAccess(store, schema, where);
        SqlExecutionTelemetry.RecordAccessPath(plan.AccessPath, plan.IndexName, plan.FallbackReason);
        SqlExecutionTelemetry.RecordCandidateRows(candidateRows);
        SqlExecutionTelemetry.RecordExaminedRows(candidateRows);
    }

    private static bool CanUsePrimaryKeyPointLookup(TableColumnType type, object value)
        => type switch
        {
            TableColumnType.Int64 => value is
                byte or sbyte or short or ushort or int or uint or long or ulong,
            // SQL Float64 equality treats +0.0 and -0.0 as equal, while physical keys preserve
            // their distinct IEEE bit patterns. A single point read is therefore not complete.
            TableColumnType.Float64 => false,
            TableColumnType.Boolean => value is bool,
            TableColumnType.String or TableColumnType.Json => value is string,
            TableColumnType.DateTime => value is DateTime or DateTimeOffset or long,
            TableColumnType.DateTime2 => value is DateTime or DateTimeOffset or long,
            TableColumnType.DateTimeOffset => value is DateTimeOffset,
            TableColumnType.Time => value is TimeOnly or TimeSpan or string,
            TableColumnType.Duration => value is TimeSpan or string or long or int or short or sbyte or byte or ushort or uint or ulong,
            TableColumnType.Blob => value is byte[],
            TableColumnType.Decimal => value is
                byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal,
            _ => false,
        };

    /// <summary>
    /// SELECT 候选行加载：在已提交基线上叠加当前 ambient 轻事务对本表的缓冲写（read-your-writes，#218）。
    /// 无活动事务、事务已结束或该表无缓冲写时走既有 PK/二级索引/scan 快路径。完整主键等值条件
    /// 只合并目标键的已提交行与事务 mutation；其他条件仍全表 scan 后叠加缓冲变更，避免漏掉尚未
    /// 提交的插入行或返回被缓冲更新覆盖前的旧值。事务 UPDATE/DELETE 也复用该语义。
    /// </summary>
    internal static IReadOnlyList<TableRow> LoadSelectCandidateRows(
        TableStore store,
        TableSchema schema,
        SqlExpression? where)
    {
        var plan = PlanExistsAccess(store, schema, where);
        var transaction = SqlTransactionContext.Current;
        IReadOnlyList<TableRow> rows;
        if (transaction is not null && transaction.TryGetBufferedMutations(schema, out var buffered))
            rows = TryLoadPrimaryKeyCandidateRowsWithOverlay(
                store,
                schema,
                where,
                buffered,
                out var primaryKeyRows)
                ? primaryKeyRows
                : ApplyMutationOverlay(schema, store.Scan(), buffered);
        else
            rows = LoadCandidateRows(store, schema, where);

        SqlExecutionTelemetry.RecordAccessPath(plan.AccessPath, plan.IndexName, plan.FallbackReason);
        SqlExecutionTelemetry.RecordCandidateRows(rows.Count);
        SqlExecutionTelemetry.RecordExaminedRows(rows.Count);
        return rows;
    }

    /// <summary>
    /// 惰性读取 SELECT 候选；scan 和单索引路径共享一个稳定 Table 快照并逐页消费。
    /// 事务 overlay、IN 与 index-union 是显式有界/阻塞回退，保持既有 read-your-writes 和去重顺序。
    /// </summary>
    internal static IEnumerable<TableRow> EnumerateSelectCandidateRows(
        TableStore store,
        TableSchema schema,
        SqlExpression? where,
        IReadOnlySet<string>? requiredColumns = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(schema);
        TableExistsAccessPlan access = SqlRowRetentionBudget.HasExecutionBudget
            ? new TableExistsAccessPlan(
                AccessPath: "table_scan", IndexName: null, UsesPrimaryKey: false, IndexPlan: null,
                PredicateCovered: false, HasResidualPredicate: where is not null,
                FallbackReason: "materialization_budget_requires_streaming_scan")
            : PlanExistsAccess(store, schema, where);

        IEnumerable<TableRow> candidates;
        string actualAccessPath = access.AccessPath;
        if (SqlRowRetentionBudget.HasExecutionBudget)
        {
            // 显式预算模式不使用先物化候选全集的 IN/索引并集快路径。
            candidates = SqlTransactionContext.Current is { } boundedTransaction
                && boundedTransaction.TryGetBufferedMutations(schema, out var boundedMutations)
                ? ApplyMutationOverlay(schema, store.EnumerateScan(), boundedMutations)
                : store.EnumerateScan();
        }
        else if (SqlTransactionContext.Current is { } transaction
            && transaction.TryGetBufferedMutations(schema, out var buffered))
        {
            candidates = TryLoadPrimaryKeyCandidateRowsWithOverlay(
                store,
                schema,
                where,
                buffered,
                out var primaryKeyRows)
                ? primaryKeyRows
                : ApplyMutationOverlay(schema, store.Scan(), buffered);
        }
        else if (TryExtractPrimaryKeyValues(
            schema,
            where,
            allowExtraPredicates: true,
            out var keyValues,
            allowNonEqualityExtraPredicates: true))
        {
            TableRow? row = store.GetByPrimaryKey(keyValues);
            candidates = row is null ? [] : [row];
        }
        else if (TryLoadInCandidateRows(store, schema, where, out var inRows))
        {
            candidates = inRows;
        }
        else if (ChooseBestIndexAccessPlan(store, schema, where) is { } indexPlan)
        {
            if (CanUseCoveringIndexOnly(schema, where, indexPlan, requiredColumns))
            {
                candidates = store.EnumerateCoveredIndex(
                    indexPlan.Index,
                    indexPlan.EqualityPrefixValues,
                    indexPlan.Range,
                    cancellationToken: SqlQueryResources.Current?.CancellationToken ?? default);
                actualAccessPath = "secondary_index_only";
            }
            else
            {
                candidates = indexPlan.Range is not null
                    ? store.EnumerateByIndexRange(
                        indexPlan.Index,
                        indexPlan.EqualityPrefixValues,
                        indexPlan.Range)
                    : store.EnumerateByIndexPrefix(
                        indexPlan.Index,
                        indexPlan.EqualityPrefixValues);
            }
        }
        else if (TryChooseIndexUnionPlan(schema, where, out var unionPlan, out _)
            && TryLoadIndexUnionRows(store, schema, unionPlan, out var unionRows, out _))
        {
            candidates = unionRows;
        }
        else
        {
            candidates = store.EnumerateScan();
        }

        SqlExecutionTelemetry.RecordAccessPath(actualAccessPath, access.IndexName, access.FallbackReason);
        return CountCandidates(candidates);

        static IEnumerable<TableRow> CountCandidates(IEnumerable<TableRow> rows)
        {
            int count = 0;
            try
            {
                foreach (TableRow row in rows)
                {
                    count++;
                    yield return row;
                }
            }
            finally
            {
                SqlExecutionTelemetry.RecordCandidateRows(count);
                SqlExecutionTelemetry.RecordExaminedRows(count);
            }
        }
    }

    private static bool CanUseCoveringIndexOnly(
        TableSchema schema,
        SqlExpression? where,
        TableIndexAccessPlan plan,
        IReadOnlySet<string>? requiredColumns)
        => requiredColumns is not null
            && string.IsNullOrWhiteSpace(plan.Index.JsonPath)
            && IsWhereFullyCoveredByIndexPlan(where, schema, plan)
            && requiredColumns.All(column =>
                plan.Index.Columns.Concat(plan.Index.IncludedColumns).Contains(column, StringComparer.Ordinal)
                // 既有 DECIMAL 索引使用 G29 文本，无法还原行值的 scale（例如 CAST AS STRING）。
                && (plan.Index.IncludedColumns.Contains(column, StringComparer.Ordinal) || schema.TryGetColumn(column)?.DataType != TableColumnType.Decimal));

    /// <summary>
    /// 为单表 EXISTS 生成与实际候选读取共用的访问计划。
    /// </summary>
    /// <param name="schema">目标关系表结构。</param>
    /// <param name="where">已完成参数和相关外层值绑定的谓词。</param>
    /// <returns>主键、二级索引或全表扫描计划。</returns>
    internal static TableExistsAccessPlan PlanExistsAccess(TableSchema schema, SqlExpression? where)
        => PlanExistsAccess(
            store: null,
            schema,
            where,
            allowIndexUnion: true,
            allowAutomaticStatisticsRefresh: false);

    /// <summary>生成带统计成本选择的 EXISTS 访问计划。</summary>
    internal static TableExistsAccessPlan PlanExistsAccess(
        TableStore store,
        TableSchema schema,
        SqlExpression? where)
        => PlanExistsAccess(
            store,
            schema,
            where,
            allowIndexUnion: true,
            allowAutomaticStatisticsRefresh: true);

    /// <summary>生成 EXPLAIN 使用的只读 EXISTS 访问计划，不触发统计采样。</summary>
    internal static TableExistsAccessPlan PlanExistsAccessForExplain(
        TableStore store,
        TableSchema schema,
        SqlExpression? where)
        => PlanExistsAccess(
            store,
            schema,
            where,
            allowIndexUnion: true,
            allowAutomaticStatisticsRefresh: false);

    /// <summary>生成单表候选访问计划；OR 分支规划时关闭递归索引并集。</summary>
    private static TableExistsAccessPlan PlanExistsAccess(
        TableStore? store,
        TableSchema schema,
        SqlExpression? where,
        bool allowIndexUnion,
        bool allowAutomaticStatisticsRefresh)
    {
        ArgumentNullException.ThrowIfNull(schema);

        if (CanUsePrimaryKeyLookup(schema, where))
        {
            bool predicateCovered = IsWhereFullyCoveredByPrimaryKey(where, schema);
            return new TableExistsAccessPlan(
                AccessPath: "primary_key",
                IndexName: "primary",
                UsesPrimaryKey: true,
                IndexPlan: null,
                PredicateCovered: predicateCovered,
                HasResidualPredicate: !predicateCovered);
        }

        if (SqlTransactionContext.Current is { } transaction
            && transaction.TryGetBufferedMutations(schema, out _))
        {
            return CreateTransactionOverlayExistsPlan(where);
        }

        if (TryChooseInAccessPlan(schema, where, out var inPlan))
        {
            bool predicateCovered = IsWhereFullyCoveredByInPlan(where, schema, inPlan);
            return new TableExistsAccessPlan(
                AccessPath: FormatInAccessPath(inPlan),
                IndexName: inPlan.UsesPrimaryKey ? "primary" : inPlan.Index!.Name,
                UsesPrimaryKey: false,
                IndexPlan: null,
                PredicateCovered: predicateCovered,
                HasResidualPredicate: !predicateCovered,
                InPlan: inPlan);
        }

        TableAccessCostEstimate? costEstimate = store is null
            ? null
            : TableCostPlanner.Estimate(
                store,
                schema,
                where,
                allowAutomaticRefresh: allowAutomaticStatisticsRefresh);
        TableIndexAccessPlan? indexPlan = costEstimate?.IndexPlan
            ?? (store is null ? ChooseBestIndexAccessPlan(schema, where) : null);
        if (indexPlan is not null)
        {
            bool predicateCovered = IsWhereFullyCoveredByIndexPlan(where, schema, indexPlan);
            return new TableExistsAccessPlan(
                AccessPath: FormatIndexAccessPath(indexPlan),
                IndexName: indexPlan.Index.Name,
                UsesPrimaryKey: false,
                IndexPlan: indexPlan,
                PredicateCovered: predicateCovered,
                HasResidualPredicate: !predicateCovered);
        }

        if (allowIndexUnion)
        {
            if (TryChooseIndexUnionPlan(schema, where, out var unionPlan, out var unionFallback))
            {
                return new TableExistsAccessPlan(
                    AccessPath: "index_union",
                    IndexName: null,
                    UsesPrimaryKey: false,
                    IndexPlan: null,
                    PredicateCovered: false,
                    HasResidualPredicate: where is not null,
                    UnionPlan: unionPlan);
            }

            if (unionFallback is not null)
            {
                return new TableExistsAccessPlan(
                    AccessPath: "table_scan",
                    IndexName: null,
                    UsesPrimaryKey: false,
                    IndexPlan: null,
                    PredicateCovered: false,
                    HasResidualPredicate: where is not null,
                    FallbackReason: unionFallback);
            }
        }

        return new TableExistsAccessPlan(
            AccessPath: "table_scan",
            IndexName: null,
            UsesPrimaryKey: false,
            IndexPlan: null,
            PredicateCovered: where is null,
            HasResidualPredicate: where is not null,
            FallbackReason: where is null
                ? null
                : costEstimate?.FallbackReason ?? "no_sargable_predicate");
    }

    /// <summary>
    /// 为一个顶层 OR 合取项构造有界索引并集；全部有效分支都必须能使用主键、IN 或二级索引。
    /// </summary>
    internal static bool TryChooseIndexUnionPlan(
        TableSchema schema,
        SqlExpression? where,
        out TableIndexUnionAccessPlan plan,
        out string? fallbackReason)
    {
        ArgumentNullException.ThrowIfNull(schema);
        plan = null!;
        fallbackReason = null;
        if (where is null)
            return false;

        if (SqlTransactionContext.Current is { } transaction
            && transaction.TryGetBufferedMutations(schema, out _))
        {
            fallbackReason = "transaction_overlay_requires_scan";
            return false;
        }

        SqlExpression? disjunction = null;
        foreach (var conjunct in FlattenAnd(where))
        {
            if (conjunct is not BinaryExpression { Operator: SqlBinaryOperator.Or })
                continue;
            if (disjunction is not null)
            {
                fallbackReason = "multiple_index_unions_not_supported";
                return false;
            }
            disjunction = conjunct;
        }

        if (disjunction is null)
            return false;

        var predicates = new List<SqlExpression>(MaxIndexUnionBranches);
        if (!TryCollectOrPredicates(disjunction, predicates))
        {
            fallbackReason = "index_union_branch_limit_exceeded";
            return false;
        }

        foreach (var predicate in predicates)
        {
            if (TryEvaluateConstantPredicate(predicate, schema, out bool? constant)
                && constant == true)
            {
                fallbackReason = "index_union_branch_matches_all";
                return false;
            }
        }

        var branches = new List<TableIndexUnionBranch>(predicates.Count);
        foreach (var predicate in predicates)
        {
            if (TryEvaluateConstantPredicate(predicate, schema, out bool? constant))
            {
                // FALSE 与 UNKNOWN 在 WHERE 中都不会选中行，不需要访问分支。
                continue;
            }

            TableExistsAccessPlan access = PlanExistsAccess(
                store: null,
                schema,
                predicate,
                allowIndexUnion: false,
                allowAutomaticStatisticsRefresh: false);
            if (string.Equals(access.AccessPath, "table_scan", StringComparison.Ordinal))
            {
                string? branchFallback = access.FallbackReason;
                if (!TryChooseIsNullIndexAccessPlan(schema, predicate, out access))
                {
                    fallbackReason = branchFallback == "transaction_overlay_requires_scan"
                        ? branchFallback
                        : "index_union_unindexed_branch";
                    return false;
                }
            }

            branches.Add(new TableIndexUnionBranch(predicate, access));
        }

        plan = new TableIndexUnionAccessPlan(branches);
        return true;
    }

    /// <summary>为单列 IS NULL 分支选择保存 NULL 键的非唯一普通二级索引。</summary>
    private static bool TryChooseIsNullIndexAccessPlan(
        TableSchema schema,
        SqlExpression predicate,
        out TableExistsAccessPlan access)
    {
        access = null!;
        if (predicate is not IsNullExpression
            {
                Negated: false,
                Operand: IdentifierExpression identifier,
            })
        {
            return false;
        }

        TableIndex? index = null;
        foreach (var candidate in schema.Indexes)
        {
            if (!candidate.IsUnique
                && string.IsNullOrWhiteSpace(candidate.JsonPath)
                && candidate.Columns.Count > 0
                && string.Equals(candidate.Columns[0], identifier.Name, StringComparison.Ordinal))
            {
                index = candidate;
                break;
            }
        }
        if (index is null)
            return false;

        var indexPlan = new TableIndexAccessPlan(index, [null], Range: null);
        access = new TableExistsAccessPlan(
            AccessPath: indexPlan.IsFullEquality ? "secondary_index" : "secondary_index_prefix",
            IndexName: index.Name,
            UsesPrimaryKey: false,
            IndexPlan: indexPlan,
            PredicateCovered: indexPlan.IsFullEquality,
            HasResidualPredicate: !indexPlan.IsFullEquality);
        return true;
    }

    /// <summary>加载并按主键去重 OR 分支候选；超过固定阈值时放弃已加载集合并要求全扫回退。</summary>
    internal static bool TryLoadIndexUnionRows(
        TableStore store,
        TableSchema schema,
        TableIndexUnionAccessPlan plan,
        out IReadOnlyList<TableRow> rows,
        out string? fallbackReason,
        int candidateLimit = MaxIndexUnionCandidates)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(candidateLimit);
        fallbackReason = null;

        int initialCapacity = Math.Min(256, Math.Min(candidateLimit, store.RowCount));
        SqlQueryResources? resources = SqlQueryResources.Current;
        using var reservation = resources?.CreateReservation();
        var seen = new HashSet<byte[]>(initialCapacity, KvKeyComparer.Instance);
        SqlSpillableRowSet? diskSeen = null;
        var result = new List<TableRow>(initialCapacity);
        if (plan.Branches.Count == 0)
        {
            rows = result;
            return true;
        }

        using var snapshot = store.AcquireReadSnapshot();
        foreach (var branch in plan.Branches)
        {
            foreach (var candidate in LoadIndexUnionBranchRows(store, snapshot, schema, branch))
            {
                resources?.ThrowIfCancellationRequested();
                byte[] primaryKey = candidate.PrimaryKey.IsEmpty
                    ? TableKeyCodec.EncodePrimaryKey(schema, candidate.Values)
                    : candidate.PrimaryKey.ToArray();
                if (diskSeen is null)
                {
                    if (seen.Contains(primaryKey))
                        continue;
                    long bytes = checked(primaryKey.Length + 48L);
                    if (resources is null || reservation!.TryReserve(bytes))
                    {
                        _ = seen.Add(primaryKey);
                    }
                    else
                    {
                        diskSeen = new SqlSpillableRowSet(
                            resources.GetWorkspace(),
                            SqlExecutor.DistinctRowComparer.Instance);
                        foreach (byte[] existing in seen)
                            _ = diskSeen.Add([existing]);
                        seen.Clear();
                        reservation.ReleaseAll();
                        if (!diskSeen.Add([primaryKey]))
                            continue;
                    }
                }
                else if (!diskSeen.Add([primaryKey]))
                {
                    continue;
                }
                if (result.Count == candidateLimit)
                {
                    rows = [];
                    fallbackReason = "index_union_candidate_limit_exceeded";
                    return false;
                }
                result.Add(candidate);
            }
        }

        result.Sort(static (left, right) => left.PrimaryKey.Span.SequenceCompareTo(right.PrimaryKey.Span));
        diskSeen?.Dispose();
        rows = result;
        return true;
    }

    /// <summary>按单个 OR 分支的已选访问计划读取有界候选。</summary>
    private static IEnumerable<TableRow> LoadIndexUnionBranchRows(
        TableStore store,
        KvReadSnapshot snapshot,
        TableSchema schema,
        TableIndexUnionBranch branch)
    {
        TableExistsAccessPlan access = branch.AccessPlan;
        if (access.UsesPrimaryKey)
        {
            _ = TryExtractPrimaryKeyValues(
                schema,
                branch.Predicate,
                allowExtraPredicates: true,
                out var keyValues,
                allowNonEqualityExtraPredicates: true);
            if (store.GetByPrimaryKey(snapshot, schema, keyValues) is { } row)
                yield return row;
            yield break;
        }

        if (access.InPlan is { } inPlan)
        {
            bool uniquePointLookup = IsUniqueInPointLookup(inPlan);
            foreach (byte[] lookupKey in inPlan.LookupKeys)
            {
                if (inPlan.UsesPrimaryKey)
                {
                    if (store.GetByEncodedPrimaryKey(snapshot, schema, lookupKey) is { } primary)
                        yield return primary;
                    continue;
                }

                foreach (var row in store.EnumerateByEncodedIndexPrefix(
                    snapshot,
                    schema,
                    inPlan.Index!,
                    lookupKey,
                    uniquePointLookup))
                    yield return row;
            }
            yield break;
        }

        if (access.IndexPlan is not { } indexPlan)
            yield break;

        IEnumerable<TableRow> candidates = indexPlan.Range is not null
            ? store.EnumerateByIndexRange(
                snapshot,
                schema,
                indexPlan.Index,
                indexPlan.EqualityPrefixValues,
                indexPlan.Range)
            : store.EnumerateByIndexPrefix(
                snapshot,
                schema,
                indexPlan.Index,
                indexPlan.EqualityPrefixValues);
        foreach (var row in candidates)
            yield return row;
    }

    /// <summary>尝试计算不依赖行值的布尔分支，供 nullable 参数 OR 消去恒假/UNKNOWN 分支。</summary>
    private static bool TryEvaluateConstantPredicate(
        SqlExpression expression,
        TableSchema schema,
        out bool? value)
    {
        value = null;
        if (!IsConstantPredicateExpression(expression))
            return false;

        try
        {
            value = EvaluateKleene(expression, schema, Array.Empty<object?>());
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or ArgumentOutOfRangeException
            or InvalidCastException
            or FormatException
            or OverflowException)
        {
            return false;
        }
    }

    /// <summary>判断表达式是否只由字面量、物化值和基础逻辑/比较节点组成。</summary>
    private static bool IsConstantPredicateExpression(SqlExpression expression)
        => expression switch
        {
            LiteralExpression or DurationLiteralExpression or MaterializedSubqueryValueExpression => true,
            CastExpression cast => IsConstantPredicateExpression(cast.Operand),
            UnaryExpression unary => IsConstantPredicateExpression(unary.Operand),
            BinaryExpression binary => IsConstantPredicateExpression(binary.Left)
                && IsConstantPredicateExpression(binary.Right),
            IsNullExpression isNull => IsConstantPredicateExpression(isNull.Operand),
            InExpression { Subquery: null } inExpression =>
                IsConstantPredicateExpression(inExpression.Value)
                && AreAllConstantPredicateExpressions(inExpression.Values),
            _ => false,
        };

    /// <summary>判断表达式集合是否全部不依赖行值。</summary>
    private static bool AreAllConstantPredicateExpressions(IReadOnlyList<SqlExpression> expressions)
    {
        foreach (var expression in expressions)
        {
            if (!IsConstantPredicateExpression(expression))
                return false;
        }

        return true;
    }

    /// <summary>
    /// 按 EXISTS 访问计划加载候选行；完整覆盖的谓词最多读取一行，残余谓词保留全部必要候选。
    /// </summary>
    /// <param name="store">目标表存储。</param>
    /// <param name="schema">目标关系表结构。</param>
    /// <param name="where">已完成参数和相关外层值绑定的谓词。</param>
    /// <returns>实际计划和待复检候选行。</returns>
    internal static TableExistsCandidateRows LoadExistsCandidateRows(
        TableStore store,
        TableSchema schema,
        SqlExpression? where)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(schema);

        var transaction = SqlTransactionContext.Current;
        var plan = PlanExistsAccess(store, schema, where);
        if (transaction is not null && transaction.TryGetBufferedMutations(schema, out var buffered))
        {
            if (TryLoadPrimaryKeyCandidateRowsWithOverlay(
                store,
                schema,
                where,
                buffered,
                out var primaryKeyRows))
            {
                return new TableExistsCandidateRows(plan, primaryKeyRows);
            }

            var overlayRows = ApplyMutationOverlay(schema, store.Scan(), buffered);
            return new TableExistsCandidateRows(plan, overlayRows);
        }

        if (plan.UnionPlan is { } unionPlan)
        {
            if (TryLoadIndexUnionRows(store, schema, unionPlan, out var unionRows, out var unionFallback))
                return new TableExistsCandidateRows(plan, unionRows);

            var fallbackPlan = plan with
            {
                AccessPath = "table_scan",
                IndexName = null,
                PredicateCovered = false,
                HasResidualPredicate = where is not null,
                FallbackReason = unionFallback,
                UnionPlan = null,
            };
            return new TableExistsCandidateRows(fallbackPlan, store.Scan());
        }

        if (plan.UsesPrimaryKey)
        {
            _ = TryExtractPrimaryKeyValues(
                schema,
                where,
                allowExtraPredicates: true,
                out var keyValues,
                allowNonEqualityExtraPredicates: true);
            var row = store.GetByPrimaryKey(keyValues);
            return new TableExistsCandidateRows(
                plan,
                row is null ? Array.Empty<TableRow>() : [row]);
        }

        int? candidateLimit = plan.PredicateCovered ? 1 : null;
        if (plan.InPlan is { } inPlan)
        {
            IReadOnlyList<TableRow> rows = inPlan.UsesPrimaryKey
                ? store.GetByEncodedPrimaryKeys(schema, inPlan.LookupKeys, candidateLimit)
                : store.GetByEncodedIndexPrefixes(
                    inPlan.Index!,
                    inPlan.LookupKeys,
                    IsUniqueInPointLookup(inPlan),
                    candidateLimit);
            return new TableExistsCandidateRows(plan, rows);
        }

        if (plan.IndexPlan is { } indexPlan)
        {
            IReadOnlyList<TableRow> rows = indexPlan.Range is not null
                ? store.GetByIndexRange(
                    indexPlan.Index,
                    indexPlan.EqualityPrefixValues,
                    indexPlan.Range,
                    candidateLimit)
                : indexPlan.IsFullEquality
                    ? store.GetByIndex(indexPlan.Index, indexPlan.EqualityPrefixValues, candidateLimit)
                    : store.GetByIndexPrefix(indexPlan.Index, indexPlan.EqualityPrefixValues, candidateLimit);
            return new TableExistsCandidateRows(plan, rows);
        }

        return new TableExistsCandidateRows(plan, store.Scan(candidateLimit));
    }

    /// <summary>
    /// 构造事务写集要求的全表扫描计划，确保 EXPLAIN 与实际 overlay 读取保持一致。
    /// </summary>
    private static TableExistsAccessPlan CreateTransactionOverlayExistsPlan(SqlExpression? where)
        => new(
            AccessPath: "table_scan",
            IndexName: null,
            UsesPrimaryKey: false,
            IndexPlan: null,
            PredicateCovered: false,
            HasResidualPredicate: where is not null,
            FallbackReason: "transaction_overlay_requires_scan");

    /// <summary>
    /// 为普通关系 SELECT 加载候选行；仅在索引顺序满足 ORDER BY 且 WHERE 无残余时安全下推分页候选上限。
    /// </summary>
    private static (IEnumerable<TableRow> Rows, bool RangeOrderSatisfied) LoadSelectCandidateRowsForStatement(
        TableStore store,
        TableSchema schema,
        SelectStatement statement,
        IReadOnlyList<Projection> projections)
    {
        var transaction = SqlTransactionContext.Current;
        if (transaction is not null && transaction.TryGetBufferedMutations(schema, out var buffered))
        {
            if (TryLoadPrimaryKeyCandidateRowsWithOverlay(
                store,
                schema,
                statement.Where,
                buffered,
                out var primaryKeyRows))
            {
                return (
                    ObserveCandidateRows(
                        primaryKeyRows,
                        "primary_key",
                        "primary",
                        fallbackReason: null),
                    false);
            }

            return (
                ObserveCandidateRows(
                    ApplyMutationOverlay(schema, store.Scan(), buffered),
                    "table_scan",
                    indexName: null,
                    "transaction_overlay_requires_scan"),
                false);
        }

        if (TryExtractPrimaryKeyValues(
            schema,
            statement.Where,
            allowExtraPredicates: true,
            out var keyValues,
            allowNonEqualityExtraPredicates: true))
        {
            var row = store.GetByPrimaryKey(keyValues);
            return (
                ObserveCandidateRows(
                    row is null ? Array.Empty<TableRow>() : [row],
                    "primary_key",
                    "primary",
                    fallbackReason: null),
                false);
        }

        if (TryChooseInAccessPlan(schema, statement.Where, out var inPlan)
            && TryLoadInCandidateRows(store, schema, statement.Where, out var inRows))
        {
            return (
                ObserveCandidateRows(
                    inRows,
                    FormatInAccessPath(inPlan),
                    inPlan.UsesPrimaryKey ? "primary" : inPlan.Index!.Name,
                    fallbackReason: null),
                false);
        }

        var plan = ChooseBestIndexAccessPlan(store, schema, statement.Where);
        if (TryChooseOrderedRangeAccessPlan(
            store,
            schema,
            statement,
            projections,
            plan,
            out var orderedPlan,
            out int candidateLimit,
            out bool descending))
        {
            if (CanUseOrderedCoveringStatement(schema, statement, orderedPlan, projections))
            {
                return (
                    ObserveCandidateRows(
                        store.EnumerateCoveredIndex(
                            orderedPlan.Index,
                            orderedPlan.EqualityPrefixValues,
                            orderedPlan.Range,
                            candidateLimit,
                            SqlQueryResources.Current?.CancellationToken ?? default,
                            descending),
                        "secondary_index_only",
                        orderedPlan.Index.Name,
                        fallbackReason: null),
                    true);
            }

            if (statement.OrderByList.Count > 1)
            {
                return (
                    ObserveCandidateRows(
                        store.GetByIndexRangeThroughValueGroup(
                            orderedPlan.Index,
                            orderedPlan.EqualityPrefixValues,
                            orderedPlan.Range!,
                            candidateLimit,
                            descending,
                            SqlQueryResources.Current?.CancellationToken ?? CancellationToken.None),
                        FormatIndexAccessPath(orderedPlan),
                        orderedPlan.Index.Name,
                        fallbackReason: null),
                    false);
            }

            return (
                ObserveCandidateRows(
                    store.GetByIndexRange(
                        orderedPlan.Index,
                        orderedPlan.EqualityPrefixValues,
                        orderedPlan.Range!,
                        candidateLimit,
                        descending),
                    FormatIndexAccessPath(orderedPlan),
                    orderedPlan.Index.Name,
                    fallbackReason: null),
                true);
        }

        // 有界 Top-N 继续使用上方的范围计划；普通覆盖扫描由 SQL 排序校正逻辑顺序。
        if (plan is not null && CanUseCoveringStatement(schema, statement, plan, projections))
        {
            return (
                ObserveCandidateRows(
                    store.EnumerateCoveredIndex(plan.Index, plan.EqualityPrefixValues, plan.Range,
                        cancellationToken: SqlQueryResources.Current?.CancellationToken ?? default),
                    "secondary_index_only", plan.Index.Name, fallbackReason: null),
                false);
        }

        if (TryChooseOrderedResidualRangeAccessPlan(
            store,
            schema,
            statement,
            projections,
            plan,
            out var residualOrderedPlan,
            out bool residualDescending))
        {
            // 残余谓词必须先于分页执行，因此这里只保持索引顺序惰性读取，不下推候选行数上限。
            IEnumerable<TableRow> residualRows = ObserveCandidateRows(
                store.EnumerateByIndexRange(
                    residualOrderedPlan.Index,
                    residualOrderedPlan.EqualityPrefixValues,
                    residualOrderedPlan.Range!,
                    descending: residualDescending),
                FormatIndexAccessPath(residualOrderedPlan),
                residualOrderedPlan.Index.Name,
                fallbackReason: null);
            if (statement.OrderByList.Count > 1)
            {
                // 复合索引中的字符串等长度前缀物理顺序不等同于 SQL 顺序，按范围值分组后校正后缀排序。
                residualRows = OrderRowsWithinRangeValueGroups(
                    residualRows,
                    schema,
                    residualOrderedPlan,
                    statement.OrderByList,
                    projections);
            }

            return (
                residualRows,
                true);
        }

        if (plan?.Range is not null)
        {
            return (
                ObserveCandidateRows(
                    store.EnumerateByIndexRange(plan.Index, plan.EqualityPrefixValues, plan.Range),
                    FormatIndexAccessPath(plan),
                    plan.Index.Name,
                    fallbackReason: null),
                false);
        }

        if (plan is { Range: null })
        {
            return (
                ObserveCandidateRows(
                    store.EnumerateByIndexPrefix(plan.Index, plan.EqualityPrefixValues),
                    FormatIndexAccessPath(plan),
                    plan.Index.Name,
                    fallbackReason: null),
                false);
        }

        string? unionFallback = null;
        if (TryChooseIndexUnionPlan(schema, statement.Where, out var unionPlan, out unionFallback))
        {
            if (TryLoadIndexUnionRows(store, schema, unionPlan, out var unionRows, out var unionLoadFallback))
            {
                return (
                    ObserveCandidateRows(
                        unionRows,
                        "index_union",
                        indexName: null,
                        fallbackReason: null),
                    false);
            }

            unionFallback = unionLoadFallback;
        }

        if (statement.Where is null)
        {
            return (
                ObserveCandidateRows(
                    store.EnumerateScan(),
                    "table_scan",
                    indexName: null,
                    fallbackReason: null),
                false);
        }

        // 没有可用访问计划时按页扫描；主键 IN / JSON 等点查已在上方返回其专用候选路径。
        return (
            ObserveCandidateRows(
                store.EnumerateScan(),
                "table_scan",
                indexName: null,
                unionFallback ?? "no_sargable_predicate"),
            false);
    }

    private static bool CanUseCoveringStatement(TableSchema schema, SelectStatement statement,
        TableIndexAccessPlan plan, IReadOnlyList<Projection> projections)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projection in projections)
        {
            if (projection.Kind == ProjectionKind.Expression) return false;
            if (projection.Column is not null) required.Add(projection.Column.Name);
        }
        foreach (var order in statement.OrderByList)
        {
            if (order.Expression is not IdentifierExpression identifier) return false;
            var projection = projections.FirstOrDefault(item => item.ColumnName == identifier.Name);
            if (projection is not null)
            {
                if (projection.Column is not null) required.Add(projection.Column.Name);
            }
            else if (schema.TryGetColumn(identifier.Name) is { } column) required.Add(column.Name);
            else return false;
        }
        return CanUseCoveringIndexOnly(schema, statement.Where, plan, required);
    }

    /// <summary>判断单列有序范围计划能否从同一索引读取分页所需的全部列，供 EXPLAIN 使用。</summary>
    internal static bool CanUseOrderedCoveringStatement(TableSchema schema, SelectStatement statement,
        TableIndexAccessPlan plan)
        => CanUseOrderedCoveringStatement(schema, statement, plan, BuildProjections(statement.Projections, schema));

    private static bool CanUseOrderedCoveringStatement(TableSchema schema, SelectStatement statement,
        TableIndexAccessPlan plan, IReadOnlyList<Projection> projections)
        => statement.OrderByList.Count == 1
            && CanUseCoveringStatement(schema, statement, plan, projections);

    /// <summary>在不物化惰性候选的前提下记录实际访问路径，并在枚举结束时批量累计检查数量。</summary>
    private static IEnumerable<TableRow> ObserveCandidateRows(
        IEnumerable<TableRow> rows,
        string accessPath,
        string? indexName,
        string? fallbackReason)
    {
        SqlExecutionTelemetry.RecordAccessPath(accessPath, indexName, fallbackReason);
        long observedRows = 0;
        try
        {
            foreach (var row in rows)
            {
                observedRows++;
                yield return row;
            }
        }
        finally
        {
            // LIMIT 早停、取消和异常都会释放枚举器；finally 保证只累计实际交给上层的候选行。
            if (observedRows > 0)
                SqlExecutionTelemetry.RecordCandidateAndExaminedRows(observedRows);
        }
    }

    /// <summary>
    /// 判断范围索引能否同时满足 ORDER BY ASC 与 LIMIT/OFFSET，并计算安全的分页边界。
    /// </summary>
    internal static bool TryChooseOrderedRangeAccessPlan(
        TableSchema schema,
        SelectStatement statement,
        out TableIndexAccessPlan plan,
        out int candidateLimit,
        out bool descending)
        => TryChooseOrderedRangeAccessPlan(
            store: null,
            schema,
            statement,
            BuildProjections(statement.Projections, schema),
            ChooseBestIndexAccessPlan(schema, statement.Where),
            out plan,
            out candidateLimit,
            out descending);

    /// <summary>使用运行时成本模型选中的基础计划判断有序范围，供 EXPLAIN 与真实执行保持一致。</summary>
    internal static bool TryChooseOrderedRangeAccessPlan(
        TableStore store,
        TableSchema schema,
        SelectStatement statement,
        TableIndexAccessPlan? existingPlan,
        out TableIndexAccessPlan plan,
        out int candidateLimit,
        out bool descending)
        => TryChooseOrderedRangeAccessPlan(
            store,
            schema,
            statement,
            BuildProjections(statement.Projections, schema),
            existingPlan,
            out plan,
            out candidateLimit,
            out descending);

    /// <summary>
    /// 选择能完整满足单表排序与分页的有符号范围索引；必要时为无界有序扫描合成全范围。
    /// </summary>
    private static bool TryChooseOrderedRangeAccessPlan(
        TableStore? store,
        TableSchema schema,
        SelectStatement statement,
        IReadOnlyList<Projection> projections,
        TableIndexAccessPlan? existingPlan,
        out TableIndexAccessPlan plan,
        out int candidateLimit,
        out bool descending)
    {
        plan = null!;
        candidateLimit = 0;
        descending = false;
        if (statement.Distinct
            || statement.OrderByList.Count == 0
            || !TryGetPaginationCandidateLimit(statement.Pagination, out candidateLimit)
            || (SqlTransactionContext.Current is { } transaction
                && transaction.TryGetBufferedMutations(schema, out _)))
        {
            return false;
        }

        if (statement.Where is null)
        {
            foreach (var index in schema.Indexes)
            {
                var candidate = new TableIndexAccessPlan(index, [], Range: null);
                if (!TryPrepareFullyCoveredOrderedRangeCandidate(
                    schema,
                    statement,
                    projections,
                    candidate,
                    out plan,
                    out descending))
                    continue;

                return true;
            }

            return false;
        }

        foreach (TableIndexAccessPlan candidate in EnumerateOrderAwareIndexPlans(
            store,
            schema,
            statement.Where,
            existingPlan,
            allowCostScanFallback: true))
        {
            if (!TryPrepareFullyCoveredOrderedRangeCandidate(
                schema,
                statement,
                projections,
                candidate,
                out plan,
                out descending))
            {
                continue;
            }

            return true;
        }

        plan = null!;
        descending = false;
        return false;
    }

    /// <summary>
    /// 把索引前缀或已有范围计划转换为可满足排序的范围计划，并确认 WHERE 已被完整覆盖。
    /// </summary>
    private static bool TryPrepareFullyCoveredOrderedRangeCandidate(
        TableSchema schema,
        SelectStatement statement,
        IReadOnlyList<Projection> projections,
        TableIndexAccessPlan candidate,
        out TableIndexAccessPlan plan,
        out bool descending)
    {
        bool synthesizedRange = candidate.Range is null;
        plan = candidate;
        descending = false;
        if (synthesizedRange && !TryCreateUnboundedOrderRange(schema, candidate, out plan))
            return false;

        if (!OrderByMatchesRangeIndexSequence(
            statement.OrderByList,
            schema,
            projections,
            plan,
            out descending))
        {
            return false;
        }

        return statement.Where is null
            ? synthesizedRange && plan.EqualityPrefixValues.Count == 0
            : IsWhereFullyCoveredByRangePlan(statement.Where, schema, plan);
    }

    /// <summary>
    /// 先返回成本模型选中的计划；完整谓词的有界排序可重新评估被全分区成本淘汰的索引。
    /// </summary>
    private static IEnumerable<TableIndexAccessPlan> EnumerateOrderAwareIndexPlans(
        TableStore? store,
        TableSchema schema,
        SqlExpression where,
        TableIndexAccessPlan? existingPlan,
        bool allowCostScanFallback = false)
    {
        if (existingPlan is not null)
            yield return existingPlan;

        // 基础成本未考虑 LIMIT 早停；只有上层完整覆盖校验可恢复有界排序，残余过滤继续遵守成本选择。
        if (store is not null && existingPlan is null && !allowCostScanFallback)
            yield break;

        foreach (TableIndexAccessPlan candidate in CollectIndexAccessPlans(schema, where))
        {
            if (existingPlan is not null
                && (string.Equals(candidate.Index.Name, existingPlan.Index.Name, StringComparison.Ordinal)
                    || !HasEquivalentEqualityPrefix(candidate, existingPlan)
                    || !IsOrderAwareAlternativeSelectiveEnough(store, schema, candidate, existingPlan)))
            {
                continue;
            }

            yield return candidate;
        }
    }

    /// <summary>确认两个候选绑定了相同列和值的连续等值前缀，避免为排序扩大 WHERE 扫描分区。</summary>
    private static bool HasEquivalentEqualityPrefix(
        TableIndexAccessPlan candidate,
        TableIndexAccessPlan existingPlan)
    {
        if (candidate.EqualityPrefixValues.Count != existingPlan.EqualityPrefixValues.Count)
            return false;

        for (int index = 0; index < candidate.EqualityPrefixValues.Count; index++)
        {
            if (!string.Equals(
                    candidate.Index.Columns[index],
                    existingPlan.Index.Columns[index],
                    StringComparison.Ordinal)
                || !ValuesEqual(
                    candidate.EqualityPrefixValues[index],
                    existingPlan.EqualityPrefixValues[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 保守判断排序替代索引是否会扩大候选范围；范围不同且缺少新鲜统计时一律保留原计划。
    /// </summary>
    private static bool IsOrderAwareAlternativeSelectiveEnough(
        TableStore? store,
        TableSchema schema,
        TableIndexAccessPlan candidate,
        TableIndexAccessPlan existingPlan)
    {
        // 原计划只有等值前缀时，等价前缀候选覆盖同一分区，替代计划不会比它更宽。
        if (existingPlan.Range is null)
            return true;
        if (candidate.Range is null)
            return false;
        if (Equals(candidate.Range, existingPlan.Range))
            return true;
        if (store is null)
            return false;

        TableStatisticsState state = store.GetStatisticsState();
        if (state is not { IsStale: false, Statistics: { } statistics })
            return false;

        long existingRows = TableCostPlanner.EstimateIndexRows(
            store.RowCount,
            schema,
            existingPlan,
            statistics);
        long candidateRows = TableCostPlanner.EstimateIndexRows(
            store.RowCount,
            schema,
            candidate,
            statistics);
        return candidateRows <= existingRows;
    }

    /// <summary>
    /// 判断已有范围索引能否按索引顺序惰性执行 AND 残余过滤，并由上层 LIMIT/OFFSET 安全早停。
    /// </summary>
    internal static bool TryChooseOrderedResidualRangeAccessPlan(
        TableSchema schema,
        SelectStatement statement,
        out TableIndexAccessPlan plan,
        out bool descending)
        => TryChooseOrderedResidualRangeAccessPlan(
            store: null,
            schema,
            statement,
            BuildProjections(statement.Projections, schema),
            ChooseBestIndexAccessPlan(schema, statement.Where),
            out plan,
            out descending);

    /// <summary>复用实际执行的成本计划选择有序残余路径，避免 EXPLAIN 与运行时索引不一致。</summary>
    internal static bool TryChooseOrderedResidualRangeAccessPlan(
        TableStore store,
        TableSchema schema,
        SelectStatement statement,
        TableIndexAccessPlan? existingPlan,
        out TableIndexAccessPlan plan,
        out bool descending)
        => TryChooseOrderedResidualRangeAccessPlan(
            store,
            schema,
            statement,
            BuildProjections(statement.Projections, schema),
            existingPlan,
            out plan,
            out descending);

    /// <summary>
    /// 选择只省略阻塞排序、不提前截断候选的有序残余范围计划。
    /// </summary>
    private static bool TryChooseOrderedResidualRangeAccessPlan(
        TableStore? store,
        TableSchema schema,
        SelectStatement statement,
        IReadOnlyList<Projection> projections,
        TableIndexAccessPlan? existingPlan,
        out TableIndexAccessPlan plan,
        out bool descending)
    {
        plan = null!;
        descending = false;
        if (statement.Distinct
            || statement.Where is not BinaryExpression { Operator: SqlBinaryOperator.And } where
            || statement.OrderByList.Count == 0
            || !TryGetPaginationCandidateLimit(statement.Pagination, out _)
            || (SqlTransactionContext.Current is { } transaction
                && transaction.TryGetBufferedMutations(schema, out _)))
        {
            return false;
        }

        // OR 仅作为已绑定等值分区内的标量残余复检；IN、函数及子查询不扩大到新路径。
        bool hasDisjunction = ContainsDisjunctionOrIn(where);
        if (hasDisjunction && !IsScalarOrderedResidualPredicate(where))
            return false;

        foreach (TableIndexAccessPlan candidate in EnumerateOrderAwareIndexPlans(
            store,
            schema,
            where,
            existingPlan))
        {
            if (hasDisjunction && candidate.EqualityPrefixValues.Count == 0)
                continue;

            var orderedCandidate = candidate;
            // 只有非空数值/时间排序列可以合成全范围，避免遗漏 NULL；候选仍不下推 LIMIT。
            if (candidate.Range is null
                && (!hasDisjunction || !TryCreateUnboundedOrderRange(schema, candidate, out orderedCandidate)))
                continue;

            if (IsWhereFullyCoveredByRangePlan(where, schema, orderedCandidate)
                || !OrderByCanUseRangeValueGroups(
                    statement.OrderByList,
                    schema,
                    projections,
                    orderedCandidate,
                    out descending))
            {
                continue;
            }

            plan = orderedCandidate;
            return true;
        }

        plan = null!;
        descending = false;
        return false;
    }

    /// <summary>接受逐行比较、常量 CAST、空值判断及 AND/OR/NOT，保留列转换、函数和子查询的既有回退。</summary>
    private static bool IsScalarOrderedResidualPredicate(SqlExpression expression)
        => expression switch
        {
            IdentifierExpression or LiteralExpression => true,
            // UTC 毫秒时间常量的显式类型绑定仍由原求值器校验，不改变比较类型或残余复检。
            CastExpression { Operand: LiteralExpression } => true,
            UnaryExpression { Operator: SqlUnaryOperator.Not } unary
                => IsScalarOrderedResidualPredicate(unary.Operand),
            IsNullExpression isNull => IsScalarOrderedResidualPredicate(isNull.Operand),
            BinaryExpression binary when binary.Operator is SqlBinaryOperator.And
                or SqlBinaryOperator.Or
                or SqlBinaryOperator.Equal
                or SqlBinaryOperator.NotEqual
                or SqlBinaryOperator.LessThan
                or SqlBinaryOperator.LessThanOrEqual
                or SqlBinaryOperator.GreaterThan
                or SqlBinaryOperator.GreaterThanOrEqual
                => IsScalarOrderedResidualPredicate(binary.Left)
                    && IsScalarOrderedResidualPredicate(binary.Right),
            _ => false,
        };

    /// <summary>
    /// 保持范围列的流式顺序，并在查询预算内外排单个并列组，以 SQL 比较语义校正复合索引后缀顺序。
    /// </summary>
    private static IEnumerable<TableRow> OrderRowsWithinRangeValueGroups(
        IEnumerable<TableRow> rows,
        TableSchema schema,
        TableIndexAccessPlan plan,
        IReadOnlyList<OrderBySpec> orderBy,
        IReadOnlyList<Projection> projections)
    {
        int rangeOrdinal = plan.Range!.Column.Ordinal;
        var orderOrdinals = new int[orderBy.Count];
        for (int index = 0; index < orderBy.Count; index++)
        {
            // 范围值相同的完整组按 SQL 请求列排序，不借用可能不同的业务索引后缀。
            orderOrdinals[index] = ResolveOrderByColumn(orderBy[index], schema, projections)?.Ordinal
                ?? throw new InvalidOperationException("有序残余计划包含无法绑定的排序列。");
        }

        var comparer = new TableRowIndexOrderComparer(orderOrdinals, orderBy[0].Direction);
        using IEnumerator<TableRow> enumerator = rows.GetEnumerator();
        if (!enumerator.MoveNext())
            yield break;

        TableRow groupHead = enumerator.Current;
        bool hasGroup = true;
        while (hasGroup)
        {
            object? rangeValue = groupHead.Values[rangeOrdinal];

            // 该局部迭代器只消费当前范围值，并把下一组首行留给外层循环。
            IEnumerable<TableRow> EnumerateCurrentGroup()
            {
                yield return groupHead;
                while (enumerator.MoveNext())
                {
                    TableRow row = enumerator.Current;
                    if (!ValuesEqual(rangeValue, row.Values[rangeOrdinal]))
                    {
                        groupHead = row;
                        yield break;
                    }

                    yield return row;
                }

                hasGroup = false;
            }

            IEnumerable<TableRow> orderedGroup = SqlQueryResources.Current is null
                ? OrderRangeValueGroupInMemory(EnumerateCurrentGroup(), comparer)
                : SqlSpillSorter.Order(EnumerateCurrentGroup(), comparer, _tableRowSpillCodec);
            foreach (TableRow groupedRow in orderedGroup)
                yield return groupedRow;
        }
    }

    /// <summary>没有查询资源作用域时保持兼容的组内排序；正常 SQL 根执行均使用预算感知外排路径。</summary>
    private static IEnumerable<TableRow> OrderRangeValueGroupInMemory(
        IEnumerable<TableRow> rows,
        IComparer<TableRow> comparer)
    {
        var group = rows.ToList();
        group.Sort(comparer);
        foreach (TableRow groupedRow in group)
            yield return groupedRow;
    }

    /// <summary>递归排除 OR、IN 与子查询，确保新路径只覆盖可逐行执行的 AND 残余谓词。</summary>
    private static bool ContainsDisjunctionOrIn(SqlExpression expression)
        => expression switch
        {
            BinaryExpression { Operator: SqlBinaryOperator.Or } => true,
            BinaryExpression binary => ContainsDisjunctionOrIn(binary.Left)
                || ContainsDisjunctionOrIn(binary.Right),
            InExpression => true,
            CastExpression cast => ContainsDisjunctionOrIn(cast.Operand),
            UnaryExpression unary => ContainsDisjunctionOrIn(unary.Operand),
            IsNullExpression isNull => ContainsDisjunctionOrIn(isNull.Operand),
            FunctionCallExpression function => function.Arguments.Any(ContainsDisjunctionOrIn),
            NamedArgumentExpression named => ContainsDisjunctionOrIn(named.Value),
            CaseExpression @case => @case.WhenClauses.Any(static clause =>
                    ContainsDisjunctionOrIn(clause.Condition)
                    || ContainsDisjunctionOrIn(clause.Result))
                || (@case.Else is not null && ContainsDisjunctionOrIn(@case.Else)),
            SubqueryExpression or ExistsExpression => true,
            _ => false,
        };

    private static bool ContainsPreviewFunction(SqlExpression expression)
        => expression switch
        {
            FunctionCallExpression or SubqueryExpression or ExistsExpression => true,
            CastExpression cast => ContainsPreviewFunction(cast.Operand),
            UnaryExpression unary => ContainsPreviewFunction(unary.Operand),
            BinaryExpression binary => ContainsPreviewFunction(binary.Left)
                || ContainsPreviewFunction(binary.Right),
            IsNullExpression isNull => ContainsPreviewFunction(isNull.Operand),
            InExpression membership => ContainsPreviewFunction(membership.Value)
                || membership.Values.Any(ContainsPreviewFunction)
                || membership.Subquery is not null,
            NamedArgumentExpression named => ContainsPreviewFunction(named.Value),
            CaseExpression @case => @case.WhenClauses.Any(static clause =>
                    ContainsPreviewFunction(clause.Condition)
                    || ContainsPreviewFunction(clause.Result))
                || (@case.Else is not null && ContainsPreviewFunction(@case.Else)),
            _ => false,
        };

    /// <summary>在等值前缀后的非空 Int64/DATETIME 列上合成无界范围，供 ORDER BY cursor 使用。</summary>
    private static bool TryCreateUnboundedOrderRange(
        TableSchema schema,
        TableIndexAccessPlan prefixPlan,
        out TableIndexAccessPlan rangePlan)
    {
        rangePlan = null!;
        if (!string.IsNullOrWhiteSpace(prefixPlan.Index.JsonPath)
            || prefixPlan.EqualityPrefixValues.Count >= prefixPlan.Index.Columns.Count)
        {
            return false;
        }

        var column = schema.TryGetColumn(prefixPlan.Index.Columns[prefixPlan.EqualityPrefixValues.Count])
            ?? throw new InvalidOperationException(
                $"索引 '{prefixPlan.Index.Name}' 引用了未知列。");
        if (column.IsNullable
            || column.DataType is not (TableColumnType.Int64 or TableColumnType.DateTime or TableColumnType.DateTime2))
        {
            return false;
        }

        rangePlan = prefixPlan with { Range = new TableIndexRange(column, Lower: null, Upper: null) };
        return true;
    }

    /// <summary>
    /// 计算可由存储扫描表达的 OFFSET + LIMIT 候选上限，超出 Int32 容量时放弃下推。
    /// </summary>
    internal static bool TryGetPaginationCandidateLimit(
        PaginationSpec? pagination,
        out int candidateLimit)
    {
        candidateLimit = 0;
        if (pagination?.Fetch is not long fetch)
            return false;

        return SqlPagination.TryGetInt32Prefix(pagination.Offset, fetch, out candidateLimit);
    }

    /// <summary>
    /// 确认 ORDER BY 从范围列开始连续匹配索引后缀；非唯一索引还可继续匹配隐式主键后缀。
    /// </summary>
    private static bool OrderByMatchesRangeIndexSequence(
        IReadOnlyList<OrderBySpec> orderBy,
        TableSchema schema,
        IReadOnlyList<Projection> projections,
        TableIndexAccessPlan plan,
        out bool descending)
    {
        descending = false;
        if (plan.Range is null || orderBy.Count == 0)
            return false;

        SortDirection direction = orderBy[0].Direction;
        descending = direction == SortDirection.Descending;
        int explicitStart = plan.EqualityPrefixValues.Count;
        int explicitCount = plan.Index.Columns.Count - explicitStart;
        int implicitCount = plan.Index.IsUnique ? 0 : schema.PrimaryKey.Count;
        if (orderBy.Count > explicitCount + implicitCount)
            return false;

        for (int i = 0; i < orderBy.Count; i++)
        {
            if (orderBy[i].Direction != direction
                || orderBy[i].Expression is not IdentifierExpression orderIdentifier)
            {
                return false;
            }

            string expectedColumnName = i < explicitCount
                ? plan.Index.Columns[explicitStart + i]
                : schema.PrimaryKey[i - explicitCount];
            var expectedColumn = schema.TryGetColumn(expectedColumnName)
                ?? throw new InvalidOperationException(
                    $"索引 '{plan.Index.Name}' 引用了未知列 '{expectedColumnName}'。");
            if (!OrderByResolvesToColumn(orderIdentifier, projections, expectedColumn))
                return false;
        }

        return true;
    }

    /// <summary>残余路径完整读取并排序同一范围值组，因此次排序列无需与物理索引后缀一致。</summary>
    private static bool OrderByCanUseRangeValueGroups(
        IReadOnlyList<OrderBySpec> orderBy,
        TableSchema schema,
        IReadOnlyList<Projection> projections,
        TableIndexAccessPlan plan,
        out bool descending)
    {
        descending = false;
        if (plan.Range is null || orderBy.Count == 0)
            return false;
        SortDirection direction = orderBy[0].Direction;
        descending = direction == SortDirection.Descending;
        for (int index = 0; index < orderBy.Count; index++)
        {
            TableColumn? column = ResolveOrderByColumn(orderBy[index], schema, projections);
            if (orderBy[index].Direction != direction || column is null
                || index == 0 && column.Ordinal != plan.Range.Column.Ordinal)
                return false;
        }
        return true;
    }

    /// <summary>复用 SELECT 的别名优先合同解析直接排序列，表达式和函数别名仍回退原路径。</summary>
    private static TableColumn? ResolveOrderByColumn(
        OrderBySpec orderBy,
        TableSchema schema,
        IReadOnlyList<Projection> projections)
    {
        if (orderBy.Expression is not IdentifierExpression identifier)
            return null;
        foreach (TableColumn column in schema.Columns)
        {
            if (OrderByResolvesToColumn(identifier, projections, column))
                return column;
        }
        return null;
    }

    /// <summary>
    /// 按关系 SELECT 当前的别名优先规则确认 ORDER BY 最终绑定到指定原始列。
    /// </summary>
    private static bool OrderByResolvesToColumn(
        IdentifierExpression orderIdentifier,
        IReadOnlyList<Projection> projections,
        TableColumn expectedColumn)
    {
        foreach (var projection in projections)
        {
            if (!string.Equals(projection.ColumnName, orderIdentifier.Name, StringComparison.Ordinal))
                continue;

            return projection.Kind == ProjectionKind.Column
                && projection.Column?.Ordinal == expectedColumn.Ordinal;
        }

        // ORDER BY 未命中投影名时，执行器会把同名源列作为隐藏排序列。
        return string.Equals(orderIdentifier.Name, expectedColumn.Name, StringComparison.Ordinal);
    }

    /// <summary>
    /// 确认 WHERE 的每个 AND 叶子都已由等值前缀或范围约束表达，防止在残余过滤前错误截断候选。
    /// </summary>
    private static bool IsWhereFullyCoveredByRangePlan(
        SqlExpression? where,
        TableSchema schema,
        TableIndexAccessPlan plan)
        => plan.Range is not null && IsWhereFullyCoveredByIndexPlan(where, schema, plan);

    /// <summary>
    /// 确认 WHERE 只包含完整主键等值约束，用于 EXPLAIN 标记残余谓词。
    /// </summary>
    private static bool IsWhereFullyCoveredByPrimaryKey(SqlExpression? where, TableSchema schema)
    {
        if (where is null
            || !TryCollectEqualityExpressions(where, allowNonEquality: false, out var equalityByColumn)
            || equalityByColumn.Count != schema.PrimaryKey.Count)
        {
            return false;
        }

        foreach (var columnName in schema.PrimaryKey)
        {
            if (!equalityByColumn.ContainsKey(columnName))
                return false;
        }

        return true;
    }

    /// <summary>
    /// 确认 WHERE 的每个 AND 叶子都已由当前索引计划表达，避免在残余过滤前错误截断候选。
    /// </summary>
    private static bool IsWhereFullyCoveredByIndexPlan(
        SqlExpression? where,
        TableSchema schema,
        TableIndexAccessPlan plan)
    {
        if (where is null)
            return false;

        foreach (var leaf in FlattenAnd(where))
        {
            if (leaf is BinaryExpression { Operator: SqlBinaryOperator.Equal } equality)
            {
                var (identifier, expression) = NormalizeIdentifierComparison(equality);
                if (identifier is null || expression is null)
                    return false;

                int equalityIndex = -1;
                for (int i = 0; i < plan.EqualityPrefixValues.Count; i++)
                {
                    if (string.Equals(plan.Index.Columns[i], identifier.Name, StringComparison.Ordinal))
                    {
                        equalityIndex = i;
                        break;
                    }
                }

                if (equalityIndex < 0)
                    return false;

                var column = schema.TryGetColumn(identifier.Name)
                    ?? throw new InvalidOperationException($"索引 '{plan.Index.Name}' 引用了未知列 '{identifier.Name}'。");
                try
                {
                    if (!ValuesEqual(ConvertTableValue(expression, column), plan.EqualityPrefixValues[equalityIndex]))
                        return false;
                }
                catch (Exception exception) when (exception is InvalidOperationException
                    or ArgumentOutOfRangeException
                    or InvalidCastException
                    or FormatException
                    or OverflowException)
                {
                    return false;
                }

                continue;
            }

            if (plan.Range is not null
                && leaf is BinaryExpression rangeComparison
                && TryNormalizeRangeComparison(
                    rangeComparison,
                    plan.Range.Column.Name,
                    out _,
                    out var rangeExpression)
                && TryConvertRangeBound(rangeExpression, plan.Range.Column, out _))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    /// <summary>
    /// 把二级索引计划映射为稳定的访问路径名称，供运行时指标与 EXPLAIN 对拍。
    /// </summary>
    private static string FormatIndexAccessPath(TableIndexAccessPlan plan)
        => !string.IsNullOrWhiteSpace(plan.Index.JsonPath)
            ? "json_path_index"
            : plan.Range is not null
                ? "secondary_index_range"
                : plan.IsFullEquality ? "secondary_index" : "secondary_index_prefix";

    /// <summary>把主键或二级索引 IN 计划映射为稳定的运行时与 EXPLAIN 访问路径名称。</summary>
    internal static string FormatInAccessPath(TableInAccessPlan plan)
        => plan.UsesPrimaryKey
            ? "primary_key_in"
            : plan.EqualityPrefixValues.Count == 0
                ? "secondary_index_in"
                : "secondary_index_prefix_in";

    /// <summary>判断二级索引 IN 的每个编码前缀是否已经覆盖完整唯一键，可直接执行单次 KV 点读。</summary>
    private static bool IsUniqueInPointLookup(TableInAccessPlan plan)
        => !plan.UsesPrimaryKey
            && plan.Index is { IsUnique: true } index
            && plan.EqualityPrefixValues.Count + 1 == index.Columns.Count;

    /// <summary>
    /// 确认 WHERE 仅由当前 IN 谓词及其复合索引连续等值前缀构成，供 EXISTS 安全下推首行上限。
    /// </summary>
    private static bool IsWhereFullyCoveredByInPlan(
        SqlExpression? where,
        TableSchema schema,
        TableInAccessPlan plan)
    {
        if (where is null)
            return false;

        var keyColumns = plan.UsesPrimaryKey ? schema.PrimaryKey : plan.Index!.Columns;
        string inColumnName = keyColumns[plan.EqualityPrefixValues.Count];
        var matchedPrefix = new bool[plan.EqualityPrefixValues.Count];
        bool matchedIn = false;

        foreach (SqlExpression leaf in FlattenAnd(where))
        {
            if (leaf is InExpression
                {
                    Negated: false,
                    Subquery: null,
                    Value: IdentifierExpression inIdentifier,
                })
            {
                if (matchedIn || !string.Equals(inIdentifier.Name, inColumnName, StringComparison.Ordinal))
                    return false;
                matchedIn = true;
                continue;
            }

            if (leaf is not BinaryExpression { Operator: SqlBinaryOperator.Equal } equality)
                return false;

            var (identifier, expression) = NormalizeIdentifierComparison(equality);
            if (identifier is null || expression is null)
                return false;

            int prefixIndex = -1;
            for (int index = 0; index < plan.EqualityPrefixValues.Count; index++)
            {
                if (string.Equals(keyColumns[index], identifier.Name, StringComparison.Ordinal))
                {
                    prefixIndex = index;
                    break;
                }
            }
            if (prefixIndex < 0 || matchedPrefix[prefixIndex])
                return false;

            TableColumn column = schema.TryGetColumn(identifier.Name)
                ?? throw new InvalidOperationException(
                    $"索引 '{plan.Index?.Name ?? "primary"}' 引用了未知列 '{identifier.Name}'。");
            if (!CanUseIndexEqualityLookup(column, expression))
                return false;

            try
            {
                if (!ValuesEqual(ConvertTableValue(expression, column), plan.EqualityPrefixValues[prefixIndex]))
                    return false;
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or ArgumentOutOfRangeException
                or InvalidCastException
                or FormatException
                or OverflowException)
            {
                return false;
            }

            matchedPrefix[prefixIndex] = true;
        }

        return matchedIn && matchedPrefix.All(static matched => matched);
    }

    /// <summary>
    /// 对完整主键等值条件执行事务内点查：先读取已提交目标行，再仅检查当前事务的小型 mutation 集。
    /// mutation 若修改主键，会先从旧键移除、再按新键加入，保持与全表 overlay 相同的可见性。
    /// </summary>
    private static bool TryLoadPrimaryKeyCandidateRowsWithOverlay(
        TableStore store,
        TableSchema schema,
        SqlExpression? where,
        IReadOnlyList<TableRowMutation> mutations,
        out IReadOnlyList<TableRow> rows)
    {
        rows = [];
        if (!TryExtractPrimaryKeyValues(
            schema,
            where,
            allowExtraPredicates: true,
            out var keyValues,
            allowNonEqualityExtraPredicates: true))
        {
            return false;
        }

        byte[] targetKey = TableKeyCodec.EncodePrimaryKeyValues(schema, keyValues);
        TableRow? current = store.GetByPrimaryKey(keyValues);
        foreach (var mutation in mutations)
        {
            byte[]? oldKey = mutation.PrimaryKeyValues is null
                ? null
                : TableKeyCodec.EncodePrimaryKeyValues(schema, mutation.PrimaryKeyValues);
            if (oldKey is not null && oldKey.AsSpan().SequenceEqual(targetKey))
                current = null;

            if (mutation.NewValues is null)
                continue;

            byte[] newKey = TableKeyCodec.EncodePrimaryKey(schema, mutation.NewValues);
            if (newKey.AsSpan().SequenceEqual(targetKey))
                current = new TableRow(mutation.NewValues.ToArray(), newKey);
        }

        rows = current is null ? [] : [current];
        return true;
    }

    /// <summary>
    /// 把轻事务缓冲的 insert/update/delete 叠加到已提交基线行上（按主键合并，保序追加新插入）。
    /// 主键编码复用 <see cref="TableKeyCodec"/>，与 COMMIT 时 <see cref="TableStore.ApplyBatch"/> 的键语义一致。
    /// </summary>
    private static IReadOnlyList<TableRow> ApplyMutationOverlay(
        TableSchema schema,
        IEnumerable<TableRow> baseRows,
        IReadOnlyList<TableRowMutation> mutations)
    {
        int capacity = SqlRowRetentionBudget.HasExecutionBudget ? 0
            : (baseRows is IReadOnlyCollection<TableRow> collection ? collection.Count : 0) + mutations.Count;
        var order = new List<string>(capacity);
        var orderedKeys = new HashSet<string>(StringComparer.Ordinal);
        var byKey = new Dictionary<string, TableRow>(capacity, StringComparer.Ordinal);

        foreach (var row in baseRows)
        {
            SqlRowRetentionBudget.RetainForExecution(row.Values);
            var key = Convert.ToHexString(row.PrimaryKey.IsEmpty
                ? TableKeyCodec.EncodePrimaryKey(schema, row.Values) : row.PrimaryKey.Span);
            if (byKey.TryAdd(key, row))
            {
                order.Add(key);
                orderedKeys.Add(key);
            }
            else
                byKey[key] = row;
        }

        foreach (var mutation in mutations)
        {
            if (mutation.PrimaryKeyValues is not null)
            {
                var oldKey = Convert.ToHexString(TableRowIdentity.TargetKey(schema, mutation));
                byKey.Remove(oldKey);
            }
            if (mutation.NewValues is not null)
            {
                SqlRowRetentionBudget.RetainForExecution(mutation.NewValues);
                var pk = TableRowIdentity.CurrentKey(schema, mutation);
                var key = Convert.ToHexString(pk);
                var newRow = new TableRow(mutation.NewValues.ToArray(), pk);
                if (orderedKeys.Add(key))
                    order.Add(key);
                byKey[key] = newRow;
            }
        }

        var result = new List<TableRow>(order.Count);
        foreach (var key in order)
            if (byKey.TryGetValue(key, out var row))
            {
                SqlRowRetentionBudget.RetainForExecution(row.Values);
                result.Add(row);
            }
        return result;
    }

    private static IReadOnlyList<object?> ExtractPrimaryKeyValues(TableSchema schema, IReadOnlyList<object?> row)
    {
        var values = new object?[schema.PrimaryKey.Count];
        for (int i = 0; i < schema.PrimaryKey.Count; i++)
        {
            var column = schema.TryGetColumn(schema.PrimaryKey[i])
                ?? throw new InvalidOperationException($"PRIMARY KEY 引用了未知列 '{schema.PrimaryKey[i]}'。");
            values[i] = row[column.Ordinal];
        }

        return values;
    }

    /// <summary>
    /// 提取完整主键等值；调用方可分别允许额外等值谓词或任意非等值残余谓词。
    /// </summary>
    private static bool TryExtractPrimaryKeyValues(
        TableSchema schema,
        SqlExpression? where,
        bool allowExtraPredicates,
        out IReadOnlyList<object?> keyValues,
        bool allowNonEqualityExtraPredicates = false)
    {
        keyValues = Array.Empty<object?>();
        if (where is null || schema.PrimaryKey.Count == 0)
            return false;

        if (!TryCollectEqualityExpressions(
            where,
            allowNonEquality: allowNonEqualityExtraPredicates,
            out var equalityByColumn))
            return false;

        if (!allowExtraPredicates && equalityByColumn.Count != schema.PrimaryKey.Count)
            return false;

        return TryBindPrimaryKeyPrefix(schema, equalityByColumn, schema.PrimaryKey.Count, out keyValues);
    }

    /// <summary>按主键列顺序无损绑定等值前缀。缺列、空值或转换不安全时交回其他访问路径。</summary>
    private static bool TryBindPrimaryKeyPrefix(
        TableSchema schema, Dictionary<string, SqlExpression> equalityByColumn, int count,
        out IReadOnlyList<object?> keyValues)
    {
        keyValues = [];
        if (equalityByColumn.Count < count)
            return false;
        var values = new object?[count];
        for (int i = 0; i < count; i++)
        {
            var keyColumnName = schema.PrimaryKey[i];
            if (!equalityByColumn.TryGetValue(keyColumnName, out var expression))
                return false;

            var column = schema.TryGetColumn(keyColumnName)
                ?? throw new InvalidOperationException($"PRIMARY KEY 引用了未知列 '{keyColumnName}'。");
            if (!CanUseIndexEqualityLookup(column, expression))
                return false;
            try
            {
                values[i] = ConvertTableValue(expression, column);
                if (values[i] is null)
                    return false;
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or ArgumentOutOfRangeException
                or InvalidCastException
                or FormatException
                or OverflowException)
            {
                return false;
            }
        }

        keyValues = values;
        return true;
    }

    internal static TableIndexAccessPlan? ChooseBestIndexAccessPlan(
        TableSchema schema,
        SqlExpression? where)
    {
        TableIndexAccessPlan? bestPlan = null;
        foreach (TableIndexAccessPlan candidatePlan in CollectIndexAccessPlans(schema, where))
        {
            if (bestPlan is null || IsHeuristicallyBetter(candidatePlan, bestPlan))
                bestPlan = candidatePlan;
        }

        return bestPlan;
    }

    /// <summary>枚举 WHERE 可表达的全部二级索引候选，不读取业务数据。</summary>
    internal static IReadOnlyList<TableIndexAccessPlan> CollectIndexAccessPlans(
        TableSchema schema,
        SqlExpression? where)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (TryExtractPrimaryKeyValues(
            schema,
            where,
            allowExtraPredicates: true,
            out _,
            allowNonEqualityExtraPredicates: true)
            || where is null
            || schema.Indexes.Count == 0)
        {
            return Array.Empty<TableIndexAccessPlan>();
        }

        bool hasColumnEqualities = TryCollectIndexEqualityExpressions(
            schema, where, out var equalityByColumn, out var isNullColumns);
        var plans = new List<TableIndexAccessPlan>(schema.Indexes.Count);
        foreach (TableIndex candidate in schema.Indexes.OrderByDescending(static index => index.Columns.Count))
        {
            IReadOnlyList<object?> candidateValues;
            TableIndexRange? candidateRange = null;
            if (!string.IsNullOrWhiteSpace(candidate.JsonPath))
            {
                if (!TryExtractJsonPathIndexValue(candidate, where, out object? jsonPathValue))
                    continue;
                candidateValues = [jsonPathValue];
            }
            else
            {
                var values = new List<object?>(candidate.Columns.Count);
                if (hasColumnEqualities)
                {
                    for (int index = 0; index < candidate.Columns.Count; index++)
                    {
                        if (!equalityByColumn.TryGetValue(candidate.Columns[index], out SqlExpression? expression))
                            break;
                        TableColumn column = schema.TryGetColumn(candidate.Columns[index])
                            ?? throw new InvalidOperationException(
                                $"索引 '{candidate.Name}' 引用了未知列 '{candidate.Columns[index]}'。");
                        if (!CanUseIndexEqualityLookup(column, expression))
                            break;
                        try
                        {
                            values.Add(ConvertTableValue(expression, column));
                        }
                        catch (Exception exception) when (exception is InvalidOperationException
                            or ArgumentOutOfRangeException
                            or InvalidCastException
                            or FormatException
                            or OverflowException)
                        {
                            break;
                        }
                    }
                }

                // 唯一索引不保存任何含 NULL 的键，不能用其裁剪 IS NULL 的真实匹配行。
                // 普通 = NULL 保持 UNKNOWN，可用空索引探测；仅排除来自 IS NULL 的候选。
                if (candidate.IsUnique && candidate.Columns.Take(values.Count).Any(isNullColumns.Contains))
                    continue;

                if (values.Count < candidate.Columns.Count)
                {
                    TableColumn rangeColumn = schema.TryGetColumn(candidate.Columns[values.Count])
                        ?? throw new InvalidOperationException(
                            $"索引 '{candidate.Name}' 引用了未知列 '{candidate.Columns[values.Count]}'。");
                    if (rangeColumn.DataType is TableColumnType.Int64 or TableColumnType.DateTime or TableColumnType.DateTime2)
                        _ = TryExtractIndexRange(where, rangeColumn, out candidateRange);
                }

                if (values.Count == 0 && candidateRange is null)
                    continue;
                int matchedColumnCount = values.Count + (candidateRange is null ? 0 : 1);
                bool isFullEquality = candidateRange is null && values.Count == candidate.Columns.Count;
                if (!isFullEquality
                    && candidate.IsUnique
                    && HasNullableUnmatchedIndexColumn(schema, candidate, matchedColumnCount))
                {
                    continue;
                }
                candidateValues = values;
            }

            plans.Add(new TableIndexAccessPlan(candidate, candidateValues, candidateRange));
        }
        return plans;
    }

    private static bool IsHeuristicallyBetter(
        TableIndexAccessPlan candidate,
        TableIndexAccessPlan current)
    {
        bool candidateIsUniquePoint = candidate.Index.IsUnique && candidate.IsFullEquality;
        bool currentIsUniquePoint = current.Index.IsUnique && current.IsFullEquality;
        return (candidateIsUniquePoint && !currentIsUniquePoint)
            || (candidateIsUniquePoint == currentIsUniquePoint
                && (candidate.MatchedColumnCount > current.MatchedColumnCount
                    || (candidate.MatchedColumnCount == current.MatchedColumnCount
                        && candidate.EqualityPrefixValues.Count > current.EqualityPrefixValues.Count)
                    || (candidate.MatchedColumnCount == current.MatchedColumnCount
                        && candidate.EqualityPrefixValues.Count == current.EqualityPrefixValues.Count
                        && candidate.IsFullEquality
                        && !current.IsFullEquality)));
    }

    /// <summary>
    /// 使用统计成本模型选择二级索引；统计缺失或过期时保持旧启发式结果。
    /// </summary>
    internal static TableIndexAccessPlan? ChooseBestIndexAccessPlan(
        TableStore store,
        TableSchema schema,
        SqlExpression? where)
        => ChooseBestIndexAccessPlan(store, schema, where, allowAutomaticStatisticsRefresh: true);

    private static TableIndexAccessPlan? ChooseBestIndexAccessPlan(
        TableStore store,
        TableSchema schema,
        SqlExpression? where,
        bool allowAutomaticStatisticsRefresh)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(schema);
        return TableCostPlanner.Estimate(
            store,
            schema,
            where,
            allowAutomaticRefresh: allowAutomaticStatisticsRefresh).IndexPlan;
    }

    /// <summary>
    /// 判断 WHERE 是否能按完整主键字面量执行点查，供执行与 EXPLAIN 复用同一判定。
    /// </summary>
    internal static bool CanUsePrimaryKeyLookup(TableSchema schema, SqlExpression? where)
        => TryExtractPrimaryKeyValues(
            schema,
            where,
            allowExtraPredicates: true,
            out _,
            allowNonEqualityExtraPredicates: true);

    /// <summary>
    /// 判断 SQL 等值字面量是否能由单个物理键完整覆盖，避免数值折叠或多种位表示漏行。
    /// </summary>
    private static bool CanUseIndexEqualityLookup(TableColumn column, SqlExpression expression)
    {
        object? value;
        try
        {
            if (expression is LiteralExpression literal)
            {
                value = EvaluateLiteral(literal);
            }
            else if (expression is UnaryExpression
            {
                Operator: SqlUnaryOperator.Negate,
                Operand: LiteralExpression negatedLiteral,
            })
            {
                value = NegateLiteral(negatedLiteral);
            }
            else if (expression is DurationLiteralExpression duration)
            {
                value = duration.Milliseconds;
            }
            else if (expression is MaterializedSubqueryValueExpression materialized)
            {
                value = materialized.Value;
            }
            else
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or OverflowException)
        {
            return false;
        }

        // “= NULL”没有 SQL 真值行；允许空前缀候选仍不会漏掉有效结果。
        return value is null || CanUsePrimaryKeyPointLookup(column.DataType, value);
    }

    /// <summary>
    /// 判断唯一联合索引未绑定的后缀中是否存在可空列。
    /// </summary>
    private static bool HasNullableUnmatchedIndexColumn(
        TableSchema schema,
        TableIndex index,
        int matchedColumnCount)
    {
        for (int i = matchedColumnCount; i < index.Columns.Count; i++)
        {
            var column = schema.TryGetColumn(index.Columns[i])
                ?? throw new InvalidOperationException($"索引 '{index.Name}' 引用了未知列 '{index.Columns[i]}'。");
            if (column.IsNullable)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 从 AND 谓词中提取指定 Int64/DATETIME 列的最强上下界。
    /// 无法无损绑定的比较保留为残余条件，不参与物理范围裁剪。
    /// </summary>
    private static bool TryExtractIndexRange(
        SqlExpression where,
        TableColumn column,
        out TableIndexRange? range)
    {
        TableIndexRangeBound? lower = null;
        TableIndexRangeBound? upper = null;
        foreach (var leaf in FlattenAnd(where))
        {
            if (leaf is not BinaryExpression binary
                || !TryNormalizeRangeComparison(binary, column.Name, out var rangeOperator, out var expression)
                || !TryConvertRangeBound(expression, column, out long value))
            {
                continue;
            }

            switch (rangeOperator)
            {
                case SqlBinaryOperator.GreaterThan:
                    lower = SelectStrongerLower(lower, new TableIndexRangeBound(value, Inclusive: false));
                    break;
                case SqlBinaryOperator.GreaterThanOrEqual:
                    lower = SelectStrongerLower(lower, new TableIndexRangeBound(value, Inclusive: true));
                    break;
                case SqlBinaryOperator.LessThan:
                    upper = SelectStrongerUpper(upper, new TableIndexRangeBound(value, Inclusive: false));
                    break;
                case SqlBinaryOperator.LessThanOrEqual:
                    upper = SelectStrongerUpper(upper, new TableIndexRangeBound(value, Inclusive: true));
                    break;
            }
        }

        range = lower is null && upper is null
            ? null
            : new TableIndexRange(column, lower, upper);
        return range is not null;
    }

    /// <summary>
    /// 把列位于比较右侧的条件翻转为统一的“列 operator 值”形式。
    /// </summary>
    private static bool TryNormalizeRangeComparison(
        BinaryExpression binary,
        string columnName,
        out SqlBinaryOperator rangeOperator,
        out SqlExpression expression)
    {
        rangeOperator = binary.Operator;
        expression = null!;
        if (binary.Operator is not (SqlBinaryOperator.LessThan
            or SqlBinaryOperator.LessThanOrEqual
            or SqlBinaryOperator.GreaterThan
            or SqlBinaryOperator.GreaterThanOrEqual))
        {
            return false;
        }

        if (binary.Left is IdentifierExpression left
            && string.Equals(left.Name, columnName, StringComparison.Ordinal))
        {
            expression = binary.Right;
            return true;
        }

        if (binary.Right is not IdentifierExpression right
            || !string.Equals(right.Name, columnName, StringComparison.Ordinal))
        {
            return false;
        }

        rangeOperator = binary.Operator switch
        {
            SqlBinaryOperator.LessThan => SqlBinaryOperator.GreaterThan,
            SqlBinaryOperator.LessThanOrEqual => SqlBinaryOperator.GreaterThanOrEqual,
            SqlBinaryOperator.GreaterThan => SqlBinaryOperator.LessThan,
            SqlBinaryOperator.GreaterThanOrEqual => SqlBinaryOperator.LessThanOrEqual,
            _ => throw new InvalidOperationException("内部错误：无法翻转非范围比较运算符。"),
        };
        expression = binary.Left;
        return true;
    }

    /// <summary>
    /// 把范围字面量无损转换为索引使用的有符号值；DATETIME 统一为 Unix 毫秒。
    /// </summary>
    private static bool TryConvertRangeBound(
        SqlExpression expression,
        TableColumn column,
        out long value)
    {
        value = 0;
        if (!IsIntegralRangeLiteral(expression))
            return false;

        try
        {
            object? converted = ConvertTableValue(expression, column);
            value = column.DataType switch
            {
                TableColumnType.Int64 => (long)converted!,
                TableColumnType.DateTime => new DateTimeOffset((DateTime)converted!).ToUnixTimeMilliseconds(),
                TableColumnType.DateTime2 => ((DateTime)converted!).Ticks,
                _ => throw new InvalidOperationException("范围索引只支持 Int64、DATETIME 或 DATETIME2。"),
            };
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or ArgumentOutOfRangeException
            or InvalidCastException
            or FormatException
            or OverflowException)
        {
            return false;
        }
    }

    /// <summary>
    /// 判断表达式是否是不会因数值舍入改变比较语义的整数范围字面量。
    /// </summary>
    private static bool IsIntegralRangeLiteral(SqlExpression expression)
        => expression is LiteralExpression { Kind: SqlLiteralKind.Integer }
            or UnaryExpression
        {
            Operator: SqlUnaryOperator.Negate,
            Operand: LiteralExpression { Kind: SqlLiteralKind.Integer }
        }
            or DurationLiteralExpression
            or CastExpression
        {
            TargetType: SqlDataType.DateTime or SqlDataType.DateTime2,
            Operand: LiteralExpression { Kind: SqlLiteralKind.Integer }
        };

    /// <summary>
    /// 合并下界，值更大或同值排他的边界更强。
    /// </summary>
    private static TableIndexRangeBound SelectStrongerLower(
        TableIndexRangeBound? current,
        TableIndexRangeBound candidate)
        => current is null
            || candidate.Value > current.Value.Value
            || (candidate.Value == current.Value.Value && !candidate.Inclusive && current.Value.Inclusive)
                ? candidate
                : current.Value;

    /// <summary>
    /// 合并上界，值更小或同值排他的边界更强。
    /// </summary>
    private static TableIndexRangeBound SelectStrongerUpper(
        TableIndexRangeBound? current,
        TableIndexRangeBound candidate)
        => current is null
            || candidate.Value < current.Value.Value
            || (candidate.Value == current.Value.Value && !candidate.Inclusive && current.Value.Inclusive)
                ? candidate
                : current.Value;

    private static bool TryExtractJsonPathIndexValue(
        TableIndex index,
        SqlExpression? where,
        out object? value)
    {
        value = null;
        if (where is null || string.IsNullOrWhiteSpace(index.JsonPath) || index.Columns.Count != 1)
            return false;

        foreach (var leaf in FlattenAnd(where))
        {
            if (leaf is not BinaryExpression { Operator: SqlBinaryOperator.Equal } binary)
                continue;

            if (!TryExtractJsonValueComparison(binary, out var columnName, out var path, out var literalValue))
                continue;

            if (string.Equals(columnName, index.Columns[0], StringComparison.Ordinal)
                && string.Equals(path.Text, index.JsonPath, StringComparison.Ordinal))
            {
                value = literalValue;
                return true;
            }
        }

        return false;
    }

    private static bool TryExtractJsonValueComparison(
        BinaryExpression binary,
        out string columnName,
        out JsonPath path,
        out object? literalValue)
    {
        columnName = string.Empty;
        path = null!;
        literalValue = null;
        if (TryBindJsonValue(binary.Left, out columnName, out path) && TryEvaluateLiteral(binary.Right, out literalValue))
            return true;
        if (TryBindJsonValue(binary.Right, out columnName, out path) && TryEvaluateLiteral(binary.Left, out literalValue))
            return true;
        return false;
    }

    private static bool TryBindJsonValue(SqlExpression expression, out string columnName, out JsonPath path)
    {
        columnName = string.Empty;
        path = null!;
        if (expression is not FunctionCallExpression
            {
                Name: var name,
                IsStar: false,
                Arguments.Count: 2,
                Arguments: [IdentifierExpression jsonColumn, LiteralExpression { Kind: SqlLiteralKind.String, StringValue: var pathText }]
            }
            || !string.Equals(name, "json_value", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            path = JsonPath.Parse(pathText!);
            columnName = jsonColumn.Name;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryEvaluateLiteral(SqlExpression expression, out object? value)
    {
        value = null;
        if (expression is not LiteralExpression literal)
            return false;
        value = EvaluateLiteral(literal);
        return true;
    }

    private static bool TryCollectEqualityExpressions(
        SqlExpression where,
        bool allowNonEquality,
        out Dictionary<string, SqlExpression> equalityByColumn)
    {
        equalityByColumn = new Dictionary<string, SqlExpression>(StringComparer.Ordinal);
        foreach (var leaf in FlattenAnd(where))
        {
            if (leaf is not BinaryExpression { Operator: SqlBinaryOperator.Equal } binary)
            {
                if (allowNonEquality)
                    continue;
                return false;
            }

            var (identifier, value) = NormalizeIdentifierComparison(binary);
            if (identifier is null || value is null)
            {
                if (allowNonEquality)
                    continue;
                return false;
            }

            if (!equalityByColumn.TryAdd(identifier.Name, value))
                return false;
        }

        return equalityByColumn.Count > 0;
    }

    /// <summary>把顶层 AND 中经过 schema 验证的布尔列和 IS NULL 补作等值索引候选，保留最终三值谓词复检。</summary>
    private static bool TryCollectIndexEqualityExpressions(
        TableSchema schema,
        SqlExpression where,
        out Dictionary<string, SqlExpression> equalityByColumn,
        out HashSet<string> isNullColumns)
    {
        isNullColumns = new HashSet<string>(StringComparer.Ordinal);
        if (!TryCollectEqualityExpressions(where, allowNonEquality: true, out equalityByColumn))
            equalityByColumn.Clear();

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int visited = 0;
        foreach (SqlExpression leaf in FlattenAnd(where))
        {
            // 超出分析预算时回退原扫描，不用未完成的前缀裁剪候选。
            if (++visited > 65_536 || System.Diagnostics.Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
            {
                equalityByColumn.Clear();
                return false;
            }
            SqlExecutor.ThrowIfCancellationRequested();
            if (leaf is IsNullExpression { Negated: false, Operand: IdentifierExpression nullColumn }
                && schema.TryGetColumn(nullColumn.Name) is not null)
            {
                // 普通非唯一索引保存 NULL 分区；候选收集阶段再明确排除不保存 NULL 的唯一索引。
                if (equalityByColumn.TryAdd(nullColumn.Name, LiteralExpression.Null()))
                    isNullColumns.Add(nullColumn.Name);
                continue;
            }

            IdentifierExpression? identifier = leaf switch
            {
                IdentifierExpression direct => direct,
                UnaryExpression { Operator: SqlUnaryOperator.Not, Operand: IdentifierExpression negated } => negated,
                _ => null,
            };
            if (identifier is null || schema.TryGetColumn(identifier.Name)?.DataType != TableColumnType.Boolean)
                continue;

            // NULL 不满足裸布尔列或 NOT 布尔列；等值 TRUE/FALSE 的候选与该三值语义一致。
            equalityByColumn.TryAdd(identifier.Name, LiteralExpression.Bool(leaf is IdentifierExpression));
        }
        return equalityByColumn.Count > 0;
    }

    private static (IdentifierExpression? Identifier, SqlExpression? Value) NormalizeIdentifierComparison(BinaryExpression binary)
    {
        if (binary.Left is IdentifierExpression left)
            return (left, binary.Right);
        if (binary.Right is IdentifierExpression right)
            return (right, binary.Left);
        return (null, null);
    }

    private static Projection[] BuildProjections(IReadOnlyList<SelectItem> items, TableSchema schema)
    {
        var projections = new List<Projection>(items.Count);
        foreach (var item in items)
        {
            if (item.Expression is not StarExpression)
                ValidateTableValueExpression(item.Expression, schema, "SELECT 投影");

            switch (item.Expression)
            {
                case StarExpression:
                    if (item.Alias is not null)
                        throw new InvalidOperationException("'*' 不允许带 alias。");
                    foreach (var column in schema.Columns)
                        projections.Add(Projection.ForColumn(column, column.Name));
                    break;

                case IdentifierExpression id:
                    var selectedColumn = schema.TryGetColumn(id.Name)
                        ?? throw new InvalidOperationException($"SELECT 中引用了未知列 '{id.Name}'。");
                    projections.Add(Projection.ForColumn(selectedColumn, item.Alias ?? selectedColumn.Name));
                    break;

                case LiteralExpression literal:
                    projections.Add(Projection.Constant(EvaluateLiteral(literal), item.Alias ?? FormatLiteralColumnName(literal)));
                    break;

                case FunctionCallExpression function:
                    projections.Add(Projection.Expression(item.Alias ?? FormatFunctionColumnName(function), function));
                    break;

                case CaseExpression caseExpression:
                    projections.Add(Projection.Expression(item.Alias ?? "case", caseExpression));
                    break;

                default:
                    projections.Add(Projection.Expression(item.Alias ?? "expression", item.Expression));
                    break;
            }
        }

        return [.. projections];
    }

    private static object? EvaluateProjection(Projection projection, TableSchema schema, IReadOnlyList<object?> row)
        => projection.Kind switch
        {
            ProjectionKind.Column => row[projection.Column!.Ordinal],
            ProjectionKind.Constant => projection.ConstantValue,
            ProjectionKind.Expression => EvaluateScalar(projection.ExpressionValue!, schema, row),
            _ => throw new InvalidOperationException("未知关系表投影类型。"),
        };

    private static SelectColumnInfo ResolveProjectionColumnInfo(Projection projection, TableSchema schema)
    {
        if (projection.Column is { } column)
        {
            return SelectColumnInfo.FromColumn(column);
        }

        if (projection.ExpressionValue is FunctionCallExpression padding
            && (padding.Name.Equals("lpad", StringComparison.OrdinalIgnoreCase)
                || padding.Name.Equals("rpad", StringComparison.OrdinalIgnoreCase))
            && FunctionRegistry.GetFunctionKind(padding.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(padding.Name, out _) != true)
        {
            return new SelectColumnInfo(TableColumnType.String, true);
        }

        if (projection.ExpressionValue is FunctionCallExpression shift
            && (shift.Name.Equals("shift_left", StringComparison.OrdinalIgnoreCase)
                || shift.Name.Equals("shift_right", StringComparison.OrdinalIgnoreCase))
            && FunctionRegistry.GetFunctionKind(shift.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(shift.Name, out _) != true)
        {
            return new SelectColumnInfo(TableColumnType.Int64, true);
        }

        if (projection.ExpressionValue is FunctionCallExpression function
            && string.Equals(function.Name, "uuid", StringComparison.OrdinalIgnoreCase)
            && FunctionRegistry.GetFunctionKind(function.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(function.Name, out _) != true)
            return new SelectColumnInfo(TableColumnType.String, false);

        if (projection.ExpressionValue is FunctionCallExpression trigonometric
            && trigonometric.Name.ToLowerInvariant() is "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2"
            && FunctionRegistry.GetFunctionKind(trigonometric.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(trigonometric.Name, out _) != true)
            return new SelectColumnInfo(TableColumnType.Float64, true);

        if (projection.Kind != ProjectionKind.Constant)
            return projection.ExpressionValue is { } expression
                ? RelationalSelectExecutor.InferColumnInfo(expression, schema.Columns)
                : new SelectColumnInfo(null);

        object? value = projection.ConstantValue;
        return new SelectColumnInfo(value switch
        {
            long or int or short or byte => TableColumnType.Int64,
            float or double => TableColumnType.Float64,
            decimal => TableColumnType.Decimal,
            bool => TableColumnType.Boolean,
            string => TableColumnType.String,
            DateTime => TableColumnType.DateTime,
            DateTimeOffset => TableColumnType.DateTimeOffset,
            TimeOnly => TableColumnType.Time,
            TimeSpan => TableColumnType.Duration,
            byte[] => TableColumnType.Blob,
            _ => null,
        }, value is null);
    }

    internal static bool EvaluateWhere(SqlExpression? expression, TableSchema schema, IReadOnlyList<object?> row)
    {
        if (expression is null)
            return true;

        // 三值逻辑：仅当谓词确定为 TRUE 时保留该行；UNKNOWN（NULL 传播）与 FALSE 一样排除。
        return EvaluateBoolean(expression, schema, row);
    }

    internal static bool EvaluateCheckConstraint(
        SqlExpression expression,
        TableSchema schema,
        IReadOnlyList<object?> row)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(row);

        // SQL CHECK 只拒绝明确 FALSE；TRUE 与 UNKNOWN（NULL 传播）均通过。
        SqlDateTimeOffsetContract.ValidateTableExpression(expression, schema);
        return EvaluateKleene(expression, schema, row) != false;
    }

    private static bool EvaluateBoolean(SqlExpression expression, TableSchema schema, IReadOnlyList<object?> row)
        => EvaluateKleene(expression, schema, row) == true;

    private static bool? EvaluateKleene(SqlExpression expression, TableSchema schema, IReadOnlyList<object?> row)
    {
        switch (expression)
        {
            case BinaryExpression binary:
                if (binary.Operator == SqlBinaryOperator.And)
                {
                    var left = EvaluateKleene(binary.Left, schema, row);
                    if (left == false) return false;
                    var right = EvaluateKleene(binary.Right, schema, row);
                    if (right == false) return false;
                    return left is null || right is null ? null : true;
                }
                if (binary.Operator == SqlBinaryOperator.Or)
                {
                    var left = EvaluateKleene(binary.Left, schema, row);
                    if (left == true) return true;
                    var right = EvaluateKleene(binary.Right, schema, row);
                    if (right == true) return true;
                    return left is null || right is null ? null : false;
                }
                if (IsComparisonOperator(binary.Operator))
                    return EvaluateComparison(binary, schema, row);
                break;

            case UnaryExpression { Operator: SqlUnaryOperator.Not } unary:
                {
                    var operand = EvaluateKleene(unary.Operand, schema, row);
                    return operand is null ? null : !operand;
                }

            case IsNullExpression isNull:
                {
                    var isNullValue = EvaluateScalar(isNull.Operand, schema, row) is null;
                    return isNull.Negated ? !isNullValue : isNullValue;
                }

            case InExpression inExpression:
                return EvaluateIn(inExpression, schema, row);
        }

        var value = EvaluateScalar(expression, schema, row);
        if (value is null)
            return null;
        if (TryConvertToBoolean(value, out var boolean))
            return boolean;
        throw new InvalidOperationException("WHERE 表达式必须计算为布尔值。");
    }

    private static bool TryConvertToBoolean(object? value, out bool result)
    {
        switch (value)
        {
            case bool boolean:
                result = boolean;
                return true;
            case byte number:
                result = number != 0;
                return true;
            case short number:
                result = number != 0;
                return true;
            case int number:
                result = number != 0;
                return true;
            case long number:
                result = number != 0;
                return true;
            case float number:
                result = number != 0;
                return true;
            case double number:
                result = number != 0;
                return true;
            case decimal number:
                result = number != 0;
                return true;
            default:
                result = false;
                return false;
        }
    }

    private static bool? EvaluateComparison(BinaryExpression binary, TableSchema schema, IReadOnlyList<object?> row)
    {
        var left = EvaluateScalar(binary.Left, schema, row);
        var right = EvaluateScalar(binary.Right, schema, row);

        if (left is decimal || right is decimal)
        {
            left = SqlScalarOperations.ExactDecimalConstant(binary.Left, left);
            right = SqlScalarOperations.ExactDecimalConstant(binary.Right, right);
        }

        if (binary.Operator is SqlBinaryOperator.IsDistinctFrom or SqlBinaryOperator.IsNotDistinctFrom)
        {
            var equal = ValuesEqual(left, right);
            return binary.Operator == SqlBinaryOperator.IsDistinctFrom ? !equal : equal;
        }

        // 三值逻辑：任一操作数为 NULL，比较结果为 UNKNOWN。检测 NULL 只能用 IS [NOT] NULL。
        if (left is null || right is null)
            return null;

        // 二进制等值只比较内容，不为相等查询要求未定义的 BLOB 排序合同。
        if (left is byte[] && right is byte[]
            && binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual)
            return binary.Operator == SqlBinaryOperator.Equal ? ValuesEqual(left, right) : !ValuesEqual(left, right);

        int? compare = CompareScalar(left, right);

        return binary.Operator switch
        {
            SqlBinaryOperator.Equal => ValuesEqual(left, right),
            SqlBinaryOperator.NotEqual => !ValuesEqual(left, right),
            SqlBinaryOperator.LessThan => compare is < 0,
            SqlBinaryOperator.LessThanOrEqual => compare is <= 0,
            SqlBinaryOperator.GreaterThan => compare is > 0,
            SqlBinaryOperator.GreaterThanOrEqual => compare is >= 0,
            SqlBinaryOperator.Like => LikePatternMatcher.IsMatch(left, right),
            SqlBinaryOperator.NotLike => !LikePatternMatcher.IsMatch(left, right),
            SqlBinaryOperator.Regex => RegexPatternMatcher.IsMatch(left, right),
            SqlBinaryOperator.NotRegex => !RegexPatternMatcher.IsMatch(left, right),
            _ => throw new InvalidOperationException($"不支持的比较运算符 {binary.Operator}。"),
        };
    }

    private static bool? EvaluateIn(InExpression expression, TableSchema schema, IReadOnlyList<object?> row)
    {
        if (expression.Subquery is not null)
            throw new InvalidOperationException("单表执行路径不支持 IN 子查询。");

        var value = EvaluateScalar(expression.Value, schema, row);
        var sawNull = false;
        foreach (var item in expression.Values)
        {
            var candidate = EvaluateScalar(value is decimal ? SqlScalarOperations.InDecimalContext(item) : item, schema, row);
            if (value is null || candidate is null)
            {
                sawNull = true;
                continue;
            }

            if (ValuesEqual(value, candidate))
                return expression.Negated ? false : true;
        }

        // 无匹配：若列表内出现 NULL，结果为 UNKNOWN；否则为确定的 not-in。
        if (sawNull)
            return null;
        return expression.Negated ? true : false;
    }

    private static object? EvaluateScalar(SqlExpression expression, TableSchema schema, IReadOnlyList<object?> row)
    {
        return expression switch
        {
            LiteralExpression literal => EvaluateLiteral(literal),
            CastExpression cast => SqlCastOperations.Convert(EvaluateScalar(cast.TargetType == SqlDataType.Decimal
                ? SqlScalarOperations.InDecimalContext(cast.Operand) : cast.Operand, schema, row), cast.TargetType),
            DurationLiteralExpression duration => duration.Milliseconds,
            MaterializedSubqueryValueExpression materialized => materialized.Value,
            IdentifierExpression identifier => GetColumnValue(schema, row, identifier.Name),
            FunctionCallExpression function => EvaluateFunction(function, schema, row),
            UnaryExpression { Operator: SqlUnaryOperator.Negate } unary => EvaluateNegation(unary, schema, row),
            BinaryExpression binary when IsArithmeticOperator(binary.Operator) => EvaluateArithmetic(binary, schema, row),
            BinaryExpression binary when binary.Operator is SqlBinaryOperator.And or SqlBinaryOperator.Or
                || IsComparisonOperator(binary.Operator) => EvaluateKleene(binary, schema, row),
            UnaryExpression { Operator: SqlUnaryOperator.Not } unary => EvaluateKleene(unary, schema, row),
            IsNullExpression isNull => EvaluateKleene(isNull, schema, row),
            InExpression inExpression => EvaluateKleene(inExpression, schema, row),
            CaseExpression caseExpression => EvaluateCase(caseExpression, schema, row),
            _ => throw new InvalidOperationException(
                $"关系表表达式暂不支持 '{expression.GetType().Name}'。"),
        };
    }

    private static object? EvaluateCase(CaseExpression expression, TableSchema schema, IReadOnlyList<object?> row)
    {
        foreach (var when in expression.WhenClauses)
        {
            if (EvaluateBoolean(when.Condition, schema, row))
                return EvaluateScalar(when.Result, schema, row);
        }

        return expression.Else is null ? null : EvaluateScalar(expression.Else, schema, row);
    }

    private static object? EvaluateFunction(FunctionCallExpression function, TableSchema schema, IReadOnlyList<object?> row)
    {
        if (function.IsStar)
        {
            throw new InvalidOperationException($"关系表函数 {function.Name}(*) 非法。");
        }

        if (string.Equals(function.Name, "json_value", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count == 2
            && function.Arguments[1] is LiteralExpression { Kind: SqlLiteralKind.String, StringValue: var path })
        {
            var json = EvaluateScalar(function.Arguments[0], schema, row) as string;
            return JsonPathEvaluator.Evaluate(json, path!);
        }

        if (string.Equals(function.Name, "lower", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count == 1)
        {
            return EvaluateScalar(function.Arguments[0], schema, row)?.ToString()?.ToLowerInvariant();
        }

        if (string.Equals(function.Name, "upper", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count == 1)
        {
            return EvaluateScalar(function.Arguments[0], schema, row)?.ToString()?.ToUpperInvariant();
        }

        if (string.Equals(function.Name, "coalesce", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count > 0)
        {
            foreach (var argument in function.Arguments)
            {
                var value = EvaluateScalar(argument, schema, row);
                if (value is not null)
                    return value;
            }

            return null;
        }

        if (string.Equals(function.Name, "regexp_like", StringComparison.OrdinalIgnoreCase))
        {
            ValidateRegexpLikeArguments(function);
            return RegexPatternMatcher.IsMatch(
                EvaluateScalar(function.Arguments[0], schema, row),
                EvaluateScalar(function.Arguments[1], schema, row),
                function.Arguments.Count == 3 ? EvaluateScalar(function.Arguments[2], schema, row) : null);
        }

        if (FunctionRegistry.TryGetScalar(function.Name, out var scalarFunction))
        {
            var arguments = function.Arguments
                .Select(argument => EvaluateScalar(argument, schema, row))
                .ToArray();
            return scalarFunction.Evaluate(arguments);
        }

        throw new InvalidOperationException($"关系表不支持标量函数 '{function.Name}'。");
    }

    private static void ValidateRegexpLikeArguments(FunctionCallExpression function)
    {
        if (function.IsStar || function.Arguments.Count is < 2 or > 3)
            throw new InvalidOperationException("函数 regexp_like 需要 2~3 个参数。");
    }

    private static object? EvaluateNegation(
        UnaryExpression unary,
        TableSchema schema,
        IReadOnlyList<object?> row)
    {
        var value = EvaluateScalar(unary.Operand, schema, row);
        return SqlScalarOperations.Negate(value);
    }

    private static object? EvaluateArithmetic(BinaryExpression binary, TableSchema schema, IReadOnlyList<object?> row)
    {
        var leftValue = EvaluateScalar(binary.Left, schema, row);
        var rightValue = EvaluateScalar(binary.Right, schema, row);
        if (leftValue is decimal || rightValue is decimal)
        {
            leftValue = SqlScalarOperations.ExactDecimalConstant(binary.Left, leftValue);
            rightValue = SqlScalarOperations.ExactDecimalConstant(binary.Right, rightValue);
        }
        return SqlScalarOperations.EvaluateArithmetic(binary.Operator, leftValue, rightValue);
    }

    private static object? GetColumnValue(TableSchema schema, IReadOnlyList<object?> row, string name)
    {
        var column = schema.TryGetColumn(name)
            ?? throw new InvalidOperationException($"引用了未知列 '{name}'。");
        return row[column.Ordinal];
    }

    private static object? ConvertTableValue(SqlExpression expression, TableColumn column)
    {
        if (column.DataType == TableColumnType.Decimal)
            expression = SqlScalarOperations.InDecimalContext(expression);
        var value = expression switch
        {
            LiteralExpression literal => EvaluateLiteral(literal),
            UnaryExpression { Operator: SqlUnaryOperator.Negate, Operand: LiteralExpression literal } => NegateLiteral(literal),
            DurationLiteralExpression duration => duration.Milliseconds,
            MaterializedSubqueryValueExpression materialized => materialized.Value,
            CastExpression => EvaluateDefaultExpression(expression),
            _ => throw new InvalidOperationException(
                $"列 '{column.Name}' 的值必须是字面量，不支持表达式 ({expression.GetType().Name})。"),
        };

        return ConvertTableValue(value, column);
    }

    private static string ValidateAndFormatDefault(SqlExpression expression, TableColumn column, bool validateDecimalDeclaration = false)
    {
        if (SqlSequenceRuntime.ValidateDefault(expression, column))
            return SqlExpressionFormatter.Format(expression);
        var value = EvaluateAndConvertSchemaDefault(expression, column);
        StringLengthValidator.Validate(column, value, "DEFAULT");
        if (!column.IsNullable && value is null)
            throw new InvalidOperationException($"NOT NULL 列 '{column.Name}' 的 DEFAULT 不能是 NULL。");
        if (validateDecimalDeclaration && value is decimal decimalValue)
            DecimalDeclarationValidator.Validate(decimalValue, column.DecimalPrecision, column.DecimalScale, column.Name);
        return SqlExpressionFormatter.Format(expression);
    }

    private static object? EvaluateAndConvertDefault(SqlExpression expression, TableColumn column)
        => ConvertTableValue(EvaluateDefaultExpression(column.DataType == TableColumnType.Decimal
            ? SqlScalarOperations.InDecimalContext(expression) : expression), column);

    internal static object? EvaluateAndConvertSchemaDefault(SqlExpression expression, TableColumn column)
        => ConvertTableValueForSchemaChange(EvaluateDefaultExpression(column.DataType == TableColumnType.Decimal
            ? SqlScalarOperations.InDecimalContext(expression) : expression, column.DataType == TableColumnType.Decimal), column);

    private static object? EvaluateDefaultExpression(SqlExpression expression)
        => EvaluateDefaultExpression(expression, requireExactDecimal: false);

    private static object? EvaluateDefaultExpression(SqlExpression expression, bool requireExactDecimal)
    {
        return expression switch
        {
            LiteralExpression literal => EvaluateLiteral(literal),
            CastExpression cast => EvaluateDefaultCast(cast, requireExactDecimal),
            DurationLiteralExpression duration => duration.Milliseconds,
            UnaryExpression { Operator: SqlUnaryOperator.Negate } unary =>
                SqlScalarOperations.Negate(EvaluateDefaultExpression(unary.Operand, requireExactDecimal)),
            BinaryExpression binary when IsArithmeticOperator(binary.Operator) =>
                SqlScalarOperations.EvaluateArithmetic(
                    binary.Operator,
                    EvaluateDefaultExpression(binary.Left, requireExactDecimal),
                    EvaluateDefaultExpression(binary.Right, requireExactDecimal)),
            FunctionCallExpression { IsStar: false } function => EvaluateDefaultFunction(function, requireExactDecimal),
            _ => throw new InvalidOperationException(
                $"列 DEFAULT 只支持字面量、常量算术和内置标量函数，不支持 {expression.GetType().Name}。"),
        };
    }

    private static object? EvaluateDefaultCast(CastExpression cast, bool requireExactDecimal)
    {
        var value = EvaluateDefaultExpression(cast.TargetType == SqlDataType.Decimal
            ? SqlScalarOperations.InDecimalContext(cast.Operand) : cast.Operand, requireExactDecimal);
        return requireExactDecimal && cast.TargetType == SqlDataType.Decimal && value is not null
            ? DecimalDeclarationValidator.ConvertExact(value, "DEFAULT")
            : SqlCastOperations.Convert(value, cast.TargetType);
    }

    private static object? EvaluateDefaultFunction(FunctionCallExpression function, bool requireExactDecimal)
    {
        if (SqlSequenceRuntime.IsNext(function.Name))
            return SqlSequenceRuntime.Next(function.Arguments.Select(EvaluateDefaultExpression).ToArray());
        if (string.Equals(function.Name, "uuid", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("函数 uuid() 不支持列 DEFAULT；请在 SELECT 或 UPDATE SET 中逐行调用。");

        var scalarFunction = FunctionRegistry.ScalarFunctions.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, function.Name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"列 DEFAULT 不支持标量函数 '{function.Name}'。");
        ValidateScalarFunctionArgumentCount(function, scalarFunction);
        var arguments = function.Arguments
            .Select(argument => EvaluateDefaultExpression(argument, requireExactDecimal))
            .ToArray();
        return scalarFunction.Evaluate(arguments);
    }

    private static object? ConvertTableValue(object? value, TableColumn column)
    {
        if (value is null)
            return null;

        return column.DataType switch
        {
            TableColumnType.Int64 => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            TableColumnType.Float64 => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            TableColumnType.Decimal => column.HasExplicitDecimalDeclaration
                ? DecimalDeclarationValidator.ConvertForWrite(value, column)
                : Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            TableColumnType.Time => ConvertTimeValue(value, column),
            TableColumnType.Duration => SqlCastOperations.ToDuration(value),
            TableColumnType.DateTimeOffset => SqlCastOperations.ToDateTimeOffset(value),
            TableColumnType.Boolean => value is bool b
                ? b
                : throw TypeMismatch(column, value),
            TableColumnType.String => value is string s
                ? s
                : throw TypeMismatch(column, value),
            TableColumnType.Json => value is string json
                ? json
                : throw TypeMismatch(column, value),
            TableColumnType.DateTime => ConvertDateTimeValue(value, column),
            TableColumnType.DateTime2 => ConvertDateTime2Value(value, column),
            TableColumnType.Blob => ConvertBlobValue(value, column),
            _ => throw new NotSupportedException($"不支持的关系表类型 {column.DataType}。"),
        };
    }

    /// <summary>
    /// Schema 迁移使用的严格类型转换。普通 INSERT 保持既有的数值兼容转换，
    /// 但 ALTER COLUMN 不能静默舍入或丢失整数精度。
    /// </summary>
    internal static object? ConvertTableValueForSchemaChange(object? value, TableColumn column)
    {
        if (column.DataType == TableColumnType.Decimal && value is not null)
            return DecimalDeclarationValidator.ConvertExact(value, column.Name);
        var converted = ConvertTableValue(value, column);
        if (value is null || converted is null)
            return converted;

        if (column.DataType == TableColumnType.Int64)
        {
            long integerTarget = (long)converted;
            bool isLossy = value switch
            {
                float floatSource => !float.IsFinite(floatSource) || (float)integerTarget != floatSource,
                double doubleSource => !double.IsFinite(doubleSource) || (double)integerTarget != doubleSource,
                _ when TryGetDecimalNumeric(value, out var decimalSource) =>
                    decimalSource != decimal.Truncate(decimalSource)
                    || decimalSource < long.MinValue
                    || decimalSource > long.MaxValue
                    || integerTarget != decimalSource,
                _ => false,
            };
            if (isLossy)
            {
                throw LossySchemaConversion(value, column);
            }
        }
        else if (column.DataType == TableColumnType.Float64)
        {
            double floatingTarget = (double)converted;
            if (!double.IsFinite(floatingTarget))
                throw LossySchemaConversion(value, column);

            object precisionSource = value;
            if (value is string numericText)
            {
                if (numericText.Length > 1024)
                    throw LossySchemaConversion(value, column);
                if (BigInteger.TryParse(numericText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var textInteger))
                {
                    if (floatingTarget != Math.Truncate(floatingTarget) || new BigInteger(floatingTarget) != textInteger)
                        throw LossySchemaConversion(value, column);
                    return converted;
                }
                // decimal.TryParse 可能越界返回 false 或先舍入文本；不能因此跳过无损检查。
                // 非整数字面量只有能严格落入 Decimal 实际值域时才尝试既有往返校验。
                precisionSource = DecimalDeclarationValidator.ConvertExact(numericText, column.Name);
            }
            if (TryGetIntegerNumeric(precisionSource, out var integerSource))
            {
                if (floatingTarget != Math.Truncate(floatingTarget)
                    || new BigInteger(floatingTarget) != integerSource)
                {
                    throw LossySchemaConversion(value, column);
                }
            }
            else if (TryGetDecimalNumeric(precisionSource, out var floatingSource))
            {
                decimal roundTripped;
                try
                {
                    roundTripped = Convert.ToDecimal(floatingTarget, CultureInfo.InvariantCulture);
                }
                catch (OverflowException)
                {
                    throw LossySchemaConversion(value, column);
                }

                if (roundTripped != floatingSource)
                    throw LossySchemaConversion(value, column);
            }
        }

        return converted;
    }

    private static bool TryGetDecimalNumeric(object value, out decimal numeric)
    {
        switch (value)
        {
            case byte or sbyte or short or ushort or int or uint or long or ulong or decimal:
                numeric = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            case float f when float.IsFinite(f):
                numeric = Convert.ToDecimal(f, CultureInfo.InvariantCulture);
                return true;
            case double d when double.IsFinite(d):
                try
                {
                    numeric = Convert.ToDecimal(d, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (OverflowException)
                {
                    break;
                }
            case string s when decimal.TryParse(
                s,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed):
                numeric = parsed;
                return true;
        }

        numeric = default;
        return false;
    }

    private static bool TryGetIntegerNumeric(object value, out BigInteger numeric)
    {
        switch (value)
        {
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                numeric = new BigInteger(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
                return true;
            case decimal source when source == decimal.Truncate(source):
                numeric = new BigInteger(source);
                return true;
            case float source when float.IsFinite(source) && source == MathF.Truncate(source):
                numeric = new BigInteger(source);
                return true;
            case double source when double.IsFinite(source) && source == Math.Truncate(source):
                numeric = new BigInteger(source);
                return true;
            case string source when decimal.TryParse(
                source,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) && parsed == decimal.Truncate(parsed):
                numeric = new BigInteger(parsed);
                return true;
            default:
                numeric = default;
                return false;
        }
    }

    private static InvalidOperationException LossySchemaConversion(object value, TableColumn column)
        => new(
            $"ALTER COLUMN 不能将值 '{value}' 无损转换为列 '{column.Name}' 的 {column.DataType} 类型。");

    private static object ConvertDateTimeValue(object value, TableColumn column)
    {
        bool offsetInput = value is DateTimeOffset;
        DateTime result = value switch
        {
            DateTime dt => dt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : dt.ToUniversalTime(),
            DateTimeOffset dto => dto.UtcDateTime,
            long ms => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime,
            int i32 => DateTimeOffset.FromUnixTimeMilliseconds(i32).UtcDateTime,
            string s when DateTimeOffset.TryParse(
                s,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto) => dto.UtcDateTime,
            _ => throw TypeMismatch(column, value),
        };
        if (result.Ticks % TimeSpan.TicksPerMillisecond != 0 && !offsetInput)
            throw new InvalidOperationException($"列 '{column.Name}' 的 DATETIME 仅支持毫秒精度；请迁移到 DATETIME2，或提供毫秒对齐值。");
        return offsetInput
            ? result.AddTicks(-(result.Ticks % TimeSpan.TicksPerMillisecond))
            : result;
    }

    private static DateTime ConvertDateTime2Value(object value, TableColumn column)
    {
        DateTime result = value switch
        {
            DateTime dt => dt.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : dt.ToUniversalTime(),
            _ => throw TypeMismatch(column, value),
        };
        return DateTime.SpecifyKind(result, DateTimeKind.Utc);
    }

    private static TimeOnly ConvertTimeValue(object value, TableColumn column)
    {
        if (value is TimeOnly time)
            return time;
        if (value is TimeSpan span && span >= TimeSpan.Zero && span < TimeSpan.FromDays(1))
            return TimeOnly.FromTimeSpan(span);
        if (value is string text
            && TimeOnly.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        throw TypeMismatch(column, value);
    }

    private static object ConvertBlobValue(object value, TableColumn column)
    {
        if (value is byte[] bytes)
            return bytes;

        if (value is not string s)
            throw TypeMismatch(column, value);

        try
        {
            return Convert.FromBase64String(s);
        }
        catch (FormatException)
        {
            return Encoding.UTF8.GetBytes(s);
        }
    }

    private static object? EvaluateLiteral(LiteralExpression literal) => literal.Kind switch
    {
        SqlLiteralKind.Null => null,
        SqlLiteralKind.Boolean => literal.BooleanValue,
        SqlLiteralKind.Integer => literal.IntegerValue,
        SqlLiteralKind.Float => literal.FloatValue,
        SqlLiteralKind.Decimal => literal.DecimalValue,
        SqlLiteralKind.String => literal.StringValue,
        SqlLiteralKind.Blob => literal.BlobValue.ToArray(),
        _ => throw new InvalidOperationException($"不支持的字面量类型 {literal.Kind}。"),
    };

    private static string FormatIndexColumns(TableIndex index)
        => string.IsNullOrWhiteSpace(index.JsonPath)
            ? string.Join(",", index.Columns)
            : $"{index.Columns[0]}->{index.JsonPath}";

    private static object NegateLiteral(LiteralExpression literal) => literal.Kind switch
    {
        SqlLiteralKind.Integer => checked(-literal.IntegerValue),
        SqlLiteralKind.Float => -literal.FloatValue,
        SqlLiteralKind.Decimal => -literal.DecimalValue,
        _ => throw new InvalidOperationException("一元负号只能用于数值字面量。"),
    };

    /// <summary>
    /// 融合 ORDER BY 与分页（#214）：有 ORDER BY + Fetch 上限时走有界 Top-N，避免全量排序百万行仅取 k 行。
    /// 无 ORDER BY 时仅分页；无分页时仅排序。
    /// </summary>
    private static SelectExecutionResult ApplyOrderByAndPagination(
        SelectExecutionResult result,
        IReadOnlyList<OrderBySpec> orderBy,
        PaginationSpec? pagination)
    {
        if (orderBy.Count == 0)
            return ApplyPagination(result, pagination);

        var sortItems = ResolveSortItems(result.Columns, orderBy);
        var comparer = new ResultRowSortComparer(sortItems);

        long offset = pagination?.Offset ?? 0;
        long? fetch = pagination?.Fetch;

        var rows = TopN.OrderByThenPaginate(
            result.Rows, comparer, offset, fetch, SqlSpillCodecs.ReadOnlyRows);
        return new SelectExecutionResult(result.Columns, rows);
    }

    /// <summary>
    /// 从惰性投影序列直接执行 ORDER BY + LIMIT，避免先构造候选结果全集。
    /// </summary>
    private static SelectExecutionResult ApplyOrderByAndPagination(
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows,
        IReadOnlyList<OrderBySpec> orderBy,
        PaginationSpec? pagination)
    {
        var sortItems = ResolveSortItems(columns, orderBy);
        var comparer = new ResultRowSortComparer(sortItems);
        var selected = TopN.OrderByThenPaginate(
            SqlRowRetentionBudget.RetainExecutionRows(rows),
            comparer,
            pagination?.Offset ?? 0,
            pagination?.Fetch,
            SqlSpillCodecs.ReadOnlyRows);
        return new SelectExecutionResult(columns, selected);
    }

    private static (int ColumnIndex, SortDirection Direction)[] ResolveSortItems(
        IReadOnlyList<string> columns,
        IReadOnlyList<OrderBySpec> orderBy)
        => orderBy.Select(order =>
            {
                if (order.Expression is not IdentifierExpression { Name: var name })
                    throw new InvalidOperationException("关系表 ORDER BY 当前仅支持列名。");

                int columnIndex = -1;
                for (int i = 0; i < columns.Count; i++)
                {
                    if (string.Equals(columns[i], name, StringComparison.Ordinal))
                    {
                        columnIndex = i;
                        break;
                    }
                }

                if (columnIndex < 0)
                    throw new InvalidOperationException($"ORDER BY 引用了结果集中不存在的列 '{name}'。");

                return (ColumnIndex: columnIndex, order.Direction);
            })
            .ToArray();

    private static TableColumn[] ResolveHiddenOrderColumns(
        IReadOnlyList<Projection> projections,
        IReadOnlyList<OrderBySpec> orderBy,
        TableSchema schema)
    {
        var projectedNames = projections
            .Select(static projection => projection.ColumnName)
            .ToHashSet(StringComparer.Ordinal);
        var hiddenOrdinals = new HashSet<int>();
        var hiddenColumns = new List<TableColumn>();

        foreach (var order in orderBy)
        {
            if (order.Expression is not IdentifierExpression identifier
                || projectedNames.Contains(identifier.Name))
            {
                continue;
            }

            var column = schema.TryGetColumn(identifier.Name);
            if (column is not null && hiddenOrdinals.Add(column.Ordinal))
                hiddenColumns.Add(column);
        }

        return hiddenColumns.ToArray();
    }

    private static SelectExecutionResult RemoveHiddenOrderColumns(
        SelectExecutionResult result,
        int visibleColumnCount)
    {
        var rows = result.Rows
            .Select(row => (IReadOnlyList<object?>)row.Take(visibleColumnCount).ToArray())
            .Select(row =>
            {
                SqlRowRetentionBudget.RetainForExecution(row);
                return row;
            })
            .ToArray();
        return new SelectExecutionResult(
            result.Columns.Take(visibleColumnCount).ToArray(),
            rows);
    }

    private sealed class ResultRowSortComparer(IReadOnlyList<(int ColumnIndex, SortDirection Direction)> sortItems)
        : IComparer<IReadOnlyList<object?>>
    {
        public int Compare(IReadOnlyList<object?>? x, IReadOnlyList<object?>? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;

            foreach (var item in sortItems)
            {
                var comparison = ScalarComparer.Instance.Compare(x[item.ColumnIndex], y[item.ColumnIndex]);
                if (comparison != 0)
                    return item.Direction == SortDirection.Descending ? -comparison : comparison;
            }

            return 0;
        }
    }

    /// <summary>按已解析的表列顺序比较索引范围行，供单个范围值并列组校正 SQL 排序。</summary>
    private sealed class TableRowIndexOrderComparer(
        IReadOnlyList<int> columnOrdinals,
        SortDirection direction) : IComparer<TableRow>
    {
        /// <summary>逐列应用统一 SQL 标量比较，并按查询方向返回首个非零结果。</summary>
        public int Compare(TableRow? x, TableRow? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;

            foreach (int ordinal in columnOrdinals)
            {
                int comparison = ScalarComparer.Instance.Compare(x.Values[ordinal], y.Values[ordinal]);
                if (comparison != 0)
                    return direction == SortDirection.Descending ? -comparison : comparison;
            }

            return 0;
        }
    }

    private static SelectExecutionResult ApplyPagination(SelectExecutionResult result, PaginationSpec? pagination)
    {
        if (pagination is null)
            return result;

        long offset = pagination.Offset;
        if (offset >= result.Rows.Count)
            return new SelectExecutionResult(result.Columns, []);

        long take = pagination.Fetch ?? (result.Rows.Count - offset);
        if (take <= 0)
            return new SelectExecutionResult(result.Columns, []);

        return new SelectExecutionResult(
            result.Columns,
            result.Rows.Skip(offset).Take(Math.Min(take, result.Rows.Count - offset)).ToArray());
    }

    /// <summary>
    /// 对惰性投影序列应用无排序分页，只保留所需窗口并在窗口完成后停止扫描。
    /// </summary>
    private static SelectExecutionResult ApplyPagination(
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows,
        PaginationSpec? pagination)
    {
        if (pagination is null)
            return new SelectExecutionResult(columns, RetainRows(rows).ToArray());

        long offset = pagination.Offset;
        long take = pagination.Fetch ?? long.MaxValue;
        if (take <= 0)
            return new SelectExecutionResult(columns, []);

        var selected = new List<IReadOnlyList<object?>>(SqlPagination.InitialCapacity(take));
        long skipped = 0;
        foreach (var row in rows)
        {
            if (skipped < offset)
            {
                skipped++;
                continue;
            }

            SqlRowRetentionBudget.Current?.Retain(row);
            selected.Add(row);
            if (selected.Count >= take)
                break;
        }

        return new SelectExecutionResult(columns, selected);
    }

    private static SelectExecutionResult ApplyPreviewPagination(
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows,
        PaginationSpec? pagination,
        int maxRows,
        long maxBytes)
    {
        long offset = pagination?.Offset ?? 0;
        long? fetch = pagination?.Fetch;
        var selected = new List<IReadOnlyList<object?>>(Math.Min(maxRows, 256));
        if (fetch is 0)
            return new SelectExecutionResult(columns, selected);

        long skipped = 0;
        long retainedBytes = 0;
        foreach (IReadOnlyList<object?> row in rows)
        {
            if (skipped < offset)
            {
                skipped++;
                continue;
            }

            if (selected.Count == maxRows)
                return new SelectExecutionResult(columns, selected) { Truncated = true };

            long rowBytes = SqlSpillRowCodec.EstimateRowBytes(row);
            if (rowBytes > maxBytes - retainedBytes)
                return new SelectExecutionResult(columns, selected) { Truncated = true };

            SqlRowRetentionBudget.Current?.Retain(row);
            selected.Add(row);
            retainedBytes += rowBytes;
            if (fetch is { } limit && selected.Count >= limit)
                break;
        }

        return new SelectExecutionResult(columns, selected);
    }

    private static IEnumerable<IReadOnlyList<object?>> RetainRows(IEnumerable<IReadOnlyList<object?>> rows)
    {
        foreach (IReadOnlyList<object?> row in rows)
        {
            SqlRowRetentionBudget.Current?.Retain(row);
            yield return row;
        }
    }

    private static IEnumerable<SqlExpression> FlattenAnd(SqlExpression expression)
    {
        if (expression is BinaryExpression { Operator: SqlBinaryOperator.And } binary)
        {
            foreach (var left in FlattenAnd(binary.Left))
                yield return left;
            foreach (var right in FlattenAnd(binary.Right))
                yield return right;
            yield break;
        }

        yield return expression;
    }

    /// <summary>按原有从左到右顺序收集顶层 OR 叶子，并在固定分支预算处停止。</summary>
    private static bool TryCollectOrPredicates(
        SqlExpression expression,
        List<SqlExpression> predicates)
    {
        int maximumNodes = (MaxIndexUnionBranches * 2) - 1;
        int visitedNodes = 0;
        var pending = new Stack<SqlExpression>(maximumNodes);
        pending.Push(expression);
        while (pending.Count > 0)
        {
            if (++visitedNodes > maximumNodes)
                return false;

            SqlExpression current = pending.Pop();
            if (current is BinaryExpression { Operator: SqlBinaryOperator.Or } binary)
            {
                pending.Push(binary.Right);
                pending.Push(binary.Left);
                continue;
            }

            if (predicates.Count == MaxIndexUnionBranches)
                return false;
            predicates.Add(current);
        }

        return true;
    }

    private static void ValidateTableAliasReferences(SelectStatement statement)
    {
        foreach (var identifier in EnumerateIdentifierReferences(statement))
        {
            if (identifier.Qualifier is null)
                continue;

            if (statement.TableAlias is null)
            {
                throw new InvalidOperationException(
                    $"限定列名 '{identifier.Qualifier}.{identifier.Name}' 要求 FROM 子句声明单表别名。");
            }

            if (!string.Equals(identifier.Qualifier, statement.TableAlias, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"限定列名 '{identifier.Qualifier}.{identifier.Name}' 引用了未知别名 '{identifier.Qualifier}'；当前查询只声明了别名 '{statement.TableAlias}'。");
            }
        }
    }

    private static IEnumerable<IdentifierExpression> EnumerateIdentifierReferences(SelectStatement statement)
    {
        foreach (var projection in statement.Projections)
        {
            foreach (var identifier in EnumerateIdentifierReferences(projection.Expression))
                yield return identifier;
        }

        if (statement.Where is not null)
        {
            foreach (var identifier in EnumerateIdentifierReferences(statement.Where))
                yield return identifier;
        }

        if (statement.OrderBy is not null)
        {
            foreach (var identifier in EnumerateIdentifierReferences(statement.OrderBy.Expression))
                yield return identifier;
        }
    }

    private static IEnumerable<IdentifierExpression> EnumerateIdentifierReferences(SqlExpression expression)
    {
        switch (expression)
        {
            case IdentifierExpression identifier:
                yield return identifier;
                yield break;

            case FunctionCallExpression function:
                foreach (var argument in function.Arguments)
                {
                    foreach (var identifier in EnumerateIdentifierReferences(argument))
                        yield return identifier;
                }
                yield break;

            case UnaryExpression unary:
                foreach (var identifier in EnumerateIdentifierReferences(unary.Operand))
                    yield return identifier;
                yield break;

            case CastExpression cast:
                foreach (var identifier in EnumerateIdentifierReferences(cast.Operand))
                    yield return identifier;
                yield break;

            case BinaryExpression binary:
                foreach (var identifier in EnumerateIdentifierReferences(binary.Left))
                    yield return identifier;
                foreach (var identifier in EnumerateIdentifierReferences(binary.Right))
                    yield return identifier;
                yield break;

            case InExpression inExpression:
                foreach (var identifier in EnumerateIdentifierReferences(inExpression.Value))
                    yield return identifier;
                foreach (var item in inExpression.Values)
                {
                    foreach (var identifier in EnumerateIdentifierReferences(item))
                        yield return identifier;
                }
                if (inExpression.Subquery is not null)
                {
                    foreach (var identifier in EnumerateIdentifierReferences(inExpression.Subquery))
                        yield return identifier;
                }
                yield break;

            case CaseExpression caseExpression:
                foreach (var when in caseExpression.WhenClauses)
                {
                    foreach (var identifier in EnumerateIdentifierReferences(when.Condition))
                        yield return identifier;
                    foreach (var identifier in EnumerateIdentifierReferences(when.Result))
                        yield return identifier;
                }
                if (caseExpression.Else is not null)
                {
                    foreach (var identifier in EnumerateIdentifierReferences(caseExpression.Else))
                        yield return identifier;
                }
                yield break;
        }
    }

    private static bool ValuesEqual(object? left, object? right)
        => SqlScalarComparer.ValuesEqual(left, right);

    private static int? CompareScalar(object? left, object? right)
        => SqlScalarComparer.Compare(left, right);

    private static double RequireDouble(object? value, string operatorName)
    {
        if (value is null)
            throw new InvalidOperationException($"运算 {operatorName} 不接受 NULL 参数。");
        if (!IsNumeric(value))
            throw new InvalidOperationException($"运算 {operatorName} 需要数值参数。");
        return Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    private static bool IsNumeric(object value) => value is
        byte or sbyte or
        short or ushort or
        int or uint or
        long or ulong or
        float or double or decimal;

    private static bool IsComparisonOperator(SqlBinaryOperator op) => op is
        SqlBinaryOperator.Equal or
        SqlBinaryOperator.NotEqual or
        SqlBinaryOperator.IsDistinctFrom or
        SqlBinaryOperator.IsNotDistinctFrom or
        SqlBinaryOperator.LessThan or
        SqlBinaryOperator.LessThanOrEqual or
        SqlBinaryOperator.GreaterThan or
        SqlBinaryOperator.GreaterThanOrEqual or
        SqlBinaryOperator.Like or
        SqlBinaryOperator.NotLike or
        SqlBinaryOperator.Regex or
        SqlBinaryOperator.NotRegex;

    private static bool IsArithmeticOperator(SqlBinaryOperator op) => op is
        SqlBinaryOperator.Add or
        SqlBinaryOperator.Subtract or
        SqlBinaryOperator.Multiply or
        SqlBinaryOperator.Divide or
        SqlBinaryOperator.Modulo or
        SqlBinaryOperator.BitwiseAnd or
        SqlBinaryOperator.BitwiseOr;

    private static TableColumnType MapTableColumnType(SqlDataType type) => type switch
    {
        SqlDataType.Int64 => TableColumnType.Int64,
        SqlDataType.Float64 => TableColumnType.Float64,
        SqlDataType.Decimal => TableColumnType.Decimal,
        SqlDataType.Boolean => TableColumnType.Boolean,
        SqlDataType.String => TableColumnType.String,
        SqlDataType.DateTime => TableColumnType.DateTime,
        SqlDataType.DateTime2 => TableColumnType.DateTime2,
        SqlDataType.Time => TableColumnType.Time,
        SqlDataType.Duration => TableColumnType.Duration,
        SqlDataType.DateTimeOffset => TableColumnType.DateTimeOffset,
        SqlDataType.Blob => TableColumnType.Blob,
        SqlDataType.Json => TableColumnType.Json,
        _ => throw new NotSupportedException($"关系表 MVP 暂不支持数据类型 {type}。"),
    };

    private static string FormatTableColumnType(TableColumnType type) => type switch
    {
        TableColumnType.Int64 => "int64",
        TableColumnType.Float64 => "float64",
        TableColumnType.Decimal => "decimal",
        TableColumnType.Boolean => "boolean",
        TableColumnType.String => "string",
        TableColumnType.DateTime => "datetime",
        TableColumnType.DateTime2 => "datetime2",
        TableColumnType.Time => "time",
        TableColumnType.Duration => "duration",
        TableColumnType.DateTimeOffset => "datetimeoffset",
        TableColumnType.Blob => "blob",
        TableColumnType.Json => "json",
        _ => type.ToString().ToLowerInvariant(),
    };

    private static string FormatLiteralColumnName(LiteralExpression literal) => literal.Kind switch
    {
        SqlLiteralKind.Null => "NULL",
        SqlLiteralKind.Boolean => literal.BooleanValue ? "TRUE" : "FALSE",
        SqlLiteralKind.Integer => literal.IntegerValue.ToString(CultureInfo.InvariantCulture),
        SqlLiteralKind.Float => literal.FloatValue.ToString(CultureInfo.InvariantCulture),
        SqlLiteralKind.Decimal => literal.DecimalValue.ToString(CultureInfo.InvariantCulture),
        SqlLiteralKind.String => literal.StringValue ?? string.Empty,
        SqlLiteralKind.Blob => "X'" + Convert.ToHexString(literal.BlobValue.Span) + "'",
        _ => literal.Kind.ToString(),
    };

    private static string FormatFunctionColumnName(FunctionCallExpression function)
        => function.Arguments.Count == 2
            && function.Arguments[1] is LiteralExpression { Kind: SqlLiteralKind.String, StringValue: var path }
            ? path!
            : function.Name;

    private static InvalidOperationException TypeMismatch(TableColumn column, object value)
        => new($"列 '{column.Name}' 期望 {column.DataType}，实际值类型为 {value.GetType().Name}。");

    private sealed record BoundAssignment(TableColumn Column, SqlExpression Value, bool UsesDefault);

    private sealed record JoinBoundAssignment(TableColumn Column, SqlExpression Value, bool UsesDefault);

    private sealed record BoundColumnDefault(TableColumn Column, SqlExpression Expression);

    private enum ProjectionKind
    {
        Column,
        Constant,
        Expression,
    }

    private sealed record Projection(
        ProjectionKind Kind,
        string ColumnName,
        TableColumn? Column,
        object? ConstantValue,
        SqlExpression? ExpressionValue = null)
    {
        /// <summary>创建直接读取关系表列的投影。</summary>
        public static Projection ForColumn(TableColumn column, string columnName)
            => new(ProjectionKind.Column, columnName, column, null);

        /// <summary>创建在每一结果行返回固定值的投影。</summary>
        public static Projection Constant(object? value, string columnName)
            => new(ProjectionKind.Constant, columnName, null, value);

        /// <summary>创建在每一关系表行上动态求值的标量表达式投影。</summary>
        public static Projection Expression(string columnName, SqlExpression expression)
            => new(ProjectionKind.Expression, columnName, null, null, expression);
    }

    private sealed class ScalarComparer : IComparer<object?>
    {
        public static ScalarComparer Instance { get; } = new();

        public int Compare(object? x, object? y)
        {
            if (x is null && y is null)
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;
            return CompareScalar(x, y) ?? 0;
        }
    }
}
