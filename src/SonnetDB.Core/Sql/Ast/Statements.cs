namespace SonnetDB.Sql.Ast;

using SonnetDB.Query;

/// <summary>SQL 语句抽象基类。</summary>
public abstract record SqlStatement
{
    /// <summary>名称是否已绑定到目录中的精确拼写，避免执行入口重复解析。</summary>
    internal bool IdentifierNamesBound { get; init; }
}

/// <summary>
/// <c>CREATE MEASUREMENT [IF NOT EXISTS] name (col TAG, col FIELD type, ...)</c>。
/// </summary>
/// <param name="Name">measurement 名称。</param>
/// <param name="Columns">列定义（按声明顺序）。</param>
/// <param name="IfNotExists">是否带 <c>IF NOT EXISTS</c> 修饰；为 <c>true</c> 时若同名 measurement 已存在则视为成功并复用现有 schema。</param>
public sealed record CreateMeasurementStatement(
    string Name,
    IReadOnlyList<ColumnDefinition> Columns,
    bool IfNotExists = false) : SqlStatement
{
    /// <summary>measurement 名称是否使用双引号声明。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>CREATE TABLE [IF NOT EXISTS] name (col TYPE [NULL|NOT NULL] [ROWVERSION], ..., PRIMARY KEY (...), FOREIGN KEY (...) REFERENCES ... (...), CONSTRAINT name CHECK (...))</c>。
/// </summary>
/// <param name="Name">关系表名称。</param>
/// <param name="Columns">列定义（按声明顺序）。</param>
/// <param name="PrimaryKey">主键列名（按声明顺序）。</param>
/// <param name="IfNotExists">是否带 <c>IF NOT EXISTS</c> 修饰；为 <c>true</c> 时同名表已存在则视为成功。</param>
/// <param name="ForeignKeys">表级外键声明。</param>
/// <param name="CheckConstraints">表级检查约束声明。</param>
public sealed partial record CreateTableStatement(
    string Name,
    IReadOnlyList<TableColumnDefinition> Columns,
    IReadOnlyList<string> PrimaryKey,
    bool IfNotExists = false,
    IReadOnlyList<TableForeignKeyClause>? ForeignKeys = null,
    IReadOnlyList<TableCheckConstraintClause>? CheckConstraints = null) : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份；旧构造方为空时按 main 处理。</summary>
    public SqlQualifiedObjectName? QualifiedName { get; init; }

    /// <summary>是否创建当前逻辑连接拥有的临时关系表。</summary>
    public bool IsTemporary { get; init; }

    /// <summary>表名是否使用双引号声明。</summary>
    public bool NameIsQuoted { get; init; }

    /// <summary>主键列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> PrimaryKeyColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>显式主键约束名；未声明时由目录生成并持久化。</summary>
    public string? PrimaryKeyConstraintName { get; init; }

    /// <summary>当前表级外键声明。</summary>
    public IReadOnlyList<TableForeignKeyClause> ForeignKeyClauses => ForeignKeys ?? Array.Empty<TableForeignKeyClause>();

    /// <summary>当前表级检查约束声明。</summary>
    public IReadOnlyList<TableCheckConstraintClause> CheckConstraintClauses => CheckConstraints ?? Array.Empty<TableCheckConstraintClause>();

    /// <summary>可选的 Modbus 表级绑定；为空表示普通关系表。</summary>
    public ModbusTableBindingClause? ModbusBinding { get; init; }
}

/// <summary>外键 ON DELETE 引用动作（NoAction / Cascade / SetNull）。</summary>
public enum ForeignKeyAction
{
    /// <summary>缺省：父表删除时若有子行引用则拒绝（与 RESTRICT 等价）。</summary>
    NoAction,
    /// <summary>父表删除时将引用的子行一并删除。</summary>
    Cascade,
    /// <summary>父表删除时将引用的子行外键列置为 NULL；要求外键列全部可空。</summary>
    SetNull,
}

/// <summary>关系表表级外键声明。</summary>
/// <param name="Name">外键约束名；未命名时为空，由表 schema 自动生成。</param>
/// <param name="Columns">本表外键列名。</param>
/// <param name="PrincipalTable">被引用表名。</param>
/// <param name="PrincipalColumns">被引用列名；第一版要求等于被引用表主键。</param>
/// <param name="OnDelete">ON DELETE 动作；缺省 NoAction。</param>
public sealed record TableForeignKeyClause(
    IReadOnlyList<string> Columns,
    string PrincipalTable,
    IReadOnlyList<string> PrincipalColumns,
    ForeignKeyAction OnDelete = ForeignKeyAction.NoAction)
{
    /// <summary>保留逐段引号状态的被引用表身份。</summary>
    public SqlQualifiedObjectName? PrincipalQualifiedName { get; init; }

    /// <summary>被引用表名是否使用双引号。</summary>
    public bool PrincipalTableIsQuoted { get; init; }

    /// <summary>本表外键列按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>被引用列按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> PrincipalColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>外键约束名；未命名时为空。</summary>
    public string? Name { get; init; }
}

/// <summary>关系表表级检查约束声明。</summary>
/// <param name="Name">约束名；未命名时为空。</param>
/// <param name="ExpressionSql">可持久化的规范化表达式文本。</param>
/// <param name="Expression">已解析的检查表达式。</param>
public sealed record TableCheckConstraintClause(
    string? Name,
    string ExpressionSql,
    SqlExpression Expression);

/// <summary>
/// <c>CREATE DOCUMENT COLLECTION [IF NOT EXISTS] name</c>。
/// </summary>
/// <param name="Name">文档集合名称。</param>
/// <param name="IfNotExists">是否带 <c>IF NOT EXISTS</c> 修饰；为 <c>true</c> 时同名集合已存在则视为成功。</param>
public sealed record CreateDocumentCollectionStatement(
    string Name,
    bool IfNotExists = false) : SqlStatement;

