using System.Security.Cryptography;
using System.Text;
using SonnetDB.Sql.Ast;

namespace SonnetDB.Sql.Execution;

/// <summary>生成不含参数值和行内容的 SQL 结构 fingerprint。</summary>
internal static class SqlStatementFingerprint
{
    // 普通 INSERT 走 AppendStatement 的默认分支，指纹只含语句类型。复用同一生成路径，
    // 不缓存 AST、SQL 文本或参数值。
    private static string? _insertFingerprint;

    internal static string Create(SqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (statement is InsertStatement && Volatile.Read(ref _insertFingerprint) is { } fingerprint)
            return fingerprint;
        var builder = new StringBuilder(256);
        AppendStatement(builder, statement);
        string result = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
        if (statement is InsertStatement)
            Volatile.Write(ref _insertFingerprint, result);
        return result;
    }

    /// <summary>
    /// 为运行时反馈生成参数敏感指纹。只返回不可逆摘要，不把绑定值写入指标、目录或日志。
    /// </summary>
    internal static string CreateParameterSensitive(SqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        string shape = Create(statement);
        // The bound AST's record representation is used only as hash input. The
        // value-independent shape fingerprint remains the public metrics key;
        // this second key prevents a skewed value from contaminating another
        // parameter value's runtime feedback.
        string boundShape = statement.ToString() ?? statement.GetType().Name;
        return Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(shape + "|" + boundShape)));
    }

    private static void AppendStatement(StringBuilder builder, SqlStatement statement)
    {
        builder.Append(statement.GetType().Name).Append('|');
        switch (statement)
        {
            case CreateTableAsStatement table:
                builder.Append(table.Name).Append('|').Append(table.IsTemporary).Append('|').Append(table.IfNotExists).Append('|');
                AppendStatement(builder, table.Query);
                break;
            case SelectStatement select:
                builder.Append(select.Measurement).Append('|')
                    .Append(select.TableAlias).Append('|')
                    .Append(select.JoinClauses.Count).Append('|')
                    .Append(select.FromSubquery is not null).Append('|')
                    .Append(select.Projections.Count).Append('|')
                    .Append(select.GroupBy.Count).Append('|')
                    .Append(select.OrderByList.Count).Append('|')
                    .Append(select.Pagination is not null).Append('|')
                    .Append(select.Distinct).Append('|')
                    .Append(select.SetOperationList.Count).Append('|')
                    .Append(select.TableValuedFunction is not null).Append('|')
                    .Append(select.GraphTable is not null).Append('|');
                if (select.ForUpdate)
                    builder.Append("FORUPDATE|").Append(select.NoWait).Append('|').Append(select.SkipLocked).Append('|');
                if (select.FromSubquery is not null)
                    AppendStatement(builder, select.FromSubquery);
                AppendExpression(builder, select.TableValuedFunction);
                AppendExpression(builder, select.Where);
                AppendExpression(builder, select.Having);
                foreach (SqlExpression groupBy in select.GroupBy)
                    AppendExpression(builder, groupBy);
                foreach (OrderBySpec orderBy in select.OrderByList)
                {
                    builder.Append(orderBy.Direction).Append('|');
                    AppendExpression(builder, orderBy.Expression);
                }
                if (select.Pagination is { } pagination)
                {
                    AppendExpression(builder, pagination.OffsetExpression);
                    AppendExpression(builder, pagination.FetchExpression);
                }
                foreach (JoinClause join in select.JoinClauses)
                {
                    builder.Append(join.TableName).Append(':').Append(join.Alias).Append(':').Append(join.Kind).Append('|');
                    AppendExpression(builder, join.On);
                    if (join.Subquery is not null)
                        AppendStatement(builder, join.Subquery);
                }
                foreach (SelectItem projection in select.Projections)
                {
                    builder.Append(projection.Alias).Append('|');
                    AppendExpression(builder, projection.Expression);
                }
                if (select.GraphTable is not null)
                    AppendGraphTable(builder, select.GraphTable);
                foreach (SqlSetOperation operation in select.SetOperationList)
                {
                    builder.Append(operation.Kind).Append('|');
                    AppendStatement(builder, operation.Query);
                }
                break;
            default:
                builder.Append(statement.GetType().Name);
                break;
        }
    }

    private static void AppendExpression(StringBuilder builder, SqlExpression? expression)
    {
        if (expression is null)
        {
            builder.Append("null|");
            return;
        }

        builder.Append(expression.GetType().Name).Append('|');
        switch (expression)
        {
            case IdentifierExpression identifier:
                builder.Append(identifier.Qualifier).Append(':').Append(identifier.Name).Append('|');
                break;
            case BinaryExpression binary:
                builder.Append(binary.Operator).Append('|');
                AppendExpression(builder, binary.Left);
                AppendExpression(builder, binary.Right);
                break;
            case UnaryExpression unary:
                builder.Append(unary.Operator).Append('|');
                AppendExpression(builder, unary.Operand);
                break;
            case CastExpression cast:
                builder.Append(cast.TargetType).Append('|');
                AppendExpression(builder, cast.Operand);
                break;
            case FunctionCallExpression function:
                builder.Append(function.Name).Append(':').Append(function.Arguments.Count).Append(':').Append(function.IsStar).Append(':').Append(function.IsDistinct).Append('|');
                foreach (SqlExpression argument in function.Arguments)
                    AppendExpression(builder, argument);
                if (function.Over is { } over)
                {
                    builder.Append("over:").Append(over.PartitionBy.Count).Append(':').Append(over.OrderBy.Count).Append('|');
                    foreach (SqlExpression partition in over.PartitionBy)
                        AppendExpression(builder, partition);
                    foreach (OrderBySpec orderBy in over.OrderBy)
                    {
                        builder.Append(orderBy.Direction).Append('|');
                        AppendExpression(builder, orderBy.Expression);
                    }
                }
                break;
            case InExpression inExpression:
                builder.Append(inExpression.Negated).Append(':').Append(inExpression.Values.Count).Append(':').Append(inExpression.Subquery is not null).Append('|');
                AppendExpression(builder, inExpression.Value);
                if (inExpression.Subquery is not null)
                    AppendStatement(builder, inExpression.Subquery);
                break;
            case IsNullExpression isNull:
                builder.Append(isNull.Negated).Append('|');
                AppendExpression(builder, isNull.Operand);
                break;
            case ExistsExpression exists:
                AppendStatement(builder, exists.Select);
                break;
            case SubqueryExpression subquery:
                AppendStatement(builder, subquery.Select);
                break;
            case NamedArgumentExpression named:
                builder.Append(named.Name).Append('|');
                AppendExpression(builder, named.Value);
                break;
            case CaseExpression caseExpression:
                builder.Append(caseExpression.WhenClauses.Count).Append('|');
                foreach (CaseWhenClause clause in caseExpression.WhenClauses)
                {
                    AppendExpression(builder, clause.Condition);
                    AppendExpression(builder, clause.Result);
                }
                AppendExpression(builder, caseExpression.Else);
                break;
            case VectorLiteralExpression vector:
                builder.Append(vector.Components.Count).Append('|');
                break;
            case GeoPointLiteralExpression:
                builder.Append("GeoPointLiteralExpression|");
                break;
            case DurationLiteralExpression:
                builder.Append("DurationLiteralExpression|");
                break;
            case LiteralExpression literal:
                // Literal values are deliberately omitted; the kind still separates NULL,
                // numeric, boolean and string expression shapes.
                builder.Append(literal.Kind).Append('|');
                break;
            case StarExpression:
            case DefaultValueExpression:
                builder.Append(expression.GetType().Name).Append('|');
                break;
            case ParameterExpression:
                builder.Append("ParameterExpression|");
                break;
        }
    }

    private static void AppendGraphTable(StringBuilder builder, GraphTableSource source)
    {
        builder.Append(source.GraphName).Append('|')
            .Append(source.LeftVertex.Variable).Append(':').Append(source.LeftVertex.Label).Append('|')
            .Append(source.Edge.Variable).Append(':').Append(source.Edge.Label).Append('|')
            .Append(source.RightVertex.Variable).Append(':').Append(source.RightVertex.Label).Append('|')
            .Append(source.Direction).Append('|');
        AppendExpression(builder, source.Predicate);
        builder.Append(source.Columns.Count).Append('|');
        foreach (SelectItem column in source.Columns)
        {
            builder.Append(column.Alias).Append('|');
            AppendExpression(builder, column.Expression);
        }

        if (source.Path is { } path)
        {
            builder.Append(path.Variable).Append('|')
                .Append(path.MinDepth).Append('|')
                .Append(path.MaxDepth).Append('|')
                .Append(path.Uniqueness).Append('|')
                .Append(path.IsAnyShortest).Append('|');
        }
        else
        {
            builder.Append("no-path|");
        }
    }
}
