using System.Globalization;
using System.Numerics;
using SonnetDB.Exceptions;
using SonnetDB.Model;
using SonnetDB.Sql.Ast;

namespace SonnetDB.Sql;

/// <summary>
/// 把带参数占位符（<see cref="ParameterExpression"/>）的 AST 用实际参数值重写为可执行 AST（#213）。
/// <para>
/// 解析产出的 AST 与参数值无关（故可被 <see cref="SqlParser"/> 的解析缓存跨不同参数值复用）；
/// 执行前对该不可变 AST 做一次纯函数式重写：<see cref="ParameterExpression"/> → 对应字面量节点，
/// 其余节点原样透传（引用不变则不复制）。值绑定而非字符串拼接，从根上杜绝 SQL 注入。
/// </para>
/// <para>
/// CLR 值 → 字面量的类型映射保留原生日期精度：
/// <c>DateTime</c> → 原生 DATETIME2 UTC ticks CAST；<c>DateTimeOffset</c> → 原生 UTC ticks CAST；<c>byte[]</c> → 保留类型的二进制内容快照；
/// <c>GeoPoint</c> → <see cref="GeoPointLiteralExpression"/>；<c>float[]</c> / <c>Memory&lt;float&gt;</c> /
/// <c>ReadOnlyMemory&lt;float&gt;</c> → <see cref="VectorLiteralExpression"/>；数值/布尔/字符串/null 各归对应字面量。
/// </para>
/// </summary>
public static class SqlParameterBinder
{
    /// <summary>
    /// 用 <paramref name="parameters"/> 绑定 <paramref name="statement"/> 中的全部参数占位符。
    /// 无占位符或 <paramref name="parameters"/> 为空时原样返回。
    /// </summary>
    /// <param name="statement">可能含 <see cref="ParameterExpression"/> 的语句 AST。</param>
    /// <param name="parameters">参数值集合。</param>
    /// <returns>已绑定的语句 AST（若无变化则为原实例）。</returns>
    /// <exception cref="InvalidOperationException">占位符缺少对应参数值时抛出。</exception>
    public static SqlStatement Bind(SqlStatement statement, SqlParameters? parameters)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (parameters is null)
            return statement;