/// <summary>
/// <c>CREATE VIEW [IF NOT EXISTS] name AS SELECT ...</c>。
/// </summary>
/// <param name="Name">视图名称。</param>
/// <param name="Query">已解析的 SELECT 定义。</param>
/// <param name="DefinitionSql">不含 CREATE VIEW 前缀的原始 SELECT 文本。</param>
/// <param name="IfNotExists">同名视图已存在时是否视为成功。</param>
public sealed record CreateViewStatement(
    string Name,
    SelectStatement Query,
    string DefinitionSql,
    bool IfNotExists = false) : SqlStatement
{
    /// <summary>视图名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>CREATE MATERIALIZED VIEW 的创建时数据模式。</summary>
public enum MaterializedViewCreateDataMode
{
    /// <summary>省略子句时保留 SonnetDB 的延迟刷新兼容行为。</summary>
    LegacyDeferred,
    /// <summary>创建时执行查询并发布首个快照。</summary>
    WithData,
    /// <summary>创建定义但不执行查询，首次刷新前不可读取。</summary>
    WithNoData,
}

/// <summary>
/// <c>CREATE MATERIALIZED VIEW [IF NOT EXISTS] name [(column, ...)] AS SELECT ... [WITH DATA|WITH NO DATA]</c>。
/// </summary>
/// <param name="Name">物化视图名称。</param>
/// <param name="Query">已解析的 SELECT 定义。</param>
/// <param name="DefinitionSql">不含 CREATE 前缀和创建数据子句的原始 SELECT 文本。</param>
/// <param name="IfNotExists">同名物化视图已存在时是否视为成功。</param>
public sealed record CreateMaterializedViewStatement(
    string Name,
    SelectStatement Query,
    string DefinitionSql,
    bool IfNotExists = false) : SqlStatement
{
    /// <summary>物化视图名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }

    /// <summary>显式的物化视图输出列名列表；为空时沿用查询输出列名。</summary>
    public IReadOnlyList<string> ColumnNames { get; init; } = Array.Empty<string>();

    /// <summary>创建时是否填充物化视图。</summary>
    public MaterializedViewCreateDataMode CreateDataMode { get; init; } = MaterializedViewCreateDataMode.LegacyDeferred;
}

/// <summary>SQL 过程参数支持的标量类型。</summary>
public enum SqlProcedureParameterType
{
    /// <summary>64 位有符号整数。</summary>
    Int64,
    /// <summary>64 位浮点数。</summary>
    Float64,
    /// <summary>布尔值。</summary>
    Boolean,
    /// <summary>UTF-8 字符串。</summary>
    String,
}

/// <summary>SQL 过程参数的数据流方向。</summary>
public enum SqlProcedureParameterDirection
{
    /// <summary>只读输入参数。</summary>
    Input,
    /// <summary>从 NULL 开始的输出参数。</summary>
    Output,
    /// <summary>可读写的输入输出参数。</summary>
    InputOutput,
}

/// <summary>SQL 过程的有序参数声明。</summary>
/// <param name="Name">参数名，不含 <c>@</c> 前缀。</param>
/// <param name="DataType">参数标量类型。</param>
/// <param name="Direction">参数方向；旧定义默认为 IN。</param>
public sealed record SqlProcedureParameter(
    string Name,
    SqlProcedureParameterType DataType,
    SqlProcedureParameterDirection Direction = SqlProcedureParameterDirection.Input)
{
    /// <summary>保留 v4 的两参数构造函数签名，并默认使用 IN。</summary>
    public SqlProcedureParameter(string name, SqlProcedureParameterType dataType)
        : this(name, dataType, SqlProcedureParameterDirection.Input) { }

    /// <summary>保留 v4 的两字段 Deconstruct 签名。</summary>
    public void Deconstruct(out string name, out SqlProcedureParameterType dataType)
    {
        name = Name;
        dataType = DataType;
    }
}

/// <summary>为当前过程的 OUT 或 INOUT 参数赋值。</summary>
/// <param name="Name">目标参数名。</param>
/// <param name="Value">赋值表达式。</param>
public sealed record SetProcedureParameterStatement(string Name, SqlExpression Value) : SqlStatement;

/// <summary>结束当前过程并返回 Int64 状态；没有 RETURN 时状态为 0。</summary>
/// <param name="Value">非 NULL 的 Int64 状态表达式。</param>
public sealed record ReturnProcedureStatement(SqlExpression Value) : SqlStatement;

/// <summary>
/// <c>CREATE PROCEDURE name (IN p TYPE, ...) LANGUAGE SQL AS BEGIN ... END</c>。
/// </summary>
/// <param name="Name">过程名称；同一数据库内不允许重载。</param>
/// <param name="Parameters">按声明顺序排列的参数。</param>
/// <param name="Body">已经解析的 SQL body。</param>
/// <param name="BodySql">不含外围 <c>BEGIN</c>/<c>END</c> 的 SQL 文本。</param>
/// <param name="Language">语言标识；首版只接受 <c>SQL</c>。</param>
public sealed record CreateProcedureStatement(
    string Name,
    IReadOnlyList<SqlProcedureParameter> Parameters,
    IReadOnlyList<SqlStatement> Body,
    string BodySql,
    string Language = "SQL") : SqlStatement;

/// <summary><c>CALL name(arg, ...)</c>。</summary>
/// <param name="Name">过程名称。</param>
/// <param name="Arguments">按位置排列的实参表达式。</param>
public sealed record CallProcedureStatement(
    string Name,
    IReadOnlyList<SqlExpression> Arguments) : SqlStatement
{
    /// <summary>类型化入口的命名实参；SQL 文本 CALL 保持位置参数合同。</summary>
    public IReadOnlyList<SonnetDB.Routines.ProcedureCallArgument>? NamedArguments { get; init; }

    internal Action<SonnetDB.Sql.Execution.ProcedureExecutionResult>? CompletionValidator { get; init; }
}

/// <summary>关系表触发器事件。</summary>
public enum SqlTriggerEvent
{
    /// <summary>INSERT。</summary>
    Insert,
    /// <summary>UPDATE。</summary>
    Update,
    /// <summary>DELETE。</summary>
    Delete,
}

/// <summary>关系表触发器执行时机。</summary>
public enum SqlTriggerTiming
{
    /// <summary>行变更缓冲后执行。</summary>
    After,
    /// <summary>最终行约束校验前执行受限赋值。</summary>
    Before,
}

/// <summary>关系表触发器执行粒度。</summary>
public enum SqlTriggerLevel
{
    /// <summary>每个受影响行执行一次。</summary>
    Row,
    /// <summary>每条语句执行一次，包括空影响集。</summary>
    Statement,
}

/// <summary>仅供 BEFORE ROW body 使用的 NEW 列赋值。</summary>
/// <param name="ColumnName">NEW 中待改写的列名。</param>
/// <param name="Value">受限标量表达式；后续赋值可读取已改写的 NEW。</param>
public sealed record SetTriggerNewStatement(string ColumnName, SqlExpression Value) : SqlStatement
{
    /// <summary>NEW 列名是否使用双引号。</summary>
    public bool ColumnNameIsQuoted { get; init; }
}

/// <summary>
/// <c>CREATE TRIGGER name AFTER event ON table FOR EACH ROW [WHEN (...)] LANGUAGE SQL AS BEGIN ... END</c>。
/// </summary>
/// <param name="Name">触发器名称。</param>
/// <param name="TableName">目标关系表。</param>
/// <param name="Event">关系表变更事件。</param>
/// <param name="When">可选只读行条件。</param>
/// <param name="WhenSql">可选条件的规范化 SQL。</param>
/// <param name="Body">已经解析的受限 SQL body。</param>
/// <param name="BodySql">不含外围 <c>BEGIN</c>/<c>END</c> 的 SQL 文本。</param>
/// <param name="Language">语言标识；首版只接受 <c>SQL</c>。</param>
public sealed record CreateTriggerStatement(
    string Name,
    string TableName,
    SqlTriggerEvent Event,
    SqlExpression? When,
    string? WhenSql,
    IReadOnlyList<SqlStatement> Body,
    string BodySql,
    string Language = "SQL") : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份。</summary>
    public SqlQualifiedObjectName? TableQualifiedName { get; init; }

    /// <summary>触发器目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>可选的 FOLLOWS/PRECEDES 参照触发器；必须属于同表同事件。</summary>
    public string? RelativeTo { get; init; }
    /// <summary>为 true 时排在参照之前，否则排在其后。</summary>
    public bool Precedes { get; init; }
    /// <summary>执行时机；默认保持 AFTER 兼容。</summary>
    public SqlTriggerTiming Timing { get; init; }
    /// <summary>执行粒度；默认保持 FOR EACH ROW 兼容。</summary>
    public SqlTriggerLevel Level { get; init; }
    /// <summary>REFERENCING OLD TABLE AS 声明的只读语句快照别名。</summary>
    public string? OldTableName { get; init; }
    /// <summary>REFERENCING NEW TABLE AS 声明的只读语句快照别名。</summary>
    public string? NewTableName { get; init; }
    /// <summary>是否为 AFTER ROW 约束触发器；当前必须同时设置 InitiallyDeferred。</summary>
    public bool IsConstraint { get; init; }
    /// <summary>是否延迟到事务提交；当前仅接受 DEFERRABLE INITIALLY DEFERRED 约束触发器。</summary>
    public bool InitiallyDeferred { get; init; }
}

/// <summary>触发器生命周期操作。</summary>
public enum SqlAlterTriggerAction
{
    /// <summary>启用。</summary>
    Enable,
    /// <summary>禁用。</summary>
    Disable,
    /// <summary>原子重命名并保留创建时间和执行顺序。</summary>
    Rename,
    /// <summary>移至同事件参照触发器之后。</summary>
    Follows,
    /// <summary>移至同事件参照触发器之前。</summary>
    Precedes,
}

/// <summary>ALTER TRIGGER 生命周期与顺序语句。</summary>
/// <param name="Name">目标名称。</param>
/// <param name="Action">生命周期操作。</param>
/// <param name="Target">重命名目标或同表同事件的顺序参照。</param>
public sealed record AlterTriggerStatement(string Name, SqlAlterTriggerAction Action, string? Target = null) : SqlStatement;

/// <summary>只读解释例程定义及其事务合同，不执行 body。</summary>
/// <param name="Kind">procedure 或 trigger。</param>
/// <param name="Name">定义名称。</param>
public sealed record ExplainRoutineStatement(string Kind, string Name) : SqlStatement;

/// <summary>查询有界例程审计或其保留窗口内的延迟统计。</summary>
/// <param name="Statistics">是否返回统计而非明细。</param>
/// <param name="Kind">可选 procedure 或 trigger 过滤。</param>
/// <param name="Name">可选定义名称过滤。</param>
public sealed record ShowRoutineDiagnosticsStatement(bool Statistics, string? Kind = null, string? Name = null) : SqlStatement;

/// <summary>
/// <c>REFRESH MATERIALIZED VIEW name</c>：显式生成并原子发布一个全量物理代际。
/// </summary>
/// <param name="Name">物化视图名称。</param>
public sealed record RefreshMaterializedViewStatement(string Name) : SqlStatement
{
    /// <summary>物化视图名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>CREATE [UNIQUE] INDEX [IF NOT EXISTS] index_name ON table_name (col, ...)</c>。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="TableName">目标表名。</param>
/// <param name="Columns">索引列名。</param>
/// <param name="IsUnique">是否为唯一索引。</param>
/// <param name="IfNotExists">索引已存在时是否视为成功。</param>
/// <param name="DocumentOptions">文档集合索引专用选项；关系表索引执行时忽略。</param>
/// <param name="Online">是否以可暂停、可恢复的在线方式构建普通关系表索引。</param>
public sealed record CreateTableIndexStatement(
    string IndexName,
    string TableName,
    IReadOnlyList<string> Columns,
    bool IsUnique,
    bool IfNotExists = false,
    DocumentIndexOptions? DocumentOptions = null,
    bool Online = false) : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份。</summary>
    public SqlQualifiedObjectName? TableQualifiedName { get; init; }

    /// <summary>各键列是否降序。</summary>
    public IReadOnlyList<bool> Descending { get; init; } = [];
    /// <summary>独立的包含列名。</summary>
    public IReadOnlyList<string> IncludedColumns { get; init; } = [];
    /// <summary>包含列名的双引号标记。</summary>
    public IReadOnlyList<bool> IncludedColumnIsQuoted { get; init; } = [];

