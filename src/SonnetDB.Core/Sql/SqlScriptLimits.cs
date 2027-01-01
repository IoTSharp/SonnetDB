namespace SonnetDB.Sql;

/// <summary>
/// ADO.NET 与 SQL HTTP 批次共同使用的脚本边界。
/// </summary>
public static class SqlScriptLimits
{
    /// <summary>单个脚本允许的顶层语句数。</summary>
    public const int MaximumStatements = 128;

    /// <summary>单个脚本允许的 UTF-8 SQL 字节数。</summary>
    public const int MaximumSqlBytes = 1_048_576;
}