        return statement switch
        {
            SelectStatement select => BindSelect(select, parameters),
            CreateTableAsStatement createAs => createAs with { Query = BindSelect(createAs.Query, parameters) },
            InsertStatement insert => BindInsert(insert, parameters),
            InsertGraphStatement graphInsert => graphInsert with
            {
                Rows = graphInsert.Rows
                    .Select(row => (IReadOnlyList<SqlExpression>)BindExprList(row, parameters))
                    .ToArray(),
            },
            UpdateGraphStatement graphUpdate => graphUpdate with
            {
                Assignments = graphUpdate.Assignments
                    .Select(assignment => assignment with
                    {
                        Value = BindExpr(assignment.Value, parameters),
                    })
                    .ToArray(),
                Where = BindExpr(graphUpdate.Where, parameters),
            },
            DeleteGraphStatement graphDelete => graphDelete with
            {
                Where = BindExpr(graphDelete.Where, parameters),
            },
            ExplainStatement explain => explain with
            {
                Statement = Bind(explain.Statement, parameters),
            },
            CreateTableStatement createTable => BindCreateTable(createTable, parameters),
            AlterTableAddCheckConstraintStatement alterCheck =>
                BindAlterTableAddCheckConstraint(alterCheck, parameters),
            UpdateStatement update => BindUpdate(update, parameters),
            WriteModbusStatement writeModbus => writeModbus with
            {
                Value = BindExpr(writeModbus.Value, parameters),
                ConfirmationToken = writeModbus.ConfirmationToken is null
                    ? null
                    : BindExpr(writeModbus.ConfirmationToken, parameters),
            },
            DeleteStatement delete => delete with
            {
                Where = BindExpr(delete.Where, parameters),
                RowLimit = delete.RowLimit is null ? null : BindDeleteRowLimit(delete.RowLimit, parameters),
            },
            CallProcedureStatement call => call with { Arguments = BindExprList(call.Arguments, parameters) },
            SetProcedureParameterStatement assignment => assignment with { Value = BindExpr(assignment.Value, parameters) },
            ReturnProcedureStatement exit => exit with { Value = BindExpr(exit.Value, parameters) },
            _ => statement, // 其他 DDL / 控制面语句不含参数占位符
        };
    }

    private static AlterTableAddCheckConstraintStatement BindAlterTableAddCheckConstraint(
        AlterTableAddCheckConstraintStatement statement,
        SqlParameters parameters)
    {
        var expression = BindExpr(statement.Expression, parameters);
        return statement with
        {
            Expression = expression,
            ExpressionSql = SqlExpressionFormatter.Format(expression),
        };
    }

    private static CreateTableStatement BindCreateTable(CreateTableStatement statement, SqlParameters parameters)
    {
        if (statement.CheckConstraintClauses.Count == 0)
            return statement;

        var checks = statement.CheckConstraintClauses
            .Select(check =>
            {
                var expression = BindExpr(check.Expression, parameters);
                return check with
                {
                    Expression = expression,
                    ExpressionSql = SqlExpressionFormatter.Format(expression),
                };
            })
            .ToArray();
        return statement with { CheckConstraints = checks };
    }

    private static SqlExpression BindDeleteRowLimit(SqlExpression expression, SqlParameters parameters)
    {
        if (expression is ParameterExpression parameter
            && parameters.TryResolve(parameter.Ordinal, parameter.Name, out var value))
        {
            if (value is not (byte or sbyte or short or ushort or int or uint or long or ulong)
                || value is ulong unsignedValue && unsignedValue > long.MaxValue)
                throw new InvalidOperationException("DELETE LIMIT 参数必须是非负 Int64 范围内的整数。");
        }

        return BindExpr(expression, parameters);
    }

    private static SelectStatement BindSelect(SelectStatement select, SqlParameters p)
    {
        var projections = BindProjections(select.Projections, p);
        var where = select.Where is null ? null : BindExpr(select.Where, p);
        var groupBy = BindExprList(select.GroupBy, p);
        var having = select.Having is null ? null : BindExpr(select.Having, p);
        var orderByItems = BindOrderBy(select.OrderByList, p);
        var joins = BindJoins(select.JoinClauses, p);
        var fromSubquery = select.FromSubquery is null ? null : BindSelect(select.FromSubquery, p);
        var setOperations = select.SetOperationList
            .Select(operation => operation with { Query = BindSelect(operation.Query, p) })
            .ToArray();
        var pagination = BindPagination(select.Pagination, p);
        var tableValuedFunction = select.TableValuedFunction is null
            ? null
            : (FunctionCallExpression)BindExpr(select.TableValuedFunction, p);
        var ctes = select.CommonTableExpressions
            .Select(cte => cte with { Query = BindSelect(cte.Query, p) })
            .ToArray();
        GraphTableSource? graphTable = select.GraphTable is null
            ? null
            : select.GraphTable with
            {
                Predicate = select.GraphTable.Predicate is null
                    ? null
                    : BindExpr(select.GraphTable.Predicate, p),
                Columns = BindProjections(select.GraphTable.Columns, p),
            };

        return select with
        {
            Projections = projections,
            Where = where,
            GroupBy = groupBy,
            Having = having,
            Pagination = pagination,
            OrderBy = null,
            OrderByItems = orderByItems,
            Join = null,
            Joins = joins,
            FromSubquery = fromSubquery,
            Unions = setOperations.Length == 0 ? null : setOperations.Select(static operation => operation.Query).ToArray(),
            SetOperations = setOperations,
            TableValuedFunction = tableValuedFunction,
            GraphTable = graphTable,
            CommonTableExpressions = ctes,
        };
    }

    private static InsertStatement BindInsert(InsertStatement insert, SqlParameters p)
    {
        var rows = new List<IReadOnlyList<SqlExpression>>(insert.Rows.Count);
        bool changed = false;
        foreach (var row in insert.Rows)
        {
            var boundRow = BindExprList(row, p);
            if (!ReferenceEquals(boundRow, row))
                changed = true;
            rows.Add(boundRow);
        }
        SqlOnConflictClause? conflict = insert.OnConflict;
        if (conflict is not null)
        {
            var assignments = conflict.UpdateAssignments
                .Select(assignment =>
                {
                    var boundValue = BindExpr(assignment.Value, p);
                    if (ReferenceEquals(boundValue, assignment.Value))
                        return assignment;
                    changed = true;
                    return assignment with { Value = boundValue };
                })
                .ToArray();
            if (!ReferenceEquals(assignments, conflict.UpdateAssignments))
            {
                conflict = conflict with { UpdateAssignments = assignments };
                changed = true;
            }
            if (conflict.UpdateWhere is not null)
            {
                var boundWhere = BindExpr(conflict.UpdateWhere, p);
                if (!ReferenceEquals(boundWhere, conflict.UpdateWhere))
                {
                    conflict = conflict with { UpdateWhere = boundWhere };
                    changed = true;
                }
            }
            if (conflict.SelectWhere is not null)
            {
                var boundWhere = BindExpr(conflict.SelectWhere, p);
                if (!ReferenceEquals(boundWhere, conflict.SelectWhere))
                {
                    conflict = conflict with { SelectWhere = boundWhere };
                    changed = true;
                }
            }
        }

        return changed || insert.Query is not null
            ? insert with
            {
                Rows = rows,
                Query = insert.Query is null ? null : BindSelect(insert.Query, p),
                OnConflict = conflict,
            }
            : insert;
    }

    private static UpdateStatement BindUpdate(UpdateStatement update, SqlParameters p)
    {
        var assignments = new List<UpdateAssignment>(update.Assignments.Count);
        bool changed = false;
        foreach (var a in update.Assignments)
        {
            var boundValue = BindExpr(a.Value, p);
            if (!ReferenceEquals(boundValue, a.Value))
            {
                changed = true;
                assignments.Add(a with { Value = boundValue });
            }
            else
            {
                assignments.Add(a);
            }
        }

        var where = BindExpr(update.Where, p);
        if (!ReferenceEquals(where, update.Where))
            changed = true;

        var fromClauses = new JoinClause[update.FromClauses.Count];
        for (int i = 0; i < fromClauses.Length; i++)
        {
            var join = update.FromClauses[i];
            fromClauses[i] = BindJoin(join, p);
            changed |= !ReferenceEquals(fromClauses[i], join);
        }

        return changed
            ? update with { Assignments = assignments, Where = where, FromClauses = fromClauses }
            : update;
    }

    private static IReadOnlyList<SelectItem> BindProjections(IReadOnlyList<SelectItem> projections, SqlParameters p)
    {
        SelectItem[]? copy = null;
        for (int i = 0; i < projections.Count; i++)
        {
            var bound = BindExpr(projections[i].Expression, p);
            if (!ReferenceEquals(bound, projections[i].Expression))
            {
                copy ??= projections.ToArray();
                copy[i] = projections[i] with { Expression = bound };
            }
        }
        return copy ?? projections;
    }

    private static IReadOnlyList<OrderBySpec> BindOrderBy(IReadOnlyList<OrderBySpec> items, SqlParameters p)
    {
        OrderBySpec[]? copy = null;
        for (int i = 0; i < items.Count; i++)
        {
            var bound = BindExpr(items[i].Expression, p);
            if (!ReferenceEquals(bound, items[i].Expression))
            {
                copy ??= items.ToArray();
                copy[i] = items[i] with { Expression = bound };
            }
        }
        return copy ?? items;
    }

    private static PaginationSpec? BindPagination(PaginationSpec? pagination, SqlParameters p)
    {
        if (pagination is null)
            return null;

        var offset = BindExpr(pagination.OffsetExpression, p);
        var fetch = pagination.FetchExpression is null ? null : BindExpr(pagination.FetchExpression, p);

        // 行位置和数量保持完整 Int64；执行阶段的物化/内存预算独立限制实际资源。
        long offsetValue = PaginationSpec.RequireNonNegativeInt64(offset, "OFFSET");
        long? fetchValue = fetch is null ? null : PaginationSpec.RequireNonNegativeInt64(fetch, "FETCH/LIMIT");

        if (ReferenceEquals(offset, pagination.OffsetExpression)
            && ReferenceEquals(fetch, pagination.FetchExpression)
            && offsetValue == pagination.Offset
            && fetchValue == pagination.Fetch)
        {
            return pagination;
        }

        return new PaginationSpec(offsetValue, fetchValue);
    }

    private static IReadOnlyList<JoinClause> BindJoins(IReadOnlyList<JoinClause> joins, SqlParameters p)
    {
        JoinClause[]? copy = null;
        for (int i = 0; i < joins.Count; i++)
        {
            var bound = BindJoin(joins[i], p);
            if (!ReferenceEquals(bound, joins[i]))
            {
                copy ??= joins.ToArray();
                copy[i] = bound;
            }
        }
        return copy ?? joins;
    }

    private static JoinClause BindJoin(JoinClause join, SqlParameters p)
    {
        var on = BindExpr(join.On, p);
        var subquery = join.Subquery is null ? null : BindSelect(join.Subquery, p);
        var values = join.ValuesRows?.Select(row => BindExprList(row, p)).ToArray();
        return ReferenceEquals(on, join.On) && subquery is null && values is null
            ? join
            : join with { On = on, Subquery = subquery, ValuesRows = values };
    }

    private static IReadOnlyList<SqlExpression> BindExprList(IReadOnlyList<SqlExpression> list, SqlParameters p)
    {
        SqlExpression[]? copy = null;
        for (int i = 0; i < list.Count; i++)
        {
            var bound = BindExpr(list[i], p);
            if (!ReferenceEquals(bound, list[i]))
            {
                copy ??= list.ToArray();
                copy[i] = bound;
            }
        }
        return copy ?? list;
    }

    /// <summary>递归重写表达式树：<see cref="ParameterExpression"/> 替换为字面量，其余节点按引用透传。</summary>
    private static SqlExpression BindExpr(SqlExpression expr, SqlParameters p)
    {
        switch (expr)
        {
            case ParameterExpression param:
                if (!p.TryResolve(param.Ordinal, param.Name, out var value))
                {
                    string label = param.Name is null ? $"位置参数 #{param.Ordinal + 1}" : $"@{param.Name}";
                    throw new InvalidOperationException($"未提供参数 {label} 的值。");
                }
                return ToLiteral(value);

            case BinaryExpression b:
                var left = BindExpr(b.Left, p);
                var right = BindExpr(b.Right, p);
                return ReferenceEquals(left, b.Left) && ReferenceEquals(right, b.Right)
                    ? b : b with { Left = left, Right = right };

            case UnaryExpression u:
                var operand = BindExpr(u.Operand, p);
                return ReferenceEquals(operand, u.Operand) ? u : u with { Operand = operand };

            case CastExpression cast:
                var castOperand = BindExpr(cast.Operand, p);
                return ReferenceEquals(castOperand, cast.Operand)
                    ? cast
                    : cast with { Operand = castOperand };

            case IsNullExpression n:
                var nOperand = BindExpr(n.Operand, p);
                return ReferenceEquals(nOperand, n.Operand) ? n : n with { Operand = nOperand };

            case InExpression inExpr:
                var inValue = BindExpr(inExpr.Value, p);
                var inValues = BindExprList(inExpr.Values, p);
                var inSubquery = inExpr.Subquery is null ? null : BindSelect(inExpr.Subquery, p);
                return ReferenceEquals(inValue, inExpr.Value)
                    && ReferenceEquals(inValues, inExpr.Values)
                    && ReferenceEquals(inSubquery, inExpr.Subquery)
                    ? inExpr
                    : inExpr with { Value = inValue, Values = inValues, Subquery = inSubquery };

            case FunctionCallExpression f:
                var args = BindExprList(f.Arguments, p);
                WindowSpecification? over = f.Over;
                if (over is not null)
                {
                    var partitionBy = BindExprList(over.PartitionBy, p);
                    var orderBy = BindOrderBy(over.OrderBy, p);
                    if (!ReferenceEquals(partitionBy, over.PartitionBy)
                        || !ReferenceEquals(orderBy, over.OrderBy))
                    {
                        over = over with { PartitionBy = partitionBy, OrderBy = orderBy };
                    }
                }

                return ReferenceEquals(args, f.Arguments) && ReferenceEquals(over, f.Over)
                    ? f
                    : f with { Arguments = args, Over = over };

            case NamedArgumentExpression na:
                var naValue = BindExpr(na.Value, p);
                return ReferenceEquals(naValue, na.Value) ? na : na with { Value = naValue };

            case CaseExpression c:
                return BindCase(c, p);

            case SubqueryExpression sub:
                var subSelect = BindSelect(sub.Select, p);
                return ReferenceEquals(subSelect, sub.Select) ? sub : sub with { Select = subSelect };

            case ExistsExpression ex:
                var exSelect = BindSelect(ex.Select, p);
                return ReferenceEquals(exSelect, ex.Select) ? ex : ex with { Select = exSelect };

            default:
                // 字面量 / 标识符 / duration / vector / geo / star：无参数占位符，原样透传。
                return expr;
        }
    }

    private static SqlExpression BindCase(CaseExpression c, SqlParameters p)
    {
        CaseWhenClause[]? whens = null;
        for (int i = 0; i < c.WhenClauses.Count; i++)
        {
            var cond = BindExpr(c.WhenClauses[i].Condition, p);
            var result = BindExpr(c.WhenClauses[i].Result, p);
            if (!ReferenceEquals(cond, c.WhenClauses[i].Condition) || !ReferenceEquals(result, c.WhenClauses[i].Result))
            {
                whens ??= c.WhenClauses.ToArray();
                whens[i] = c.WhenClauses[i] with { Condition = cond, Result = result };
            }
        }

        var elseExpr = c.Else is null ? null : BindExpr(c.Else, p);
        bool elseChanged = !ReferenceEquals(elseExpr, c.Else);

        if (whens is null && !elseChanged)
            return c;

        return c with { WhenClauses = whens ?? c.WhenClauses, Else = elseExpr };
    }

    /// <summary>
    /// 把 CLR 参数值映射为字面量或保留完整精度的原生 CAST 节点。
    /// </summary>
    internal static SqlExpression ToLiteral(object? value)
    {
        // 保留枚举底层整数类型，复用相同的无损字面量与范围限制。
        if (value is Enum enumValue)
            value = Convert.ChangeType(enumValue, enumValue.GetTypeCode(), CultureInfo.InvariantCulture);

        switch (value)
        {
            case SqlParameters.TypedValue typed:
                object? input = typed.Value;
                if (typed.DataType == SqlDataType.DateTime && input is DateTime or DateTimeOffset)
                {
                    DateTime legacy = input is DateTimeOffset offset ? offset.UtcDateTime
                        : ((DateTime)input).Kind == DateTimeKind.Unspecified
                            ? DateTime.SpecifyKind((DateTime)input, DateTimeKind.Utc) : ((DateTime)input).ToUniversalTime();
                    if (legacy.Ticks % TimeSpan.TicksPerMillisecond != 0)
                        throw new InvalidOperationException("DATETIME 参数仅支持毫秒精度；请使用 DATETIME2。");
                    return new CastExpression(LiteralExpression.Integer(new DateTimeOffset(legacy).ToUnixTimeMilliseconds()), typed.DataType)
                    { IsParameterValue = true, IsExplicitParameterType = true };
                }
                if (typed.DataType == SqlDataType.DateTime2 && input is DateTimeOffset preciseOffset)
                    return new CastExpression(LiteralExpression.Integer(preciseOffset.UtcTicks), typed.DataType)
                    { IsParameterValue = true, IsExplicitParameterType = true };
                if (typed.DataType == SqlDataType.DateTime2 && input is DateTime preciseDateTime)
                    return ToLiteral(preciseDateTime);
                if (typed.DataType == SqlDataType.DateTimeOffset && input is DateTime dateTime)
                    input = new DateTimeOffset(dateTime.Kind == DateTimeKind.Unspecified
                        ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc) : dateTime.ToUniversalTime());
                if (typed.DataType == SqlDataType.DateTimeOffset && input is DateTimeOffset typedOffset)
                    return new CastExpression(LiteralExpression.Integer(typedOffset.UtcTicks), typed.DataType)
                    { IsParameterValue = true, IsExplicitParameterType = true };
                return new CastExpression(ToLiteral(input), typed.DataType)
                { IsParameterValue = true, IsExplicitParameterType = true };
            case null:
            case DBNull:
                return LiteralExpression.Null();
            case bool b:
                return LiteralExpression.Bool(b);
            case string s:
                return LiteralExpression.String(s);
            case byte by:
                return LiteralExpression.Integer(by);
            case sbyte sb:
                return LiteralExpression.Integer(sb);
            case short sh:
                return LiteralExpression.Integer(sh);
            case ushort us:
                return LiteralExpression.Integer(us);
            case int i:
                return LiteralExpression.Integer(i);
            case uint ui:
                return LiteralExpression.Integer(ui);
            case long l:
                return LiteralExpression.Integer(l);
            case ulong ul:
                return LiteralExpression.Integer(checked((long)ul));
            case BigInteger:
                throw new SndbParameterTypeException(
                    SndbParameterTypeException.BigIntegerUnsupportedCode,
                    "BigInteger 参数不受支持；请在应用层检查有符号 Int64 范围后转换为 long，或转换为 string 并存入 STRING 列。");
            case float f:
                return LiteralExpression.Float(f);
            case double d:
                return LiteralExpression.Float(d);
            case decimal m:
                return LiteralExpression.Decimal(m);
            case DateTime dt:
                // Unspecified 视为 UTC；默认 CLR DateTime 参数进入精确 DATETIME2。
                var utc = dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime();
                return new CastExpression(LiteralExpression.Integer(utc.Ticks), SqlDataType.DateTime2)
                { IsParameterValue = true };
            case DateTimeOffset dto:
                return new CastExpression(LiteralExpression.Integer(dto.UtcTicks), SqlDataType.DateTimeOffset)
                { IsParameterValue = true };
            case TimeOnly time:
                return LiteralExpression.String(time.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
            case TimeSpan span:
                return new CastExpression(LiteralExpression.Integer(span.Ticks), SqlDataType.Duration);
            case float[] vector:
                return ToVectorLiteral(vector);
            case Memory<float> vector:
                return ToVectorLiteral(vector.Span);
            case ReadOnlyMemory<float> vector:
                return ToVectorLiteral(vector.Span);
            case byte[] bytes:
                return LiteralExpression.Blob(bytes);
            case Guid g:
                return LiteralExpression.String(g.ToString("D", CultureInfo.InvariantCulture));
            case GeoPoint geo:
                return new GeoPointLiteralExpression(geo.Lat, geo.Lon);
            default:
                throw new NotSupportedException(
                    $"SQL 参数不支持 CLR 类型 {value.GetType().FullName}。");
        }
    }

    private static VectorLiteralExpression ToVectorLiteral(ReadOnlySpan<float> vector)
    {
        if (vector.Length == 0)
            throw new ArgumentException("VECTOR 参数不能为空。", nameof(vector));

        var components = new double[vector.Length];
        for (int i = 0; i < vector.Length; i++)
        {
            if (!float.IsFinite(vector[i]))
                throw new ArgumentException("VECTOR 参数只能包含有限浮点数。", nameof(vector));
            components[i] = vector[i];
        }
        return new VectorLiteralExpression(components);
    }
}