    /// <summary>索引名是否使用双引号。</summary>
    public bool IndexNameIsQuoted { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>索引列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary>
/// 普通 <c>CREATE INDEX</c> 用于文档集合时的专用选项。
/// </summary>
/// <param name="IsSparse">是否为 sparse index。</param>
/// <param name="TtlSeconds">TTL 保留秒数。</param>
/// <param name="PartialFilter">partial index 过滤条件。</param>
public sealed record DocumentIndexOptions(
    bool IsSparse = false,
    long? TtlSeconds = null,
    SqlExpression? PartialFilter = null);

/// <summary>
/// <c>CREATE [UNIQUE] [SPARSE] [TTL] INDEX [IF NOT EXISTS] index_name ON collection_name ('$.path', ...)</c>。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="CollectionName">目标文档集合名。</param>
/// <param name="Paths">JSON path 列表。</param>
/// <param name="IsUnique">是否为唯一索引。</param>
/// <param name="IsSparse">是否为 sparse 索引。</param>
/// <param name="TtlSeconds">TTL 保留秒数。</param>
/// <param name="PartialFilter">partial index 过滤条件。</param>
/// <param name="IfNotExists">索引已存在时是否视为成功。</param>
public sealed record CreateDocumentIndexStatement(
    string IndexName,
    string CollectionName,
    IReadOnlyList<string> Paths,
    bool IsUnique = false,
    bool IsSparse = false,
    long? TtlSeconds = null,
    SqlExpression? PartialFilter = null,
    bool IfNotExists = false) : SqlStatement;

/// <summary>
/// <c>CREATE JSON INDEX [IF NOT EXISTS] index_name ON collection_name ('$.path')</c>。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="CollectionName">目标文档集合名。</param>
/// <param name="Path">JSON path 表达式。</param>
/// <param name="IfNotExists">索引已存在时是否视为成功。</param>
public sealed record CreateDocumentPathIndexStatement(
    string IndexName,
    string CollectionName,
    string Path,
    bool IfNotExists = false) : SqlStatement;

/// <summary>
/// <c>CREATE JSON INDEX [IF NOT EXISTS] index_name ON table_name (json_col, '$.path')</c>。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="TableName">目标关系表名。</param>
/// <param name="JsonColumnName">JSON 列名。</param>
/// <param name="Path">JSON path 表达式。</param>
/// <param name="IfNotExists">索引已存在时是否视为成功。</param>
public sealed record CreateTableJsonPathIndexStatement(
    string IndexName,
    string TableName,
    string JsonColumnName,
    string Path,
    bool IfNotExists = false) : SqlStatement
{
    /// <summary>索引名是否使用双引号。</summary>
    public bool IndexNameIsQuoted { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>JSON 列名是否使用双引号。</summary>
    public bool JsonColumnNameIsQuoted { get; init; }
}

/// <summary>
/// <c>IMPORT JSON 'file.json' INTO target [FORMAT AUTO|ARRAY|LINES] [ID PATH '$.id']</c>。
/// </summary>
public sealed record ImportJsonStatement(
    string FilePath,
    string TargetName,
    JsonImportFormat Format = JsonImportFormat.Auto,
    string? IdPath = null) : SqlStatement;

/// <summary>JSON 文件导入格式。</summary>
public enum JsonImportFormat
{
    /// <summary>自动识别 JSON array / JSON Lines / 单对象。</summary>
    Auto,
    /// <summary>顶层 JSON array。</summary>
    Array,
    /// <summary>JSON Lines / NDJSON。</summary>
    Lines,
}

/// <summary>
/// <c>CREATE FULLTEXT INDEX [IF NOT EXISTS] index_name ON collection_name (field, ...) [USING tokenizer]</c>。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="CollectionName">目标文档集合名。</param>
/// <param name="Fields">需要写入全文索引的文档伪字段或 JSON path 字段。</param>
/// <param name="Tokenizer">分词器名称，支持 <c>unicode</c> / <c>cjk</c> / <c>jieba</c>。</param>
/// <param name="IfNotExists">索引已存在时是否视为成功。</param>
public sealed record CreateFullTextIndexStatement(
    string IndexName,
    string CollectionName,
    IReadOnlyList<string> Fields,
    string Tokenizer,
    bool IfNotExists = false) : SqlStatement;

/// <summary>
/// <c>CREATE VECTOR INDEX [IF NOT EXISTS] index_name ON collection_name (json_path)
/// WITH (dimensions=384, metric='cosine', m=16, ef_construction=200, ef_search=64)</c>。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="CollectionName">目标文档集合名。</param>
/// <param name="Path">向量字段 JSON path。</param>
/// <param name="Dimensions">向量维度。</param>
/// <param name="Metric">距离度量。</param>
/// <param name="M">HNSW 每层最大邻居数。</param>
/// <param name="EfConstruction">HNSW 构建候选集大小。</param>
/// <param name="EfSearch">HNSW 查询候选集大小。</param>
/// <param name="IfNotExists">索引已存在时是否视为成功。</param>
public sealed record CreateDocumentVectorIndexStatement(
    string IndexName,
    string CollectionName,
    string Path,
    int Dimensions,
    KnnMetric Metric,
    int M,
    int EfConstruction,
    int EfSearch,
    bool IfNotExists = false) : SqlStatement;

/// <summary>关系表列定义。</summary>
/// <param name="Name">列名。</param>
/// <param name="DataType">列数据类型。</param>
/// <param name="Nullability">列空值修饰符；主键列执行时始终强制为 NOT NULL。</param>
/// <param name="IsRowVersion">是否为乐观并发版本列；执行层自动维护。</param>
public sealed record TableColumnDefinition(
    string Name,
    SqlDataType DataType,
    ColumnNullability Nullability = ColumnNullability.Unspecified,
    bool IsRowVersion = false)
{
    /// <summary>列名是否使用双引号声明。</summary>
    public bool NameIsQuoted { get; init; }

    /// <summary>STRING/VARCHAR 的最大 UTF-16 代码单元数；null 表示无界。</summary>
    public int? StringLength { get; init; }

    /// <summary>DECIMAL/NUMERIC 的总精度；未声明时使用 38。</summary>
    public byte DecimalPrecision { get; init; } = 38;

    /// <summary>DECIMAL/NUMERIC 的小数位数；未声明时使用 28。</summary>
    public byte DecimalScale { get; init; } = 28;

    /// <summary>是否在 DECIMAL/NUMERIC 类型后显式声明了精度和小数位。</summary>
    public bool HasExplicitDecimalDeclaration { get; init; }

    /// <summary>
    /// 是否由数据库在插入时自动分配单调递增的整数值。
    /// </summary>
    public bool IsAutoIncrement { get; init; }

    /// <summary>列默认值表达式。</summary>
    public SqlExpression? DefaultExpression { get; init; }

    /// <summary>可选的 Modbus 地址映射；为空表示普通关系列。</summary>
    public ModbusColumnMappingClause? ModbusMapping { get; init; }

    /// <summary>是否由该列记录 Modbus 采样时间。</summary>
    public bool IsModbusSampleTime { get; init; }

    /// <summary>是否由该列记录 Modbus 采样质量位。</summary>
    public bool IsModbusQuality { get; init; }
}

/// <summary>
/// <c>ALTER TABLE table ADD COLUMN col TYPE [NULL|NOT NULL] [DEFAULT expr|ROWVERSION|AUTO_INCREMENT]</c>。
/// </summary>
public sealed record AlterTableAddColumnStatement(
    string TableName,
    string ColumnName,
    SqlDataType DataType,
    ColumnNullability Nullability = ColumnNullability.Unspecified,
    SqlExpression? DefaultExpression = null,
    bool IsRowVersion = false,
    bool IsAutoIncrement = false) : SqlStatement
{
    /// <summary>STRING/VARCHAR 的最大 UTF-16 代码单元数；null 表示无界。</summary>
    public int? StringLength { get; init; }

    /// <summary>显式 DECIMAL/NUMERIC 总精度；未声明括号时为空。</summary>
    public byte? DecimalPrecision { get; init; }

    /// <summary>显式 DECIMAL/NUMERIC 小数位数；未声明括号时为空。</summary>
    public byte? DecimalScale { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>新增列名是否使用双引号。</summary>
    public bool ColumnNameIsQuoted { get; init; }
}

/// <summary>
/// <c>ALTER TABLE table ADD [CONSTRAINT name] PRIMARY KEY (column [, ...])</c>
/// 或 <c>ALTER TABLE table ALTER PRIMARY KEY (...)</c>；仅允许空表重定义。
/// </summary>
/// <param name="TableName">目标关系表名称。</param>
/// <param name="Columns">目标主键列名。</param>
/// <param name="ConstraintName">可选的主键约束名。</param>
public sealed record AlterTableAlterPrimaryKeyStatement(
    string TableName,
    IReadOnlyList<string> Columns,
    string? ConstraintName = null) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>主键列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary>
/// <c>ALTER TABLE table ALTER [COLUMN] col [TYPE type|SET DATA TYPE type] [NULL|NOT NULL] [SET|DROP DEFAULT]</c>。
/// 每条语句至少包含一种变更；SQL Server 风格的类型和空值修饰符可以在同一条语句中出现。
/// </summary>
/// <param name="TableName">目标关系表名称。</param>
/// <param name="ColumnName">目标列名。</param>
/// <param name="DataType">新的数据类型；为空表示不修改类型。</param>
/// <param name="Nullability">新的空值修饰；未指定表示不修改。</param>
/// <param name="DefaultAction">默认值变更动作。</param>
/// <param name="DefaultExpression">SET DEFAULT 使用的表达式。</param>
public sealed record AlterTableAlterColumnStatement(
    string TableName,
    string ColumnName,
    SqlDataType? DataType = null,
    ColumnNullability Nullability = ColumnNullability.Unspecified,
    ColumnDefaultAction DefaultAction = ColumnDefaultAction.Unchanged,
    SqlExpression? DefaultExpression = null) : SqlStatement
{
    /// <summary>STRING/VARCHAR 的最大 UTF-16 代码单元数；null 表示无界。</summary>
    public int? StringLength { get; init; }

    /// <summary>本次类型变更显式声明的 DECIMAL/NUMERIC 总精度。</summary>
    public byte? DecimalPrecision { get; init; }

    /// <summary>本次类型变更显式声明的 DECIMAL/NUMERIC 小数位数。</summary>
    public byte? DecimalScale { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>目标列名是否使用双引号。</summary>
    public bool ColumnNameIsQuoted { get; init; }
}

/// <summary>
/// <c>ALTER TABLE table ADD [CONSTRAINT name] FOREIGN KEY (...) REFERENCES principal (...)</c>。
/// </summary>
/// <param name="TableName">目标关系表名称。</param>
/// <param name="ConstraintName">外键约束名；为空时由表 schema 自动生成。</param>
/// <param name="Columns">本表外键列名。</param>
/// <param name="PrincipalTable">被引用表名。</param>
/// <param name="PrincipalColumns">被引用列名。</param>
/// <param name="OnDelete">ON DELETE 动作；缺省 NoAction。</param>
public sealed record AlterTableAddForeignKeyStatement(
    string TableName,
    string? ConstraintName,
    IReadOnlyList<string> Columns,
    string PrincipalTable,
    IReadOnlyList<string> PrincipalColumns,
    ForeignKeyAction OnDelete = ForeignKeyAction.NoAction) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>本表外键列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>被引用表名是否使用双引号。</summary>
    public bool PrincipalTableIsQuoted { get; init; }

    /// <summary>被引用列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> PrincipalColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary>
/// <c>ALTER TABLE table ADD [CONSTRAINT name] CHECK (expression)</c>。
/// </summary>
/// <param name="TableName">目标关系表名称。</param>
/// <param name="ConstraintName">检查约束名；为空时由表 schema 自动生成。</param>
/// <param name="ExpressionSql">可持久化的规范化表达式文本。</param>
/// <param name="Expression">已解析的检查表达式。</param>
public sealed record AlterTableAddCheckConstraintStatement(
    string TableName,
    string? ConstraintName,
    string ExpressionSql,
    SqlExpression Expression) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }
}

/// <summary>
/// <c>ALTER TABLE table DROP COLUMN [IF EXISTS] col</c>。
/// </summary>
/// <param name="TableName">目标关系表名称。</param>
/// <param name="ColumnName">目标列名。</param>
/// <param name="IfExists">是否带 <c>IF EXISTS</c> 修饰；为 <c>true</c> 时列不存在视为成功。</param>
public sealed record AlterTableDropColumnStatement(string TableName, string ColumnName, bool IfExists = false) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>目标列名是否使用双引号。</summary>
    public bool ColumnNameIsQuoted { get; init; }
}

/// <summary>
/// <c>ALTER TABLE table DROP CONSTRAINT constraint</c>。
/// </summary>
public sealed record AlterTableDropConstraintStatement(string TableName, string ConstraintName) : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份。</summary>
    public SqlQualifiedObjectName? QualifiedName { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>目标约束名称是否使用双引号。</summary>
    public bool ConstraintNameIsQuoted { get; init; }
}

/// <summary>
/// <c>ALTER TABLE table RENAME COLUMN old TO new</c>。
/// </summary>
public sealed record AlterTableRenameColumnStatement(string TableName, string OldColumnName, string NewColumnName) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>原列名是否使用双引号。</summary>
    public bool OldColumnNameIsQuoted { get; init; }

    /// <summary>新列名是否使用双引号。</summary>
    public bool NewColumnNameIsQuoted { get; init; }
}

/// <summary>
/// <c>ALTER TABLE old RENAME TO new</c>。
/// </summary>
public sealed record AlterTableRenameTableStatement(string OldTableName, string NewTableName) : SqlStatement
{
    /// <summary>原表名是否使用双引号。</summary>
    public bool OldTableNameIsQuoted { get; init; }

