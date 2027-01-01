using System.Text;
using SonnetDB.Sql;
using SonnetDB.Sql.Ast;

namespace SonnetDB.Data.Internal;

/// <summary>
/// 解析 ADO.NET CommandText 的通用多语句批次，并冻结命令开始时的参数快照。
/// </summary>
internal sealed class SqlCommandBatch
{
    private SqlCommandBatch(
        IReadOnlyList<string> statements,
        SndbParameterCollection parameters,
        bool containsTransactionControl)
    {
        Statements = statements;
        Parameters = parameters;
        ContainsTransactionControl = containsTransactionControl;
        CommandText = string.Join(";\n", statements);
    }

    /// <summary>按顶层分号边界切分后的语句。</summary>
    internal IReadOnlyList<string> Statements { get; }

    /// <summary>包含原始参数与批次生成参数的冻结集合。</summary>
    internal SndbParameterCollection Parameters { get; }

    /// <summary>脚本是否包含 BEGIN、COMMIT、ROLLBACK 或保存点控制语句。</summary>
    internal bool ContainsTransactionControl { get; }

    /// <summary>发送给远程连接的规范化脚本。</summary>
    internal string CommandText { get; }

    /// <summary>
    /// 解析并规范化多语句命令。单语句命令返回 null，语法错误和参数缺失直接抛出。
    /// </summary>
    internal static SqlCommandBatch? TryCreate(
        string sql,
        SndbParameterCollection parameters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<SqlStatement> parsed = SqlParser.ParseScriptWithRanges(
            sql,
            out IReadOnlyList<Range> ranges,
            out IReadOnlyList<Token> tokens);
        if (parsed.Count <= 1)
            return null;

        if (parsed.Count > SqlScriptLimits.MaximumStatements)
        {
            throw new InvalidOperationException(
                $"多语句 CommandText 最多包含 {SqlScriptLimits.MaximumStatements} 条语句。");
        }

        if (Encoding.UTF8.GetByteCount(sql) > SqlScriptLimits.MaximumSqlBytes)
        {
            throw new InvalidOperationException(
                $"多语句 CommandText 不能超过 {SqlScriptLimits.MaximumSqlBytes} 个 UTF-8 字节。");
        }

        var frozen = new SndbParameterCollection();
        foreach (SndbParameter parameter in parameters.Items)
            frozen.Add(CloneParameter(parameter, parameter.ParameterName));

        var statements = new List<string>(ranges.Count);
        int tokenIndex = 0;
        int parameterOrdinal = 0;
        foreach (Range range in ranges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = range.Start.Value;
            int end = range.End.Value;
            var text = new StringBuilder(end - start);
            int copiedThrough = start;

            while (tokenIndex < tokens.Count && tokens[tokenIndex].Position < end)
            {
                Token token = tokens[tokenIndex++];
                if (token.Kind != TokenKind.Parameter)
                    continue;

                int ordinal = parameterOrdinal++;
                bool namedParameterProvided = token.Text.Length != 0 && parameters.Contains(token.Text);
                if (namedParameterProvided)
                    continue;

                if (ordinal >= parameters.Count)
                    throw new InvalidOperationException($"未提供位置参数 {ordinal} 的值。");

                string generatedName = CreateGeneratedName(frozen, tokens, ordinal);
                text.Append(sql.AsSpan(copiedThrough, token.Position - copiedThrough));
                text.Append('@').Append(generatedName);
                copiedThrough = token.Position + token.Text.Length + 1;
                frozen.Add(CloneParameter(parameters.Items[ordinal], generatedName));
            }

            text.Append(sql.AsSpan(copiedThrough, end - copiedThrough));
            string statement = text.ToString();
            _ = SqlParser.Parse(statement);
            statements.Add(statement);
        }

        cancellationToken.ThrowIfCancellationRequested();
        bool containsTransactionControl = parsed.Any(IsTransactionControl);
        return new SqlCommandBatch(statements, frozen, containsTransactionControl);
    }

    private static bool IsTransactionControl(SqlStatement statement)
        => statement is BeginTransactionStatement
            or CommitTransactionStatement
            or RollbackTransactionStatement
            or SavepointStatement
            or RollbackToSavepointStatement
            or ReleaseSavepointStatement;

    private static string CreateGeneratedName(
        SndbParameterCollection frozen,
        IReadOnlyList<Token> tokens,
        int ordinal)
    {
        string name = "__sndb_batch_" + ordinal;
        while (frozen.Contains(name)
            || tokens.Any(token => token.Kind == TokenKind.Parameter
                && token.Text.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            name += "_";
        }

        return name;
    }

    private static SndbParameter CloneParameter(SndbParameter source, string parameterName)
        => new(parameterName, FreezeValue(source.Value))
        {
            DbType = source.DbType,
            Direction = source.Direction,
            IsNullable = source.IsNullable,
            Size = source.Size,
            Precision = source.Precision,
            Scale = source.Scale,
            SourceColumn = source.SourceColumn,
            SourceColumnNullMapping = source.SourceColumnNullMapping,
        };

    private static object? FreezeValue(object? value) => value switch
    {
        byte[] bytes => bytes.ToArray(),
        float[] vector => vector.ToArray(),
        Memory<float> vector => vector.ToArray(),
        ReadOnlyMemory<float> vector => vector.ToArray(),
        _ => value,
    };
}