    /// <summary>新表名是否使用双引号。</summary>
    public bool NewTableNameIsQuoted { get; init; }
}

/// <summary>
/// <c>ALTER DOCUMENT COLLECTION name SET VALIDATOR '{...}' [VALIDATION ACTION ERROR|WARN]</c>。
/// </summary>
/// <param name="CollectionName">目标文档集合名。</param>
/// <param name="ValidatorJson">validator JSON 定义。</param>
/// <param name="ValidationAction">校验失败动作；为空时使用 validator JSON 或默认 error。</param>
public sealed record AlterDocumentCollectionSetValidatorStatement(
    string CollectionName,
    string ValidatorJson,
    string? ValidationAction = null) : SqlStatement;

/// <summary>
/// <c>ALTER DOCUMENT COLLECTION name DROP VALIDATOR</c>。
/// </summary>
/// <param name="CollectionName">目标文档集合名。</param>
public sealed record AlterDocumentCollectionDropValidatorStatement(string CollectionName) : SqlStatement;

/// <summary>
/// 向量索引声明抽象基类。
/// </summary>
/// <param name="Metric">
/// 距离度量（<c>metric=cosine|l2|inner_product</c>），默认 cosine；决定建图度量与 ANN gate（#223）。
/// </param>
public abstract record VectorIndexSpec(KnnMetric Metric);

/// <summary>
/// HNSW 向量索引声明：<c>WITH INDEX hnsw(m=16, ef=200[, ef_construction=200][, metric=cosine])</c>。
/// </summary>
/// <param name="M">每个节点在每层保留的最大邻接数。</param>
/// <param name="Ef">检索时（efSearch）使用的候选规模。</param>
/// <param name="EfConstruction">建图时（efConstruction）使用的候选规模，与 <paramref name="Ef"/> 解耦（#223 / I9）。</param>
/// <param name="Metric">距离度量。</param>
public sealed record HnswVectorIndexSpec(int M, int Ef, int EfConstruction, KnnMetric Metric) : VectorIndexSpec(Metric);

/// <summary>
/// IVF-Flat 向量索引声明：<c>WITH INDEX ivf(nlist=64, nprobe=8, max_iterations=25[, metric=cosine])</c>。
/// </summary>
public sealed record IvfVectorIndexSpec(int NList, int NProbe, int MaxIterations, KnnMetric Metric) : VectorIndexSpec(Metric);

/// <summary>
/// IVF-PQ 向量索引声明：<c>WITH INDEX ivf_pq(nlist=64, nprobe=8, m=8, nbits=8[, metric=cosine])</c>。
/// </summary>
public sealed record IvfPqVectorIndexSpec(int NList, int NProbe, int MaxIterations, int M, int NBits, KnnMetric Metric) : VectorIndexSpec(Metric);

/// <summary>
/// Vamana / DiskANN 向量索引声明：<c>WITH INDEX vamana(max_degree=32, search_list_size=75, alpha=1.2, beam_width=4[, metric=cosine])</c>。
/// </summary>
public sealed record VamanaVectorIndexSpec(int MaxDegree, int SearchListSize, float Alpha, int BeamWidth, KnnMetric Metric) : VectorIndexSpec(Metric);

/// <summary>列定义。</summary>
/// <param name="Name">列名。</param>
/// <param name="Kind">Tag 或 Field。</param>
/// <param name="DataType">列数据类型；Tag 列固定为 <see cref="SqlDataType.String"/>。</param>
/// <param name="VectorDimension">
/// 向量列的维度（仅当 <see cref="DataType"/> 为 <see cref="SqlDataType.Vector"/> 时非 <c>null</c>，且 &gt; 0）。
/// </param>
/// <param name="VectorIndex">
/// 向量列的可选索引声明；仅当 <see cref="DataType"/> 为 <see cref="SqlDataType.Vector"/> 时允许非 <c>null</c>。
/// </param>
/// <param name="Nullability">
/// DDL 兼容用的 <c>NULL</c> / <c>NOT NULL</c> 修饰符；当前不持久化到 catalog，也不改变稀疏字段语义。
/// </param>
/// <param name="DefaultExpression">
/// DDL 兼容用的 <c>DEFAULT</c> 表达式；parser 保留 AST，执行层会明确拒绝。
/// </param>
public sealed record ColumnDefinition(
    string Name,
    ColumnKind Kind,
    SqlDataType DataType,
    int? VectorDimension = null,
    VectorIndexSpec? VectorIndex = null,
    ColumnNullability Nullability = ColumnNullability.Unspecified,
    SqlExpression? DefaultExpression = null)
{
    /// <summary>列名是否使用双引号声明。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>INSERT INTO measurement (col, ...) VALUES (v, ...), (...)</c>，
/// 或关系表专用的 <c>INSERT INTO table DEFAULT VALUES</c>。
/// </summary>
/// <param name="Measurement">目标 measurement 名称。</param>
/// <param name="Columns">列名列表（按 VALUES 行内位置顺序）。</param>
/// <param name="Rows">
/// 每行的值表达式（与 <paramref name="Columns"/> 等长）；
/// <c>DEFAULT VALUES</c> 使用一个空行并由 <see cref="IsDefaultValues"/> 标记。
/// </param>
public sealed record InsertStatement(
    string Measurement,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<SqlExpression>> Rows) : SqlStatement
{
    /// <summary>关系表目标的结构化身份；measurement 写入保持为空。</summary>
    public SqlQualifiedObjectName? TargetQualifiedName { get; init; }

    /// <summary>目标表或 measurement 名称是否使用双引号。</summary>
    public bool MeasurementIsQuoted { get; init; }

    /// <summary>插入列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>
    /// measurement INSERT 列角色提示，与 <see cref="Columns"/> 按位置对应；
    /// 空集合或全 <c>null</c> 表示没有提示。
    /// 关系表和文档集合不接受此语法。
    /// </summary>
    public IReadOnlyList<ColumnKind?> ColumnRoleHints { get; init; } = Array.Empty<ColumnKind?>();

    /// <summary>关系表 INSERT SELECT 的查询源；与 VALUES 互斥。</summary>
    public SelectStatement? Query { get; init; }
    /// <summary>
    /// 是否为 <c>INSERT INTO table DEFAULT VALUES</c>。
    /// 为保持既有构造器与解构 API 兼容，该语法通过 init 属性标记。
    /// </summary>
    public bool IsDefaultValues { get; init; }

    /// <summary>关系表原子替换；删除全部冲突旧行后按完整 INSERT 新行写入。</summary>
    public bool IsReplace { get; init; }

    /// <summary>
    /// <c>RETURNING</c> 请求返回的列名；单个 <c>*</c> 表示返回关系表全部列。
    /// 空集合表示未声明 <c>RETURNING</c>。
    /// </summary>
    public IReadOnlyList<string> ReturningColumns { get; init; } = Array.Empty<string>();

    /// <summary>RETURNING 列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ReturningColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>可选的 SonnetDB 原生冲突处理子句。</summary>
    public SqlOnConflictClause? OnConflict { get; init; }
}

/// <summary>关系表 INSERT 的有限冲突处理动作。</summary>
public enum SqlOnConflictAction
{
    /// <summary>冲突行跳过，不产生写入或错误。</summary>
    DoNothing,
    /// <summary>冲突行按 <c>DO UPDATE SET</c> 赋值并原子替换。</summary>
    DoUpdate,
    /// <summary>冲突行按可选条件返回，不修改其内容。</summary>
    DoSelect,
}

/// <summary>
/// SonnetDB 原生 <c>ON CONFLICT [(column, ...)] DO NOTHING</c> /
/// <c>DO SELECT [FOR UPDATE] [WHERE condition]</c> /
/// <c>DO UPDATE SET column = expression</c> 子集。
/// 空目标列表示 <c>DO NOTHING</c> 匹配任一主键或唯一索引；<c>DO SELECT</c> /
/// <c>DO UPDATE</c> 要求显式目标列。
/// </summary>
/// <param name="TargetColumns">冲突目标列；为空时匹配任一唯一约束。</param>
/// <param name="Action">冲突处理动作。</param>
public sealed record SqlOnConflictClause(
    IReadOnlyList<string> TargetColumns,
    SqlOnConflictAction Action = SqlOnConflictAction.DoNothing)
{
    /// <summary>冲突目标列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> TargetColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>
    /// <c>DO UPDATE SET</c> 的赋值列表；<c>DO NOTHING</c> 时必须为空。
    /// 赋值表达式可用 <c>excluded.column</c> 引用本次候选行。
    /// </summary>
    public IReadOnlyList<UpdateAssignment> UpdateAssignments { get; init; } = Array.Empty<UpdateAssignment>();

    /// <summary>冲突行更新前求值的可选谓词；仅真值会产生 UPDATE。</summary>
    public SqlExpression? UpdateWhere { get; init; }

    /// <summary>冲突行选择前求值的可选谓词；仅真值会返回已有行。</summary>
    public SqlExpression? SelectWhere { get; init; }

    /// <summary>是否在选择冲突行时保留其排他行锁到事务结束。</summary>
    public bool SelectForUpdate { get; init; }
}

/// <summary>
/// 非递归 <c>WITH name AS (SELECT ...)</c> 公共表表达式。
/// </summary>
/// <param name="Name">CTE 名称。</param>
/// <param name="Query">CTE 查询定义。</param>
/// <param name="ColumnNames">可选输出列名列表，按查询结果列的位置重命名。</param>
public sealed record CommonTableExpression(
    string Name,
    SelectStatement Query,
    IReadOnlyList<string>? ColumnNames = null)
{
    /// <summary>CTE 名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }

    /// <summary>CTE 输出列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary>SELECT 集合运算的语义。</summary>
public enum SqlSetOperationKind
{
    /// <summary>合并并去重。</summary>
    Union,
    /// <summary>合并并保留重复行。</summary>
    UnionAll,
    /// <summary>只保留两侧共有的行并去重。</summary>
    Intersect,
    /// <summary>保留左侧存在而右侧不存在的行并去重。</summary>
    Except,
}

/// <summary>一个后续 SELECT 集合分支。</summary>
/// <param name="Kind">集合运算语义。</param>
/// <param name="Query">右侧 SELECT 查询。</param>
public sealed record SqlSetOperation(SqlSetOperationKind Kind, SelectStatement Query);

/// <summary>
/// <c>SELECT projections FROM measurement [JOIN table ON expr] [WHERE expr] [GROUP BY expr, ...]</c>。
/// </summary>
/// <param name="Projections">投影列表，可包含 <c>*</c> / 函数 / 列引用。</param>
/// <param name="Measurement">目标 measurement 名称（FROM 是 TVF 时为 TVF 推断的 source measurement，例如 <c>forecast(meter, ...)</c> → <c>meter</c>）。</param>
/// <param name="Where">可选 WHERE 表达式。</param>
/// <param name="GroupBy">GROUP BY 表达式列表；当未指定 GROUP BY 时为空集合（不为 <c>null</c>）。</param>
/// <param name="Having">可选 HAVING 表达式；在聚合分组之后过滤组，可以引用聚合函数（仅在存在 GROUP BY 或聚合投影时有效）。</param>
/// <param name="TableValuedFunction">FROM 子句若为表值函数调用（PR #55 起的 forecast 等）则非 <c>null</c>，否则 <c>null</c>。</param>
/// <param name="Pagination">可选分页子句；支持 <c>OFFSET/FETCH</c> 与兼容语法 <c>LIMIT</c>。</param>
/// <param name="OrderBy">可选排序子句；为兼容旧调用方，指向 <paramref name="OrderByItems"/> 的第一项。</param>
/// <param name="OrderByItems">完整排序列表；measurement 执行层当前使用第一项，关系表执行层支持多列结果列名排序。</param>
/// <param name="TableAlias">FROM 子句声明的可选单表别名。</param>
/// <param name="Join">可选 JOIN 子句；兼容旧调用方，等价于 <see cref="Joins"/> 第一项。</param>
/// <param name="FromSubquery">FROM 子句若为子查询则非 <c>null</c>。</param>
/// <param name="Joins">JOIN 子句列表；为空集合时表示无 JOIN。</param>
/// <param name="Unions">兼容旧 API 的 UNION 分支；新代码请使用 <see cref="SetOperations"/>。</param>
public sealed partial record SelectStatement(
    IReadOnlyList<SelectItem> Projections,
    string Measurement,
    SqlExpression? Where,
    IReadOnlyList<SqlExpression> GroupBy,
    FunctionCallExpression? TableValuedFunction = null,
    PaginationSpec? Pagination = null,
    OrderBySpec? OrderBy = null,
    string? TableAlias = null,
    JoinClause? Join = null,
    SelectStatement? FromSubquery = null,
    IReadOnlyList<JoinClause>? Joins = null,
    SqlExpression? Having = null,
    IReadOnlyList<OrderBySpec>? OrderByItems = null,
    bool Distinct = false,
    IReadOnlyList<SelectStatement>? Unions = null) : SqlStatement
{
    /// <summary>关系 FROM 源的结构化身份；measurement、CTE、TVF 与虚拟源可为空。</summary>
    public SqlQualifiedObjectName? SourceQualifiedName { get; init; }

    /// <summary>在显式事务中锁定实际选中的关系基表行。</summary>
    public bool ForUpdate { get; init; }

    /// <summary>锁定读遇到竞争目标立即返回稳定冲突，不排队等待。</summary>
    public bool NoWait { get; init; }

    /// <summary>锁定读遇到竞争目标时跳过该行并继续返回其它可锁定行。</summary>
    public bool SkipLocked { get; init; }

    /// <summary>FROM 名称是否使用双引号。</summary>
    public bool MeasurementIsQuoted { get; init; }

    /// <summary>点号分隔的 FROM 名称各部分是否使用双引号；普通单名称包含一项。</summary>
    public IReadOnlyList<bool> MeasurementNamePartIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>FROM 别名是否使用双引号。</summary>
    public bool TableAliasIsQuoted { get; init; }

    /// <summary>
    /// 当前 SELECT 前置的非递归公共表表达式；解析后由执行入口展开为现有派生表节点。
    /// </summary>
    public IReadOnlyList<CommonTableExpression> CommonTableExpressions { get; init; } =
        Array.Empty<CommonTableExpression>();

    /// <summary>普通 CTE 查询在自身求值完成后应用的输出列名。</summary>
    internal IReadOnlyList<string>? CteOutputColumnNames { get; init; }

    /// <summary>WITH RECURSIVE 是否启用有界递归求值。</summary>
    public bool IsRecursive { get; init; }

    /// <summary>当前 SELECT 后续的 UNION/INTERSECT/EXCEPT 分支。</summary>
    public IReadOnlyList<SqlSetOperation> SetOperations { get; init; } =
        Array.Empty<SqlSetOperation>();

    /// <summary>当前 SELECT 的 JOIN 列表。</summary>
    public IReadOnlyList<JoinClause> JoinClauses =>
        Joins ?? (Join is null ? Array.Empty<JoinClause>() : new[] { Join });

    /// <summary>当前 SELECT 的完整 ORDER BY 列表。</summary>
    public IReadOnlyList<OrderBySpec> OrderByList =>
        OrderByItems ?? (OrderBy is null ? Array.Empty<OrderBySpec>() : new[] { OrderBy });

    /// <summary>当前 SELECT 后续的集合运算分支（兼容旧 UNION AST）。</summary>
    public IReadOnlyList<SelectStatement> UnionStatements => SetOperationList.Select(static operation => operation.Query).ToArray();

    /// <summary>标准化后的集合运算分支；旧调用方构造的 Unions 按 UNION 处理。</summary>
    public IReadOnlyList<SqlSetOperation> SetOperationList => SetOperations.Count != 0
        ? SetOperations
        : (Unions ?? Array.Empty<SelectStatement>())
            .Select(static query => new SqlSetOperation(SqlSetOperationKind.Union, query))
            .ToArray();

    /// <summary>
    /// FROM 子句中的 SQL/PGQ <c>GRAPH_TABLE</c> 固定模式源；为保持既有构造器兼容而使用 init 属性扩展。
    /// </summary>
    public GraphTableSource? GraphTable { get; init; }
}

/// <summary>SQL/PGQ 固定模式中的顶点变量。</summary>
/// <param name="Variable">变量名。</param>
/// <param name="Label">要求匹配的 label；原生图当前使用正整数 label ID 文本。</param>
public sealed record GraphPatternVertex(string Variable, string Label);

/// <summary>SQL/PGQ 固定模式中的边变量。</summary>
/// <param name="Variable">变量名。</param>
/// <param name="Label">要求匹配的 label；原生图当前使用正整数 label ID 文本。</param>
public sealed record GraphPatternEdge(string Variable, string Label);

/// <summary>SQL/PGQ 路径模式的有界量词、唯一性和 shortest 语义。</summary>
/// <param name="Variable">可选路径变量；声明后可投影 length、vertex_ids、edge_ids、start_id 和 end_id。</param>
/// <param name="MinDepth">最小 hop 数。</param>
/// <param name="MaxDepth">最大 hop 数。</param>
/// <param name="Uniqueness">路径内顶点或边的唯一性约束。</param>
/// <param name="IsAnyShortest">是否只保留每个可达终点的一条最短路径。</param>
public sealed record GraphPathPattern(
    string? Variable,
    int MinDepth,
    int MaxDepth,
    SonnetDB.Graphs.GraphPathUniqueness Uniqueness,
    bool IsAnyShortest);

/// <summary>
/// <c>GRAPH_TABLE(graph MATCH (a IS label)-[e IS type]-&gt;(b IS label)
/// [WHERE predicate] COLUMNS (...))</c> 的 typed AST。
/// </summary>
/// <param name="GraphName">原生图或关系映射图名称。</param>
/// <param name="LeftVertex">模式左侧顶点。</param>
/// <param name="Edge">边变量。</param>
/// <param name="RightVertex">模式右侧顶点。</param>
/// <param name="Direction">相对于左侧顶点的方向。</param>
/// <param name="Predicate">可选变量属性谓词。</param>
/// <param name="Columns">转换为关系行的列投影。</param>
public sealed record GraphTableSource(
    string GraphName,
    GraphPatternVertex LeftVertex,
    GraphPatternEdge Edge,
    GraphPatternVertex RightVertex,
    SonnetDB.Graphs.GraphDirection Direction,
    SqlExpression? Predicate,
    IReadOnlyList<SelectItem> Columns)
{
    /// <summary>
    /// 可选的受限可变长度或 shortest path 模式；为空时保持固定一跳语义。
    /// </summary>
    public GraphPathPattern? Path { get; init; }
}

/// <summary>
/// <c>[INNER|LEFT|RIGHT|FULL|CROSS] JOIN table [AS] alias [ON expr]</c> 子句。
/// </summary>
/// <param name="TableName">被 JOIN 的关系表名。</param>
/// <param name="Alias">关系表别名；未显式声明时为 <paramref name="TableName"/>。</param>
/// <param name="On">ON 条件表达式；CROSS JOIN 使用恒真表达式。</param>
public sealed record JoinClause(
    string TableName,
    string Alias,
    SqlExpression On,
    SelectStatement? Subquery = null,
    JoinKind Kind = JoinKind.Inner)
{
    /// <summary>关系 JOIN 源的结构化身份；派生表和值来源为空。</summary>
    public SqlQualifiedObjectName? TableQualifiedName { get; init; }

    /// <summary>派生 VALUES 来源；为空表示关系表或 SELECT 来源。</summary>
    public IReadOnlyList<IReadOnlyList<SqlExpression>>? ValuesRows { get; init; }

    /// <summary>派生来源按位置指定的输出列名。</summary>
    public IReadOnlyList<string> ColumnNames { get; init; } = Array.Empty<string>();

    /// <summary>按位置标记派生输出列名的双引号声明。</summary>
    public IReadOnlyList<bool> ColumnNamesIsQuoted { get; init; } = Array.Empty<bool>();
    /// <summary>JOIN 目标名称是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>JOIN 别名是否使用双引号。</summary>
    public bool AliasIsQuoted { get; init; }
}

/// <summary>JOIN 类型。</summary>
public enum JoinKind
{
    /// <summary>内连接。</summary>
    Inner,
    /// <summary>左外连接。</summary>
    Left,
    /// <summary>右外连接。</summary>
    Right,
    /// <summary>全外连接。</summary>
    Full,
    /// <summary>笛卡尔连接。</summary>
    Cross,
}

/// <summary>排序方向。</summary>
public enum SortDirection
{
    /// <summary>升序。</summary>
    Ascending,
    /// <summary>降序。</summary>
    Descending,
}

/// <summary>
/// 排序子句参数。
/// </summary>
/// <param name="Expression">排序表达式。</param>
/// <param name="Direction">排序方向；未显式指定时为升序。</param>
public sealed record OrderBySpec(SqlExpression Expression, SortDirection Direction);

/// <summary>
/// 分页子句参数：<c>OFFSET</c> + 可选 <c>FETCH</c>/<c>LIMIT</c>。
/// 当 <see cref="Fetch"/> 为 <c>null</c> 时表示“从偏移量开始返回全部剩余行”。
/// </summary>
/// <param name="OffsetExpression">跳过行数表达式；执行前必须绑定为非负整数字面量。</param>
/// <param name="FetchExpression">返回行数上限表达式；<c>null</c> 表示不限制，非空时执行前必须绑定为非负整数字面量。</param>
public sealed record PaginationSpec(SqlExpression OffsetExpression, SqlExpression? FetchExpression)
{
    /// <summary>
    /// 用已知整数分页参数创建分页子句。
    /// </summary>
    /// <param name="offset">跳过行数（&gt;= 0）。</param>
    /// <param name="fetch">返回行数上限（&gt;= 0）；<c>null</c> 表示不限制。</param>
    public PaginationSpec(int offset, int? fetch)
        : this((long)offset, fetch.HasValue ? (long?)fetch.Value : null)
    {
    }

    /// <summary>用完整 Int64 位置及数量创建分页子句；内存预算独立于分页范围。</summary>
    /// <param name="offset">跳过行数，范围为 0..Int64.MaxValue。</param>
    /// <param name="fetch">返回行数上限，范围为 0..Int64.MaxValue；null 表示不限制。</param>
    public PaginationSpec(long offset, long? fetch)
        : this(ToPaginationLiteral(offset, "OFFSET"), fetch.HasValue ? ToPaginationLiteral(fetch.Value, "FETCH") : null)
    {
    }

    /// <summary>
    /// 已绑定后的跳过行数。
    /// </summary>
    public long Offset
    {
        get => RequireNonNegativeInt64(OffsetExpression, "OFFSET");
        init => OffsetExpression = ToPaginationLiteral(value, "OFFSET");
    }

    /// <summary>
    /// 已绑定后的返回行数上限；<c>null</c> 表示不限制。
    /// </summary>
    public long? Fetch
    {
        get => FetchExpression is null ? null : RequireNonNegativeInt64(FetchExpression, "FETCH/LIMIT");
        init => FetchExpression = value.HasValue ? ToPaginationLiteral(value.Value, "FETCH") : null;
    }

    internal static long RequireNonNegativeInt64(SqlExpression expression, string clauseName)
    {
        if (expression is not LiteralExpression { Kind: SqlLiteralKind.Integer } literal)
        {
            throw new InvalidOperationException($"分页参数 {clauseName} 必须是非负整数。");
        }

        if (literal.IntegerValue < 0)
        {
            throw new InvalidOperationException($"分页参数 {clauseName} 必须是非负整数。");
        }

        return literal.IntegerValue;
    }

    private static LiteralExpression ToPaginationLiteral(long value, string clauseName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), $"分页参数 {clauseName} 必须是非负整数。");
        }

        return LiteralExpression.Integer(value);
    }
}

/// <summary>SELECT 投影项。</summary>
/// <param name="Expression">投影表达式（可能为 <see cref="StarExpression"/>）。</param>
/// <param name="Alias">可选 <c>AS alias</c> 别名。</param>
public sealed record SelectItem(
    SqlExpression Expression,
    string? Alias)
{
    /// <summary>投影别名是否使用双引号。</summary>
    public bool AliasIsQuoted { get; init; }
}

/// <summary>GROUP BY time(duration) 桶规格。</summary>
/// <param name="BucketSizeMs">桶大小（毫秒，&gt; 0）。</param>
public sealed record TimeBucketSpec(long BucketSizeMs);

/// <summary>
/// <c>DELETE FROM measurement WHERE expr</c>；目前仅支持 WHERE 时间窗 + tag 等值组合。
/// </summary>
/// <param name="Measurement">目标 measurement 名称。</param>
/// <param name="Where">WHERE 表达式（必填）。</param>
public sealed record DeleteStatement(
    string Measurement,
    SqlExpression Where) : SqlStatement
{
    /// <summary>关系表删除目标的结构化身份；measurement 删除保持为空。</summary>
    public SqlQualifiedObjectName? TargetQualifiedName { get; init; }

    /// <summary>删除目标名称是否使用双引号。</summary>
    public bool MeasurementIsQuoted { get; init; }

    /// <summary>关系表 DELETE 直接选择的最大行数；仅接受非负 Int64 字面量或绑定后的整数参数。</summary>
    public SqlExpression? RowLimit { get; init; }

    /// <summary><c>RETURNING</c> 请求返回的列；空集合表示未声明。</summary>
    public IReadOnlyList<string> ReturningColumns { get; init; } = Array.Empty<string>();

    /// <summary>RETURNING 列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ReturningColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary><c>TRUNCATE TABLE name</c> generation 快速清表。</summary>
/// <param name="TableName">目标关系表名称。</param>
public sealed record TruncateTableStatement(string TableName) : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份。</summary>
    public SqlQualifiedObjectName? QualifiedName { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }
}

/// <summary>
/// <c>UPDATE table [AS alias] [JOIN ...] SET col = expr [, ...] [FROM ...] [WHERE expr]</c>。
/// </summary>
/// <param name="TableName">目标关系表名称。</param>
/// <param name="Assignments">SET 子句中的列赋值列表。</param>
/// <param name="Where">WHERE 表达式；省略子句时为常量 TRUE，执行器仅允许关系表全表更新。</param>
/// <param name="TableAlias">目标表可选别名。</param>
/// <param name="FromClauses">可选的关系表联接来源；每个目标行最多按首个匹配来源更新一次。</param>
public sealed record UpdateStatement(
    string TableName,
    IReadOnlyList<UpdateAssignment> Assignments,
    SqlExpression Where,
    string? TableAlias = null) : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份。</summary>
    public SqlQualifiedObjectName? QualifiedName { get; init; }

    /// <summary>原 SQL 是否省略 WHERE 子句；仅关系表允许按常量 TRUE 更新全部行。</summary>
    public bool WhereClauseIsOmitted { get; init; }

    /// <summary>更新目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>目标表别名是否使用双引号。</summary>
    public bool TableAliasIsQuoted { get; init; }

    /// <summary>
    /// UPDATE 联接来源。首项可以来自 <c>UPDATE ... JOIN</c> 或 <c>FROM</c>，后续项为链式 JOIN。
    /// 关系表联接只读，不会改写来源表；重复来源匹配按关系执行顺序取首行，目标行只计一次。
    /// </summary>
    public IReadOnlyList<JoinClause> FromClauses { get; init; } = Array.Empty<JoinClause>();

    /// <summary>UPDATE 联接来源的兼容别名。</summary>
    public IReadOnlyList<JoinClause> From => FromClauses;

    /// <summary><c>RETURNING</c> 请求返回的列；空集合表示未声明。</summary>
    public IReadOnlyList<string> ReturningColumns { get; init; } = Array.Empty<string>();

    /// <summary>RETURNING 列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> ReturningColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary>UPDATE SET 子句中的一个列赋值。</summary>
/// <param name="ColumnName">列名。</param>
/// <param name="Value">赋值表达式。</param>
public sealed record UpdateAssignment(string ColumnName, SqlExpression Value)
{
    /// <summary>赋值列名是否使用双引号。</summary>
    public bool ColumnNameIsQuoted { get; init; }
}

/// <summary>
/// <c>DROP TABLE [IF EXISTS] name</c>：删除关系表 schema 与 rowstore。
/// </summary>
/// <param name="Name">目标关系表名称。</param>
/// <param name="IfExists">是否带 <c>IF EXISTS</c> 修饰；为 <c>true</c> 时表不存在视为成功（0 行受影响），否则报错。</param>
public sealed record DropTableStatement(string Name, bool IfExists = false) : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份。</summary>
    public SqlQualifiedObjectName? QualifiedName { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>DROP MEASUREMENT [IF EXISTS] name</c>：删除 measurement schema、series catalog 与已落盘时序数据。
/// </summary>
/// <param name="Name">目标 measurement 名称。</param>
/// <param name="IfExists">是否带 <c>IF EXISTS</c> 修饰；为 <c>true</c> 时 measurement 不存在视为成功（0 行受影响）。</param>
public sealed record DropMeasurementStatement(string Name, bool IfExists = false) : SqlStatement
{
    /// <summary>目标 measurement 名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>DROP DOCUMENT COLLECTION name</c>：删除文档集合 schema 与主数据。
/// </summary>
/// <param name="Name">目标文档集合名称。</param>
public sealed record DropDocumentCollectionStatement(string Name) : SqlStatement;

/// <summary>
/// <c>DROP VIEW [IF EXISTS] name</c>：删除逻辑视图定义。
/// </summary>
/// <param name="Name">视图名称。</param>
/// <param name="IfExists">视图不存在时是否视为成功。</param>
public sealed record DropViewStatement(string Name, bool IfExists = false) : SqlStatement
{
    /// <summary>视图名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>DROP MATERIALIZED VIEW [IF EXISTS] name</c>：删除定义及物理代际。
/// </summary>
/// <param name="Name">物化视图名称。</param>
/// <param name="IfExists">物化视图不存在时是否视为成功。</param>
public sealed record DropMaterializedViewStatement(string Name, bool IfExists = false) : SqlStatement
{
    /// <summary>物化视图名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary><c>DROP PROCEDURE [IF EXISTS] name</c>。</summary>
/// <param name="Name">过程名称。</param>
/// <param name="IfExists">过程不存在时是否视为成功。</param>
public sealed record DropProcedureStatement(string Name, bool IfExists = false) : SqlStatement;

/// <summary><c>DROP TRIGGER [IF EXISTS] name</c>。</summary>
/// <param name="Name">触发器名称。</param>
/// <param name="IfExists">触发器不存在时是否视为成功。</param>
public sealed record DropTriggerStatement(string Name, bool IfExists = false) : SqlStatement;

/// <summary>
/// <c>DROP INDEX index_name ON table_name</c>：删除关系表二级索引声明。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="TableName">表名。</param>
public sealed record DropTableIndexStatement(string IndexName, string TableName) : SqlStatement
{
    /// <summary>保留逐段引号状态的目标关系表身份。</summary>
    public SqlQualifiedObjectName? TableQualifiedName { get; init; }

    /// <summary>索引名是否使用双引号。</summary>
    public bool IndexNameIsQuoted { get; init; }

    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }
}

/// <summary>
/// <c>DROP JSON INDEX index_name ON collection_name</c>：删除文档集合 JSON path 索引声明。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="CollectionName">集合名。</param>
public sealed record DropDocumentPathIndexStatement(string IndexName, string CollectionName) : SqlStatement;

/// <summary>
/// <c>DROP FULLTEXT INDEX index_name ON collection_name</c>：删除文档集合全文索引声明和派生索引目录。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="CollectionName">集合名。</param>
public sealed record DropFullTextIndexStatement(string IndexName, string CollectionName) : SqlStatement;

/// <summary>
/// <c>DROP VECTOR INDEX index_name ON collection_name</c>：删除文档集合向量索引声明和派生索引目录。
/// </summary>
/// <param name="IndexName">索引名。</param>
/// <param name="CollectionName">集合名。</param>
public sealed record DropDocumentVectorIndexStatement(string IndexName, string CollectionName) : SqlStatement;

/// <summary><c>BEGIN</c>：开始当前执行器作用域内的轻事务。</summary>
public sealed record BeginTransactionStatement : SqlStatement;

/// <summary><c>COMMIT</c>：提交当前轻事务。</summary>
public sealed record CommitTransactionStatement : SqlStatement;

/// <summary><c>ROLLBACK</c>：回滚当前轻事务。</summary>
public sealed record RollbackTransactionStatement : SqlStatement;

/// <summary><c>SAVEPOINT name</c>：在当前轻事务中创建或替换一个用户可见保存点。</summary>
/// <param name="Name">保存点名称。</param>
public sealed record SavepointStatement(string Name) : SqlStatement
{
    /// <summary>名称是否使用双引号精确匹配。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary><c>ROLLBACK TO [SAVEPOINT] name</c>：撤销保存点之后的事务变更并保留该保存点。</summary>
/// <param name="Name">保存点名称。</param>
public sealed record RollbackToSavepointStatement(string Name) : SqlStatement
{
    /// <summary>名称是否使用双引号精确匹配。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary><c>RELEASE SAVEPOINT name</c>：释放保存点及其之后创建的保存点。</summary>
/// <param name="Name">保存点名称。</param>
public sealed record ReleaseSavepointStatement(string Name) : SqlStatement
{
    /// <summary>名称是否使用双引号精确匹配。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>SHOW MEASUREMENTS</c>：列出当前数据库中所有 measurement。
/// 返回单列 <c>name</c>(string)，按字典序升序排列。
/// </summary>
public sealed record ShowMeasurementsStatement : SqlStatement;

/// <summary>
/// <c>SHOW TABLES</c>：列出当前数据库中所有关系表。
/// 返回单列 <c>name</c>(string)，按字典序升序排列。
/// </summary>
public sealed record ShowTablesStatement : SqlStatement;

/// <summary>
/// <c>SHOW VIEWS</c>：列出当前数据库的逻辑视图。
/// </summary>
public sealed record ShowViewsStatement : SqlStatement;

/// <summary>
/// <c>SHOW MATERIALIZED VIEWS</c>：列出物化视图及刷新状态。
/// </summary>
public sealed record ShowMaterializedViewsStatement : SqlStatement;

/// <summary><c>SHOW PROCEDURES</c>。</summary>
public sealed record ShowProceduresStatement : SqlStatement;

/// <summary><c>SHOW TRIGGERS [ON table]</c>。</summary>
/// <param name="TableName">可选目标表过滤。</param>
public sealed record ShowTriggersStatement(string? TableName = null) : SqlStatement
{
    /// <summary>可选目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }
}

/// <summary>
/// <c>SHOW DOCUMENT COLLECTIONS</c>：列出当前数据库中所有 JSON 文档集合。
/// </summary>
public sealed record ShowDocumentCollectionsStatement : SqlStatement;

/// <summary>
/// <c>SHOW INDEXES ON table</c>：列出指定关系表的二级索引。
/// </summary>
/// <param name="TableName">目标关系表名称。</param>
public sealed record ShowTableIndexesStatement(string TableName) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }
}

/// <summary>
/// <c>SHOW JSON INDEXES ON collection</c>：列出指定文档集合的 JSON path 索引。
/// </summary>
/// <param name="CollectionName">目标文档集合名称。</param>
public sealed record ShowDocumentIndexesStatement(string CollectionName) : SqlStatement;

/// <summary>
/// <c>SHOW FULLTEXT INDEXES ON collection</c>：列出指定文档集合的全文索引。
/// </summary>
/// <param name="CollectionName">目标文档集合名称。</param>
public sealed record ShowFullTextIndexesStatement(string CollectionName) : SqlStatement;

/// <summary>
/// <c>DESCRIBE [MEASUREMENT] &lt;name&gt;</c>（兼容别名 <c>DESC</c>）：描述指定 measurement 的列结构。
/// 返回三列 <c>column_name</c>(string)、<c>column_type</c>(string，取值 <c>tag</c> / <c>field</c>)、<c>data_type</c>(string，例如 <c>float64</c> / <c>int64</c> / <c>boolean</c> / <c>string</c>)。
/// </summary>
/// <param name="Name">目标 measurement 名称。</param>
public sealed record DescribeMeasurementStatement(string Name) : SqlStatement
{
    /// <summary>目标 measurement 名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>DESCRIBE TABLE &lt;name&gt;</c>：描述指定关系表的列结构。
/// </summary>
/// <param name="Name">目标关系表名称。</param>
public sealed record DescribeTableStatement(string Name) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary><c>ANALYZE [TABLE] name</c>：刷新关系表轻量统计。</summary>
/// <param name="TableName">待分析的关系表名称。</param>
public sealed record AnalyzeTableStatement(string TableName) : SqlStatement
{
    /// <summary>目标表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }
}

/// <summary>
/// <c>DESCRIBE VIEW name</c>：返回逻辑视图定义和直接依赖。
/// </summary>
/// <param name="Name">视图名称。</param>
public sealed record DescribeViewStatement(string Name) : SqlStatement
{
    /// <summary>视图名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary>
/// <c>DESCRIBE MATERIALIZED VIEW name</c>：返回定义、依赖和刷新元数据。
/// </summary>
/// <param name="Name">物化视图名称。</param>
public sealed record DescribeMaterializedViewStatement(string Name) : SqlStatement
{
    /// <summary>物化视图名称是否使用双引号。</summary>
    public bool NameIsQuoted { get; init; }
}

/// <summary><c>DESCRIBE PROCEDURE name</c>。</summary>
/// <param name="Name">过程名称。</param>
public sealed record DescribeProcedureStatement(string Name) : SqlStatement;

/// <summary><c>DESCRIBE TRIGGER name</c>。</summary>
/// <param name="Name">触发器名称。</param>
public sealed record DescribeTriggerStatement(string Name) : SqlStatement;

/// <summary>
/// <c>DESCRIBE DOCUMENT COLLECTION &lt;name&gt;</c>：描述指定文档集合。
/// </summary>
/// <param name="Name">目标文档集合名称。</param>
public sealed record DescribeDocumentCollectionStatement(string Name) : SqlStatement;

/// <summary><c>CREATE GRAPH [IF NOT EXISTS] name</c>。</summary>
/// <param name="Name">原生属性图名称。</param>
/// <param name="IfNotExists">图已存在时是否视为成功。</param>
public sealed record CreateGraphStatement(string Name, bool IfNotExists = false) : SqlStatement;

/// <summary><c>DROP GRAPH [IF EXISTS] name</c>。</summary>
/// <param name="Name">原生属性图名称。</param>
/// <param name="IfExists">图不存在时是否视为成功。</param>
public sealed record DropGraphStatement(string Name, bool IfExists = false) : SqlStatement;

/// <summary><c>SHOW GRAPHS</c>：列出当前数据库中的原生属性图。</summary>
public sealed record ShowGraphsStatement : SqlStatement;

/// <summary><c>DESCRIBE GRAPH name</c>：返回图目录和格式元数据。</summary>
/// <param name="Name">原生属性图名称。</param>
public sealed record DescribeGraphStatement(string Name) : SqlStatement;

/// <summary><c>CREATE PROPERTY GRAPH</c> 中的顶点表映射。</summary>
/// <param name="TableName">关系表名称。</param>
/// <param name="KeyColumns">唯一 key 列。</param>
/// <param name="Label">顶点 label。</param>
/// <param name="PropertyColumns">属性列。</param>
public sealed record PropertyGraphVertexTableClause(
    string TableName,
    IReadOnlyList<string> KeyColumns,
    string Label,
    IReadOnlyList<string> PropertyColumns)
{
    /// <summary>顶点表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>键列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> KeyColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>属性列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> PropertyColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary><c>CREATE PROPERTY GRAPH</c> 中的边表映射。</summary>
/// <param name="TableName">关系表名称。</param>
/// <param name="KeyColumns">唯一 key 列。</param>
/// <param name="SourceTable">源顶点表。</param>
/// <param name="SourceColumns">边表 source key 列。</param>
/// <param name="SourceReferenceColumns">源顶点被引用 key 列。</param>
/// <param name="DestinationTable">目标顶点表。</param>
/// <param name="DestinationColumns">边表 destination key 列。</param>
/// <param name="DestinationReferenceColumns">目标顶点被引用 key 列。</param>
/// <param name="Label">边 label。</param>
/// <param name="PropertyColumns">属性列。</param>
public sealed record PropertyGraphEdgeTableClause(
    string TableName,
    IReadOnlyList<string> KeyColumns,
    string SourceTable,
    IReadOnlyList<string> SourceColumns,
    IReadOnlyList<string> SourceReferenceColumns,
    string DestinationTable,
    IReadOnlyList<string> DestinationColumns,
    IReadOnlyList<string> DestinationReferenceColumns,
    string Label,
    IReadOnlyList<string> PropertyColumns)
{
    /// <summary>边表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>边表键列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> KeyColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>源顶点表名是否使用双引号。</summary>
    public bool SourceTableIsQuoted { get; init; }

    /// <summary>源列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> SourceColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>源顶点引用列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> SourceReferenceColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>目标顶点表名是否使用双引号。</summary>
    public bool DestinationTableIsQuoted { get; init; }

    /// <summary>目标列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> DestinationColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>目标顶点引用列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> DestinationReferenceColumnIsQuoted { get; init; } = Array.Empty<bool>();

    /// <summary>属性列名中按位置标记使用双引号的名称。</summary>
    public IReadOnlyList<bool> PropertyColumnIsQuoted { get; init; } = Array.Empty<bool>();
}

/// <summary>创建只读 SQL/PGQ 关系映射图。</summary>
/// <param name="Name">映射图名称。</param>
/// <param name="VertexTables">顶点表映射。</param>
/// <param name="EdgeTables">边表映射。</param>
/// <param name="IfNotExists">同名映射已存在时是否视为成功。</param>
public sealed record CreatePropertyGraphStatement(
    string Name,
    IReadOnlyList<PropertyGraphVertexTableClause> VertexTables,
    IReadOnlyList<PropertyGraphEdgeTableClause> EdgeTables,
    bool IfNotExists = false) : SqlStatement;

/// <summary>删除 SQL/PGQ 关系映射图。</summary>
/// <param name="Name">映射图名称。</param>
/// <param name="IfExists">映射不存在时是否视为成功。</param>
public sealed record DropPropertyGraphStatement(string Name, bool IfExists = false) : SqlStatement;

/// <summary>列出 SQL/PGQ 关系映射图。</summary>
public sealed record ShowPropertyGraphsStatement : SqlStatement;

/// <summary>描述 SQL/PGQ 关系映射图及实际 endpoint 访问路径。</summary>
/// <param name="Name">映射图名称。</param>
public sealed record DescribePropertyGraphStatement(string Name) : SqlStatement;

/// <summary>图 SQL 写入元素类别。</summary>
public enum GraphMutationKind : byte
{
    /// <summary>顶点。</summary>
    Vertex = 1,
    /// <summary>边。</summary>
    Edge = 2,
}

/// <summary>批量 Graph values mutation 的写入模式。</summary>
public enum GraphValuesMutationMode : byte
{
    /// <summary>仅允许创建新元素，期望 element version 为 0。</summary>
    Insert = 1,

    /// <summary>按显式 <c>element_version</c> 创建或完整替换元素。</summary>
    Upsert = 2,
}

/// <summary>
/// <c>INSERT|UPSERT INTO GRAPH graph VERTEX|EDGE (... ) VALUES (...)</c>。
/// V1 使用数值 ID、逗号分隔的 label/property ID，并以 <c>property_&lt;id&gt;</c> 表示属性列。
/// </summary>
/// <param name="GraphName">目标图名称。</param>
/// <param name="Kind">元素类别。</param>
/// <param name="Columns">列名。</param>
/// <param name="Rows">待插入行。</param>
public sealed record InsertGraphStatement(
    string GraphName,
    GraphMutationKind Kind,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<SqlExpression>> Rows) : SqlStatement
{
    /// <summary>INSERT 或带显式 element version 的 UPSERT 模式。</summary>
    public GraphValuesMutationMode Mode { get; init; } = GraphValuesMutationMode.Insert;
}

/// <summary>
/// <c>UPDATE GRAPH graph VERTEX|EDGE SET ... WHERE id = ... AND element_version = ...</c>。
/// </summary>
/// <param name="GraphName">目标原生图。</param>
/// <param name="Kind">顶点或边。</param>
/// <param name="Assignments">部分替换的 labels、endpoint、label 或 <c>property_&lt;id&gt;</c>。</param>
/// <param name="Where">必须精确绑定 id 与当前 element version 的谓词。</param>
public sealed record UpdateGraphStatement(
    string GraphName,
    GraphMutationKind Kind,
    IReadOnlyList<UpdateAssignment> Assignments,
    SqlExpression Where) : SqlStatement;

/// <summary>
/// <c>DELETE FROM GRAPH graph VERTEX|EDGE WHERE id = ... AND element_version = ...</c>。
/// </summary>
/// <param name="GraphName">目标原生图。</param>
/// <param name="Kind">顶点或边。</param>
/// <param name="Where">必须精确绑定 id 与当前 element version 的谓词。</param>
public sealed record DeleteGraphStatement(
    string GraphName,
    GraphMutationKind Kind,
    SqlExpression Where) : SqlStatement;

/// <summary><c>ANALYZE GRAPH name</c>：刷新 planner 使用的可重建内存统计。</summary>
/// <param name="GraphName">目标原生图。</param>
public sealed record AnalyzeGraphStatement(string GraphName) : SqlStatement;

/// <summary>
/// <c>EXPLAIN &lt;read-only statement&gt;</c>：对只读语句返回估算扫描与命中统计。
/// 当前支持 <c>SELECT</c>、各类只读 <c>SHOW</c> 与 <c>DESCRIBE</c> 语句。
/// </summary>
/// <param name="Statement">被解释的只读语句。</param>
public sealed record ExplainStatement(SqlStatement Statement) : SqlStatement
{
    /// <summary>是否实际执行只读语句并返回运行指标。</summary>
    public bool Analyze { get; init; }
}

/// <summary>设置或清除关系表或列的持久化注释。</summary>
/// <param name="TableName">表名。</param>
/// <param name="ColumnName">列名；null 表示表注释。</param>
/// <param name="Comment">注释文本；null 清除注释。</param>
public sealed record CommentOnTableStatement(string TableName, string? ColumnName, string? Comment) : SqlStatement
{
    /// <summary>表名是否使用双引号。</summary>
    public bool TableNameIsQuoted { get; init; }

    /// <summary>列名是否使用双引号。</summary>
    public bool ColumnNameIsQuoted { get; init; }
}
