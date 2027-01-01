using System.Globalization;
using SonnetDB.Documents;
using SonnetDB.Engine;
using SonnetDB.Query.Functions;
using SonnetDB.Query.Functions.Aggregates;
using SonnetDB.Sql.Ast;
using SonnetDB.Tables;
using SonnetDB.Views;

namespace SonnetDB.Sql.Execution;

/// <summary>
/// 关系型 SELECT 执行器，覆盖关系表 JOIN、FROM 子查询和关系表聚合。
/// </summary>
internal static partial class RelationalSelectExecutor
{
    /// <summary>
    /// 执行顶层关系 SELECT，并为本次查询创建统一的子查询记忆表。
    /// </summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="statement">待执行的 SELECT AST。</param>
    /// <returns>关系查询结果。</returns>
    public static SelectExecutionResult Execute(Tsdb tsdb, SelectStatement statement)
        => Execute(tsdb, SqlNameBinder.BindSelect(tsdb, statement), outerScope: null, new SubqueryMemo(metrics: null));

    /// <summary>
    /// 执行需要保留 JOIN 声明顺序的内部关系查询。
    /// </summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="statement">待执行的 SELECT AST。</param>
    /// <returns>关系查询结果。</returns>
    internal static SelectExecutionResult ExecutePreservingJoinOrder(
        Tsdb tsdb,
        SelectStatement statement,
        RelationalSelectExecutionMetrics? metrics = null)
        => Execute(
            tsdb,
            SqlNameBinder.BindSelect(tsdb, statement),
            outerScope: null,
            new SubqueryMemo(metrics),
            preserveDeclaredJoinOrder: true);

    /// <summary>
    /// 使用子查询执行指标运行关系查询，供回归测试和基准验证记忆化效果。
    /// </summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="statement">待执行的 SELECT AST。</param>
    /// <param name="metrics">接收实际子查询执行次数与缓存命中次数的指标。</param>
    /// <returns>关系查询结果。</returns>
    internal static SelectExecutionResult Execute(
        Tsdb tsdb,
        SelectStatement statement,
        RelationalSelectExecutionMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        return Execute(tsdb, SqlNameBinder.BindSelect(tsdb, statement), outerScope: null, new SubqueryMemo(metrics));
    }

    /// <summary>
    /// 相关子查询入口：携带外层 (列, 行) 上下文执行子 SELECT。
    /// 子查询内部 WHERE / 投影解析标识符时，若当前内层关系命中 0 个匹配，
    /// 沿 <see cref="RelationalScope.Parent"/> 链逐层回退到外层，模拟 SQL 标准的作用域语义。
    /// </summary>
    private static SelectExecutionResult Execute(
        Tsdb tsdb,
        SelectStatement statement,
        RelationalScope? outerScope,
        SubqueryMemo memo,
        bool preserveDeclaredJoinOrder = false)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        FunctionCallExpression[] statisticsCalls = ValidateRelationalStatisticsShapes(statement);
        foreach (var item in statement.Projections)
            foreach (var call in EnumerateAggregateCalls(item.Expression))
                if (StringAggregateFunction.IsBuiltIn(call.Name))
                    _ = StringAggregateFunction.ValidateCall(call);
        if (statement.Having is not null)
            foreach (var call in EnumerateAggregateCalls(statement.Having))
                if (StringAggregateFunction.IsBuiltIn(call.Name))
                    _ = StringAggregateFunction.ValidateCall(call);

        SqlExecutor.EnsureMaterializationSourceSupported(tsdb, statement);

        if (outerScope is null && TryExecutePrefixGroupCount(tsdb, statement, memo, out var groupedCount))
            return groupedCount;
        if (outerScope is null && TryExecuteExactCount(tsdb, statement, memo, out var exactCount))
            return exactCount;

        if (statement.UnionStatements.Count != 0)
        {
            return SqlExecutor.ExecuteUnion(
                statement,
                branch => Execute(tsdb, branch, outerScope, memo));
        }

        if (statement.Pagination?.Fetch == 0)
        {
            var declarationPlan = new RelationInputPlan(null, null, 0);
            Relation declared = LoadFrom(tsdb, statement, declarationPlan, memo);
            foreach (JoinClause join in statement.JoinClauses)
            {
                Relation right = LoadJoin(tsdb, join, declarationPlan with { IsDeclarationOnly = true }, memo);
                declared = declared with
                {
                    Columns = WidenJoinColumns(declared.Columns, right.Columns, join.Kind),
                    Rows = [],
                };
            }
            ValidateRelationalStatisticsTypes(statisticsCalls, declared.Columns);
            var projections = ContainsAggregate(statement.Projections)
                || statement.GroupBy.Count != 0 || statement.Having is not null
                || statisticsCalls.Length != 0
                ? BuildAggregateProjections(statement.Projections, statement.GroupBy, declared)
                : BuildRawProjections(statement.Projections, declared);
            return new SelectExecutionResult(projections.Select(static projection => projection.Name).ToArray(), [])
            {
                ColumnInfo = projections.Select(projection => InferSelectColumnInfo(
                    projection.Expression, declared.Columns)).ToArray(),
            };
        }

        if (outerScope is null
            && !SqlRowRetentionBudget.HasExecutionBudget
            && TryRewriteNonCorrelatedInSemijoin(
                tsdb,
                statement,
                memo,
                out var semijoinStatement,
                out var semijoinSchema))
        {
            return TableSqlExecutor.ExecuteSelect(tsdb, semijoinStatement, semijoinSchema);
        }

        if (statement.TableValuedFunction is not null)
            throw new InvalidOperationException("关系型 SELECT 暂不支持 FROM 表值函数。");

        var inputPushdown = PlanRelationInputs(tsdb, statement, outerScope);
        Relation relation;
        if (!preserveDeclaredJoinOrder
            && outerScope is null
            && statement.JoinClauses.Count >= 2
            && TryLoadJoinOrderSources(tsdb, statement, inputPushdown, memo, out Relation[] joinSources))
        {
            JoinOrderPlan joinOrder = PlanJoinOrder(statement, joinSources);
            memo.RecordJoinOrder(joinOrder, joinSources);
            if (joinOrder.FallbackReason is null)
            {
                relation = joinSources[joinOrder.SourceOrder[0]];
                for (int step = 1; step < joinOrder.SourceOrder.Count; step++)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    Relation right = joinSources[joinOrder.SourceOrder[step]];
                    relation = Join(
                        tsdb,
                        relation,
                        right,
                        joinOrder.StepPredicates[step - 1],
                        JoinKind.Inner,
                        outerScope,
                        memo);
                }
                relation = RestoreDeclaredColumnOrder(relation, joinSources);
            }
            else
            {
                relation = joinSources[0];
                for (int joinIndex = 0; joinIndex < statement.JoinClauses.Count; joinIndex++)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    JoinClause join = statement.JoinClauses[joinIndex];
                    relation = Join(
                        tsdb,
                        relation,
                        joinSources[joinIndex + 1],
                        join.On,
                        join.Kind,
                        outerScope,
                        memo);
                }
            }
        }
        else
        {
            relation = LoadFrom(tsdb, statement, inputPushdown.From, memo);
            for (int joinIndex = 0; joinIndex < statement.JoinClauses.Count; joinIndex++)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var join = statement.JoinClauses[joinIndex];
                var right = LoadJoin(tsdb, join, inputPushdown.Joins[joinIndex], memo);
                if (preserveDeclaredJoinOrder)
                    ValidateDeclaredExpression(join.On, relation.Columns.Concat(right.Columns).ToArray(), outerScope);
                // FROM has a TRUE join predicate; use only its WHERE equality keys here.
                // The complete WHERE remains below, evaluated once on matched rows.
                if (preserveDeclaredJoinOrder && statement.JoinClauses.Count == 1
                    && join.Kind == JoinKind.Inner && join.On is LiteralExpression { Kind: SqlLiteralKind.Boolean, BooleanValue: true }
                    && statement.Where is not null
                    && TryPlanHashJoin(relation, right, statement.Where, out var fromKeys, out _))
                {
                    relation = HashJoin(tsdb, relation, right, fromKeys, Array.Empty<SqlExpression>(),
                        JoinKind.Inner, RelationalHashBuildSide.Right, outerScope, memo);
                    continue;
                }
                relation = Join(
                    tsdb,
                    relation,
                    right,
                    join.On,
                    join.Kind,
                    outerScope,
                    memo,
                    preserveDeclaredJoinOrder);
            }
        }

        if (preserveDeclaredJoinOrder)
        {
            if (statement.Where is not null)
                ValidateDeclaredExpression(statement.Where, relation.Columns, outerScope);
            foreach (var projection in statement.Projections)
                ValidateDeclaredExpression(projection.Expression, relation.Columns, outerScope);
        }

        if (statement.Where is not null)
        {
            relation = relation with
            {
                Rows = FilterRows(
                    tsdb,
                    relation.Columns,
                    relation.Rows,
                    statement.Where,
                    outerScope,
                    memo),
            };
        }

        bool hasWindow = ContainsWindow(statement.Projections);
        if (hasWindow && (ContainsAggregate(statement.Projections)
            || statement.GroupBy.Count > 0 || statement.Having is not null || statisticsCalls.Length != 0))
            throw new NotSupportedException("关系表窗口函数当前不能与普通聚合、GROUP BY 或 HAVING 混用。");

        if (ContainsAggregate(statement.Projections)
            || statement.GroupBy.Count > 0
            || statement.Having is not null
            || statisticsCalls.Length != 0)
        {
            ValidateRelationalStatisticsTypes(statisticsCalls, relation.Columns);
            var retainedRows = RetainBranchRows(relation.Rows);
            if (statisticsCalls.Length == 0
                || statement.Projections.Any(item => RequiresIntegralAggregateInput(item.Expression))
                || statement.Having is not null && RequiresIntegralAggregateInput(statement.Having))
            {
                retainedRows = retainedRows.ToArray();
            }
            return ExecuteAggregateProjection(
                tsdb, statement, relation with { Rows = retainedRows }, outerScope, memo, statisticsCalls);
        }

        bool canApplyRelationOrderBy = CanApplyRelationOrderBy(statement.OrderByList, relation);
        if (canApplyRelationOrderBy && statement.OrderByList.Count > 0)
        {
            relation = ApplyRelationOrderByAndPagination(
                tsdb,
                relation,
                statement.OrderByList,
                hasWindow ? null : statement.Pagination,
                outerScope,
                memo);
        }

        (IReadOnlyList<string> Columns, IEnumerable<IReadOnlyList<object?>> Rows,
            IReadOnlyList<SelectColumnInfo> ColumnInfo) projected =
            hasWindow
                ? ProjectWindowRows(tsdb, statement, relation, outerScope, memo)
                : ProjectRawRows(tsdb, statement, relation, outerScope, memo);
        if (statement.OrderByList.Count > 0 && !canApplyRelationOrderBy)
        {
            return ApplyOrderByAndPagination(
                projected.Columns,
                projected.Rows,
                statement.OrderByList,
                statement.Pagination) with
            { ColumnInfo = projected.ColumnInfo };
        }
        if (canApplyRelationOrderBy && statement.OrderByList.Count > 0)
            return ApplyPagination(
                new SelectExecutionResult(projected.Columns, RetainBranchRows(projected.Rows).ToArray())
                {
                    ColumnInfo = projected.ColumnInfo,
                }, hasWindow ? statement.Pagination : null);
        return ApplyPagination(projected.Columns, projected.Rows, statement.Pagination)
            with
        { ColumnInfo = projected.ColumnInfo };
    }

    /// <summary>
    /// 把可证明非相关的单表正向 IN 子查询一次性物化为键集合，再交回普通表访问规划执行 MultiGet。
    /// </summary>
    internal static bool TryRewriteNonCorrelatedInSemijoin(
        Tsdb tsdb,
        SelectStatement statement,
        out SelectStatement rewritten,
        out TableSchema schema)
        => TryRewriteNonCorrelatedInSemijoin(
            tsdb,
            statement,
            memo: null,
            out rewritten,
            out schema);

    /// <summary>运行时 semijoin 重写核心；可选记录内表实际执行次数。</summary>
    private static bool TryRewriteNonCorrelatedInSemijoin(
        Tsdb tsdb,
        SelectStatement statement,
        SubqueryMemo? memo,
        out SelectStatement rewritten,
        out TableSchema schema)
    {
        rewritten = statement;
        schema = null!;
        if (statement.Where is null
            || statement.FromSubquery is not null
            || statement.JoinClauses.Count != 0
            || ResolveTable(tsdb, statement) is not { } tableSchema)
        {
            return false;
        }
        schema = tableSchema;

        InExpression? target = null;
        foreach (var conjunct in FlattenAndExpr(statement.Where))
        {
            if (conjunct is InExpression
                {
                    Negated: false,
                    Subquery: not null,
                    Value: IdentifierExpression,
                } candidate)
            {
                if (target is not null)
                    return false;
                target = candidate;
                continue;
            }

            if (ContainsSubquery(conjunct))
                return false;
        }

        if (target?.Subquery is not { } subquery
            || !TableInSubqueryExecutor.IsNonCorrelated(
                tsdb,
                subquery,
                tableSchema,
                statement.TableAlias ?? statement.Measurement))
        {
            return false;
        }

        var emptyReplacement = target with { Values = [], Subquery = null };
        SqlExpression preflightWhere = ReplaceTopLevelConjunct(
            statement.Where,
            target,
            emptyReplacement);
        var preflight = statement with { Where = preflightWhere };
        if (NeedsRelationalPath(preflight)
            || !TableSqlExecutor.TryChooseInAccessPlan(tableSchema, preflightWhere, out _))
        {
            return false;
        }

        memo?.RecordExecution();
        SelectExecutionResult inner = SqlExecutor.ExecuteSelect(tsdb, subquery);
        if (inner.Columns.Count != 1)
            throw new InvalidOperationException("SELECT 的 IN 子查询必须只返回一列。");

        var values = new SqlExpression[inner.Rows.Count];
        for (int i = 0; i < inner.Rows.Count; i++)
        {
            IReadOnlyList<object?> row = inner.Rows[i];
            if (row.Count != 1)
                throw new InvalidOperationException("SELECT 的 IN 子查询必须只返回一列。");
            values[i] = new MaterializedSubqueryValueExpression(row[0]);
        }

        var replacement = target with { Values = values, Subquery = null };
        SqlExpression rewrittenWhere = ReplaceTopLevelConjunct(statement.Where, target, replacement);
        rewritten = statement with { Where = rewrittenWhere };
        return true;
    }

    /// <summary>为无法改写成外表 MultiGet 的非相关 IN/NOT IN 返回 Hash membership 计划。</summary>
    internal static RelationalMembershipExplainPlan? ExplainMembershipJoin(
        Tsdb tsdb,
        SelectStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);
        if (statement.Where is null
            || statement.FromSubquery is not null
            || statement.JoinClauses.Count != 0
            || ResolveTable(tsdb, statement) is not { } outerSchema)
        {
            return null;
        }

        InExpression? target = null;
        foreach (SqlExpression conjunct in FlattenAndExpr(statement.Where))
        {
            if (conjunct is InExpression
                {
                    Subquery: not null,
                    Value: IdentifierExpression,
                } candidate)
            {
                if (target is not null)
                    return null;
                target = candidate;
                continue;
            }
            if (ContainsSubquery(conjunct))
                return null;
        }
        if (target?.Subquery is not { } subquery
            || !TableInSubqueryExecutor.IsNonCorrelated(
                tsdb,
                subquery,
                outerSchema,
                statement.TableAlias ?? statement.Measurement))
        {
            return null;
        }

        long outerRows = tsdb.Tables.Open(outerSchema.ObjectName).RowCount;
        long innerRows = tsdb.Tables.Catalog.TryGet(subquery.Measurement) is { } innerSchema
            ? tsdb.Tables.Open(innerSchema.Name).RowCount
            : 0;
        return new RelationalMembershipExplainPlan(
            target.Negated ? "hash_antijoin" : "hash_semijoin",
            outerRows,
            innerRows,
            target.Negated);
    }

    /// <summary>在顶层 AND 树中按节点身份替换已识别的 IN 子查询。</summary>
    private static SqlExpression ReplaceTopLevelConjunct(
        SqlExpression expression,
        SqlExpression target,
        SqlExpression replacement)
    {
        if (ReferenceEquals(expression, target))
            return replacement;
        if (expression is not BinaryExpression { Operator: SqlBinaryOperator.And } binary)
            return expression;

        SqlExpression left = ReplaceTopLevelConjunct(binary.Left, target, replacement);
        SqlExpression right = ReplaceTopLevelConjunct(binary.Right, target, replacement);
        return ReferenceEquals(left, binary.Left) && ReferenceEquals(right, binary.Right)
            ? binary
            : binary with { Left = left, Right = right };
    }

    /// <summary>
    /// 相关子查询求值时携带的外层作用域：当前层标识符未命中时，
    /// 沿父链向外层逐层回退（v1 用于 EXISTS / 标量子查询 WHERE 引用外层列）。
    /// </summary>
    private sealed record RelationalScope(
        IReadOnlyList<RelColumn> Columns,
        IReadOnlyList<object?> Row,
        RelationalScope? Parent = null,
        CorrelationProbe? Probe = null);

    /// <summary>
    /// 相关性探针（#216）：子查询执行期间若通过外层作用域链解析到任何列，则被 <see cref="Trip"/> 置位。
    /// 一次完整子查询执行后仍未置位，说明该子查询与当前外层行无关（非相关），其结果可被缓存复用。
    /// </summary>
    private sealed class CorrelationProbe
    {
        public bool Tripped { get; private set; }
        public void Trip() => Tripped = true;
    }

    /// <summary>
    /// 子查询结果记忆表（#216）：按子查询 <see cref="SelectStatement"/> AST 节点身份缓存。
    /// 非相关子查询整段外层扫描只执行一次；已判定为相关的子查询记入 <see cref="_correlated"/>，此后每行照常执行。
    /// 生命周期 = 一次顶层关系查询执行，并由所有递归表达式子查询共享。
    /// </summary>
    private sealed class SubqueryMemo
    {
        private readonly Dictionary<SelectStatement, SelectExecutionResult> _cache = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SelectStatement, bool> _existsCache = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SelectStatement, SubqueryMembership> _membershipCache = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<SelectStatement> _correlated = new(ReferenceEqualityComparer.Instance);
        private readonly RelationalSelectExecutionMetrics? _metrics;

        public SubqueryMemo(RelationalSelectExecutionMetrics? metrics) => _metrics = metrics;

        public bool TryGetCached(SelectStatement subquery, out SelectExecutionResult result)
            => _cache.TryGetValue(subquery, out result!);

        /// <summary>尝试读取非相关 EXISTS 的布尔缓存。</summary>
        public bool TryGetExistsCached(SelectStatement subquery, out bool result)
            => _existsCache.TryGetValue(subquery, out result);

        public bool IsKnownCorrelated(SelectStatement subquery) => _correlated.Contains(subquery);

        public void CacheNonCorrelated(SelectStatement subquery, SelectExecutionResult result)
            => _cache[subquery] = result;

        /// <summary>缓存一次已证明非相关的 EXISTS 结果。</summary>
        public void CacheNonCorrelatedExists(SelectStatement subquery, bool result)
            => _existsCache[subquery] = result;

        public void MarkCorrelated(SelectStatement subquery) => _correlated.Add(subquery);

        public bool TryGetOrCreateMembership(
            SelectStatement subquery,
            SelectExecutionResult result,
            out SubqueryMembership membership,
            out bool built)
        {
            membership = null!;
            built = false;
            if (!_cache.TryGetValue(subquery, out SelectExecutionResult? cached)
                || !ReferenceEquals(cached, result))
            {
                return false;
            }
            if (_membershipCache.TryGetValue(subquery, out membership!))
                return true;

            membership = SubqueryMembership.Create(result);
            _membershipCache.Add(subquery, membership);
            built = true;
            return true;
        }

        public void RecordExecution() => _metrics?.RecordSubqueryExecution();

        public void RecordCacheHit() => _metrics?.RecordSubqueryCacheHit();

        /// <summary>转发一次 EXISTS 快速路径的执行证据。</summary>
        public void RecordExistsFastPath(
            TableExistsAccessPlan plan,
            int candidateRows,
            int examinedRows,
            bool earlyExit)
        {
            _metrics?.RecordExistsFastPath(plan, examinedRows, earlyExit);
            SqlExecutionTelemetry.RecordAccessPath(plan.AccessPath, plan.IndexName, plan.FallbackReason);
            SqlExecutionTelemetry.RecordCandidateRows(candidateRows);
            SqlExecutionTelemetry.RecordExaminedRows(examinedRows);
        }

        /// <summary>转发一次 EXISTS 完整关系路径回退原因。</summary>
        public void RecordExistsFallback(string reason, bool hasResidualPredicate)
        {
            _metrics?.RecordExistsFallback(reason, hasResidualPredicate);
            SqlExecutionTelemetry.RecordAccessPath("relational_fallback", fallbackReason: reason);
        }

        /// <summary>记录一次关系输入谓词、投影或 LIMIT 下推的执行证据。</summary>
        public void RecordRelationInput(
            RelationInputPlan plan,
            int sourceColumns,
            int projectedColumns,
            long candidateRows,
            long retainedRows)
            => _metrics?.RecordRelationInput(
                plan.Predicate is not null,
                plan.RowLimit is not null && !plan.IsDeclarationOnly,
                sourceColumns,
                projectedColumns,
                candidateRows,
                retainedRows);

        /// <summary>记录一次 Hash Join 的实际 build/probe 证据。</summary>
        public void RecordHashJoin(
            RelationalHashBuildSide buildSide,
            RelationalJoinInputEstimate buildEstimate,
            long actualBuildRows,
            long actualProbeRows)
            => _metrics?.RecordHashJoin(buildSide, buildEstimate, actualBuildRows, actualProbeRows);

        /// <summary>记录一次非 Hash JOIN 物理算子的实际执行证据。</summary>
        public void RecordJoinOperator(
            string operatorName,
            string? indexName,
            long probeRows,
            long lookupCount,
            long candidateRows)
            => _metrics?.RecordJoinOperator(
                operatorName,
                indexName,
                probeRows,
                lookupCount,
                candidateRows);

        /// <summary>记录一次非相关 IN/NOT IN 集合连接探测。</summary>
        public void RecordMembershipJoin(bool negated, bool built, int buildRows)
            => _metrics?.RecordMembershipJoin(negated, built, buildRows);

        /// <summary>记录有限 join-order 枚举结果。</summary>
        public void RecordJoinOrder(JoinOrderPlan plan, IReadOnlyList<Relation> sources)
        {
            if (_metrics is null)
                return;
            string order = string.Join(
                ",",
                plan.SourceOrder.Select(index => sources[index].TableInput?.Alias ?? $"source_{index}"));
            _metrics.RecordJoinOrder(order, plan.CandidateCount, plan.Reordered, plan.FallbackReason);
        }
    }

    private sealed record SubqueryMembership(HashSet<JoinValueKey> Values, bool HasNull)
    {
        public static SubqueryMembership Create(SelectExecutionResult result)
        {
            var values = new HashSet<JoinValueKey>();
            bool hasNull = false;
            foreach (IReadOnlyList<object?> row in result.Rows)
            {
                if (row.Count != 1)
                    throw new InvalidOperationException("IN 子查询必须只返回一列。");
                if (row[0] is null)
                {
                    hasNull = true;
                    continue;
                }
                values.Add(new JoinValueKey(row[0]!));
            }
            return new SubqueryMembership(values, hasNull);
        }

        public bool Contains(object value) => Values.Contains(new JoinValueKey(value));
    }

    public static bool NeedsRelationalPath(SelectStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        return statement.FromSubquery is not null
            || statement.JoinClauses.Count != 0
            || statement.GroupBy.Count != 0
            || statement.Having is not null
            || statement.Where is not null && ContainsRelationalStatistics(statement.Where)
            || ContainsAggregate(statement.Projections)
            || ContainsWindow(statement.Projections)
            || statement.OrderByList.Any(static order =>
                ContainsRelationalStatistics(order.Expression)
                || order.Expression is FunctionCallExpression { IsStar: false, IsDistinct: false, Over: null } function
                && function.Name.Equals("date_trunc", StringComparison.OrdinalIgnoreCase)
                && FunctionRegistry.GetFunctionKind(function.Name) == FunctionKind.Scalar
                && UserFunctionRegistry.Current?.TryGetScalar(function.Name, out _) != true)
            || ContainsSubquery(statement);
    }

    /// <summary>供 EXPLAIN 判断当前关系查询是否包含阻塞聚合边界。</summary>
    internal static bool ContainsAggregateForExplain(SelectStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        return ContainsAggregate(statement.Projections)
            || statement.OrderByList.Any(order => ContainsRelationalStatistics(order.Expression));
    }

    /// <summary>为关系 JOIN 生成与运行时共用的物理算子和 Hash build side 计划。</summary>
    internal static RelationalJoinPipelinePlan ExplainJoinOperators(
        Tsdb tsdb,
        SelectStatement statement)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(statement);

        if (statement.JoinClauses.Count == 0)
        {
            return new RelationalJoinPipelinePlan(
                [],
                statement.TableAlias ?? statement.Measurement,
                0,
                JoinOrderReordered: false,
                JoinOrderFallbackReason: null);
        }

        RelationInputPushdownPlan inputPushdown = PlanRelationInputs(tsdb, statement, outerScope: null);
        var sources = new Relation[statement.JoinClauses.Count + 1];
        if (!TryCreateExplainRelation(
                tsdb,
                statement.Measurement,
                statement.TableAlias ?? statement.Measurement,
                statement.FromSubquery,
                inputPushdown.From,
                out sources[0]))
        {
            return BuildExplainFallbackPipeline(
                statement,
                "left_input_requires_runtime_materialization");
        }

        for (int joinIndex = 0; joinIndex < statement.JoinClauses.Count; joinIndex++)
        {
            JoinClause join = statement.JoinClauses[joinIndex];
            if (join.ValuesRows is not null || !TryCreateExplainRelation(
                    tsdb,
                    join.TableName,
                    join.Alias,
                    join.Subquery,
                    inputPushdown.Joins[joinIndex],
                    out sources[joinIndex + 1]))
            {
                return BuildExplainFallbackPipeline(
                    statement,
                    "right_input_requires_runtime_materialization");
            }
        }

        JoinOrderPlan joinOrder = PlanJoinOrder(statement, sources);
        IReadOnlyList<int> sourceOrder = joinOrder.SourceOrder;
        IReadOnlyList<SqlExpression> predicates = joinOrder.StepPredicates;
        bool declaredOrderFallback = joinOrder.FallbackReason is not null;
        var plans = new List<RelationalJoinOperatorPlan>(statement.JoinClauses.Count);
        Relation relation = sources[sourceOrder[0]];
        for (int step = 1; step < sourceOrder.Count; step++)
        {
            int sourceIndex = declaredOrderFallback ? step : sourceOrder[step];
            Relation right = sources[sourceIndex];
            JoinKind kind = declaredOrderFallback
                ? statement.JoinClauses[step - 1].Kind
                : JoinKind.Inner;
            SqlExpression predicate = declaredOrderFallback
                ? statement.JoinClauses[step - 1].On
                : predicates[step - 1];
            if (kind is JoinKind.Right or JoinKind.Full or JoinKind.Cross)
            {
                plans.Add(CreateNestedLoopPlan(
                    step,
                    kind,
                    relation.Estimate,
                    right.Estimate,
                    "outer_or_cross_join_requires_declared_order"));
            }
            else if (TryPlanHashJoin(relation, right, predicate, out List<JoinKeyPair> explainKeys, out _))
            {
                JoinExecutionPlan executionPlan = ChooseJoinExecutionPlan(
                    relation,
                    right,
                    explainKeys,
                    kind);
                plans.Add(CreateJoinOperatorPlan(
                    step,
                    kind,
                    executionPlan,
                    relation.Estimate,
                    right.Estimate));
            }
            else
            {
                plans.Add(CreateNestedLoopPlan(
                    step,
                    kind,
                    relation.Estimate,
                    right.Estimate,
                    "hash_key_not_proven"));
            }

            relation = new Relation(
                relation.Columns.Concat(right.Columns).ToArray(),
                [],
                RelationalJoinCostPlanner.Combine(kind, relation.Estimate, right.Estimate));
        }

        string order = string.Join(
            ",",
            sourceOrder.Select(index => sources[index].TableInput!.Alias));
        return new RelationalJoinPipelinePlan(
            plans,
            order,
            joinOrder.CandidateCount,
            joinOrder.Reordered,
            joinOrder.FallbackReason);
    }

    private static RelationalJoinPipelinePlan BuildExplainFallbackPipeline(
        SelectStatement statement,
        string fallbackReason)
        => new(
            BuildExplainFallbackPlans(statement.JoinClauses, fallbackReason),
            string.Join(
                ",",
                new[] { statement.TableAlias ?? statement.Measurement }
                    .Concat(statement.JoinClauses.Select(static join => join.Alias))),
            0,
            JoinOrderReordered: false,
            fallbackReason);

    private static bool TryCreateExplainRelation(
        Tsdb tsdb,
        string sourceName,
        string alias,
        SelectStatement? subquery,
        RelationInputPlan inputPlan,
        out Relation relation)
    {
        relation = null!;
        if (subquery is not null || tsdb.Tables.Catalog.TryGet(sourceName) is not { } schema)
            return false;

        TableColumn[] selectedColumns = SelectInputColumns(schema, inputPlan.RequiredColumns);
        var columns = new RelColumn[selectedColumns.Length];
        for (int index = 0; index < selectedColumns.Length; index++)
        {
            TableColumn column = selectedColumns[index];
            columns[index] = new RelColumn(alias, column.Name, column.Name, column.DataType) { Info = SelectColumnInfo.FromColumn(column) };
        }

        relation = new Relation(
            columns,
            [],
            EstimateTableInput(tsdb.Tables.Open(schema.ObjectName), schema, selectedColumns, inputPlan),
            new TableRelationInput(
                tsdb.Tables.Open(schema.ObjectName),
                schema,
                alias,
                selectedColumns,
                inputPlan));
        return true;
    }

    private static IReadOnlyList<RelationalJoinOperatorPlan> BuildExplainFallbackPlans(
        IReadOnlyList<JoinClause> joins,
        string fallbackReason)
    {
        var plans = new RelationalJoinOperatorPlan[joins.Count];
        var unknown = new RelationalJoinInputEstimate(long.MaxValue, 1);
        for (int index = 0; index < plans.Length; index++)
            plans[index] = CreateRuntimeJoinPlan(index + 1, joins[index].Kind, unknown, unknown, fallbackReason);
        return plans;
    }

    private static RelationalJoinOperatorPlan CreateHashJoinPlan(
        int ordinal,
        JoinKind kind,
        RelationalHashBuildSide buildSide,
        RelationalJoinInputEstimate left,
        RelationalJoinInputEstimate right)
        => buildSide == RelationalHashBuildSide.Left
            ? new RelationalJoinOperatorPlan(
                ordinal,
                "hash_join",
                buildSide,
                left,
                right,
                RelationalJoinCostPlanner.Combine(kind, left, right))
            : new RelationalJoinOperatorPlan(
                ordinal,
                "hash_join",
                buildSide,
                right,
                left,
                RelationalJoinCostPlanner.Combine(kind, left, right));

    private static RelationalJoinOperatorPlan CreateJoinOperatorPlan(
        int ordinal,
        JoinKind kind,
        JoinExecutionPlan executionPlan,
        RelationalJoinInputEstimate left,
        RelationalJoinInputEstimate right)
        => executionPlan.Operator switch
        {
            RelationalJoinOperator.IndexNestedLoop => new RelationalJoinOperatorPlan(
                ordinal,
                "index_nested_loop",
                RelationalHashBuildSide.Right,
                right,
                left,
                RelationalJoinCostPlanner.Combine(kind, left, right),
                IndexName: executionPlan.IndexNestedLoop!.IndexName),
            RelationalJoinOperator.Merge => new RelationalJoinOperatorPlan(
                ordinal,
                "merge_join",
                executionPlan.HashBuildSide,
                executionPlan.HashBuildSide == RelationalHashBuildSide.Left ? left : right,
                executionPlan.HashBuildSide == RelationalHashBuildSide.Left ? right : left,
                RelationalJoinCostPlanner.Combine(kind, left, right),
                IndexName: $"{executionPlan.Merge!.Left.IndexName},{executionPlan.Merge.Right.IndexName}"),
            _ => CreateHashJoinPlan(
                ordinal,
                kind,
                executionPlan.HashBuildSide,
                left,
                right),
        };

    private static RelationalJoinOperatorPlan CreateNestedLoopPlan(
        int ordinal,
        JoinKind kind,
        RelationalJoinInputEstimate left,
        RelationalJoinInputEstimate right,
        string fallbackReason)
        => new(
            ordinal,
            "nested_loop",
            RelationalHashBuildSide.Right,
            right,
            left,
            RelationalJoinCostPlanner.Combine(kind, left, right),
            fallbackReason);

    private static RelationalJoinOperatorPlan CreateRuntimeJoinPlan(
        int ordinal,
        JoinKind kind,
        RelationalJoinInputEstimate left,
        RelationalJoinInputEstimate right,
        string fallbackReason)
        => new(
            ordinal,
            "runtime_join",
            RelationalHashBuildSide.Right,
            right,
            left,
            RelationalJoinCostPlanner.Combine(kind, left, right),
            fallbackReason);

    /// <summary>
    /// 为独立的单表 EXISTS 生成与运行时快速路径共用的访问计划描述，不执行业务数据扫描。
    /// </summary>
    /// <param name="tsdb">目标数据库。</param>
    /// <param name="subquery">EXISTS 内层 SELECT。</param>
    /// <returns>访问路径、索引、残余谓词和回退原因。</returns>
    internal static RelationalExistsExplainPlan ExplainExists(Tsdb tsdb, SelectStatement subquery)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(subquery);

        if (!TryGetSingleTableExistsSchema(tsdb, subquery, out var schema, out string fallbackReason))
            return BuildExistsFallbackPlan(tsdb, subquery, fallbackReason);
        if (!TryBindExistsWhere(
            subquery.Where,
            schema,
            subquery.TableAlias ?? subquery.Measurement,
            outerScope: null,
            out var boundWhere))
        {
            return BuildExistsFallbackPlan(tsdb, subquery, "correlated_value_requires_runtime_binding");
        }

        TableStore store = tsdb.Tables.Open(schema.ObjectName);
        var access = TableSqlExecutor.PlanExistsAccessForExplain(store, schema, boundWhere);
        long tableRows = EstimateExistsTableRows(tsdb, schema);
        TableAccessCostEstimate? costEstimate = access.UsesPrimaryKey
            ? new TableAccessCostEstimate(
                "primary_key", "primary", 1, 1, 0, 1,
                "catalog", null, null, "primary_key rows<=1", null, null)
            : access.InPlan is { } inPlan
                ? new TableAccessCostEstimate(
                    access.AccessPath,
                    access.IndexName,
                    Math.Min(tableRows, inPlan.LookupKeys.Count),
                    Math.Max(1, Math.Min(tableRows, inPlan.LookupKeys.Count)),
                    0,
                    Math.Max(1, Math.Min(tableRows, inPlan.LookupKeys.Count)),
                    "catalog",
                    null,
                    null,
                    $"{access.AccessPath} rows<={Math.Min(tableRows, inPlan.LookupKeys.Count)}",
                    access.FallbackReason,
                    null)
                : TableCostPlanner.Estimate(
                    store,
                    schema,
                    boundWhere,
                    allowAutomaticRefresh: false);
        long estimatedRows = EstimateExistsCandidateRows(store, schema, access, tableRows);
        return new RelationalExistsExplainPlan(
            Measurement: schema.Name,
            AccessPath: access.AccessPath,
            IndexName: access.IndexName,
            EstimatedCandidateRows: estimatedRows,
            EarlyExit: true,
            HasResidualPredicate: access.HasResidualPredicate,
            FallbackReason: access.FallbackReason,
            EstimatedRowWidth: costEstimate?.EstimatedRowWidth,
            EstimatedLogicalReads: costEstimate?.EstimatedLogicalReads,
            EstimatedCost: costEstimate?.EstimatedCost,
            EstimateSource: costEstimate?.EstimateSource,
            StatisticsSequence: costEstimate?.StatisticsSequence,
            StatisticsFreshnessMilliseconds: costEstimate?.StatisticsFreshnessMilliseconds,
            CandidatePlans: costEstimate?.CandidatePlans);
    }

    /// <summary>使用新鲜统计估算 EXISTS 残余复检候选；统计不可用时保持稳定上界。</summary>
    private static long EstimateExistsCandidateRows(
        TableStore store,
        TableSchema schema,
        TableExistsAccessPlan access,
        long tableRows)
    {
        if (tableRows == 0)
            return 0;
        if (access.PredicateCovered
            || access.UsesPrimaryKey
            || access.IndexPlan is { Index.IsUnique: true, IsFullEquality: true })
        {
            return 1;
        }

        if (access.InPlan is { } inPlan)
            return Math.Min(tableRows, inPlan.LookupKeys.Count);

        TableStatisticsState state = store.GetStatisticsState();
        if (access.IndexPlan is { } indexPlan
            && state is { Statistics: { } statistics, IsStale: false })
        {
            return TableCostPlanner.EstimateIndexRows(tableRows, schema, indexPlan, statistics);
        }

        return tableRows;
    }

    /// <summary>
    /// 估算当前事务可见的表行数；只叠加已规范化写集的净行数变化，不读取业务行。
    /// </summary>
    private static long EstimateExistsTableRows(Tsdb tsdb, TableSchema schema)
    {
        long rows = tsdb.Tables.Open(schema.ObjectName).RowCount;
        if (SqlTransactionContext.Current is not { } transaction
            || !transaction.TryGetBufferedMutations(schema, out var mutations))
        {
            return rows;
        }

        foreach (var mutation in mutations)
        {
            if (mutation.PrimaryKeyValues is null && mutation.NewValues is not null)
                rows++;
            else if (mutation.PrimaryKeyValues is not null && mutation.NewValues is null)
                rows--;
        }

        return Math.Max(0, rows);
    }

    /// <summary>
    /// 构造完整关系执行器回退计划，明确该路径会先物化关系输入。
    /// </summary>
    private static RelationalExistsExplainPlan BuildExistsFallbackPlan(
        Tsdb tsdb,
        SelectStatement subquery,
        string fallbackReason)
    {
        var schema = tsdb.Tables.Catalog.TryGet(subquery.Measurement);
        long estimatedRows = schema is null ? 0 : EstimateExistsTableRows(tsdb, schema);
        return new RelationalExistsExplainPlan(
            Measurement: subquery.Measurement,
            AccessPath: "relational_fallback",
            IndexName: null,
            EstimatedCandidateRows: estimatedRows,
            EarlyExit: false,
            HasResidualPredicate: subquery.Where is not null,
            FallbackReason: fallbackReason);
    }

    private sealed record RelationInputDescriptor(string Alias, TableSchema Schema);

    private sealed record RelationInputPlan(
        SqlExpression? Predicate,
        IReadOnlySet<string>? RequiredColumns,
        int? RowLimit)
    {
        /// <summary>仅用于声明绑定，不计为实际 LIMIT 下推的零行计划。</summary>
        public bool IsDeclarationOnly { get; init; }

        public static RelationInputPlan Disabled { get; } = new(null, null, null);
    }

    private sealed record RelationInputPushdownPlan(
        RelationInputPlan From,
        IReadOnlyList<RelationInputPlan> Joins)
    {
        public static RelationInputPushdownPlan Disabled(int joinCount)
        {
            var joins = new RelationInputPlan[joinCount];
            Array.Fill(joins, RelationInputPlan.Disabled);
            return new RelationInputPushdownPlan(RelationInputPlan.Disabled, joins);
        }
    }

    private static RelationInputPushdownPlan PlanRelationInputs(
        Tsdb tsdb,
        SelectStatement statement,
        RelationalScope? outerScope)
    {
        if (statement.JoinClauses.Count == 0 || outerScope is not null)
            return RelationInputPushdownPlan.Disabled(statement.JoinClauses.Count);

        var inputs = new List<RelationInputDescriptor>(statement.JoinClauses.Count + 1);
        if (!TryCreateInputDescriptor(
                tsdb,
                statement.Measurement,
                statement.TableAlias ?? statement.Measurement,
                statement.FromSubquery,
                out var from))
        {
            return RelationInputPushdownPlan.Disabled(statement.JoinClauses.Count);
        }
        inputs.Add(from);

        foreach (var join in statement.JoinClauses)
        {
            if (join.ValuesRows is not null
                || !TryCreateInputDescriptor(tsdb, join.TableName, join.Alias, join.Subquery, out var input))
                return RelationInputPushdownPlan.Disabled(statement.JoinClauses.Count);
            inputs.Add(input);
        }

        if (HasDuplicateInputAlias(inputs))
        {
            return RelationInputPushdownPlan.Disabled(statement.JoinClauses.Count);
        }

        bool hasSubquery = ContainsSubquery(statement);
        var pushedPredicates = new List<SqlExpression>[inputs.Count];
        for (int i = 0; i < pushedPredicates.Length; i++)
            pushedPredicates[i] = [];

        if (!hasSubquery && statement.Where is not null && HasOnlyInnerJoins(statement.JoinClauses))
        {
            foreach (var conjunct in FlattenAndExpr(statement.Where))
            {
                if (TryResolveExpressionInput(conjunct, inputs, out int inputIndex, out var normalized))
                    pushedPredicates[inputIndex].Add(normalized);
            }
        }

        var requiredColumns = new HashSet<string>[inputs.Count];
        for (int i = 0; i < requiredColumns.Length; i++)
            requiredColumns[i] = new HashSet<string>(StringComparer.Ordinal);

        bool projectionPushdown = !hasSubquery
            && !HasStarProjection(statement.Projections)
            && TryCollectRequiredColumns(statement, inputs, requiredColumns);

        int? fromLimit = TryGetSafeFromInputLimit(statement, hasSubquery);
        var plans = new RelationInputPlan[inputs.Count];
        for (int i = 0; i < inputs.Count; i++)
        {
            plans[i] = new RelationInputPlan(
                CombineConjuncts(pushedPredicates[i]),
                projectionPushdown ? requiredColumns[i] : null,
                i == 0 ? fromLimit : null);
        }

        return new RelationInputPushdownPlan(plans[0], plans[1..]);
    }

    private static bool HasDuplicateInputAlias(IReadOnlyList<RelationInputDescriptor> inputs)
    {
        for (int i = 0; i < inputs.Count; i++)
        {
            for (int j = i + 1; j < inputs.Count; j++)
            {
                if (NameEquals(inputs[i].Alias, inputs[j].Alias))
                    return true;
            }
        }
        return false;
    }

    private static bool HasOnlyInnerJoins(IReadOnlyList<JoinClause> joins)
    {
        foreach (var join in joins)
        {
            if (join.Kind != JoinKind.Inner)
                return false;
        }
        return true;
    }

    private static bool HasStarProjection(IReadOnlyList<SelectItem> projections)
    {
        foreach (var projection in projections)
        {
            if (projection.Expression is StarExpression)
                return true;
        }
        return false;
    }

    private static bool TryCreateInputDescriptor(
        Tsdb tsdb,
        string sourceName,
        string alias,
        SelectStatement? subquery,
        out RelationInputDescriptor descriptor)
    {
        descriptor = null!;
        if (subquery is not null)
            return false;

        var schema = tsdb.Tables.Catalog.TryGet(sourceName);
        if (schema is null)
            return false;

        descriptor = new RelationInputDescriptor(alias, schema);
        return true;
    }

    private static bool TryResolveExpressionInput(
        SqlExpression expression,
        IReadOnlyList<RelationInputDescriptor> inputs,
        out int inputIndex,
        out SqlExpression normalized)
    {
        inputIndex = -1;
        normalized = expression;
        if (ContainsFunctionCall(expression))
            return false;

        bool foundIdentifier = false;
        foreach (var identifier in EnumerateLocalIdentifiers(expression))
        {
            if (!TryResolveIdentifierInput(identifier, inputs, out int resolved))
                return false;
            if (foundIdentifier && inputIndex != resolved)
                return false;
            foundIdentifier = true;
            inputIndex = resolved;
        }
        if (!foundIdentifier)
            return false;

        normalized = NormalizeInputExpression(expression, inputs[inputIndex]);
        return true;
    }

    private static bool ContainsFunctionCall(SqlExpression expression)
    {
        switch (expression)
        {
            case FunctionCallExpression:
                return true;
            case CastExpression cast:
                return ContainsFunctionCall(cast.Operand);
            case UnaryExpression unary:
                return ContainsFunctionCall(unary.Operand);
            case BinaryExpression binary:
                return ContainsFunctionCall(binary.Left) || ContainsFunctionCall(binary.Right);
            case IsNullExpression isNull:
                return ContainsFunctionCall(isNull.Operand);
            case InExpression inExpression:
                if (ContainsFunctionCall(inExpression.Value))
                    return true;
                foreach (var value in inExpression.Values)
                {
                    if (ContainsFunctionCall(value))
                        return true;
                }
                return false;
            case CaseExpression caseExpression:
                foreach (var clause in caseExpression.WhenClauses)
                {
                    if (ContainsFunctionCall(clause.Condition)
                        || ContainsFunctionCall(clause.Result))
                    {
                        return true;
                    }
                }
                return caseExpression.Else is not null
                    && ContainsFunctionCall(caseExpression.Else);
            case NamedArgumentExpression named:
                return ContainsFunctionCall(named.Value);
            default:
                return false;
        }
    }

    private static bool TryCollectRequiredColumns(
        SelectStatement statement,
        IReadOnlyList<RelationInputDescriptor> inputs,
        IReadOnlyList<HashSet<string>> requiredColumns)
    {
        foreach (var expression in EnumerateRelationExpressions(statement))
        {
            foreach (var identifier in EnumerateLocalIdentifiers(expression))
            {
                if (!TryResolveIdentifierInput(identifier, inputs, out int inputIndex))
                    return false;
                requiredColumns[inputIndex].Add(identifier.Name);
            }
        }
        return true;
    }

    private static IEnumerable<SqlExpression> EnumerateRelationExpressions(SelectStatement statement)
    {
        foreach (var projection in statement.Projections)
            yield return projection.Expression;
        if (statement.Where is not null)
            yield return statement.Where;
        foreach (var groupBy in statement.GroupBy)
            yield return groupBy;
        if (statement.Having is not null)
            yield return statement.Having;
        foreach (var orderBy in statement.OrderByList)
            yield return orderBy.Expression;
        foreach (var join in statement.JoinClauses)
            yield return join.On;
    }

    private static IEnumerable<IdentifierExpression> EnumerateLocalIdentifiers(SqlExpression expression)
    {
        switch (expression)
        {
            case IdentifierExpression identifier:
                yield return identifier;
                yield break;
            case CastExpression cast:
                foreach (var identifier in EnumerateLocalIdentifiers(cast.Operand))
                    yield return identifier;
                yield break;
            case UnaryExpression unary:
                foreach (var identifier in EnumerateLocalIdentifiers(unary.Operand))
                    yield return identifier;
                yield break;
            case BinaryExpression binary:
                foreach (var identifier in EnumerateLocalIdentifiers(binary.Left))
                    yield return identifier;
                foreach (var identifier in EnumerateLocalIdentifiers(binary.Right))
                    yield return identifier;
                yield break;
            case IsNullExpression isNull:
                foreach (var identifier in EnumerateLocalIdentifiers(isNull.Operand))
                    yield return identifier;
                yield break;
            case InExpression inExpression:
                foreach (var identifier in EnumerateLocalIdentifiers(inExpression.Value))
                    yield return identifier;
                foreach (var value in inExpression.Values)
                    foreach (var identifier in EnumerateLocalIdentifiers(value))
                        yield return identifier;
                yield break;
            case CaseExpression caseExpression:
                foreach (var clause in caseExpression.WhenClauses)
                {
                    foreach (var identifier in EnumerateLocalIdentifiers(clause.Condition))
                        yield return identifier;
                    foreach (var identifier in EnumerateLocalIdentifiers(clause.Result))
                        yield return identifier;
                }
                if (caseExpression.Else is not null)
                    foreach (var identifier in EnumerateLocalIdentifiers(caseExpression.Else))
                        yield return identifier;
                yield break;
            case FunctionCallExpression function:
                foreach (var argument in function.Arguments)
                    foreach (var identifier in EnumerateLocalIdentifiers(argument))
                        yield return identifier;
                yield break;
            case NamedArgumentExpression named:
                foreach (var identifier in EnumerateLocalIdentifiers(named.Value))
                    yield return identifier;
                yield break;
            case SubqueryExpression or ExistsExpression:
                yield break;
        }
    }

    private static bool TryResolveIdentifierInput(
        IdentifierExpression identifier,
        IReadOnlyList<RelationInputDescriptor> inputs,
        out int inputIndex)
    {
        inputIndex = -1;
        int matches = 0;
        for (int i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            if (identifier.Qualifier is not null
                && !IdentifierQualifierEquals(input.Alias, identifier))
            {
                continue;
            }
            if (!TryGetCanonicalColumn(input.Schema, identifier.Name, out _))
                continue;

            inputIndex = i;
            matches++;
            if (matches > 1)
                return false;
        }
        return matches == 1;
    }

    private static bool TryGetCanonicalColumn(
        TableSchema schema,
        string name,
        out TableColumn column)
    {
        column = null!;
        int matches = 0;
        foreach (var candidate in schema.Columns)
        {
            if (!NameEquals(candidate.Name, name))
                continue;
            column = candidate;
            matches++;
            if (matches > 1)
                return false;
        }
        return matches == 1;
    }

    private static SqlExpression NormalizeInputExpression(
        SqlExpression expression,
        RelationInputDescriptor input)
        => expression switch
        {
            IdentifierExpression identifier => identifier with
            {
                Name = GetCanonicalColumn(input.Schema, identifier.Name).Name,
                Qualifier = input.Schema.Name,
                IsNameBound = true,
            },
            UnaryExpression unary => unary with
            {
                Operand = NormalizeInputExpression(unary.Operand, input),
            },
            CastExpression cast => cast with
            {
                Operand = NormalizeInputExpression(cast.Operand, input),
            },
            BinaryExpression binary => binary with
            {
                Left = NormalizeInputExpression(binary.Left, input),
                Right = NormalizeInputExpression(binary.Right, input),
            },
            IsNullExpression isNull => isNull with
            {
                Operand = NormalizeInputExpression(isNull.Operand, input),
            },
            InExpression inExpression => inExpression with
            {
                Value = NormalizeInputExpression(inExpression.Value, input),
                Values = NormalizeInputExpressions(inExpression.Values, input),
            },
            CaseExpression caseExpression => caseExpression with
            {
                WhenClauses = NormalizeCaseClauses(caseExpression.WhenClauses, input),
                Else = caseExpression.Else is null
                    ? null
                    : NormalizeInputExpression(caseExpression.Else, input),
            },
            FunctionCallExpression function => function with
            {
                Arguments = NormalizeInputExpressions(function.Arguments, input),
            },
            NamedArgumentExpression named => named with
            {
                Value = NormalizeInputExpression(named.Value, input),
            },
            _ => expression,
        };

    private static TableColumn GetCanonicalColumn(TableSchema schema, string name)
        => TryGetCanonicalColumn(schema, name, out var column)
            ? column
            : throw new InvalidOperationException($"关系输入列 '{name}' 的绑定不再唯一。");

    private static SqlExpression[] NormalizeInputExpressions(
        IReadOnlyList<SqlExpression> expressions,
        RelationInputDescriptor input)
    {
        var normalized = new SqlExpression[expressions.Count];
        for (int i = 0; i < expressions.Count; i++)
            normalized[i] = NormalizeInputExpression(expressions[i], input);
        return normalized;
    }

    private static CaseWhenClause[] NormalizeCaseClauses(
        IReadOnlyList<CaseWhenClause> clauses,
        RelationInputDescriptor input)
    {
        var normalized = new CaseWhenClause[clauses.Count];
        for (int i = 0; i < clauses.Count; i++)
        {
            normalized[i] = clauses[i] with
            {
                Condition = NormalizeInputExpression(clauses[i].Condition, input),
                Result = NormalizeInputExpression(clauses[i].Result, input),
            };
        }
        return normalized;
    }

    private static SqlExpression? CombineConjuncts(IReadOnlyList<SqlExpression> conjuncts)
    {
        if (conjuncts.Count == 0)
            return null;

        SqlExpression combined = conjuncts[0];
        for (int i = 1; i < conjuncts.Count; i++)
            combined = new BinaryExpression(SqlBinaryOperator.And, combined, conjuncts[i]);
        return combined;
    }

    private static int? TryGetSafeFromInputLimit(SelectStatement statement, bool hasSubquery)
    {
        if (hasSubquery
            || statement.Pagination?.Fetch is not long fetch
            || statement.OrderByList.Count != 0
            || statement.Distinct
            || statement.Where is not null
            || statement.GroupBy.Count != 0
            || statement.Having is not null
            || ContainsAggregate(statement.Projections)
            || !HasOnlyLeftJoins(statement.JoinClauses))
        {
            return null;
        }

        try
        {
            return checked((int)(statement.Pagination.Offset + fetch));
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static bool HasOnlyLeftJoins(IReadOnlyList<JoinClause> joins)
    {
        foreach (var join in joins)
        {
            if (join.Kind != JoinKind.Left)
                return false;
        }
        return true;
    }

    private const int MaxJoinOrderInputs = 6;

    private sealed record JoinOrderPlan(
        IReadOnlyList<int> SourceOrder,
        IReadOnlyList<SqlExpression> StepPredicates,
        int CandidateCount,
        bool Reordered,
        string? FallbackReason);

    private sealed class JoinPredicateEdge
    {
        public JoinPredicateEdge(int leftSource, int rightSource)
        {
            LeftSource = leftSource;
            RightSource = rightSource;
        }

        public int LeftSource { get; }

        public int RightSource { get; }

        public List<SqlExpression> Predicates { get; } = [];

        public bool HasEquality { get; set; }
    }

    private static bool TryLoadJoinOrderSources(
        Tsdb tsdb,
        SelectStatement statement,
        RelationInputPushdownPlan inputPushdown,
        SubqueryMemo memo,
        out Relation[] sources)
    {
        sources = [];
        if (statement.FromSubquery is not null
            || ResolveTable(tsdb, statement) is not { } fromSchema)
        {
            return false;
        }

        var loaded = new Relation[statement.JoinClauses.Count + 1];
        loaded[0] = LoadTable(
            tsdb,
            fromSchema,
            statement.TableAlias ?? statement.Measurement,
            inputPushdown.From,
            memo);
        for (int index = 0; index < statement.JoinClauses.Count; index++)
        {
            JoinClause join = statement.JoinClauses[index];
            if (join.ValuesRows is not null || join.Subquery is not null
                || ResolveTable(tsdb, join) is not { } schema)
            {
                return false;
            }
            loaded[index + 1] = LoadTable(
                tsdb,
                schema,
                join.Alias,
                inputPushdown.Joins[index],
                memo);
        }
        sources = loaded;
        return true;
    }

    private static JoinOrderPlan PlanJoinOrder(
        SelectStatement statement,
        IReadOnlyList<Relation> sources)
    {
        JoinOrderPlan Original(string? fallbackReason, int candidateCount = 0)
            => new(
                Enumerable.Range(0, sources.Count).ToArray(),
                statement.JoinClauses.Select(static join => join.On).ToArray(),
                candidateCount,
                Reordered: false,
                fallbackReason);

        if (sources.Count < 3)
            return Original(fallbackReason: null);
        if (!HasOnlyInnerJoins(statement.JoinClauses))
            return Original("outer_join_preserves_declared_order");
        if (sources.Count > MaxJoinOrderInputs)
            return Original("join_graph_exceeds_enumeration_limit");
        if (sources.Any(static source => source.TableInput is null))
            return Original("runtime_materialized_input_preserves_declared_order");
        if (sources.Any(static source => HasTransactionOverlay(source.TableInput!.Schema.Name)))
            return Original("transaction_overlay_preserves_declared_order");

        if (!TryBuildJoinPredicateEdges(statement, sources, out Dictionary<(int, int), JoinPredicateEdge>? edges))
            return Original("join_predicate_not_reorderable");

        int[] workingOrder = new int[sources.Count];
        bool[] used = new bool[sources.Count];
        int[]? bestOrder = null;
        double bestCost = double.MaxValue;
        int candidateCount = 0;

        void Search(int depth, Relation? current, double cost)
        {
            if (depth == sources.Count)
            {
                candidateCount++;
                if (cost < bestCost
                    || cost.Equals(bestCost) && IsLexicographicallyEarlier(workingOrder, bestOrder))
                {
                    bestCost = cost;
                    bestOrder = workingOrder.ToArray();
                }
                return;
            }

            for (int sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
            {
                if (used[sourceIndex])
                    continue;

                if (depth == 0)
                {
                    used[sourceIndex] = true;
                    workingOrder[0] = sourceIndex;
                    Search(1, sources[sourceIndex], sources[sourceIndex].Estimate.EstimatedBytes / 4096);
                    used[sourceIndex] = false;
                    continue;
                }

                SqlExpression? predicate = BuildJoinStepPredicate(sourceIndex, used, edges);
                if (predicate is null
                    || !TryPlanHashJoin(current!, sources[sourceIndex], predicate, out List<JoinKeyPair> keys, out _))
                {
                    continue;
                }

                JoinExecutionPlan executionPlan = ChooseJoinExecutionPlan(
                    current!,
                    sources[sourceIndex],
                    keys,
                    JoinKind.Inner);
                double stepCost = EstimateJoinExecutionCost(
                    current!,
                    sources[sourceIndex],
                    executionPlan);
                RelationalJoinInputEstimate outputEstimate = RelationalJoinCostPlanner.Combine(
                    JoinKind.Inner,
                    current!.Estimate,
                    sources[sourceIndex].Estimate);
                var next = new Relation(
                    current.Columns.Concat(sources[sourceIndex].Columns).ToArray(),
                    [],
                    outputEstimate);
                used[sourceIndex] = true;
                workingOrder[depth] = sourceIndex;
                Search(
                    depth + 1,
                    next,
                    cost + stepCost + outputEstimate.EstimatedBytes / 4096);
                used[sourceIndex] = false;
            }
        }

        Search(0, current: null, cost: 0);
        if (bestOrder is null)
            return Original("disconnected_join_graph_preserves_declared_order", candidateCount);

        var predicates = new SqlExpression[sources.Count - 1];
        Array.Clear(used);
        used[bestOrder[0]] = true;
        for (int step = 1; step < bestOrder.Length; step++)
        {
            predicates[step - 1] = BuildJoinStepPredicate(bestOrder[step], used, edges)
                ?? throw new InvalidOperationException("JOIN 顺序计划缺少连接谓词。");
            used[bestOrder[step]] = true;
        }

        bool reordered = false;
        for (int index = 0; index < bestOrder.Length; index++)
            reordered |= bestOrder[index] != index;
        return new JoinOrderPlan(bestOrder, predicates, candidateCount, reordered, FallbackReason: null);
    }

    private static bool TryBuildJoinPredicateEdges(
        SelectStatement statement,
        IReadOnlyList<Relation> sources,
        out Dictionary<(int, int), JoinPredicateEdge> edges)
    {
        edges = [];
        foreach (JoinClause join in statement.JoinClauses)
        {
            foreach (SqlExpression conjunct in FlattenAndExpr(join.On))
            {
                if (ContainsSubquery(conjunct) || ContainsFunctionCall(conjunct))
                    return false;

                var referenced = new HashSet<int>();
                foreach (IdentifierExpression identifier in EnumerateLocalIdentifiers(conjunct))
                {
                    if (!TryResolveIdentifierSource(sources, identifier, out int sourceIndex))
                        return false;
                    referenced.Add(sourceIndex);
                }
                if (referenced.Count != 2)
                    return false;

                int leftSource = referenced.Min();
                int rightSource = referenced.Max();
                if (!edges.TryGetValue((leftSource, rightSource), out JoinPredicateEdge? edge))
                {
                    edge = new JoinPredicateEdge(leftSource, rightSource);
                    edges.Add((leftSource, rightSource), edge);
                }
                edge.Predicates.Add(conjunct);
                edge.HasEquality |= IsCrossSourceEquality(conjunct, sources, leftSource, rightSource);
            }
        }
        return edges.Count > 0;
    }

    private static bool TryResolveIdentifierSource(
        IReadOnlyList<Relation> sources,
        IdentifierExpression identifier,
        out int sourceIndex)
    {
        sourceIndex = -1;
        int matches = 0;
        for (int index = 0; index < sources.Count; index++)
        {
            Relation source = sources[index];
            if (identifier.Qualifier is not null
                && !IdentifierQualifierEquals(source.TableInput!.Alias, identifier))
            {
                continue;
            }
            if (!source.Columns.Any(column => IdentifierNameEquals(column.Name, identifier)))
                continue;
            sourceIndex = index;
            matches++;
            if (matches > 1)
                return false;
        }
        return matches == 1;
    }

    private static bool IsCrossSourceEquality(
        SqlExpression expression,
        IReadOnlyList<Relation> sources,
        int expectedLeft,
        int expectedRight)
    {
        if (expression is not BinaryExpression
            {
                Operator: SqlBinaryOperator.Equal,
                Left: IdentifierExpression left,
                Right: IdentifierExpression right,
            }
            || !TryResolveIdentifierSource(sources, left, out int leftSource)
            || !TryResolveIdentifierSource(sources, right, out int rightSource))
        {
            return false;
        }
        return Math.Min(leftSource, rightSource) == expectedLeft
            && Math.Max(leftSource, rightSource) == expectedRight;
    }

    private static SqlExpression? BuildJoinStepPredicate(
        int sourceIndex,
        IReadOnlyList<bool> joined,
        IReadOnlyDictionary<(int, int), JoinPredicateEdge> edges)
    {
        var predicates = new List<SqlExpression>();
        bool hasEquality = false;
        for (int other = 0; other < joined.Count; other++)
        {
            if (!joined[other])
                continue;
            var key = (Math.Min(sourceIndex, other), Math.Max(sourceIndex, other));
            if (!edges.TryGetValue(key, out JoinPredicateEdge? edge))
                continue;
            predicates.AddRange(edge.Predicates);
            hasEquality |= edge.HasEquality;
        }
        return hasEquality ? CombineConjuncts(predicates) : null;
    }

    private static double EstimateJoinExecutionCost(
        Relation left,
        Relation right,
        JoinExecutionPlan plan)
        => plan.Operator switch
        {
            RelationalJoinOperator.IndexNestedLoop => RelationalJoinCostPlanner.EstimateIndexNestedLoopCost(
                left.Estimate,
                right.Estimate,
                plan.IndexNestedLoop!.IsUnique),
            RelationalJoinOperator.Merge => RelationalJoinCostPlanner.EstimateMergeJoinCost(
                new RelationalJoinInputEstimate(left.TableInput!.Store.RowCount, left.Estimate.RowWidth),
                new RelationalJoinInputEstimate(right.TableInput!.Store.RowCount, right.Estimate.RowWidth)),
            _ => RelationalJoinCostPlanner.EstimateHashJoinCost(
                left.Estimate,
                right.Estimate,
                plan.HashBuildSide),
        };

    private static bool IsLexicographicallyEarlier(IReadOnlyList<int> candidate, IReadOnlyList<int>? current)
    {
        if (current is null)
            return true;
        for (int index = 0; index < candidate.Count; index++)
        {
            if (candidate[index] == current[index])
                continue;
            return candidate[index] < current[index];
        }
        return false;
    }

    private static Relation RestoreDeclaredColumnOrder(
        Relation relation,
        IReadOnlyList<Relation> declaredSources)
    {
        RelColumn[] declaredColumns = declaredSources
            .SelectMany(static source => source.Columns)
            .ToArray();
        var mapping = new int[declaredColumns.Length];
        bool identity = true;
        for (int target = 0; target < declaredColumns.Length; target++)
        {
            int source = -1;
            for (int candidate = 0; candidate < relation.Columns.Count; candidate++)
            {
                if (ReferenceEquals(declaredColumns[target], relation.Columns[candidate]))
                {
                    source = candidate;
                    break;
                }
            }
            if (source < 0)
                throw new InvalidOperationException("JOIN 顺序恢复无法定位声明列。");
            mapping[target] = source;
            identity &= source == target;
        }
        if (identity)
            return relation;

        return new Relation(declaredColumns, ReorderRows(), relation.Estimate);

        IEnumerable<object?[]> ReorderRows()
        {
            foreach (object?[] row in relation.Rows)
            {
                var reordered = new object?[mapping.Length];
                for (int index = 0; index < mapping.Length; index++)
                    reordered[index] = row[mapping[index]];
                yield return reordered;
            }
        }
    }

    private static Relation LoadFrom(
        Tsdb tsdb,
        SelectStatement statement,
        RelationInputPlan plan,
        SubqueryMemo memo)
    {
        if (string.IsNullOrEmpty(statement.Measurement) && statement.FromSubquery is null)
            return new Relation(
                Array.Empty<RelColumn>(),
                [Array.Empty<object?>()],
                new RelationalJoinInputEstimate(1, 1));

        var alias = statement.TableAlias ?? statement.Measurement;
        if (statement.FromSubquery is not null)
            return LoadSubquery(tsdb, statement.FromSubquery, alias, plan.RowLimit == 0);

        if (RecursiveCteScope.Find(statement.Measurement) is { } recursiveSource)
            return LoadRecursiveSource(recursiveSource, alias);
        if (SonnetDB.Routines.TriggerTransitionTables.FindSchema(statement.Measurement) is { } transitionSchema)
            return LoadTransitionTable(statement.Measurement, alias, transitionSchema);
        var schema = statement.SourceQualifiedName is { } qualified
            ? tsdb.Tables.Catalog.Resolve(qualified.SchemaName, qualified.SchemaIsQuoted, qualified.Name, qualified.NameIsQuoted)
            : tsdb.Tables.Catalog.TryGet(statement.Measurement);
        if (schema is not null)
            return LoadTable(tsdb, schema, alias, plan, memo);
        if (tsdb.MaterializedViews.Catalog.TryGet(statement.Measurement) is not null)
            return LoadMaterializedView(tsdb.MaterializedViews, statement.Measurement, alias);
        throw new InvalidOperationException($"table/materialized view '{statement.Measurement}' 不存在。");
    }

    private static Relation LoadJoin(
        Tsdb tsdb,
        JoinClause join,
        RelationInputPlan plan,
        SubqueryMemo memo)
    {
        if (join.ValuesRows is not null)
            return LoadValues(tsdb, join, memo, schemaOnly: plan.RowLimit == 0);
        if (join.Subquery is not null)
            return LoadSubquery(tsdb, join.Subquery, join.Alias, schemaOnly: plan.RowLimit == 0, columnAliases: join.ColumnNames);

        if (RecursiveCteScope.Find(join.TableName) is { } recursiveSource)
            return LoadRecursiveSource(recursiveSource, join.Alias);
        if (SonnetDB.Routines.TriggerTransitionTables.FindSchema(join.TableName) is { } transitionSchema)
            return LoadTransitionTable(join.TableName, join.Alias, transitionSchema);
        var schema = join.TableQualifiedName is { } qualified
            ? tsdb.Tables.Catalog.Resolve(qualified.SchemaName, qualified.SchemaIsQuoted, qualified.Name, qualified.NameIsQuoted)
            : tsdb.Tables.Catalog.TryGet(join.TableName);
        if (schema is not null)
            return LoadTable(tsdb, schema, join.Alias, plan, memo);
        if (tsdb.MaterializedViews.Catalog.TryGet(join.TableName) is not null)
            return LoadMaterializedView(tsdb.MaterializedViews, join.TableName, join.Alias);
        throw new InvalidOperationException($"JOIN 右侧 table/materialized view '{join.TableName}' 不存在。");
    }

    private static Relation LoadTransitionTable(string name, string alias, TableSchema schema)
        => new(schema.Columns.Select(column => new RelColumn(alias, column.Name, column.Name, column.DataType) { Info = SelectColumnInfo.FromColumn(column) }).ToArray(),
            SonnetDB.Routines.TriggerTransitionTables.Read(name),
            new RelationalJoinInputEstimate(100_000, Math.Max(1, schema.Columns.Count * 32)));

    private static Relation LoadRecursiveSource(SelectExecutionResult source, string alias)
    {
        var columns = source.Columns.Select((name, ordinal) => FromResultColumn(source, ordinal, alias, name)).ToArray();
        return new Relation(
            columns,
            CloneRows(),
            new RelationalJoinInputEstimate(
                source.Rows.Count,
                RelationalJoinCostPlanner.EstimateUnknownRowWidth(columns.Length)));

        IEnumerable<object?[]> CloneRows()
        {
            foreach (IReadOnlyList<object?> row in source.Rows)
            {
                SqlRowRetentionBudget.Current?.Retain(row);
                yield return row.ToArray();
            }
        }
    }

    private static Relation LoadTable(
        Tsdb tsdb,
        TableSchema schema,
        string alias,
        RelationInputPlan plan,
        SubqueryMemo memo)
    {
        var selectedColumns = SelectInputColumns(schema, plan.RequiredColumns);
        var columns = new RelColumn[selectedColumns.Length];
        for (int i = 0; i < selectedColumns.Length; i++)
        {
            var column = selectedColumns[i];
            columns[i] = new RelColumn(alias, column.Name, column.Name, column.DataType) { Info = SelectColumnInfo.FromColumn(column) };
        }
        TableStore store = tsdb.Tables.Open(schema.ObjectName);
        RelationalJoinInputEstimate estimate = EstimateTableInput(store, schema, selectedColumns, plan);
        if (plan.RowLimit == 0)
        {
            memo.RecordRelationInput(
                plan,
                schema.Columns.Count,
                selectedColumns.Length,
                candidateRows: 0,
                retainedRows: 0);
            return new Relation(
                columns,
                [],
                estimate,
                new TableRelationInput(store, schema, alias, selectedColumns, plan));
        }
        // read-your-writes：叠加当前 ambient 轻事务对本表的缓冲写（#218）。
        IEnumerable<TableRow> candidates = TableSqlExecutor.EnumerateSelectCandidateRows(
            store,
            schema,
            plan.Predicate,
            plan.RequiredColumns);
        return new Relation(
            columns,
            ProjectRows(),
            estimate,
            new TableRelationInput(store, schema, alias, selectedColumns, plan));

        IEnumerable<object?[]> ProjectRows()
        {
            long candidateCount = 0;
            long retainedCount = 0;
            try
            {
                foreach (TableRow candidate in candidates)
                {
                    candidateCount++;
                    SqlExecutor.ThrowIfCancellationRequested();
                    if (!TableSqlExecutor.EvaluateWhere(plan.Predicate, schema, candidate.Values))
                        continue;

                    var row = new object?[selectedColumns.Length];
                    for (int i = 0; i < selectedColumns.Length; i++)
                        row[i] = candidate.Values[selectedColumns[i].Ordinal];
                    retainedCount++;
                    yield return row;
                    if (plan.RowLimit is int rowLimit && retainedCount >= rowLimit)
                        yield break;
                }
            }
            finally
            {
                memo.RecordRelationInput(
                    plan,
                    schema.Columns.Count,
                    selectedColumns.Length,
                    candidateCount,
                    retainedCount);
            }
        }
    }

    private static TableColumn[] SelectInputColumns(
        TableSchema schema,
        IReadOnlySet<string>? requiredColumns)
    {
        if (requiredColumns is null)
            return schema.Columns.ToArray();

        var selected = new TableColumn[requiredColumns.Count];
        int index = 0;
        foreach (var column in schema.Columns)
        {
            if (requiredColumns.Contains(column.Name))
                selected[index++] = column;
        }
        if (index != selected.Length)
            throw new InvalidOperationException("关系输入投影包含无法绑定的列。");
        return selected;
    }

    private static RelationalJoinInputEstimate EstimateTableInput(
        TableStore store,
        TableSchema schema,
        IReadOnlyList<TableColumn> selectedColumns,
        RelationInputPlan plan)
    {
        TableAccessCostEstimate cost = TableCostPlanner.Estimate(
            store,
            schema,
            plan.Predicate,
            allowAutomaticRefresh: false);
        TableExistsAccessPlan access = TableSqlExecutor.PlanExistsAccess(schema, plan.Predicate);
        long accessRows = access.UsesPrimaryKey
            ? Math.Min(1, cost.EstimatedRows)
            : cost.EstimatedRows;
        long rows = plan.RowLimit is int rowLimit
            ? Math.Min(accessRows, rowLimit)
            : accessRows;
        double width = RelationalJoinCostPlanner.EstimateProjectedRowWidth(
            schema.Columns,
            selectedColumns,
            cost.EstimatedRowWidth);
        return new RelationalJoinInputEstimate(rows, width);
    }

    private static Relation LoadMaterializedView(
        MaterializedViewManager manager,
        string name,
        string alias)
    {
        SelectExecutionResult snapshot = manager.ReadSnapshot(name);
        var columns = snapshot.Columns
            .Select((column, ordinal) => FromResultColumn(snapshot, ordinal, alias, column) with { Name = column })
            .ToArray();
        var rows = new List<object?[]>();
        foreach (IReadOnlyList<object?> row in snapshot.Rows)
        {
            SqlRowRetentionBudget.Current?.Retain(row);
            rows.Add(row.ToArray());
        }
        return new Relation(
            columns,
            rows,
            new RelationalJoinInputEstimate(
                rows.Count,
                RelationalJoinCostPlanner.EstimateUnknownRowWidth(columns.Length)));
    }

    private static Relation LoadValues(Tsdb tsdb, JoinClause join, SubqueryMemo memo, bool schemaOnly = false)
    {
        var source = join.ValuesRows!;
        if (source.Count is 0 or > 100_000 || join.ColumnNames.Count is 0 or > 4096
            || (long)source.Count * join.ColumnNames.Count > 1_000_000)
            throw new InvalidOperationException("派生 VALUES 超过行列或单元格上限。");
        if (join.ColumnNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != join.ColumnNames.Count)
            throw new InvalidOperationException("派生 VALUES 输出列名重复。");
        var types = new TableColumnType?[join.ColumnNames.Count];
        var mixed = new bool[types.Length];
        var rows = new List<object?[]>(schemaOnly ? 0 : source.Count);
        long retainedBytes = 0;
        foreach (var expressions in source)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            if (expressions.Count != types.Length)
                throw new InvalidOperationException("派生 VALUES 输出列数与行宽不一致。");
            var row = schemaOnly ? null : new object?[types.Length];
            for (int index = 0; index < types.Length; index++)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var expression = expressions[index];
                SqlProjectionExpressionEvaluator.Validate(expression, static _ => false, "派生 VALUES");
                object? value = null;
                if (row is not null)
                {
                    value = EvaluateScalar(tsdb, expression, Array.Empty<RelColumn>(), Array.Empty<object?>(), memo: memo);
                    row[index] = value;
                }
                var type = InferSelectColumnInfo(expression, Array.Empty<RelColumn>()).DataType;
                if (type is not null)
                {
                    if (types[index] is not null && types[index] != type) mixed[index] = true;
                    else types[index] = type;
                }
                else if (value is not null || schemaOnly && expression is not LiteralExpression { Kind: SqlLiteralKind.Null })
                {
                    mixed[index] = true;
                }
            }
            if (row is null)
                continue;
            retainedBytes = checked(retainedBytes + SqlSpillRowCodec.EstimateRowBytes(row));
            if (retainedBytes > 64 * 1024 * 1024)
                throw new InvalidOperationException("派生 VALUES 超过 64 MiB 物化预算。");
            SqlRowRetentionBudget.Current?.Retain(row);
            rows.Add(row);
        }
        var columns = join.ColumnNames.Select((name, index) =>
            new RelColumn(join.Alias, name, name, mixed[index] ? null : types[index])).ToArray();
        return new Relation(columns, rows, new RelationalJoinInputEstimate(rows.Count,
            RelationalJoinCostPlanner.EstimateUnknownRowWidth(columns.Length)));
    }

    private static void ValidateDeclaredExpression(SqlExpression expression,
        IReadOnlyList<RelColumn> columns, RelationalScope? outerScope)
    {
        var dummy = new object?[columns.Count];
        SqlProjectionExpressionEvaluator.Validate(expression, identifier =>
        {
            _ = GetColumnValue(columns, dummy, identifier, outerScope);
            return true;
        }, "UPDATE JOIN/FROM");
    }

    private static Relation LoadSubquery(Tsdb tsdb, SelectStatement subquery, string alias,
        bool schemaOnly = false, IReadOnlyList<string>? columnAliases = null)
    {
        var result = SqlExecutor.ExecuteSelect(tsdb, schemaOnly
            ? subquery with { Pagination = new PaginationSpec(0, 0) }
            : subquery);
        if (columnAliases is { Count: > 0 } && columnAliases.Count != result.Columns.Count)
            throw new InvalidOperationException("派生 SELECT 输出列别名数与投影列数不一致。");
        var columns = result.Columns
            .Select((column, index) => FromResultColumn(result, index, alias, column) with
            {
                Name = columnAliases is { Count: > 0 } ? columnAliases[index]
                    : subquery.CteOutputColumnNames is not null ? column
                    : index < subquery.Projections.Count && subquery.Projections[index].Alias is { } projectionAlias
                        ? projectionAlias : NormalizeSubqueryColumnName(column),
                OutputName = columnAliases is { Count: > 0 } ? columnAliases[index] : column,
            })
            .ToArray();
        var rows = new List<object?[]>();
        foreach (IReadOnlyList<object?> row in result.Rows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            SqlRowRetentionBudget.Current?.Retain(row);
            rows.Add(row.ToArray());
        }
        return new Relation(
            columns,
            rows,
            new RelationalJoinInputEstimate(
                rows.Count,
                RelationalJoinCostPlanner.EstimateUnknownRowWidth(columns.Length)));
    }

    private static string NormalizeSubqueryColumnName(string column)
    {
        var dot = column.LastIndexOf('.');
        return dot > -1 && dot < column.Length - 1
            ? column[(dot + 1)..]
            : column;
    }

    private static Relation Join(
        Tsdb tsdb,
        Relation left,
        Relation right,
        SqlExpression on,
        JoinKind kind,
        RelationalScope? outerScope,
        SubqueryMemo memo,
        bool preserveDeclaredJoinOrder = false)
    {
        if (kind is JoinKind.Right or JoinKind.Full)
            left = left with { Columns = MakeNullable(left.Columns) };
        if (kind is JoinKind.Left or JoinKind.Full)
            right = right with { Columns = MakeNullable(right.Columns) };
        if (preserveDeclaredJoinOrder)
        {
            // A unique lookup preserves the declared right-side match order because
            // each left row can match at most one right row.
            if (kind is JoinKind.Inner or JoinKind.Left
                && TryPlanHashJoin(left, right, on, out var orderedKeys, out var orderedResidual))
            {
                if (TryPlanIndexNestedLoop(left, right, orderedKeys, out var orderedIndex)
                    && orderedIndex is { IsUnique: true })
                    return IndexNestedLoopJoin(tsdb, left, right, orderedKeys, orderedResidual,
                        kind, orderedIndex, outerScope, memo);
                // Build the declared right side: buckets retain source order and probes
                // retain target order, including duplicates and transaction overlays.
                return HashJoin(tsdb, left, right, orderedKeys, orderedResidual,
                    kind, RelationalHashBuildSide.Right, outerScope, memo);
            }

            return NestedLoopJoin(tsdb, left, right, on, kind, outerScope, memo);
        }

        // RIGHT/FULL/CROSS 的输出保留规则与现有 Hash/Index/Merge 算子不同；
        // 先使用声明顺序嵌套循环，确保 NULL 扩展和重复键语义正确。
        if (kind is JoinKind.Right or JoinKind.Full or JoinKind.Cross)
            return NestedLoopJoin(tsdb, left, right, on, kind, outerScope, memo);

        // #215：等值连接走哈希连接（O(N+M)），替换全物化嵌套循环笛卡尔积（O(N×M)）。
        // 仅当 ON 能拆出至少一组 left_col = right_col 等值键、且无相关子查询等复杂依赖时启用；
        // 否则回退嵌套循环。残差（非等值）合取项在候选对上再求值，保持语义完全一致。
        if (TryPlanHashJoin(left, right, on, out var keyPairs, out var residual))
        {
            JoinExecutionPlan plan = ChooseJoinExecutionPlan(left, right, keyPairs, kind);
            return plan.Operator switch
            {
                RelationalJoinOperator.IndexNestedLoop => IndexNestedLoopJoin(
                    tsdb,
                    left,
                    right,
                    keyPairs,
                    residual,
                    kind,
                    plan.IndexNestedLoop!,
                    outerScope,
                    memo),
                RelationalJoinOperator.Merge => MergeJoin(
                    tsdb,
                    left,
                    right,
                    keyPairs,
                    residual,
                    plan.Merge!,
                    outerScope,
                    memo),
                _ => HashJoin(
                    tsdb,
                    left,
                    right,
                    keyPairs,
                    residual,
                    kind,
                    plan.HashBuildSide,
                    outerScope,
                    memo),
            };
        }

        return NestedLoopJoin(tsdb, left, right, on, kind, outerScope, memo);
    }

    /// <summary>保持声明连接顺序；空左输入的 INNER/LEFT/CROSS 不读取右输入，RIGHT/FULL 继续保留右行。</summary>
    private static Relation NestedLoopJoin(
        Tsdb tsdb,
        Relation left,
        Relation right,
        SqlExpression on,
        JoinKind kind,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        var columns = left.Columns.Concat(right.Columns).ToArray();
        return new Relation(
            columns,
            JoinRows(),
            RelationalJoinCostPlanner.Combine(kind, left.Estimate, right.Estimate));

        IEnumerable<object?[]> JoinRows()
        {
            SqlExecutor.ThrowIfCancellationRequested();
            using IEnumerator<object?[]> leftEnumerator = left.Rows.GetEnumerator();
            bool hasLeft = leftEnumerator.MoveNext();
            bool preserveRight = kind is JoinKind.Right or JoinKind.Full;
            if (!hasLeft && !preserveRight)
                yield break;

            IReadOnlyList<object?[]> rightRows;
            if (SqlRowRetentionBudget.Current is { } budget)
            {
                var retained = new List<object?[]>();
                foreach (object?[] row in right.Rows)
                {
                    budget.Retain(row);
                    retained.Add(row);
                }
                rightRows = retained;
            }
            else
            {
                rightRows = right.Rows.ToArray();
            }
            bool preserveLeft = kind is JoinKind.Left or JoinKind.Full;
            bool[] rightMatched = preserveRight ? new bool[rightRows.Count] : Array.Empty<bool>();
            foreach (object?[] leftRow in hasLeft ? EnumerateCurrentRows(leftEnumerator) : [])
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var matched = false;
                for (int rightIndex = 0; rightIndex < rightRows.Count; rightIndex++)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    object?[] rightRow = rightRows[rightIndex];
                    var row = new object?[leftRow.Length + rightRow.Length];
                    Array.Copy(leftRow, row, leftRow.Length);
                    Array.Copy(rightRow, 0, row, leftRow.Length, rightRow.Length);
                    if (EvaluateBoolean(tsdb, on, columns, row, outerScope, memo))
                    {
                        matched = true;
                        if (preserveRight)
                            rightMatched[rightIndex] = true;
                        yield return row;
                    }
                }

                if (!matched && preserveLeft)
                {
                    var row = new object?[leftRow.Length + right.Columns.Count];
                    Array.Copy(leftRow, row, leftRow.Length);
                    yield return row;
                }
            }

            if (preserveRight)
            {
                for (int rightIndex = 0; rightIndex < rightRows.Count; rightIndex++)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    if (rightMatched[rightIndex])
                        continue;

                    var row = new object?[left.Columns.Count + right.Columns.Count];
                    Array.Copy(rightRows[rightIndex], 0, row, left.Columns.Count, right.Columns.Count);
                    yield return row;
                }
            }
        }
    }

    /// <summary>重放已经读取的首行并沿同一枚举器继续，避免连接探测重复获取快照或漏掉第一行。</summary>
    private static IEnumerable<object?[]> EnumerateCurrentRows(IEnumerator<object?[]> rows)
    {
        do
        {
            SqlExecutor.ThrowIfCancellationRequested();
            yield return rows.Current;
        }
        while (rows.MoveNext());
    }

    /// <summary>一组等值连接键：左关系列下标 = 右关系列下标。</summary>
    private readonly record struct JoinKeyPair(int LeftColumnIndex, int RightColumnIndex);

    private enum RelationalJoinOperator
    {
        Hash,
        IndexNestedLoop,
        Merge,
    }

    private sealed record JoinExecutionPlan(
        RelationalJoinOperator Operator,
        RelationalHashBuildSide HashBuildSide,
        IndexNestedLoopAccess? IndexNestedLoop = null,
        MergeJoinAccess? Merge = null);

    private sealed record IndexNestedLoopAccess(
        bool UsesPrimaryKey,
        TableIndex? Index,
        IReadOnlyList<int> ProbeColumnIndices,
        bool IsUnique)
    {
        public string IndexName => UsesPrimaryKey ? "primary" : Index!.Name;
    }

    private sealed record OrderedTableAccess(
        bool UsesPrimaryKey,
        TableIndex? Index,
        IReadOnlyList<int> JoinColumnIndices)
    {
        public string IndexName => UsesPrimaryKey ? "primary" : Index!.Name;
    }

    private sealed record MergeJoinAccess(
        OrderedTableAccess Left,
        OrderedTableAccess Right);

    /// <summary>
    /// 尝试把 ON 谓词规划为哈希连接：拆出顶层 AND 合取，识别形如 <c>left_col = right_col</c> 的等值项
    /// （两侧均为唯一可解析的裸列引用，一侧属左关系、一侧属右关系）。至少一组等值键才启用哈希连接；
    /// 其余合取项作为残差 <paramref name="residual"/> 在候选对上再求值。含相关子查询等无法静态判定的项则整体放弃。
    /// </summary>
    private static bool TryPlanHashJoin(
        Relation left,
        Relation right,
        SqlExpression on,
        out List<JoinKeyPair> keyPairs,
        out List<SqlExpression> residual)
    {
        keyPairs = [];
        residual = [];

        foreach (var conjunct in FlattenAndExpr(on))
        {
            if (conjunct is BinaryExpression { Operator: SqlBinaryOperator.Equal, Left: var l, Right: var r }
                && l is IdentifierExpression li
                && r is IdentifierExpression ri
                && TryBindSide(left, right, li, out int lLeftIdx, out int lRightIdx)
                && TryBindSide(left, right, ri, out int rLeftIdx, out int rRightIdx))
            {
                // 一侧解析到左关系、另一侧解析到右关系，才是可哈希的等值连接键。
                if (lLeftIdx >= 0 && rRightIdx >= 0)
                {
                    keyPairs.Add(new JoinKeyPair(lLeftIdx, rRightIdx));
                    continue;
                }
                if (lRightIdx >= 0 && rLeftIdx >= 0)
                {
                    keyPairs.Add(new JoinKeyPair(rLeftIdx, lRightIdx));
                    continue;
                }
                // 两侧同属一关系（如 l.a = l.b）：不是连接键，作为残差保留。
                residual.Add(conjunct);
                continue;
            }

            // 非等值 / 非裸列比较：只有当它不引用无法静态解析的东西时才作残差；
            // 含子查询的项无法安全下推到候选对上（可能依赖外层），放弃哈希连接走嵌套循环。
            if (ContainsSubquery(conjunct))
            {
                keyPairs = [];
                residual = [];
                return false;
            }
            residual.Add(conjunct);
        }

        return keyPairs.Count > 0;
    }

    /// <summary>
    /// 判定标识符是解析到左关系还是右关系（唯一命中）。返回 true 且 leftIndex/rightIndex 之一 &gt;= 0。
    /// 两个关系都命中（歧义）或都不命中则返回 false。
    /// </summary>
    private static bool TryBindSide(Relation left, Relation right, IdentifierExpression id, out int leftIndex, out int rightIndex)
    {
        leftIndex = TryResolveInRelation(left, id) ?? -1;
        rightIndex = TryResolveInRelation(right, id) ?? -1;
        // 恰好命中一侧才可用（避免歧义列）。
        return (leftIndex >= 0) ^ (rightIndex >= 0);
    }

    private static JoinExecutionPlan ChooseJoinExecutionPlan(
        Relation left,
        Relation right,
        IReadOnlyList<JoinKeyPair> keyPairs,
        JoinKind kind)
    {
        RelationalHashBuildSide hashBuildSide = RelationalJoinCostPlanner.ChooseHashBuildSide(
            kind,
            left.Estimate,
            right.Estimate);
        double bestCost = RelationalJoinCostPlanner.EstimateHashJoinCost(
            left.Estimate,
            right.Estimate,
            hashBuildSide);
        var best = new JoinExecutionPlan(RelationalJoinOperator.Hash, hashBuildSide);

        if (TryPlanIndexNestedLoop(left, right, keyPairs, out IndexNestedLoopAccess? indexAccess))
        {
            double indexCost = RelationalJoinCostPlanner.EstimateIndexNestedLoopCost(
                left.Estimate,
                right.Estimate,
                indexAccess!.IsUnique);
            if (indexCost < bestCost)
            {
                bestCost = indexCost;
                best = new JoinExecutionPlan(
                    RelationalJoinOperator.IndexNestedLoop,
                    RelationalHashBuildSide.Right,
                    IndexNestedLoop: indexAccess);
            }
        }

        if (kind == JoinKind.Inner
            && TryPlanMergeJoin(left, right, keyPairs, out MergeJoinAccess? mergeAccess)
            && Math.Min(left.Estimate.EstimatedBytes, right.Estimate.EstimatedBytes)
                >= RelationalJoinCostPlanner.MergeJoinMinimumAvoidedBuildBytes)
        {
            double mergeCost = RelationalJoinCostPlanner.EstimateMergeJoinCost(
                new RelationalJoinInputEstimate(left.TableInput!.Store.RowCount, left.Estimate.RowWidth),
                new RelationalJoinInputEstimate(right.TableInput!.Store.RowCount, right.Estimate.RowWidth));
            if (mergeCost < bestCost)
            {
                best = new JoinExecutionPlan(
                    RelationalJoinOperator.Merge,
                    hashBuildSide,
                    Merge: mergeAccess);
            }
        }

        return best;
    }

    private static bool TryPlanIndexNestedLoop(
        Relation left,
        Relation right,
        IReadOnlyList<JoinKeyPair> keyPairs,
        out IndexNestedLoopAccess? access)
    {
        access = null;
        if (right.TableInput is not { Plan.RowLimit: null } input
            || HasTransactionOverlay(input.Schema.Name))
        {
            return false;
        }

        foreach (JoinKeyPair pair in keyPairs)
        {
            TableColumnType? probeType = left.Columns[pair.LeftColumnIndex].StaticType;
            TableColumnType? indexedType = right.Columns[pair.RightColumnIndex].StaticType;
            if (probeType is null || probeType != indexedType)
                return false;
        }

        var probeByRightColumn = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (JoinKeyPair pair in keyPairs)
        {
            string columnName = right.Columns[pair.RightColumnIndex].Name;
            if (!probeByRightColumn.TryAdd(columnName, pair.LeftColumnIndex))
                return false;
        }

        if (TryMapOrderedColumns(input.Schema.PrimaryKey, probeByRightColumn, out int[] primaryProbeColumns)
            && primaryProbeColumns.Length == input.Schema.PrimaryKey.Count)
        {
            access = new IndexNestedLoopAccess(
                UsesPrimaryKey: true,
                Index: null,
                primaryProbeColumns,
                IsUnique: true);
            return true;
        }

        TableIndex? bestIndex = null;
        int[] bestProbeColumns = [];
        foreach (TableIndex index in input.Schema.Indexes)
        {
            if (!string.IsNullOrWhiteSpace(index.JsonPath)
                || !TryMapOrderedPrefix(index.Columns, probeByRightColumn, out int[] probeColumns))
            {
                continue;
            }

            bool candidateUnique = index.IsUnique && probeColumns.Length == index.Columns.Count;
            bool bestUnique = bestIndex is not null
                && bestIndex.IsUnique
                && bestProbeColumns.Length == bestIndex.Columns.Count;
            if (bestIndex is null
                || candidateUnique && !bestUnique
                || candidateUnique == bestUnique && probeColumns.Length > bestProbeColumns.Length
                || candidateUnique == bestUnique
                    && probeColumns.Length == bestProbeColumns.Length
                    && string.CompareOrdinal(index.Name, bestIndex.Name) < 0)
            {
                bestIndex = index;
                bestProbeColumns = probeColumns;
            }
        }

        if (bestIndex is null)
            return false;

        access = new IndexNestedLoopAccess(
            UsesPrimaryKey: false,
            bestIndex,
            bestProbeColumns,
            bestIndex.IsUnique && bestProbeColumns.Length == bestIndex.Columns.Count);
        return true;
    }

    private static bool TryPlanMergeJoin(
        Relation left,
        Relation right,
        IReadOnlyList<JoinKeyPair> keyPairs,
        out MergeJoinAccess? access)
    {
        access = null;
        if (left.TableInput is not { Plan.RowLimit: null } leftInput
            || right.TableInput is not { Plan.RowLimit: null } rightInput
            || HasTransactionOverlay(leftInput.Schema.Name)
            || HasTransactionOverlay(rightInput.Schema.Name))
        {
            return false;
        }

        IReadOnlyList<OrderedTableAccess> leftCandidates = CollectOrderedAccesses(
            left,
            leftInput,
            keyPairs,
            useRight: false);
        IReadOnlyList<OrderedTableAccess> rightCandidates = CollectOrderedAccesses(
            right,
            rightInput,
            keyPairs,
            useRight: true);
        foreach (OrderedTableAccess leftCandidate in leftCandidates)
        {
            foreach (OrderedTableAccess rightCandidate in rightCandidates)
            {
                if (leftCandidate.JoinColumnIndices.Count != rightCandidate.JoinColumnIndices.Count)
                    continue;

                bool samePairOrder = true;
                for (int index = 0; index < leftCandidate.JoinColumnIndices.Count; index++)
                {
                    JoinKeyPair pair = keyPairs[leftCandidate.JoinColumnIndices[index]];
                    int rightPairIndex = rightCandidate.JoinColumnIndices[index];
                    if (rightPairIndex != leftCandidate.JoinColumnIndices[index]
                        || !AreMergeTypesCompatible(
                            left.Columns[pair.LeftColumnIndex].StaticType,
                            right.Columns[pair.RightColumnIndex].StaticType))
                    {
                        samePairOrder = false;
                        break;
                    }
                }

                if (samePairOrder)
                {
                    access = new MergeJoinAccess(leftCandidate, rightCandidate);
                    return true;
                }
            }
        }

        return false;
    }

    private static IReadOnlyList<OrderedTableAccess> CollectOrderedAccesses(
        Relation relation,
        TableRelationInput input,
        IReadOnlyList<JoinKeyPair> keyPairs,
        bool useRight)
    {
        var pairByColumn = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int pairIndex = 0; pairIndex < keyPairs.Count; pairIndex++)
        {
            JoinKeyPair pair = keyPairs[pairIndex];
            int columnIndex = useRight ? pair.RightColumnIndex : pair.LeftColumnIndex;
            if (!pairByColumn.TryAdd(relation.Columns[columnIndex].Name, pairIndex))
                return [];
        }

        var result = new List<OrderedTableAccess>();
        if (TryMapOrderedColumns(input.Schema.PrimaryKey, pairByColumn, out int[] primaryPairs)
            && primaryPairs.Length == keyPairs.Count)
        {
            result.Add(new OrderedTableAccess(true, null, primaryPairs));
        }

        foreach (TableIndex index in input.Schema.Indexes)
        {
            if (string.IsNullOrWhiteSpace(index.JsonPath)
                && TryMapOrderedPrefix(index.Columns, pairByColumn, out int[] indexPairs)
                && indexPairs.Length == keyPairs.Count)
            {
                result.Add(new OrderedTableAccess(false, index, indexPairs));
            }
        }

        return result;
    }

    private static bool TryMapOrderedColumns(
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, int> valueByColumn,
        out int[] values)
    {
        values = new int[columns.Count];
        for (int index = 0; index < columns.Count; index++)
        {
            if (!valueByColumn.TryGetValue(columns[index], out values[index]))
            {
                values = [];
                return false;
            }
        }
        return true;
    }

    private static bool TryMapOrderedPrefix(
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, int> valueByColumn,
        out int[] values)
    {
        var mapped = new List<int>(columns.Count);
        foreach (string column in columns)
        {
            if (!valueByColumn.TryGetValue(column, out int value))
                break;
            mapped.Add(value);
        }
        values = [.. mapped];
        return values.Length > 0;
    }

    private static bool HasTransactionOverlay(string tableName)
        => SqlTransactionContext.Current is { } transaction
            && transaction.HasBufferedMutations(tableName);

    private static bool AreMergeTypesCompatible(TableColumnType? left, TableColumnType? right)
        => left == right && left is TableColumnType.Boolean
            or TableColumnType.Int64
            or TableColumnType.DateTime
            or TableColumnType.DateTime2;

    private static Relation IndexNestedLoopJoin(
        Tsdb tsdb,
        Relation left,
        Relation right,
        IReadOnlyList<JoinKeyPair> keyPairs,
        IReadOnlyList<SqlExpression> residual,
        JoinKind kind,
        IndexNestedLoopAccess access,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        TableRelationInput input = right.TableInput!;
        var columns = left.Columns.Concat(right.Columns).ToArray();
        RelationalJoinInputEstimate estimate = RelationalJoinCostPlanner.Combine(kind, left.Estimate, right.Estimate);
        return new Relation(columns, JoinRows(), estimate);

        IEnumerable<object?[]> JoinRows()
        {
            long probeRows = 0;
            long lookupCount = 0;
            long candidateRows = 0;
            long retainedRows = 0;
            using TableReadSnapshot snapshot = input.Store.AcquireTableReadSnapshot();
            try
            {
                foreach (object?[] leftRow in left.Rows)
                {
                    probeRows++;
                    SqlExecutor.ThrowIfCancellationRequested();
                    bool matched = false;
                    if (TryCollectProbeValues(leftRow, access.ProbeColumnIndices, out object?[] probeValues))
                    {
                        lookupCount++;
                        IEnumerable<TableRow> candidates = access.UsesPrimaryKey
                            ? GetPrimaryCandidate(
                                input.Store.GetByPrimaryKey(snapshot.Snapshot, snapshot.Schema, probeValues))
                            : input.Store.EnumerateByIndexPrefix(
                                snapshot.Snapshot,
                                snapshot.Schema,
                                access.Index!,
                                probeValues);
                        foreach (TableRow candidate in candidates)
                        {
                            candidateRows++;
                            SqlExecutor.ThrowIfCancellationRequested();
                            if (!TableSqlExecutor.EvaluateWhere(input.Plan.Predicate, snapshot.Schema, candidate.Values))
                                continue;

                            retainedRows++;
                            object?[] rightRow = ProjectTableRow(candidate, input.SelectedColumns);
                            if (!JoinKeysMatch(leftRow, rightRow, keyPairs))
                                continue;

                            object?[] row = CombineRows(leftRow, rightRow);
                            if (residual.Count > 0
                                && !ResidualHolds(tsdb, residual, columns, row, outerScope, memo))
                            {
                                continue;
                            }

                            matched = true;
                            yield return row;
                        }
                    }

                    if (!matched && kind == JoinKind.Left)
                    {
                        var row = new object?[leftRow.Length + right.Columns.Count];
                        Array.Copy(leftRow, row, leftRow.Length);
                        yield return row;
                    }
                }
            }
            finally
            {
                memo.RecordRelationInput(
                    input.Plan,
                    input.Schema.Columns.Count,
                    input.SelectedColumns.Count,
                    candidateRows,
                    retainedRows);
                memo.RecordJoinOperator(
                    "index_nested_loop",
                    access.IndexName,
                    probeRows,
                    lookupCount,
                    candidateRows);
            }
        }
    }

    private static IEnumerable<TableRow> GetPrimaryCandidate(TableRow? row)
    {
        if (row is not null)
            yield return row;
    }

    private static bool TryCollectProbeValues(
        IReadOnlyList<object?> row,
        IReadOnlyList<int> columnIndices,
        out object?[] values)
    {
        values = new object?[columnIndices.Count];
        for (int index = 0; index < columnIndices.Count; index++)
        {
            object? value = row[columnIndices[index]];
            if (value is null)
                return false;
            values[index] = value;
        }
        return true;
    }

    private static object?[] ProjectTableRow(
        TableRow row,
        IReadOnlyList<TableColumn> selectedColumns)
    {
        var projected = new object?[selectedColumns.Count];
        for (int index = 0; index < selectedColumns.Count; index++)
            projected[index] = row.Values[selectedColumns[index].Ordinal];
        return projected;
    }

    private static bool JoinKeysMatch(
        IReadOnlyList<object?> left,
        IReadOnlyList<object?> right,
        IReadOnlyList<JoinKeyPair> keyPairs)
    {
        foreach (JoinKeyPair pair in keyPairs)
        {
            object? leftValue = left[pair.LeftColumnIndex];
            object? rightValue = right[pair.RightColumnIndex];
            if (leftValue is null || rightValue is null || !ValuesEqual(leftValue, rightValue))
                return false;
        }
        return true;
    }

    private static object?[] CombineRows(IReadOnlyList<object?> left, IReadOnlyList<object?> right)
    {
        var row = new object?[left.Count + right.Count];
        for (int index = 0; index < left.Count; index++)
            row[index] = left[index];
        for (int index = 0; index < right.Count; index++)
            row[left.Count + index] = right[index];
        return row;
    }

    private static Relation MergeJoin(
        Tsdb tsdb,
        Relation left,
        Relation right,
        IReadOnlyList<JoinKeyPair> keyPairs,
        IReadOnlyList<SqlExpression> residual,
        MergeJoinAccess access,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        TableRelationInput leftInput = left.TableInput!;
        TableRelationInput rightInput = right.TableInput!;
        var columns = left.Columns.Concat(right.Columns).ToArray();
        RelationalJoinInputEstimate estimate = RelationalJoinCostPlanner.Combine(
            JoinKind.Inner,
            left.Estimate,
            right.Estimate);
        return new Relation(columns, JoinRows(), estimate);

        IEnumerable<object?[]> JoinRows()
        {
            TableColumnType[] keyTypes = access.Left.JoinColumnIndices
                .Select(pairIndex => left.Columns[keyPairs[pairIndex].LeftColumnIndex].StaticType!.Value)
                .ToArray();
            IReadOnlyDictionary<string, TableReadBinding> bindings = tsdb.Tables.AcquireReadSnapshots(
                [leftInput.Schema.Name, rightInput.Schema.Name]);
            try
            {
                IEnumerable<object?[]> leftRows = EnumerateOrderedTableRows(
                    leftInput,
                    access.Left,
                    bindings[leftInput.Schema.Name].Snapshot,
                    memo);
                IEnumerable<object?[]> rightRows = EnumerateOrderedTableRows(
                    rightInput,
                    access.Right,
                    bindings[rightInput.Schema.Name].Snapshot,
                    memo);
                using IEnumerator<object?[]> leftEnumerator = leftRows.GetEnumerator();
                using IEnumerator<object?[]> rightEnumerator = rightRows.GetEnumerator();
                bool hasLeft = MoveNextNonNullJoinRow(
                    leftEnumerator,
                    keyPairs,
                    access.Left.JoinColumnIndices,
                    useRight: false,
                    out object?[]? leftRow);
                bool hasRight = MoveNextNonNullJoinRow(
                    rightEnumerator,
                    keyPairs,
                    access.Right.JoinColumnIndices,
                    useRight: true,
                    out object?[]? rightRow);
                long comparedRows = 0;
                long emittedRows = 0;
                try
                {
                    while (hasLeft && hasRight)
                    {
                        SqlExecutor.ThrowIfCancellationRequested();
                        comparedRows++;
                        int comparison = CompareJoinRows(
                            leftRow!,
                            rightRow!,
                            keyPairs,
                            access.Left.JoinColumnIndices,
                            keyTypes);
                        if (comparison < 0)
                        {
                            hasLeft = MoveNextNonNullJoinRow(
                                leftEnumerator,
                                keyPairs,
                                access.Left.JoinColumnIndices,
                                useRight: false,
                                out leftRow);
                            continue;
                        }
                        if (comparison > 0)
                        {
                            hasRight = MoveNextNonNullJoinRow(
                                rightEnumerator,
                                keyPairs,
                                access.Right.JoinColumnIndices,
                                useRight: true,
                                out rightRow);
                            continue;
                        }

                        object?[] leftGroupKey = leftRow!;
                        object?[] rightGroupKey = rightRow!;
                        SqlRowRetentionBudget.RetainForExecution(leftRow!);
                        SqlRowRetentionBudget.RetainForExecution(rightRow!);
                        var leftGroup = new List<object?[]> { leftRow! };
                        var rightGroup = new List<object?[]> { rightRow! };
                        hasLeft = CollectMergeGroup(
                            leftEnumerator,
                            leftGroup,
                            leftGroupKey,
                            keyPairs,
                            access.Left.JoinColumnIndices,
                            keyTypes,
                            useRight: false,
                            out leftRow);
                        hasRight = CollectMergeGroup(
                            rightEnumerator,
                            rightGroup,
                            rightGroupKey,
                            keyPairs,
                            access.Right.JoinColumnIndices,
                            keyTypes,
                            useRight: true,
                            out rightRow);

                        foreach (object?[] leftMatch in leftGroup)
                        {
                            foreach (object?[] rightMatch in rightGroup)
                            {
                                object?[] row = CombineRows(leftMatch, rightMatch);
                                if (residual.Count > 0
                                    && !ResidualHolds(tsdb, residual, columns, row, outerScope, memo))
                                {
                                    continue;
                                }
                                emittedRows++;
                                yield return row;
                            }
                        }
                    }
                }
                finally
                {
                    memo.RecordJoinOperator(
                        "merge_join",
                        $"{access.Left.IndexName},{access.Right.IndexName}",
                        comparedRows,
                        lookupCount: 0,
                        candidateRows: emittedRows);
                }
            }
            finally
            {
                foreach (TableReadBinding binding in bindings.Values)
                    binding.Snapshot.Dispose();
            }
        }
    }

    private static IEnumerable<object?[]> EnumerateOrderedTableRows(
        TableRelationInput input,
        OrderedTableAccess access,
        TableReadSnapshot snapshot,
        SubqueryMemo memo)
    {
        IEnumerable<TableRow> candidates = access.UsesPrimaryKey
            ? input.Store.EnumerateScan(snapshot.Snapshot, snapshot.Schema)
            : input.Store.EnumerateByIndexPrefix(
                snapshot.Snapshot,
                snapshot.Schema,
                access.Index!,
                Array.Empty<object?>());
        long candidateCount = 0;
        long retainedCount = 0;
        try
        {
            foreach (TableRow candidate in candidates)
            {
                candidateCount++;
                SqlExecutor.ThrowIfCancellationRequested();
                if (!TableSqlExecutor.EvaluateWhere(input.Plan.Predicate, snapshot.Schema, candidate.Values))
                    continue;
                retainedCount++;
                yield return ProjectTableRow(candidate, input.SelectedColumns);
            }
        }
        finally
        {
            memo.RecordRelationInput(
                input.Plan,
                input.Schema.Columns.Count,
                input.SelectedColumns.Count,
                candidateCount,
                retainedCount);
        }
    }

    private static bool MoveNextNonNullJoinRow(
        IEnumerator<object?[]> enumerator,
        IReadOnlyList<JoinKeyPair> keyPairs,
        IReadOnlyList<int> pairOrder,
        bool useRight,
        out object?[]? row)
    {
        while (enumerator.MoveNext())
        {
            object?[] candidate = enumerator.Current;
            bool hasNull = false;
            foreach (int pairIndex in pairOrder)
            {
                JoinKeyPair pair = keyPairs[pairIndex];
                if (candidate[useRight ? pair.RightColumnIndex : pair.LeftColumnIndex] is null)
                {
                    hasNull = true;
                    break;
                }
            }
            if (!hasNull)
            {
                row = candidate;
                return true;
            }
        }
        row = null;
        return false;
    }

    private static bool CollectMergeGroup(
        IEnumerator<object?[]> enumerator,
        List<object?[]> group,
        IReadOnlyList<object?> groupKeyRow,
        IReadOnlyList<JoinKeyPair> keyPairs,
        IReadOnlyList<int> pairOrder,
        IReadOnlyList<TableColumnType> keyTypes,
        bool useRight,
        out object?[]? next)
    {
        while (MoveNextNonNullJoinRow(enumerator, keyPairs, pairOrder, useRight, out object?[]? candidate))
        {
            if (CompareSameSideJoinRows(groupKeyRow, candidate!, keyPairs, pairOrder, keyTypes, useRight) != 0)
            {
                next = candidate;
                return true;
            }
            SqlRowRetentionBudget.RetainForExecution(candidate!);
            group.Add(candidate!);
        }
        next = null;
        return false;
    }

    private static int CompareJoinRows(
        IReadOnlyList<object?> left,
        IReadOnlyList<object?> right,
        IReadOnlyList<JoinKeyPair> keyPairs,
        IReadOnlyList<int> pairOrder,
        IReadOnlyList<TableColumnType> keyTypes)
    {
        for (int orderIndex = 0; orderIndex < pairOrder.Count; orderIndex++)
        {
            int pairIndex = pairOrder[orderIndex];
            JoinKeyPair pair = keyPairs[pairIndex];
            int comparison = CompareMergeJoinValues(
                left[pair.LeftColumnIndex]!,
                right[pair.RightColumnIndex]!,
                keyTypes[orderIndex]);
            if (comparison != 0)
                return comparison;
        }
        return 0;
    }

    private static int CompareSameSideJoinRows(
        IReadOnlyList<object?> left,
        IReadOnlyList<object?> right,
        IReadOnlyList<JoinKeyPair> keyPairs,
        IReadOnlyList<int> pairOrder,
        IReadOnlyList<TableColumnType> keyTypes,
        bool useRight)
    {
        for (int orderIndex = 0; orderIndex < pairOrder.Count; orderIndex++)
        {
            int pairIndex = pairOrder[orderIndex];
            JoinKeyPair pair = keyPairs[pairIndex];
            int columnIndex = useRight ? pair.RightColumnIndex : pair.LeftColumnIndex;
            int comparison = CompareMergeJoinValues(
                left[columnIndex]!,
                right[columnIndex]!,
                keyTypes[orderIndex]);
            if (comparison != 0)
                return comparison;
        }
        return 0;
    }

    private static int CompareMergeJoinValues(object left, object right, TableColumnType type)
    {
        if (ValuesEqual(left, right))
            return 0;

        return type switch
        {
            TableColumnType.Boolean => ((bool)left).CompareTo((bool)right),
            TableColumnType.Int64 => CompareLegacySignedIndexOrder(
                Convert.ToInt64(left, CultureInfo.InvariantCulture),
                Convert.ToInt64(right, CultureInfo.InvariantCulture)),
            TableColumnType.DateTime => CompareLegacySignedIndexOrder(
                ToUnixMilliseconds(left),
                ToUnixMilliseconds(right)),
            TableColumnType.DateTime2 => CompareLegacySignedIndexOrder(
                ToUtcTicks(left),
                ToUtcTicks(right)),
            _ => throw new InvalidOperationException($"Merge Join 不支持 {type} 索引顺序。"),
        };
    }

    private static int CompareLegacySignedIndexOrder(long left, long right)
        => unchecked((ulong)left).CompareTo(unchecked((ulong)right));

    private static long ToUnixMilliseconds(object value)
        => value switch
        {
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToUnixTimeMilliseconds(),
            DateTime dateTime => new DateTimeOffset(
                dateTime.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
                    : dateTime).ToUnixTimeMilliseconds(),
            long milliseconds => milliseconds,
            _ => throw new InvalidOperationException($"无法把 {value.GetType().Name} 转换为 DATETIME。"),
        };

    private static long ToUtcTicks(object value)
        => value switch
        {
            DateTimeOffset dateTimeOffset => dateTimeOffset.UtcDateTime.Ticks,
            DateTime dateTime => (dateTime.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc) : dateTime.ToUniversalTime()).Ticks,
            long ticks => ticks,
            _ => throw new InvalidOperationException($"无法把 {value.GetType().Name} 转换为 DATETIME2。"),
        };

    /// <summary>按选定侧构建哈希；先探测输入是否为空，保持同一枚举器与外连接的未匹配行语义。</summary>
    private static Relation HashJoin(
        Tsdb tsdb,
        Relation left,
        Relation right,
        List<JoinKeyPair> keyPairs,
        IReadOnlyList<SqlExpression> residual,
        JoinKind kind,
        RelationalHashBuildSide buildSide,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        var columns = left.Columns.Concat(right.Columns).ToArray();
        RelationalJoinInputEstimate estimate = RelationalJoinCostPlanner.Combine(kind, left.Estimate, right.Estimate);
        return new Relation(columns, JoinRows(), estimate);

        IEnumerable<object?[]> JoinRows()
        {
            SqlExecutionTelemetry.RecordEstimatedRows(estimate.Rows);
            long actualBuildRows = 0;
            long actualProbeRows = 0;
            try
            {
                bool buildRight = buildSide == RelationalHashBuildSide.Right;
                IEnumerable<object?[]> buildRows = buildRight ? right.Rows : left.Rows;
                IEnumerable<object?[]> probeRows = buildRight ? left.Rows : right.Rows;
                SqlExecutor.ThrowIfCancellationRequested();
                using IEnumerator<object?[]>? buildEnumerator = buildRight ? null : buildRows.GetEnumerator();
                // 左侧被选作 build 时也先确认其存在，空左输入不能先为右侧取得扫描快照。
                if (buildEnumerator is not null)
                {
                    if (!buildEnumerator.MoveNext())
                        yield break;
                    buildRows = EnumerateCurrentRows(buildEnumerator);
                }
                using IEnumerator<object?[]>? probeEnumerator = probeRows is IReadOnlyList<object?[]>
                    ? null
                    : probeRows.GetEnumerator();
                // LEFT 规划必须 build 右侧；仅当 probe 为保留侧或 INNER 时才允许空输入短路。
                bool hasProbe = probeRows is IReadOnlyList<object?[]> probeListBeforeBuild
                    ? probeListBeforeBuild.Count > 0
                    : probeEnumerator!.MoveNext();
                if (!hasProbe && (kind == JoinKind.Inner || buildRight))
                {
                    yield break;
                }
                if (probeEnumerator is not null)
                    probeRows = hasProbe ? EnumerateCurrentRows(probeEnumerator) : [];

                SqlQueryResources? resources = SqlQueryResources.Current;
                using var reservation = resources?.CreateReservation();
                var buildTable = new Dictionary<JoinValueKey, List<object?[]>>();
                HashJoinSpillTable? spillTable = null;
                foreach (object?[] buildRow in buildRows)
                {
                    actualBuildRows++;
                    SqlExecutor.ThrowIfCancellationRequested();
                    SqlRowRetentionBudget.Current?.Retain(buildRow);
                    if (TryMakeKey(buildRow, keyPairs, useRight: buildRight, out JoinValueKey key))
                    {
                        if (resources is not null && spillTable is null)
                        {
                            long bytes = checked(SqlSpillRowCodec.EstimateRowBytes(buildRow) + 80);
                            if (!reservation!.TryReserve(bytes))
                            {
                                spillTable = new HashJoinSpillTable(
                                    resources,
                                    keyPairs,
                                    buildRight);
                                foreach (List<object?[]> existingRows in buildTable.Values)
                                {
                                    foreach (object?[] existingRow in existingRows)
                                        spillTable.Add(existingRow);
                                }
                                buildTable.Clear();
                                reservation.ReleaseAll();
                            }
                        }

                        if (spillTable is not null)
                        {
                            spillTable.Add(buildRow);
                            continue;
                        }

                        if (!buildTable.TryGetValue(key, out List<object?[]>? bucket))
                        {
                            bucket = [];
                            buildTable.Add(key, bucket);
                        }
                        bucket.Add(buildRow);
                    }
                }

                // INNER 的空 build（包括只有 NULL 连接键）没有匹配，避免再枚举剩余 probe。
                if (kind == JoinKind.Inner && spillTable is null && buildTable.Count == 0)
                    yield break;

                bool hasResidual = residual.Count > 0;

                // 仅对已物化 probe 输入启用并行；残差和 spill 路径保留原有逐行执行，
                // 以避免共享子查询状态或临时文件迭代器改变可观察语义。
                if (spillTable is null
                    && !hasResidual
                    && probeRows is IReadOnlyList<object?[]> probeList)
                {
                    actualProbeRows = probeList.Count;
                    IReadOnlyList<IReadOnlyList<object?[]>> mapped = SqlParallelExecution.MapOrdered(
                        probeList,
                        probeRow => BuildHashJoinProbeRows(
                            probeRow,
                            buildRight,
                            kind,
                            buildTable,
                            keyPairs,
                            right),
                        "hash_join",
                        estimate.Rows);
                    foreach (IReadOnlyList<object?[]> rows in mapped)
                    {
                        foreach (object?[] row in rows)
                            yield return row;
                    }

                    yield break;
                }

                SqlExecutionTelemetry.RecordParallelDecision(
                    "hash_join",
                    enabled: false,
                    workerCount: 1,
                    hasResidual ? "residual_predicate" : "probe_not_materialized_or_spill");
                foreach (object?[] probeRow in probeRows)
                {
                    actualProbeRows++;
                    SqlExecutor.ThrowIfCancellationRequested();
                    bool matched = false;
                    if (TryMakeKey(probeRow, keyPairs, useRight: !buildRight, out JoinValueKey probeKey))
                    {
                        IEnumerable<object?[]> candidates = spillTable is null
                            ? buildTable.TryGetValue(probeKey, out List<object?[]>? inMemory)
                                ? inMemory
                                : []
                            : spillTable.Find(probeKey);
                        foreach (object?[] buildRow in candidates)
                        {
                            SqlExecutor.ThrowIfCancellationRequested();
                            object?[] leftRow = buildRight ? probeRow : buildRow;
                            object?[] rightRow = buildRight ? buildRow : probeRow;
                            var row = new object?[leftRow.Length + rightRow.Length];
                            Array.Copy(leftRow, row, leftRow.Length);
                            Array.Copy(rightRow, 0, row, leftRow.Length, rightRow.Length);

                            if (hasResidual && !ResidualHolds(tsdb, residual, columns, row, outerScope, memo))
                                continue;

                            matched = true;
                            yield return row;
                        }
                    }

                    if (!matched && kind == JoinKind.Left)
                    {
                        var row = new object?[probeRow.Length + right.Columns.Count];
                        Array.Copy(probeRow, row, probeRow.Length);
                        yield return row;
                    }
                }
            }
            finally
            {
                RelationalJoinInputEstimate buildEstimate = buildSide == RelationalHashBuildSide.Left
                    ? left.Estimate
                    : right.Estimate;
                memo.RecordHashJoin(buildSide, buildEstimate, actualBuildRows, actualProbeRows);
            }
        }

        IReadOnlyList<object?[]> BuildHashJoinProbeRows(
            object?[] probeRow,
            bool buildRight,
            JoinKind joinKind,
            IReadOnlyDictionary<JoinValueKey, List<object?[]>> hash,
            IReadOnlyList<JoinKeyPair> keys,
            Relation rightRelation)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var output = new List<object?[]>();
            bool matched = false;
            if (TryMakeKey(probeRow, keys, useRight: !buildRight, out JoinValueKey probeKey)
                && hash.TryGetValue(probeKey, out List<object?[]>? candidates))
            {
                foreach (object?[] buildRow in candidates)
                {
                    object?[] leftRow = buildRight ? probeRow : buildRow;
                    object?[] rightRow = buildRight ? buildRow : probeRow;
                    var row = new object?[leftRow.Length + rightRow.Length];
                    Array.Copy(leftRow, row, leftRow.Length);
                    Array.Copy(rightRow, 0, row, leftRow.Length, rightRow.Length);
                    matched = true;
                    SqlRowRetentionBudget.RetainForExecution(row);
                    output.Add(row);
                }
            }

            if (!matched && joinKind == JoinKind.Left)
            {
                var row = new object?[probeRow.Length + rightRelation.Columns.Count];
                Array.Copy(probeRow, row, probeRow.Length);
                SqlRowRetentionBudget.RetainForExecution(row);
                output.Add(row);
            }

            return output;
        }
    }

    private static bool ResidualHolds(
        Tsdb tsdb,
        IReadOnlyList<SqlExpression> residual,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        foreach (var conjunct in residual)
        {
            if (!EvaluateBoolean(tsdb, conjunct, columns, row, outerScope, memo))
                return false;
        }
        return true;
    }

    /// <summary>提取一行在连接键上的取值构成哈希 key；任一键值为 NULL 返回 false（NULL 不匹配）。</summary>
    private static bool TryMakeKey(
        IReadOnlyList<object?> row,
        IReadOnlyList<JoinKeyPair> keyPairs,
        bool useRight,
        out JoinValueKey key)
    {
        if (keyPairs.Count == 1)
        {
            JoinKeyPair pair = keyPairs[0];
            object? value = row[useRight ? pair.RightColumnIndex : pair.LeftColumnIndex];
            if (value is null)
            {
                key = default;
                return false;
            }
            key = new JoinValueKey(value);
            return true;
        }

        var values = new object?[keyPairs.Count];
        for (int i = 0; i < keyPairs.Count; i++)
        {
            int idx = useRight ? keyPairs[i].RightColumnIndex : keyPairs[i].LeftColumnIndex;
            var v = row[idx];
            if (v is null)
            {
                key = default;
                return false;
            }
            values[i] = v;
        }
        key = new JoinValueKey(values);
        return true;
    }

    /// <summary>多列连接键的值组合，基于 <see cref="ValuesEqual"/> / 归一化数值实现相等与哈希。</summary>
    private readonly struct JoinValueKey : IEquatable<JoinValueKey>
    {
        private readonly object? _singleValue;
        private readonly object?[]? _values;
        private readonly int _count;

        public JoinValueKey(object value)
        {
            _singleValue = value;
            _values = null;
            _count = 1;
        }

        public JoinValueKey(object?[] values)
        {
            _singleValue = null;
            _values = values;
            _count = values.Length;
        }

        public bool Equals(JoinValueKey other)
        {
            if (_count != other._count)
                return false;
            if (_count == 1)
                return ValuesEqual(_singleValue, other._singleValue);
            for (int i = 0; i < _count; i++)
            {
                if (!ValuesEqual(_values![i], other._values![i]))
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is JoinValueKey k && Equals(k);

        public override int GetHashCode()
        {
            if (_count == 1)
                return GetValueHashCode(_singleValue);

            var hash = new HashCode();
            foreach (object? value in _values ?? [])
                hash.Add(GetValueHashCode(value));
            return hash.ToHashCode();
        }

        // 数值统一按 double 归一化，使 1 (int) 与 1.0 (double) 落同一桶（与 ValuesEqual 的数值相等一致）。
        internal static int GetValueHashCode(object? value)
        {
            if (value is byte[] bytes)
            {
                var hash = new HashCode();
                foreach (byte item in bytes)
                    hash.Add(item);
                return hash.ToHashCode();
            }

            object normalized = value switch
            {
                null => 0d,
                // 旧 DATETIME 可与 Unix 毫秒 INT 相等，必须保持同一哈希。
                // DATETIME2 相邻 ticks 可以同桶，完整 ticks 比较仍负责区分。
                DateTime => (double)ToUnixMilliseconds(value),
                DateTimeOffset offset => offset.UtcTicks,
                byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                    => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                _ => value,
            };
            return normalized.GetHashCode();
        }
    }

    /// <summary>Hash Join 构建侧的磁盘哈希分桶；只读取探测键对应的桶。</summary>
    private sealed class HashJoinSpillTable
    {
        private const int BucketCount = 64;
        private readonly SqlQueryResources _resources;
        private readonly IReadOnlyList<JoinKeyPair> _keyPairs;
        private readonly bool _buildRight;
        private readonly string?[] _bucketPaths = new string?[BucketCount];
        private bool _recordedSpill;

        internal HashJoinSpillTable(
            SqlQueryResources resources,
            IReadOnlyList<JoinKeyPair> keyPairs,
            bool buildRight)
        {
            _resources = resources;
            _keyPairs = keyPairs;
            _buildRight = buildRight;
        }

        internal void Add(object?[] row)
        {
            _resources.ThrowIfCancellationRequested();
            if (!TryMakeKey(row, _keyPairs, _buildRight, out JoinValueKey key))
                return;
            int bucket = (int)((uint)key.GetHashCode() % BucketCount);
            string path = _bucketPaths[bucket]
                ??= _resources.GetWorkspace().CreateFilePath($"hash-join-{bucket:D2}");
            long before;
            if (!File.Exists(path))
            {
                using BinaryWriter initial = SqlSpillRowCodec.CreateWriter(path);
                initial.Write(0);
            }
            before = new FileInfo(path).Length;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 64 * 1024))
            {
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                int count = reader.ReadInt32();
                stream.Position = 0;
                using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                writer.Write(checked(count + 1));
                stream.Position = stream.Length;
                SqlSpillRowCodec.WriteRow(writer, row);
            }
            RecordWrite(new FileInfo(path).Length - before);
        }

        internal IEnumerable<object?[]> Find(JoinValueKey probeKey)
        {
            int bucket = (int)((uint)probeKey.GetHashCode() % BucketCount);
            string? path = _bucketPaths[bucket];
            if (path is null)
                yield break;
            using BinaryReader reader = SqlSpillRowCodec.CreateReader(path);
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                _resources.ThrowIfCancellationRequested();
                object?[] row = SqlSpillRowCodec.ReadRow(reader);
                if (TryMakeKey(row, _keyPairs, _buildRight, out JoinValueKey candidateKey)
                    && candidateKey.Equals(probeKey))
                {
                    yield return row;
                }
            }
        }

        private void RecordWrite(long bytes)
        {
            if (_recordedSpill)
                SqlExecutionTelemetry.RecordSpillBytes(bytes);
            else
            {
                SqlExecutionTelemetry.RecordSpill(bytes);
                _recordedSpill = true;
            }
        }
    }

    private static IEnumerable<SqlExpression> FlattenAndExpr(SqlExpression expression)
    {
        if (expression is BinaryExpression { Operator: SqlBinaryOperator.And } and)
        {
            foreach (var l in FlattenAndExpr(and.Left))
                yield return l;
            foreach (var r in FlattenAndExpr(and.Right))
                yield return r;
        }
        else
        {
            yield return expression;
        }
    }

    private static IEnumerable<object?[]> FilterRows(
        Tsdb tsdb,
        IReadOnlyList<RelColumn> columns,
        IEnumerable<object?[]> rows,
        SqlExpression predicate,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        foreach (object?[] row in rows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            if (EvaluateBoolean(tsdb, predicate, columns, row, outerScope, memo))
                yield return row;
        }
    }

    private static (IReadOnlyList<string> Columns, IEnumerable<IReadOnlyList<object?>> Rows,
        IReadOnlyList<SelectColumnInfo> ColumnInfo) ProjectRawRows(
        Tsdb tsdb,
        SelectStatement statement,
        Relation relation,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        var projections = BuildRawProjections(statement.Projections, relation);
        return (projections.Select(static projection => projection.Name).ToArray(), ProjectRows(),
            projections.Select(projection => InferSelectColumnInfo(projection.Expression, relation.Columns)).ToArray());

        IEnumerable<IReadOnlyList<object?>> ProjectRows()
        {
            foreach (object?[] row in relation.Rows)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var output = new object?[projections.Count];
                for (int i = 0; i < projections.Count; i++)
                    output[i] = EvaluateScalar(tsdb, projections[i].Expression, relation.Columns, row, outerScope, memo);
                yield return output;
            }
        }
    }

    private static bool CanApplyRelationOrderBy(IReadOnlyList<OrderBySpec> orderBy, Relation relation)
        => orderBy.All(order => CanEvaluateAgainstRelation(order.Expression, relation));

    /// <summary>
    /// 判断排序表达式是否能在投影前直接基于关系行求值；子查询内部拥有独立列作用域，
    /// 仅需把当前关系作为其外层作用域。无法解析的裸标识符保留给投影别名排序路径。
    /// </summary>
    private static bool CanEvaluateAgainstRelation(SqlExpression expression, Relation relation)
    {
        return expression switch
        {
            LiteralExpression or DurationLiteralExpression or SubqueryExpression or ExistsExpression => true,
            IdentifierExpression identifier => TryResolveInRelation(relation, identifier) is not null,
            UnaryExpression unary => CanEvaluateAgainstRelation(unary.Operand, relation),
            CastExpression cast => CanEvaluateAgainstRelation(cast.Operand, relation),
            BinaryExpression binary => CanEvaluateAgainstRelation(binary.Left, relation)
                && CanEvaluateAgainstRelation(binary.Right, relation),
            IsNullExpression isNull => CanEvaluateAgainstRelation(isNull.Operand, relation),
            InExpression inExpression => CanEvaluateAgainstRelation(inExpression.Value, relation)
                && (inExpression.Subquery is not null
                    || inExpression.Values.All(value => CanEvaluateAgainstRelation(value, relation))),
            CaseExpression caseExpression => caseExpression.WhenClauses.All(when =>
                    CanEvaluateAgainstRelation(when.Condition, relation)
                    && CanEvaluateAgainstRelation(when.Result, relation))
                && (caseExpression.Else is null || CanEvaluateAgainstRelation(caseExpression.Else, relation)),
            FunctionCallExpression function when !function.IsStar =>
                function.Arguments.All(argument => CanEvaluateAgainstRelation(argument, relation)),
            NamedArgumentExpression named => CanEvaluateAgainstRelation(named.Value, relation),
            _ => false,
        };
    }

    private static int? TryResolveInRelation(Relation relation, IdentifierExpression identifier)
    {
        int? matchIndex = null;
        int matchCount = 0;
        for (int i = 0; i < relation.Columns.Count; i++)
        {
            var column = relation.Columns[i];
            if (!IdentifierNameEquals(column.Name, identifier))
                continue;
            if (identifier.Qualifier is not null
                && !IdentifierQualifierEquals(column.Qualifier, identifier))
                continue;
            matchIndex = i;
            matchCount++;
            if (matchCount > 1)
                return null;
        }
        return matchCount == 1 ? matchIndex : null;
    }

    private static SelectExecutionResult ExecuteAggregateProjection(
        Tsdb tsdb,
        SelectStatement statement,
        Relation relation,
        RelationalScope? outerScope,
        SubqueryMemo memo,
        IReadOnlyList<FunctionCallExpression>? statisticsCalls = null)
    {
        var projections = BuildAggregateProjections(statement.Projections, statement.GroupBy, relation);
        string[] columnNames = projections.Select(static projection => projection.Name).ToArray();
        bool sortByStatistics = statement.OrderByList.Any(order => ContainsRelationalStatistics(order.Expression));
        int[]? sortColumns = sortByStatistics
            ? statement.OrderByList.Select(order => ResolveAggregateOrderColumn(order, projections, columnNames)).ToArray()
            : null;
        SqlQueryResources? resources = SqlQueryResources.Current;
        using var statisticsReservation = ReserveStatisticsState(resources, statisticsCalls ?? []);
        using var reservation = resources?.CreateReservation();
        var groups = new Dictionary<GroupKey, List<object?[]>>();
        DiskGroupStore? diskGroups = null;
        foreach (var row in relation.Rows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var keyValues = statement.GroupBy
                .Select(group => EvaluateScalar(tsdb, group, relation.Columns, row, outerScope, memo))
                .ToArray();
            SqlRowRetentionBudget.RetainForExecution(keyValues);
            var key = new GroupKey(keyValues);
            if (resources is not null && diskGroups is null)
            {
                long bytes = checked(SqlSpillRowCodec.EstimateRowBytes(row) + 80);
                if (!reservation!.TryReserve(bytes))
                {
                    diskGroups = new DiskGroupStore(resources);
                    foreach ((GroupKey existingKey, List<object?[]> existingRows) in groups)
                    {
                        foreach (object?[] existingRow in existingRows)
                            diskGroups.Add(existingKey, existingRow);
                    }
                    groups.Clear();
                    reservation.ReleaseAll();
                }
            }

            if (diskGroups is not null)
            {
                diskGroups.Add(key, row);
                continue;
            }
            if (!groups.TryGetValue(key, out var bucket))
            {
                bucket = new List<object?[]>();
                groups.Add(key, bucket);
            }
            bucket.Add(row);
        }

        if (groups.Count == 0 && statement.GroupBy.Count == 0)
            groups.Add(new GroupKey([]), []);

        IEnumerable<IReadOnlyList<object?[]>> groupedRows = diskGroups is null
            ? groups.Values
            : diskGroups.EnumerateGroups();

        // 预先决定每个聚合 spec 的输入是不是"全行全空非空值都是整数类型"。
        // 这个判断必须跨所有组、整个结果集计算一次，否则不同组各自看自己的子集会得到
        // 不一致的结论：A 组返回 long 120、B 组返回 double 120.0，同一列异质类型。
        bool[]? allIntegralByProjection = null;
        var allIntegralByNestedAggregate = new Dictionary<FunctionCallExpression, bool>(
            ReferenceEqualityComparer.Instance);
        for (int i = 0; i < projections.Count; i++)
        {
            if (projections[i].Aggregate is not null)
            {
                allIntegralByProjection ??= new bool[projections.Count];
                allIntegralByProjection[i] = IsIntegralAggregateInput(
                    tsdb, projections[i].Aggregate!, relation, outerScope, memo);
                continue;
            }

            foreach (var function in EnumerateAggregateCalls(projections[i].Expression))
            {
                var aggregate = new AggregateSpec(function);
                allIntegralByNestedAggregate[function] = IsIntegralAggregateInput(
                    tsdb, aggregate, relation, outerScope, memo);
            }
        }

        if (statement.Having is not null)
        {
            // HAVING 与投影共享同一套全结果集类型推断，避免大整数聚合在谓词中降为 Double。
            foreach (var function in EnumerateAggregateCalls(statement.Having))
            {
                var aggregate = new AggregateSpec(function);
                allIntegralByNestedAggregate[function] = IsIntegralAggregateInput(
                    tsdb, aggregate, relation, outerScope, memo);
            }
        }

        var columnInfo = projections.Select(projection => InferSelectColumnInfo(
            projection.Expression, relation.Columns)).ToArray();
        if (sortColumns is not null)
        {
            var comparer = new RelationSortComparer(
                statement.OrderByList.Select(static order => order.Direction).ToArray());
            RelationSortRow[] sorted = TopN.OrderByThenPaginate(
                SortCandidates(sortColumns), comparer, statement.Pagination?.Offset ?? 0, statement.Pagination?.Fetch,
                RelationSortRowSpillCodec);
            return new SelectExecutionResult(columnNames, sorted.Select(static item => item.Row).ToArray())
            {
                ColumnInfo = columnInfo,
            };
        }

        var rows = new List<IReadOnlyList<object?>>(groups.Count);
        foreach (IReadOnlyList<object?[]> group in groupedRows)
        {
            if (ProjectGroup(group) is { } output)
                rows.Add(output);
        }
        ReleaseGrouping();
        return ApplyOrderByAndPagination(new SelectExecutionResult(columnNames, rows)
        {
            ColumnInfo = columnInfo,
        }, statement.OrderByList, statement.Pagination);

        object?[]? ProjectGroup(IReadOnlyList<object?[]> group)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var representative = group.Count == 0
                ? Array.Empty<object?>()
                : group[0];

            if (statement.Having is not null
                && !EvaluateHavingPredicate(
                    tsdb, statement.Having, relation.Columns, representative, group,
                    allIntegralByNestedAggregate, outerScope, memo))
            {
                return null;
            }

            var output = new object?[projections.Count];
            for (int i = 0; i < projections.Count; i++)
            {
                var projection = projections[i];
                output[i] = projection.Aggregate is null
                    ? ContainsAggregate(projection.Expression)
                        ? EvaluateAggregateProjectionExpression(
                            tsdb, projection.Expression, relation.Columns, representative, group,
                            allIntegralByNestedAggregate, outerScope, memo)
                        : EvaluateScalar(tsdb, projection.Expression, relation.Columns, representative, outerScope, memo)
                    : EvaluateAggregate(tsdb, projection.Aggregate, relation.Columns, group,
                        allIntegralInput: allIntegralByProjection?[i] ?? false,
                        outerScope,
                        memo);
            }
            SqlRowRetentionBudget.RetainForExecution(output);
            return output;
        }

        IEnumerable<RelationSortRow> SortCandidates(int[] columns)
        {
            foreach (IReadOnlyList<object?[]> group in groupedRows)
            {
                if (ProjectGroup(group) is not { } output)
                    continue;

                var sortValues = new object?[columns.Length];
                for (int i = 0; i < sortValues.Length; ++i)
                {
                    int index = columns[i];
                    sortValues[i] = index >= 0
                        ? output[index]
                        : EvaluateRelationalStatistics(tsdb, (FunctionCallExpression)statement.OrderByList[i].Expression,
                            relation.Columns, group, outerScope, memo);
                }
                SqlRowRetentionBudget.RetainForExecution(sortValues);
                yield return new RelationSortRow(output, sortValues);
            }
            ReleaseGrouping();
        }

        void ReleaseGrouping()
        {
            groups.Clear();
            statisticsReservation?.ReleaseAll();
            reservation?.ReleaseAll();
        }
    }

    /// <summary>
    /// 先内联投影表达式中的聚合调用，再按普通标量表达式求值，例如 count(*) + 1。
    /// </summary>
    private static object? EvaluateAggregateProjectionExpression(
        Tsdb tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> representative,
        IReadOnlyList<object?[]> group,
        IReadOnlyDictionary<FunctionCallExpression, bool> allIntegralByAggregate,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        var inlined = InlineAggregates(
            tsdb, expression, columns, group, outerScope, memo, allIntegralByAggregate);
        return EvaluateScalar(tsdb, inlined, columns, representative, outerScope, memo);
    }

    /// <summary>
    /// 统一判定关系聚合输入是否全为整数，优先使用 schema 静态类型，无法确定时才扫描完整结果集。
    /// </summary>
    private static bool IsIntegralAggregateInput(
        Tsdb tsdb,
        AggregateSpec aggregate,
        Relation relation,
        RelationalScope? outerScope,
        SubqueryMemo memo)
        => !StringAggregateFunction.IsBuiltIn(aggregate.Function.Name)
            && !IsRelationalStatisticsFunction(aggregate.Function.Name)
            && (InferAggregateInputIntegral(aggregate, relation.Columns)
            ?? IsAggregateInputAllIntegral(
                tsdb, aggregate, relation.Columns, relation.Rows, outerScope, memo));

    /// <summary>
    /// 判定某个聚合的输入表达式在 <paramref name="allRows"/> 全集合上是否只产出整数（或 null）。
    /// 这是为了让 sum/min/max 的返回类型在整张结果集上保持一致（M3 修复）：要么全 long，要么全 double。
    /// </summary>
    private static bool IsAggregateInputAllIntegral(
        Tsdb tsdb,
        AggregateSpec aggregate,
        IReadOnlyList<RelColumn> columns,
        IEnumerable<object?[]> allRows,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        var fn = aggregate.Function;
        if (fn.IsStar) return true; // count(*) 不关心输入类型
        if (fn.Arguments.Count == 0) return true;

        foreach (var row in allRows)
        {
            var v = EvaluateScalar(tsdb, fn.Arguments[0], columns, row, outerScope, memo);
            if (v is null) continue;
            if (v is not (byte or short or int or long))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 用 schema 静态类型判定聚合输入是否整型（Q15）。返回 <c>true</c>/<c>false</c> 表示可静态定论；
    /// <c>null</c> 表示输入表达式静态类型未知（算术 / 函数派生 / 子查询列等），需回退逐行预扫。
    /// <c>count(*)</c> 与常量输入按整型处理。
    /// </summary>
    private static bool? InferAggregateInputIntegral(AggregateSpec aggregate, IReadOnlyList<RelColumn> columns)
    {
        var fn = aggregate.Function;
        if (fn.IsStar) return true;
        if (fn.Arguments.Count == 0) return true;
        return InferExpressionIntegral(fn.Arguments[0], columns);
    }

    /// <summary>推断标量表达式的静态数值类别：整型 true、浮点 false、无法静态判定 null。</summary>
    private static bool? InferExpressionIntegral(SqlExpression expression, IReadOnlyList<RelColumn> columns)
    {
        switch (expression)
        {
            case LiteralExpression { Kind: SqlLiteralKind.Integer }:
                return true;
            case LiteralExpression { Kind: SqlLiteralKind.Float }:
                return false;
            case IdentifierExpression id:
                var idx = TryResolveColumnIndex(columns, id);
                if (idx is null) return null;
                return columns[idx.Value].StaticType switch
                {
                    TableColumnType.Int64 => true,
                    TableColumnType.Float64 => false,
                    // 非数值列（string/bool/…）交给聚合本身求值时报错，此处不声明整型倾向。
                    _ => null,
                };
            case UnaryExpression { Operator: SqlUnaryOperator.Negate } unary:
                return InferExpressionIntegral(unary.Operand, columns);
            case BinaryExpression binary when IsArithmeticOperator(binary.Operator):
                // 除法可能产生非整数结果，静态无法保证整型。
                if (binary.Operator == SqlBinaryOperator.Divide)
                    return false;
                var left = InferExpressionIntegral(binary.Left, columns);
                var right = InferExpressionIntegral(binary.Right, columns);
                if (left is null || right is null) return null;
                return left.Value && right.Value;
            default:
                return null;
        }
    }

    /// <summary>解析标识符到列下标（唯一命中返回下标，0/多命中返回 null），用于静态类型推断。</summary>
    private static int? TryResolveColumnIndex(IReadOnlyList<RelColumn> columns, IdentifierExpression identifier)
    {
        int? matchIndex = null;
        int matchCount = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (!IdentifierNameEquals(column.Name, identifier))
                continue;
            if (identifier.Qualifier is not null
                && !IdentifierQualifierEquals(column.Qualifier, identifier))
                continue;
            matchIndex = i;
            matchCount++;
            if (matchCount > 1)
                return null;
        }
        return matchCount == 1 ? matchIndex : null;
    }

    /// <summary>
    /// 评估 HAVING 表达式。区别于 WHERE：可在叶子节点引用聚合函数（如 <c>sum(amount) &gt;= 100</c>），
    /// 此时按当前分组（<paramref name="group"/>）现场计算聚合；非聚合叶子节点退回到组内代表行求值。
    /// </summary>
    private static bool EvaluateHavingPredicate(
        Tsdb tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> representative,
        IReadOnlyList<object?[]> group,
        IReadOnlyDictionary<FunctionCallExpression, bool> allIntegralByAggregate,
        RelationalScope? outerScope,
        SubqueryMemo memo)
        => EvaluateHavingKleene(
            tsdb, expression, columns, representative, group,
            allIntegralByAggregate, outerScope, memo) == true;

    private static bool? EvaluateHavingKleene(
        Tsdb tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> representative,
        IReadOnlyList<object?[]> group,
        IReadOnlyDictionary<FunctionCallExpression, bool> allIntegralByAggregate,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        if (expression is BinaryExpression binary)
        {
            if (binary.Operator == SqlBinaryOperator.And)
            {
                var left = EvaluateHavingKleene(
                    tsdb, binary.Left, columns, representative, group,
                    allIntegralByAggregate, outerScope, memo);
                if (left == false) return false;
                var right = EvaluateHavingKleene(
                    tsdb, binary.Right, columns, representative, group,
                    allIntegralByAggregate, outerScope, memo);
                if (right == false) return false;
                return left is null || right is null ? null : true;
            }
            if (binary.Operator == SqlBinaryOperator.Or)
            {
                var left = EvaluateHavingKleene(
                    tsdb, binary.Left, columns, representative, group,
                    allIntegralByAggregate, outerScope, memo);
                if (left == true) return true;
                var right = EvaluateHavingKleene(
                    tsdb, binary.Right, columns, representative, group,
                    allIntegralByAggregate, outerScope, memo);
                if (right == true) return true;
                return left is null || right is null ? null : false;
            }
            if (IsComparisonOperator(binary.Operator))
            {
                var left = EvaluateHavingScalar(
                    tsdb, binary.Left, columns, representative, group,
                    allIntegralByAggregate, outerScope, memo);
                var right = EvaluateHavingScalar(
                    tsdb, binary.Right, columns, representative, group,
                    allIntegralByAggregate, outerScope, memo);
                if (binary.Operator is SqlBinaryOperator.IsDistinctFrom or SqlBinaryOperator.IsNotDistinctFrom)
                {
                    var equal = ValuesEqual(left, right);
                    return binary.Operator == SqlBinaryOperator.IsDistinctFrom ? !equal : equal;
                }

                if (left is null || right is null)
                    return null;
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
                    _ => throw new InvalidOperationException($"HAVING 不支持的比较运算符 {binary.Operator}。"),
                };
            }
        }
        else if (expression is UnaryExpression { Operator: SqlUnaryOperator.Not } unary)
        {
            var operand = EvaluateHavingKleene(
                tsdb, unary.Operand, columns, representative, group,
                allIntegralByAggregate, outerScope, memo);
            return operand is null ? null : !operand;
        }
        else if (expression is IsNullExpression isNull)
        {
            var isNullValue = EvaluateHavingScalar(
                tsdb, isNull.Operand, columns, representative, group,
                allIntegralByAggregate, outerScope, memo) is null;
            return isNull.Negated ? !isNullValue : isNullValue;
        }
        else if (expression is InExpression inExpression)
        {
            var inlined = (InExpression)InlineAggregates(
                tsdb, inExpression, columns, group, outerScope, memo, allIntegralByAggregate);
            return EvaluateIn(tsdb, inlined, columns, representative, outerScope, memo);
        }

        var value = EvaluateHavingScalar(
            tsdb, expression, columns, representative, group,
            allIntegralByAggregate, outerScope, memo);
        if (value is null)
            return null;
        if (value is bool b)
            return b;
        throw new InvalidOperationException("HAVING 表达式必须计算为布尔值。");
    }

    /// <summary>
    /// HAVING 标量求值：先把表达式树里出现的聚合函数调用全部就地计算并替换成字面量，
    /// 再用普通 <see cref="EvaluateScalar"/> 在代表行作用域里求剩余表达式。
    /// 这样 <c>HAVING sum(x)+1 &gt; 10</c> / <c>HAVING abs(sum(x)) &gt; 5</c> 这类
    /// 把聚合包在算术或外层函数里的写法都能正常工作——旧实现只识别顶层裸聚合调用，
    /// 任何包装都会让聚合走 <see cref="EvaluateFunction"/> 分支并抛出。
    /// </summary>
    private static object? EvaluateHavingScalar(
        Tsdb tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> representative,
        IReadOnlyList<object?[]> group,
        IReadOnlyDictionary<FunctionCallExpression, bool> allIntegralByAggregate,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        var inlined = InlineAggregates(
            tsdb, expression, columns, group, outerScope, memo, allIntegralByAggregate);
        return EvaluateScalar(tsdb, inlined, columns, representative, outerScope, memo);
    }

    /// <summary>
    /// 递归把表达式树里所有聚合函数调用就地求值，并替换为对应字面量。
    /// 非聚合节点递归克隆子节点；标量函数参数中嵌套的聚合也会被替换。
    /// </summary>
    private static SqlExpression InlineAggregates(
        Tsdb tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?[]> group,
        RelationalScope? outerScope,
        SubqueryMemo memo,
        IReadOnlyDictionary<FunctionCallExpression, bool>? allIntegralByAggregate = null)
    {
        switch (expression)
        {
            case FunctionCallExpression aggCall when IsAggregateFunction(aggCall.Name):
                {
                    bool allIntegralInput = allIntegralByAggregate is not null
                        && allIntegralByAggregate.TryGetValue(aggCall, out var integral)
                        && integral;
                    var value = EvaluateAggregate(tsdb, new AggregateSpec(aggCall), columns, group,
                        allIntegralInput, outerScope, memo);
                    return WrapValueAsLiteral(value);
                }
            case BinaryExpression binary:
                {
                    var left = InlineAggregates(
                        tsdb, binary.Left, columns, group, outerScope, memo, allIntegralByAggregate);
                    var right = InlineAggregates(
                        tsdb, binary.Right, columns, group, outerScope, memo, allIntegralByAggregate);
                    if (ReferenceEquals(left, binary.Left) && ReferenceEquals(right, binary.Right))
                        return expression;
                    return binary with { Left = left, Right = right };
                }
            case UnaryExpression unary:
                {
                    var operand = InlineAggregates(
                        tsdb, unary.Operand, columns, group, outerScope, memo, allIntegralByAggregate);
                    if (ReferenceEquals(operand, unary.Operand))
                        return expression;
                    return unary with { Operand = operand };
                }
            case CastExpression cast:
                {
                    var operand = InlineAggregates(
                        tsdb, cast.Operand, columns, group, outerScope, memo, allIntegralByAggregate);
                    return ReferenceEquals(operand, cast.Operand) ? expression : cast with { Operand = operand };
                }
            case FunctionCallExpression scalarCall when !scalarCall.IsStar:
                {
                    var args = new SqlExpression[scalarCall.Arguments.Count];
                    bool changed = false;
                    for (int i = 0; i < scalarCall.Arguments.Count; i++)
                    {
                        args[i] = InlineAggregates(
                            tsdb, scalarCall.Arguments[i], columns, group, outerScope, memo,
                            allIntegralByAggregate);
                        if (!ReferenceEquals(args[i], scalarCall.Arguments[i]))
                            changed = true;
                    }
                    return changed ? scalarCall with { Arguments = args } : expression;
                }
            case CaseExpression caseExpression:
                {
                    var clauses = caseExpression.WhenClauses
                        .Select(clause => clause with
                        {
                            Condition = InlineAggregates(
                                tsdb, clause.Condition, columns, group, outerScope, memo,
                                allIntegralByAggregate),
                            Result = InlineAggregates(
                                tsdb, clause.Result, columns, group, outerScope, memo,
                                allIntegralByAggregate),
                        })
                        .ToArray();
                    var elseExpression = caseExpression.Else is null
                        ? null
                        : InlineAggregates(
                            tsdb, caseExpression.Else, columns, group, outerScope, memo,
                            allIntegralByAggregate);
                    return caseExpression with { WhenClauses = clauses, Else = elseExpression };
                }
            case IsNullExpression isNull:
                return isNull with
                {
                    Operand = InlineAggregates(
                        tsdb, isNull.Operand, columns, group, outerScope, memo,
                        allIntegralByAggregate),
                };
            case InExpression inExpression:
                return inExpression with
                {
                    Value = InlineAggregates(
                        tsdb, inExpression.Value, columns, group, outerScope, memo,
                        allIntegralByAggregate),
                    Values = inExpression.Values.Select(value => InlineAggregates(
                        tsdb, value, columns, group, outerScope, memo,
                        allIntegralByAggregate)).ToArray(),
                };
            default:
                return expression;
        }
    }

    private static SqlExpression WrapValueAsLiteral(object? value)
    {
        return value switch
        {
            null => LiteralExpression.Null(),
            bool b => LiteralExpression.Bool(b),
            long l => LiteralExpression.Integer(l),
            int i => LiteralExpression.Integer(i),
            short s => LiteralExpression.Integer(s),
            byte by => LiteralExpression.Integer(by),
            double d => LiteralExpression.Float(d),
            float f => LiteralExpression.Float(f),
            // AST 没有 Decimal 字面量；复用已有显式转换，避免聚合结果先降为 Double。
            decimal m => new CastExpression(
                LiteralExpression.String(m.ToString(CultureInfo.InvariantCulture)), SqlDataType.Decimal),
            DateTime dateTime => new CastExpression(
                LiteralExpression.Integer(dateTime.Kind == DateTimeKind.Local
                    ? dateTime.ToUniversalTime().Ticks : dateTime.Ticks), SqlDataType.DateTime2),
            DateTimeOffset dateTimeOffset => new CastExpression(
                LiteralExpression.Integer(dateTimeOffset.UtcTicks), SqlDataType.DateTimeOffset),
            string str => LiteralExpression.String(str),
            _ => throw new InvalidOperationException(
                $"HAVING 内联聚合结果类型 '{value.GetType().Name}' 暂不支持。"),
        };
    }

    private static IReadOnlyList<Projection> BuildRawProjections(IReadOnlyList<SelectItem> items, Relation relation)
    {
        var result = new List<Projection>();
        foreach (var item in items)
        {
            if (item.Expression is StarExpression)
            {
                if (item.Alias is not null)
                    throw new InvalidOperationException("'*' 不允许带 alias。");
                foreach (var column in relation.Columns)
                    result.Add(new Projection(FormatStarColumnName(column, relation),
                        new IdentifierExpression(column.Name, column.Qualifier) { IsNameBound = true }));
                continue;
            }

            result.Add(new Projection(item.Alias ?? FormatExpressionName(item.Expression), item.Expression));
        }
        return result;
    }

    private static IReadOnlyList<Projection> BuildAggregateProjections(
        IReadOnlyList<SelectItem> items,
        IReadOnlyList<SqlExpression> groupBy,
        Relation relation)
    {
        var result = new List<Projection>();
        foreach (var item in items)
        {
            if (item.Expression is StarExpression)
                throw new InvalidOperationException("聚合查询不支持 SELECT *。");

            if (item.Expression is FunctionCallExpression function && IsAggregateFunction(function.Name))
            {
                result.Add(new Projection(
                    item.Alias ?? FormatExpressionName(function),
                    item.Expression,
                    new AggregateSpec(function)));
                continue;
            }

            if (ContainsAggregate(item.Expression))
            {
                result.Add(new Projection(item.Alias ?? FormatExpressionName(item.Expression), item.Expression));
                continue;
            }

            if (!MatchesGroupBy(item.Expression, groupBy))
                throw new InvalidOperationException("关系表聚合查询中的非聚合投影必须出现在 GROUP BY 中。");

            result.Add(new Projection(item.Alias ?? FormatExpressionName(item.Expression), item.Expression));
        }

        _ = relation;
        return result;
    }

    private static SelectColumnInfo InferSelectColumnInfo(
        SqlExpression expression, IReadOnlyList<RelColumn> columns)
        => InferSelectColumnInfoCore(expression, columns) with
        { RequiresRefresh = columns.Any(static column => column.Info?.RequiresRefresh == true) };

    private static SelectColumnInfo InferSelectColumnInfoCore(
        SqlExpression expression, IReadOnlyList<RelColumn> columns)
    {
        if (expression is IdentifierExpression identifier)
        {
            RelColumn? match = null;
            foreach (var column in columns)
            {
                if (!IdentifierNameEquals(column.Name, identifier)
                    || identifier.Qualifier is not null && column.Qualifier.Length != 0
                        && !IdentifierQualifierEquals(column.Qualifier, identifier))
                    continue;
                if (match is not null)
                    return new SelectColumnInfo(null);
                match = column;
            }
            return match?.Info ?? new SelectColumnInfo(match?.StaticType);
        }

        if (expression is LiteralExpression literal)
        {
            return new SelectColumnInfo(literal.Kind switch
            {
                SqlLiteralKind.Integer => TableColumnType.Int64,
                SqlLiteralKind.Float => TableColumnType.Float64,
                SqlLiteralKind.Decimal => TableColumnType.Decimal,
                SqlLiteralKind.Boolean => TableColumnType.Boolean,
                SqlLiteralKind.String => TableColumnType.String,
                SqlLiteralKind.Blob => TableColumnType.Blob,
                _ => null,
            }, literal.Kind == SqlLiteralKind.Null);
        }

        if (expression is CastExpression cast)
        {
            return new SelectColumnInfo(cast.TargetType switch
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
                _ => null,
            }, InferSelectColumnInfo(cast.Operand, columns).IsNullable);
        }

        if (expression is IsNullExpression)
            return new SelectColumnInfo(TableColumnType.Boolean, false);

        if (expression is UnaryExpression unary)
        {
            var operand = InferSelectColumnInfo(unary.Operand, columns);
            return new SelectColumnInfo(unary.Operator == SqlUnaryOperator.Not
                ? TableColumnType.Boolean : operand.DataType, operand.IsNullable)
            { RequiresRefresh = operand.RequiresRefresh };
        }

        if (expression is BinaryExpression binary)
        {
            var left = InferSelectColumnInfo(binary.Left, columns);
            var right = InferSelectColumnInfo(binary.Right, columns);
            bool? nullable = left.IsNullable == true || right.IsNullable == true ? true
                : left.IsNullable == false && right.IsNullable == false ? false : null;
            TableColumnType? type = null;
            if (!IsArithmeticOperator(binary.Operator))
                type = TableColumnType.Boolean;
            else if (binary.Operator == SqlBinaryOperator.Subtract
                && left.DataType == right.DataType && left.DataType is TableColumnType.DateTime or TableColumnType.DateTime2 or TableColumnType.DateTimeOffset
                || binary.Operator is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract
                && left.DataType == TableColumnType.Duration && right.DataType == TableColumnType.Duration)
                type = TableColumnType.Duration;
            else if (binary.Operator is SqlBinaryOperator.BitwiseAnd or SqlBinaryOperator.BitwiseOr)
                type = left.DataType == TableColumnType.Int64 && right.DataType == TableColumnType.Int64
                    ? TableColumnType.Int64 : null;
            else if (left.DataType is TableColumnType.Int64 or TableColumnType.Float64 or TableColumnType.Decimal
                && right.DataType is TableColumnType.Int64 or TableColumnType.Float64 or TableColumnType.Decimal)
                type = left.DataType == TableColumnType.Decimal || right.DataType == TableColumnType.Decimal
                    ? TableColumnType.Decimal
                    : binary.Operator == SqlBinaryOperator.Divide || left.DataType == TableColumnType.Float64
                        || right.DataType == TableColumnType.Float64 ? TableColumnType.Float64 : TableColumnType.Int64;
            return new SelectColumnInfo(type, nullable)
            { RequiresRefresh = left.RequiresRefresh || right.RequiresRefresh };
        }

        if (expression is CaseExpression conditional)
        {
            var branches = conditional.WhenClauses.Select(static clause => clause.Result).ToArray();
            if (conditional.Else is { } otherwise)
                branches = branches.Append(otherwise).ToArray();
            return MergeExpressionDeclarations(branches, columns, coalesce: false,
                implicitNullBranch: conditional.Else is null);
        }

        if (expression is FunctionCallExpression scalar
            && scalar.Name.Equals("coalesce", StringComparison.OrdinalIgnoreCase))
            return MergeExpressionDeclarations(scalar.Arguments, columns, coalesce: true);

        if (InferUInt64ParseColumnInfo(expression, columns) is { } unsignedInteger)
            return unsignedInteger;

        if (InferUInt64BitwiseColumnInfo(expression, columns) is { } unsignedBitwise)
            return unsignedBitwise;

        if (InferConcatDeclaration(expression) is { } concat)
            return concat;

        if (expression is FunctionCallExpression temporal && !temporal.IsStar
            && FunctionRegistry.GetFunctionKind(temporal.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(temporal.Name, out _) != true)
        {
            string name = temporal.Name.ToLowerInvariant();
            if (temporal.Arguments.Count == 0 && name is "current_datetime" or "current_utc_datetime")
                return new SelectColumnInfo(TableColumnType.DateTime, false);
            if (temporal.Arguments.Count == 0 && name is "current_datetime_offset" or "current_utc_datetime_offset")
                return new SelectColumnInfo(TableColumnType.DateTimeOffset, false);
            if (temporal.Arguments.Count == 1
                && name is "date_only" or "to_datetime" or "to_utc_datetime" or "to_local_datetime")
            {
                var input = InferSelectColumnInfo(temporal.Arguments[0], columns);
                return new SelectColumnInfo(input.DataType == TableColumnType.DateTime2 ? TableColumnType.DateTime2 : TableColumnType.DateTime, input.IsNullable)
                { RequiresRefresh = input.RequiresRefresh };
            }
            if (temporal.Arguments.Count == 2 && name == "date_trunc")
            {
                var unit = InferSelectColumnInfo(temporal.Arguments[0], columns);
                var input = InferSelectColumnInfo(temporal.Arguments[1], columns);
                if (input.DataType is TableColumnType.DateTime or TableColumnType.DateTime2
                    or TableColumnType.DateTimeOffset or TableColumnType.Int64)
                {
                    return new SelectColumnInfo(input.DataType,
                        unit.IsNullable == true || input.IsNullable == true ? true
                            : unit.IsNullable == false && input.IsNullable == false ? false : null)
                    { RequiresRefresh = unit.RequiresRefresh || input.RequiresRefresh };
                }
            }
            if (temporal.Arguments.Count == 3 && name is "date_add_datetime" or "date_add_datetime_offset" or "date_add")
            {
                var input = InferSelectColumnInfo(temporal.Arguments[0], columns);
                if (name is "date_add_datetime" or "date_add_datetime_offset"
                    || input.DataType is TableColumnType.DateTime or TableColumnType.DateTime2 or TableColumnType.Int64 or TableColumnType.DateTimeOffset)
                {
                    var amount = InferSelectColumnInfo(temporal.Arguments[1], columns);
                    var outputType = name == "date_add_datetime_offset"
                        ? TableColumnType.DateTimeOffset
                        : input.DataType == TableColumnType.DateTime2 ? TableColumnType.DateTime2
                            : name == "date_add" && input.DataType == TableColumnType.DateTimeOffset
                                ? TableColumnType.DateTimeOffset : TableColumnType.DateTime;
                    return new SelectColumnInfo(outputType,
                        input.IsNullable == true || amount.IsNullable == true ? true
                            : input.IsNullable == false && amount.IsNullable == false ? false : null)
                    { RequiresRefresh = input.RequiresRefresh || amount.RequiresRefresh };
                }
            }
        }

        if (expression is FunctionCallExpression round
            && round.Name.Equals("round", StringComparison.OrdinalIgnoreCase)
            && round.Arguments.Count is 1 or 2
            && !round.IsStar
            && FunctionRegistry.GetFunctionKind(round.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(round.Name, out _) != true)
        {
            var input = InferSelectColumnInfo(round.Arguments[0], columns);
            // 舍入可能增加整数位；不沿用输入列的 precision/scale 或主键等属性。
            return new SelectColumnInfo(input.DataType switch
            {
                TableColumnType.Decimal => TableColumnType.Decimal,
                TableColumnType.Int64 or TableColumnType.Float64 => TableColumnType.Float64,
                _ => null,
            }, input.IsNullable);
        }

        if (expression is FunctionCallExpression padding
            && (padding.Name.Equals("lpad", StringComparison.OrdinalIgnoreCase)
                || padding.Name.Equals("rpad", StringComparison.OrdinalIgnoreCase))
            && FunctionRegistry.GetFunctionKind(padding.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(padding.Name, out _) != true)
        {
            return new SelectColumnInfo(TableColumnType.String, true);
        }

        if (expression is FunctionCallExpression shift
            && (shift.Name.Equals("shift_left", StringComparison.OrdinalIgnoreCase)
                || shift.Name.Equals("shift_right", StringComparison.OrdinalIgnoreCase))
            && FunctionRegistry.GetFunctionKind(shift.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(shift.Name, out _) != true)
        {
            return new SelectColumnInfo(TableColumnType.Int64, true);
        }

        if (expression is FunctionCallExpression uuidScalar
            && string.Equals(uuidScalar.Name, "uuid", StringComparison.OrdinalIgnoreCase)
            && FunctionRegistry.GetFunctionKind(uuidScalar.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(uuidScalar.Name, out _) != true)
            return new SelectColumnInfo(TableColumnType.String, false);

        if (expression is FunctionCallExpression sequence && SqlSequenceRuntime.IsNext(sequence.Name))
            return new SelectColumnInfo(TableColumnType.Int64, false);

        if (expression is FunctionCallExpression jsonSetter
            && (string.Equals(jsonSetter.Name, "json_set_value", StringComparison.OrdinalIgnoreCase)
                || string.Equals(jsonSetter.Name, "json_object", StringComparison.OrdinalIgnoreCase))
            && FunctionRegistry.GetFunctionKind(jsonSetter.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(jsonSetter.Name, out _) != true)
            return new SelectColumnInfo(TableColumnType.String, false);

        if (expression is FunctionCallExpression trigonometric
            && trigonometric.Name.ToLowerInvariant() is "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2"
            && FunctionRegistry.GetFunctionKind(trigonometric.Name) == FunctionKind.Scalar
            && UserFunctionRegistry.Current?.TryGetScalar(trigonometric.Name, out _) != true)
            return new SelectColumnInfo(TableColumnType.Float64, true);

        if (expression is SubqueryExpression stringAggregateSubquery
            && stringAggregateSubquery.Select.Projections.Count == 1
            && stringAggregateSubquery.Select.Projections[0].Expression is FunctionCallExpression stringAggregateCall
            && StringAggregateFunction.IsBuiltIn(stringAggregateCall.Name))
            return new SelectColumnInfo(TableColumnType.String, true);

        if (expression is FunctionCallExpression function && IsAggregateFunction(function.Name))
        {
            string name = function.Name.ToLowerInvariant();
            if (StringAggregateFunction.IsBuiltIn(name))
                return new SelectColumnInfo(TableColumnType.String, true);
            if (IsRelationalStatisticsFunction(name))
                return GetRelationalStatisticsColumnInfo(function, columns);
            if (name == "count")
                return new SelectColumnInfo(TableColumnType.Int64, false);
            var input = function.Arguments.Count == 1
                ? InferSelectColumnInfo(function.Arguments[0], columns)
                : new SelectColumnInfo(null);
            var inputType = input.DataType;
            return name switch
            {
                "min" or "max" => input with
                { IsNullable = true, IsKey = false, IsAutoIncrement = false, IsRowVersion = false },
                "avg" => new SelectColumnInfo(
                    inputType == TableColumnType.Decimal
                        ? TableColumnType.Decimal : TableColumnType.Float64, true),
                "sum" when inputType is TableColumnType.Decimal or TableColumnType.Float64
                    => new SelectColumnInfo(inputType, true),
                "sum" when inputType == TableColumnType.Int64
                    => new SelectColumnInfo(TableColumnType.Int64, true),
                _ => new SelectColumnInfo(null, true),
            };
        }

        return new SelectColumnInfo(null);
    }

    internal static SelectColumnInfo InferColumnInfo(SqlExpression expression, IReadOnlyList<TableColumn> columns)
        => InferSelectColumnInfo(expression, columns.Select(column =>
            new RelColumn(string.Empty, column.Name, column.Name, column.DataType)
            { Info = SelectColumnInfo.FromColumn(column) }).ToArray());

    private static SelectColumnInfo MergeExpressionDeclarations(
        IReadOnlyList<SqlExpression> expressions, IReadOnlyList<RelColumn> columns,
        bool coalesce, bool implicitNullBranch = false)
    {
        // CASE / COALESCE 返回原值，不做数值类型提升；混合非 NULL 声明保持未知。
        var branches = expressions.Select(expression => InferSelectColumnInfo(expression, columns)).ToArray();
        var typed = branches.Where(static branch => branch.DataType is not null).ToArray();
        var first = typed.FirstOrDefault();
        bool same = first is not null && typed.All(branch => branch.DataType == first.DataType)
            && expressions.Select((expression, index) => branches[index].DataType is not null
                || expression is LiteralExpression { Kind: SqlLiteralKind.Null }).All(static known => known);
        bool? nullable = coalesce
            ? branches.Any(static branch => branch.IsNullable == false) ? false
                : branches.All(static branch => branch.IsNullable == true) ? true : null
            : implicitNullBranch || branches.Any(static branch => branch.IsNullable == true) ? true
                : branches.All(static branch => branch.IsNullable == false) ? false : null;
        return new SelectColumnInfo(same ? first!.DataType : null, nullable)
        {
            NumericPrecision = same && typed.All(branch => branch.NumericPrecision == first!.NumericPrecision)
                ? first!.NumericPrecision : null,
            NumericScale = same && typed.All(branch => branch.NumericScale == first!.NumericScale)
                ? first!.NumericScale : null,
            ColumnSize = same && typed.All(branch => branch.ColumnSize == first!.ColumnSize) ? first!.ColumnSize : null,
            RequiresRefresh = branches.Any(static branch => branch.RequiresRefresh),
        };
    }

    private static RelColumn FromResultColumn(SelectExecutionResult result, int ordinal, string alias, string name)
    {
        SelectColumnInfo info = result.ColumnInfo?[ordinal]
            ?? (result.ColumnSchema is { } schema ? SelectColumnInfo.FromColumn(schema[ordinal]) : new SelectColumnInfo(null));
        return new RelColumn(alias, NormalizeSubqueryColumnName(name), name, info.DataType) { Info = info };
    }

    private static RelColumn[] MakeNullable(IReadOnlyList<RelColumn> columns)
        => columns.Select(column => column with
        {
            Info = (column.Info ?? new SelectColumnInfo(column.StaticType)) with
            { IsNullable = true, IsKey = false, IsAutoIncrement = false },
        }).ToArray();

    private static RelColumn[] WidenJoinColumns(IReadOnlyList<RelColumn> left, IReadOnlyList<RelColumn> right, JoinKind kind)
        => (kind is JoinKind.Right or JoinKind.Full ? MakeNullable(left) : left)
            .Concat(kind is JoinKind.Left or JoinKind.Full ? MakeNullable(right) : right).ToArray();

    private static object? EvaluateAggregate(
        Tsdb tsdb,
        AggregateSpec aggregate,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?[]> rows,
        bool allIntegralInput = false,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        var fn = aggregate.Function;
        var name = fn.Name.ToLowerInvariant();
        if (IsRelationalStatisticsFunction(name))
            return EvaluateRelationalStatistics(tsdb, fn, columns, rows, outerScope, memo);
        if (StringAggregateFunction.IsBuiltIn(name))
            return StringAggregateFunction.Evaluate(fn, rows,
                row => EvaluateScalar(tsdb, fn.Arguments[0], columns, row, outerScope, memo),
                tsdb.SqlMemoryOptions.QueryLimitBytes);
        if (name == "count")
        {
            if (fn.IsStar)
            {
                if (fn.IsDistinct)
                    throw new InvalidOperationException("COUNT(DISTINCT *) 当前不支持；请指定列名。");
                return (long)rows.Count;
            }
            RequireArgumentCount(fn, 1);
            var countValues = rows
                .Select(row => EvaluateScalar(tsdb, fn.Arguments[0], columns, row, outerScope, memo))
                .Where(static value => value is not null);
            return fn.IsDistinct
                ? countValues.Distinct(SqlDistinctValueComparer.Instance).LongCount()
                : countValues.LongCount();
        }

        RequireArgumentCount(fn, 1);
        var rawValues = rows
            .Select(row => EvaluateScalar(tsdb, fn.Arguments[0], columns, row, outerScope, memo))
            .Where(static value => value is not null)
            .ToArray();
        if (fn.IsDistinct)
            rawValues = rawValues.Distinct(SqlDistinctValueComparer.Instance).ToArray();

        if (rawValues.Length == 0)
            return null;

        if (name is "min" or "max" && rawValues.All(static value => value is DateTimeOffset))
        {
            long ticks = ((DateTimeOffset)rawValues[0]!).UtcTicks;
            foreach (DateTimeOffset instant in rawValues.Cast<DateTimeOffset>())
                ticks = name == "min" ? Math.Min(ticks, instant.UtcTicks) : Math.Max(ticks, instant.UtcTicks);
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        if (name is "min" or "max" && rawValues.All(static value => value is DateTime))
        {
            DateTime selected = (DateTime)rawValues[0]!;
            foreach (DateTime candidate in rawValues.Cast<DateTime>())
            {
                int comparison = SqlScalarComparer.Compare(candidate, selected)!.Value;
                if (name == "min" ? comparison < 0 : comparison > 0)
                    selected = candidate;
            }
            return selected;
        }

        // 保留整数类型：当调用方已确认所有非空输入跨整个结果集都是 byte/short/int/long 时，
        // sum/min/max 在所有组上一致返回 long——与 Postgres 等关系库一致，避免同列异质类型
        // （组 A 返回 long 120，组 B 因有一个 double 返回 120.0）。
        if (allIntegralInput && rawValues.Length > 0 && (name == "sum" || name == "min" || name == "max"))
        {
            long[] longs = rawValues.Select(static v => Convert.ToInt64(v)).ToArray();
            return name switch
            {
                "sum" => SumLongsChecked(longs),
                "min" => longs.Min(),
                "max" => longs.Max(),
                _ => throw new InvalidOperationException($"unreachable: integral aggregate {name}"),
            };
        }

        // AVG over the legacy integral types has historically returned Double.
        // Keep that contract while DECIMAL columns continue through the exact path below.
        if (allIntegralInput && name == "avg")
            return rawValues.Length == 0
                ? null
                : rawValues.Select(static value => Convert.ToDouble(value, CultureInfo.InvariantCulture)).Average();

        if (rawValues.Length > 0
            && rawValues.All(static value => IsExactNumeric(value))
            && (name is "sum" or "min" or "max" or "avg"))
        {
            decimal[] decimals = rawValues
                .Select(static value => Convert.ToDecimal(value, CultureInfo.InvariantCulture))
                .ToArray();
            try
            {
                return name switch
                {
                    "sum" => decimals.Aggregate(0m, static (sum, value) => checked(sum + value)),
                    "min" => decimals.Min(),
                    "max" => decimals.Max(),
                    "avg" => decimals.Aggregate(0m, static (sum, value) => checked(sum + value)) / decimals.Length,
                    _ => throw new InvalidOperationException($"unreachable: decimal aggregate {name}"),
                };
            }
            catch (OverflowException exception)
            {
                throw new InvalidOperationException("DECIMAL 聚合发生溢出。", exception);
            }
        }

        var values = rawValues
            .Select(value => RequireDouble(value, fn.Name))
            .ToArray();

        return name switch
        {
            "sum" => values.Sum(),
            "min" => values.Length == 0 ? null : values.Min(),
            "max" => values.Length == 0 ? null : values.Max(),
            "avg" => values.Length == 0 ? null : values.Average(),
            _ => throw new InvalidOperationException($"关系表聚合暂不支持函数 '{fn.Name}'。"),
        };
    }

    /// <summary>
    /// 累加 Int64 输入；任意中间结果越界时拒绝查询，避免降为 Double 后丢失精度。
    /// </summary>
    private static long SumLongsChecked(long[] longs)
    {
        long sum = 0;
        try
        {
            foreach (long value in longs)
                sum = checked(sum + value);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException("SUM(INT) 的 Int64 累加发生溢出。", exception);
        }
        return sum;
    }

    private static bool EvaluateBoolean(
        Tsdb? tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
        => EvaluateKleene(tsdb, expression, columns, row, outerScope, memo) == true;

    private static bool? EvaluateKleene(
        Tsdb? tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        switch (expression)
        {
            case BinaryExpression binary:
                if (binary.Operator == SqlBinaryOperator.And)
                {
                    var left = EvaluateKleene(tsdb, binary.Left, columns, row, outerScope, memo);
                    if (left == false) return false;
                    var right = EvaluateKleene(tsdb, binary.Right, columns, row, outerScope, memo);
                    if (right == false) return false;
                    return left is null || right is null ? null : true;
                }
                if (binary.Operator == SqlBinaryOperator.Or)
                {
                    var left = EvaluateKleene(tsdb, binary.Left, columns, row, outerScope, memo);
                    if (left == true) return true;
                    var right = EvaluateKleene(tsdb, binary.Right, columns, row, outerScope, memo);
                    if (right == true) return true;
                    return left is null || right is null ? null : false;
                }
                if (IsComparisonOperator(binary.Operator))
                    return EvaluateComparison(tsdb, binary, columns, row, outerScope, memo);
                break;

            case UnaryExpression { Operator: SqlUnaryOperator.Not } unary:
                {
                    var operand = EvaluateKleene(tsdb, unary.Operand, columns, row, outerScope, memo);
                    return operand is null ? null : !operand;
                }

            case IsNullExpression isNull:
                {
                    var isNullValue = EvaluateScalar(tsdb, isNull.Operand, columns, row, outerScope, memo) is null;
                    return isNull.Negated ? !isNullValue : isNullValue;
                }

            case InExpression inExpression:
                return EvaluateIn(tsdb, inExpression, columns, row, outerScope, memo);
        }

        var value = EvaluateScalar(tsdb, expression, columns, row, outerScope, memo);
        if (value is null)
            return null;
        if (TryConvertToBoolean(value, out var boolean))
            return boolean;
        throw new InvalidOperationException("WHERE / ON 表达式必须计算为布尔值。");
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

    private static bool? EvaluateComparison(
        Tsdb? tsdb,
        BinaryExpression binary,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        var left = EvaluateScalar(tsdb, binary.Left, columns, row, outerScope, memo);
        var right = EvaluateScalar(tsdb, binary.Right, columns, row, outerScope, memo);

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

    private static bool? EvaluateIn(
        Tsdb? tsdb,
        InExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        var value = EvaluateScalar(tsdb, expression.Value, columns, row, outerScope, memo);
        var sawNull = false;
        bool Matches(object? candidate)
        {
            if (value is null || candidate is null)
            {
                sawNull = true;
                return false;
            }
            return ValuesEqual(value, candidate);
        }

        bool matched;
        if (expression.Subquery is not null)
        {
            if (tsdb is null)
                throw new InvalidOperationException("IN 子查询需要数据库上下文。");

            var result = ExecuteSubqueryMemoized(tsdb, expression.Subquery, columns, row, outerScope, memo);
            if (result.Columns.Count != 1)
                throw new InvalidOperationException("IN 子查询必须只返回一列。");
            if (memo is not null
                && memo.TryGetOrCreateMembership(
                    expression.Subquery,
                    result,
                    out SubqueryMembership membership,
                    out bool built))
            {
                matched = value is not null && membership.Contains(value);
                sawNull |= membership.HasNull || value is null && result.Rows.Count > 0;
                memo.RecordMembershipJoin(expression.Negated, built, result.Rows.Count);
            }
            else
            {
                matched = result.Rows.Any(candidate => Matches(candidate[0]));
            }
        }
        else
        {
            matched = expression.Values.Any(item => Matches(
                EvaluateScalar(tsdb, value is decimal ? SqlScalarOperations.InDecimalContext(item) : item,
                    columns, row, outerScope, memo)));
        }

        if (!matched && sawNull)
            return null;

        return expression.Negated ? !matched : matched;
    }

    /// <summary>
    /// 执行子查询并记忆化（#216）：命中 memo 缓存直接复用；否则带相关性探针执行一次，
    /// 探针未置位（未读任何外层列）则缓存为非相关，供本层后续外层行复用；置位则标记相关、每行照常执行。
    /// 同一顶层 SELECT 的 WHERE、投影、排序、JOIN 和函数参数共享 memo，递归子查询也沿用该实例。
    /// </summary>
    private static SelectExecutionResult ExecuteSubqueryMemoized(
        Tsdb tsdb,
        SelectStatement subquery,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope,
        SubqueryMemo? memo)
    {
        if (memo is not null && memo.TryGetCached(subquery, out var cached))
        {
            memo.RecordCacheHit();
            return cached;
        }

        if (memo is null || memo.IsKnownCorrelated(subquery))
        {
            var inner = new RelationalScope(columns, row, outerScope);
            memo?.RecordExecution();
            return Execute(tsdb, subquery, inner, memo ?? new SubqueryMemo(metrics: null));
        }

        // 首次评估：挂探针执行；未触外层则缓存为非相关。
        var probe = new CorrelationProbe();
        var probedScope = new RelationalScope(columns, row, outerScope, probe);
        memo.RecordExecution();
        var result = Execute(tsdb, subquery, probedScope, memo);
        if (probe.Tripped)
            memo.MarkCorrelated(subquery);
        else
            memo.CacheNonCorrelated(subquery, result);
        return result;
    }

    private static object? EvaluateScalar(
        Tsdb? tsdb,
        SqlExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        return expression switch
        {
            LiteralExpression literal => EvaluateLiteral(literal),
            CastExpression cast => SqlCastOperations.Convert(
                EvaluateScalar(tsdb, cast.TargetType == SqlDataType.Decimal
                    ? SqlScalarOperations.InDecimalContext(cast.Operand) : cast.Operand, columns, row, outerScope, memo), cast.TargetType),
            DurationLiteralExpression duration => duration.Milliseconds,
            IdentifierExpression identifier => GetColumnValue(columns, row, identifier, outerScope),
            UnaryExpression { Operator: SqlUnaryOperator.Negate } unary => SqlScalarOperations.Negate(EvaluateScalar(tsdb, unary.Operand, columns, row, outerScope, memo)),
            BinaryExpression binary when IsArithmeticOperator(binary.Operator) => EvaluateArithmetic(tsdb, binary, columns, row, outerScope, memo),
            BinaryExpression binary when binary.Operator is SqlBinaryOperator.And or SqlBinaryOperator.Or
                || IsComparisonOperator(binary.Operator) => EvaluateKleene(tsdb, binary, columns, row, outerScope, memo),
            UnaryExpression { Operator: SqlUnaryOperator.Not } unary => EvaluateKleene(tsdb, unary, columns, row, outerScope, memo),
            IsNullExpression isNull => EvaluateKleene(tsdb, isNull, columns, row, outerScope, memo),
            InExpression inExpression => EvaluateKleene(tsdb, inExpression, columns, row, outerScope, memo),
            CaseExpression caseExpression => EvaluateCase(tsdb, caseExpression, columns, row, outerScope, memo),
            FunctionCallExpression function => EvaluateFunction(tsdb, function, columns, row, outerScope, memo),
            SubqueryExpression subquery => EvaluateScalarSubquery(tsdb, subquery, columns, row, outerScope, memo),
            ExistsExpression exists => EvaluateExists(tsdb, exists, columns, row, outerScope, memo),
            _ => throw new InvalidOperationException($"关系表表达式暂不支持 '{expression.GetType().Name}'。"),
        };
    }

    private static object? EvaluateCase(
        Tsdb? tsdb,
        CaseExpression expression,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        foreach (var when in expression.WhenClauses)
        {
            if (EvaluateBoolean(tsdb, when.Condition, columns, row, outerScope, memo))
                return EvaluateScalar(tsdb, when.Result, columns, row, outerScope, memo);
        }

        return expression.Else is null
            ? null
            : EvaluateScalar(tsdb, expression.Else, columns, row, outerScope, memo);
    }

    /// <summary>
    /// 在关系结果行及可选外层作用域中计算共享数值算术表达式。
    /// </summary>
    private static object? EvaluateArithmetic(
        Tsdb? tsdb,
        BinaryExpression binary,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        var leftValue = EvaluateScalar(tsdb, binary.Left, columns, row, outerScope, memo);
        var rightValue = EvaluateScalar(tsdb, binary.Right, columns, row, outerScope, memo);
        if (leftValue is decimal || rightValue is decimal)
        {
            leftValue = SqlScalarOperations.ExactDecimalConstant(binary.Left, leftValue);
            rightValue = SqlScalarOperations.ExactDecimalConstant(binary.Right, rightValue);
        }
        return SqlScalarOperations.EvaluateArithmetic(binary.Operator, leftValue, rightValue);
    }

    private static object? EvaluateFunction(
        Tsdb? tsdb,
        FunctionCallExpression function,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        if (function.IsDistinct)
            throw new InvalidOperationException($"函数 '{function.Name}' 不支持 DISTINCT 修饰词。");
        if (IsAggregateFunction(function.Name))
            throw new InvalidOperationException($"聚合函数 '{function.Name}' 只能出现在聚合投影中。");

        if (function.IsStar)
        {
            throw new InvalidOperationException($"关系表函数 {function.Name}(*) 非法。");
        }

        if (string.Equals(function.Name, "json_value", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count == 2
            && function.Arguments[1] is LiteralExpression { Kind: SqlLiteralKind.String, StringValue: var path })
        {
            var json = EvaluateScalar(tsdb, function.Arguments[0], columns, row, outerScope, memo) as string;
            return JsonPathEvaluator.Evaluate(json, path!);
        }

        if (string.Equals(function.Name, "lower", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count == 1)
        {
            return EvaluateScalar(tsdb, function.Arguments[0], columns, row, outerScope, memo)?.ToString()?.ToLowerInvariant();
        }

        if (string.Equals(function.Name, "upper", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count == 1)
        {
            return EvaluateScalar(tsdb, function.Arguments[0], columns, row, outerScope, memo)?.ToString()?.ToUpperInvariant();
        }

        if (string.Equals(function.Name, "coalesce", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count > 0)
        {
            foreach (var argument in function.Arguments)
            {
                var value = EvaluateScalar(tsdb, argument, columns, row, outerScope, memo);
                if (value is not null)
                    return value;
            }

            return null;
        }

        if (string.Equals(function.Name, "regexp_like", StringComparison.OrdinalIgnoreCase))
        {
            if (function.Arguments.Count is < 2 or > 3)
                throw new InvalidOperationException("函数 regexp_like 需要 2~3 个参数。");
            return RegexPatternMatcher.IsMatch(
                EvaluateScalar(tsdb, function.Arguments[0], columns, row, outerScope, memo),
                EvaluateScalar(tsdb, function.Arguments[1], columns, row, outerScope, memo),
                function.Arguments.Count == 3
                    ? EvaluateScalar(tsdb, function.Arguments[2], columns, row, outerScope, memo)
                    : null);
        }

        if (FunctionRegistry.TryGetScalar(function.Name, out var scalarFunction))
        {
            var arguments = function.Arguments
                .Select(argument => EvaluateScalar(tsdb, argument, columns, row, outerScope, memo))
                .ToArray();
            return scalarFunction.Evaluate(arguments);
        }

        throw new InvalidOperationException($"关系表不支持标量函数 '{function.Name}'。");
    }

    /// <summary>
    /// 计算标量子查询。若子查询是相关子查询（引用外层列），会自动通过 <see cref="RelationalScope"/>
    /// 链回退到外层；非相关子查询则等价于早期实现，单独执行一次。
    /// </summary>
    private static object? EvaluateScalarSubquery(
        Tsdb? tsdb,
        SubqueryExpression subquery,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        if (tsdb is null)
            throw new InvalidOperationException("ON / WHERE 中的子查询需要数据库上下文。");

        var result = ExecuteSubqueryMemoized(tsdb, subquery.Select, columns, row, outerScope, memo);
        if (result.Columns.Count != 1)
            throw new InvalidOperationException("标量子查询必须只返回一列。");
        if (result.Rows.Count == 0)
            return null;
        if (result.Rows.Count > 1)
            throw new InvalidOperationException("标量子查询最多只能返回一行。");
        return result.Rows[0][0];
    }

    private static bool EvaluateExists(
        Tsdb? tsdb,
        ExistsExpression exists,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope = null,
        SubqueryMemo? memo = null)
    {
        if (tsdb is null)
            throw new InvalidOperationException("EXISTS 子查询需要数据库上下文。");

        return ExecuteExistsMemoized(tsdb, exists.Select, columns, row, outerScope, memo);
    }

    /// <summary>
    /// 按子查询 AST 身份记忆非相关 EXISTS 的布尔结果；相关查询继续逐外层行执行。
    /// </summary>
    private static bool ExecuteExistsMemoized(
        Tsdb tsdb,
        SelectStatement subquery,
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        RelationalScope? outerScope,
        SubqueryMemo? memo)
    {
        if (memo is not null && memo.TryGetCached(subquery, out var cachedRows))
        {
            memo.RecordCacheHit();
            return cachedRows.Rows.Count != 0;
        }
        if (memo is not null && memo.TryGetExistsCached(subquery, out bool cachedExists))
        {
            memo.RecordCacheHit();
            return cachedExists;
        }

        var activeMemo = memo ?? new SubqueryMemo(metrics: null);
        if (memo is null || memo.IsKnownCorrelated(subquery))
        {
            var innerScope = new RelationalScope(columns, row, outerScope);
            memo?.RecordExecution();
            return ExecuteExistsCore(tsdb, subquery, innerScope, activeMemo);
        }

        // 先绑定外层值再读取候选，保证索引 miss 时也能识别相关性，避免错误缓存 false。
        var probe = new CorrelationProbe();
        var probedScope = new RelationalScope(columns, row, outerScope, probe);
        memo.RecordExecution();
        bool result = ExecuteExistsCore(tsdb, subquery, probedScope, activeMemo);
        if (probe.Tripped)
            memo.MarkCorrelated(subquery);
        else
            memo.CacheNonCorrelatedExists(subquery, result);
        return result;
    }

    /// <summary>
    /// 优先执行单表 EXISTS 快速路径；无法证明等价时回退完整关系子查询执行器。
    /// </summary>
    private static bool ExecuteExistsCore(
        Tsdb tsdb,
        SelectStatement subquery,
        RelationalScope outerScope,
        SubqueryMemo memo)
    {
        if (TryExecuteSingleTableExists(tsdb, subquery, outerScope, memo, out bool result, out string fallbackReason))
            return result;

        memo.RecordExistsFallback(fallbackReason, subquery.Where is not null);
        return Execute(tsdb, subquery, outerScope, memo).Rows.Count != 0;
    }

    /// <summary>
    /// 对可证明等价的普通单表 EXISTS 复用 PK/二级索引候选规划，并在首个真值行停止。
    /// </summary>
    private static bool TryExecuteSingleTableExists(
        Tsdb tsdb,
        SelectStatement subquery,
        RelationalScope outerScope,
        SubqueryMemo memo,
        out bool result,
        out string fallbackReason)
    {
        result = false;
        if (!TryGetSingleTableExistsSchema(tsdb, subquery, out var schema, out fallbackReason))
            return false;
        if (!TryBindExistsWhere(subquery.Where, schema, subquery.TableAlias ?? subquery.Measurement, outerScope, out var boundWhere))
        {
            fallbackReason = "outer_reference_not_safely_bindable";
            return false;
        }

        SqlExecutor.ThrowIfCancellationRequested();
        var candidates = TableSqlExecutor.LoadExistsCandidateRows(
            tsdb.Tables.Open(schema.ObjectName),
            schema,
            boundWhere);
        int examinedRows = 0;
        foreach (var candidate in candidates.Rows)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            examinedRows++;
            if (!TableSqlExecutor.EvaluateWhere(boundWhere, schema, candidate.Values))
                continue;

            memo.RecordExistsFastPath(candidates.Plan, candidates.Rows.Count, examinedRows, earlyExit: true);
            result = true;
            fallbackReason = string.Empty;
            return true;
        }

        memo.RecordExistsFastPath(candidates.Plan, candidates.Rows.Count, examinedRows, earlyExit: false);
        fallbackReason = string.Empty;
        return true;
    }

    /// <summary>
    /// 校验 EXISTS 子查询是否属于无副作用、无阻塞算子的普通单表安全形状。
    /// </summary>
    private static bool TryGetSingleTableExistsSchema(
        Tsdb tsdb,
        SelectStatement subquery,
        out TableSchema schema,
        out string fallbackReason)
    {
        schema = null!;
        if (subquery.FromSubquery is not null
            || subquery.TableValuedFunction is not null
            || subquery.JoinClauses.Count != 0
            || subquery.UnionStatements.Count != 0)
        {
            fallbackReason = "complex_source";
            return false;
        }
        if (subquery.GroupBy.Count != 0
            || subquery.Having is not null
            || subquery.Where is not null && ContainsRelationalStatistics(subquery.Where)
            || subquery.Distinct)
        {
            fallbackReason = "aggregate_or_distinct";
            return false;
        }
        if (subquery.OrderByList.Count != 0 || subquery.Pagination is not null)
        {
            fallbackReason = "ordering_or_pagination";
            return false;
        }

        schema = tsdb.Tables.Catalog.TryGet(subquery.Measurement)!;
        if (schema is null)
        {
            fallbackReason = "source_is_not_table";
            return false;
        }

        string qualifier = subquery.TableAlias ?? subquery.Measurement;
        foreach (var projection in subquery.Projections)
        {
            if (!IsSafeExistsProjection(projection, schema, qualifier))
            {
                fallbackReason = "projection_requires_evaluation";
                return false;
            }
        }

        fallbackReason = string.Empty;
        return true;
    }

    /// <summary>
    /// EXISTS 可跳过常量、星号及有效内表列投影；其他表达式保留旧执行路径以维持异常语义。
    /// </summary>
    private static bool IsSafeExistsProjection(SelectItem projection, TableSchema schema, string qualifier)
    {
        if (projection.Expression is StarExpression)
            return projection.Alias is null;
        if (projection.Expression is LiteralExpression)
            return true;
        return projection.Expression is IdentifierExpression identifier
            && IsInnerTableIdentifier(identifier, schema, qualifier);
    }

    /// <summary>
    /// 把 WHERE 中解析到外层作用域的标识符绑定为运行时值，内表列保持原 AST。
    /// </summary>
    private static bool TryBindExistsWhere(
        SqlExpression? where,
        TableSchema schema,
        string qualifier,
        RelationalScope? outerScope,
        out SqlExpression? boundWhere)
    {
        if (where is null)
        {
            boundWhere = null;
            return true;
        }

        if (TryBindExistsExpression(where, schema, qualifier, outerScope, out var bound))
        {
            boundWhere = bound;
            return true;
        }

        boundWhere = null;
        return false;
    }

    /// <summary>
    /// 递归绑定 EXISTS 谓词；嵌套子查询和单表执行器不支持的节点返回 false 触发回退。
    /// </summary>
    private static bool TryBindExistsExpression(
        SqlExpression expression,
        TableSchema schema,
        string qualifier,
        RelationalScope? outerScope,
        out SqlExpression bound)
    {
        switch (expression)
        {
            case LiteralExpression or DurationLiteralExpression:
                bound = expression;
                return true;

            case IdentifierExpression identifier:
                if (TryGetInnerTableColumn(identifier, schema, qualifier, out var innerColumn, out bool ambiguous))
                {
                    bound = string.Equals(identifier.Name, innerColumn.Name, StringComparison.Ordinal)
                        ? identifier
                        : identifier with { Name = innerColumn.Name };
                    return true;
                }
                if (ambiguous)
                {
                    bound = expression;
                    return false;
                }
                if (outerScope is null || !TryResolveOuterValue(outerScope, identifier, out var outerValue))
                {
                    bound = expression;
                    return false;
                }
                bound = new MaterializedSubqueryValueExpression(outerValue);
                return true;

            case BinaryExpression binary:
                if (!TryBindExistsExpression(binary.Left, schema, qualifier, outerScope, out var left)
                    || !TryBindExistsExpression(binary.Right, schema, qualifier, outerScope, out var right))
                {
                    bound = expression;
                    return false;
                }
                bound = ReferenceEquals(left, binary.Left) && ReferenceEquals(right, binary.Right)
                    ? binary
                    : binary with { Left = left, Right = right };
                return true;

            case UnaryExpression unary:
                if (!TryBindExistsExpression(unary.Operand, schema, qualifier, outerScope, out var operand))
                {
                    bound = expression;
                    return false;
                }
                bound = ReferenceEquals(operand, unary.Operand) ? unary : unary with { Operand = operand };
                return true;

            case IsNullExpression isNull:
                if (!TryBindExistsExpression(isNull.Operand, schema, qualifier, outerScope, out var nullOperand))
                {
                    bound = expression;
                    return false;
                }
                bound = ReferenceEquals(nullOperand, isNull.Operand)
                    ? isNull
                    : isNull with { Operand = nullOperand };
                return true;

            case InExpression { Subquery: null } inExpression:
                if (!TryBindExistsExpression(inExpression.Value, schema, qualifier, outerScope, out var inValue)
                    || !TryBindExistsExpressionList(
                        inExpression.Values,
                        schema,
                        qualifier,
                        outerScope,
                        out var inValues))
                {
                    bound = expression;
                    return false;
                }
                bound = ReferenceEquals(inValue, inExpression.Value) && ReferenceEquals(inValues, inExpression.Values)
                    ? inExpression
                    : inExpression with { Value = inValue, Values = inValues };
                return true;

            case FunctionCallExpression function:
                if (!TryBindExistsExpressionList(
                    function.Arguments,
                    schema,
                    qualifier,
                    outerScope,
                    out var arguments))
                {
                    bound = expression;
                    return false;
                }
                bound = ReferenceEquals(arguments, function.Arguments)
                    ? function
                    : function with { Arguments = arguments };
                return true;

            case CaseExpression caseExpression:
                return TryBindExistsCase(caseExpression, schema, qualifier, outerScope, out bound);

            default:
                bound = expression;
                return false;
        }
    }

    /// <summary>
    /// 绑定表达式列表，并仅在至少一项变化时分配副本。
    /// </summary>
    private static bool TryBindExistsExpressionList(
        IReadOnlyList<SqlExpression> expressions,
        TableSchema schema,
        string qualifier,
        RelationalScope? outerScope,
        out IReadOnlyList<SqlExpression> boundExpressions)
    {
        SqlExpression[]? copy = null;
        for (int i = 0; i < expressions.Count; i++)
        {
            if (!TryBindExistsExpression(expressions[i], schema, qualifier, outerScope, out var bound))
            {
                boundExpressions = expressions;
                return false;
            }
            if (!ReferenceEquals(bound, expressions[i]))
            {
                copy ??= expressions.ToArray();
                copy[i] = bound;
            }
        }

        boundExpressions = copy ?? expressions;
        return true;
    }

    /// <summary>
    /// 绑定 CASE 的条件、结果和 ELSE 分支，保持未变化节点的引用身份。
    /// </summary>
    private static bool TryBindExistsCase(
        CaseExpression expression,
        TableSchema schema,
        string qualifier,
        RelationalScope? outerScope,
        out SqlExpression bound)
    {
        CaseWhenClause[]? clauses = null;
        for (int i = 0; i < expression.WhenClauses.Count; i++)
        {
            var clause = expression.WhenClauses[i];
            if (!TryBindExistsExpression(clause.Condition, schema, qualifier, outerScope, out var condition)
                || !TryBindExistsExpression(clause.Result, schema, qualifier, outerScope, out var result))
            {
                bound = expression;
                return false;
            }
            if (!ReferenceEquals(condition, clause.Condition) || !ReferenceEquals(result, clause.Result))
            {
                clauses ??= expression.WhenClauses.ToArray();
                clauses[i] = clause with { Condition = condition, Result = result };
            }
        }

        SqlExpression? elseExpression = null;
        if (expression.Else is not null
            && !TryBindExistsExpression(expression.Else, schema, qualifier, outerScope, out elseExpression))
        {
            bound = expression;
            return false;
        }

        bound = clauses is null && ReferenceEquals(elseExpression, expression.Else)
            ? expression
            : expression with { WhenClauses = clauses ?? expression.WhenClauses, Else = elseExpression };
        return true;
    }

    /// <summary>
    /// 判断标识符是否由当前内表解析；未限定同名列始终优先绑定内层。
    /// </summary>
    private static bool IsInnerTableIdentifier(
        IdentifierExpression identifier,
        TableSchema schema,
        string qualifier)
        => TryGetInnerTableColumn(identifier, schema, qualifier, out _, out _);

    /// <summary>
    /// 按关系执行器的大小写不敏感规则解析唯一内表列，并显式报告多列歧义。
    /// </summary>
    private static bool TryGetInnerTableColumn(
        IdentifierExpression identifier,
        TableSchema schema,
        string qualifier,
        out TableColumn column,
        out bool ambiguous)
    {
        column = null!;
        ambiguous = false;
        if (identifier.Qualifier is not null && !IdentifierQualifierEquals(qualifier, identifier))
            return false;

        TableColumn? match = null;
        foreach (var schemaColumn in schema.Columns)
        {
            if (!IdentifierNameEquals(schemaColumn.Name, identifier))
                continue;
            if (match is not null)
            {
                ambiguous = true;
                return false;
            }
            match = schemaColumn;
        }

        if (match is null)
            return false;

        column = match;
        return true;
    }

    /// <summary>
    /// 沿外层作用域解析唯一列值，并置位从起点到命中层的相关性探针。
    /// </summary>
    private static bool TryResolveOuterValue(
        RelationalScope outerScope,
        IdentifierExpression identifier,
        out object? value)
    {
        for (RelationalScope? scope = outerScope; scope is not null; scope = scope.Parent)
        {
            int? hit = TryResolveInScope(scope, identifier);
            if (!hit.HasValue)
                continue;

            for (RelationalScope? probeScope = outerScope;
                 probeScope is not null;
                 probeScope = probeScope.Parent)
            {
                probeScope.Probe?.Trip();
                if (ReferenceEquals(probeScope, scope))
                    break;
            }

            value = scope.Row[hit.Value];
            return true;
        }

        value = null;
        return false;
    }

    private static object? GetColumnValue(
        IReadOnlyList<RelColumn> columns,
        IReadOnlyList<object?> row,
        IdentifierExpression identifier,
        RelationalScope? outerScope = null)
    {
        var matches = new List<int>();
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (!IdentifierNameEquals(column.Name, identifier))
                continue;
            if (identifier.Qualifier is not null
                && !IdentifierQualifierEquals(column.Qualifier, identifier))
                continue;
            matches.Add(i);
        }

        if (matches.Count == 0)
        {
            // 内层未命中——若处于相关子查询，沿外层作用域链回退（SQL 标准的列解析顺序）。
            var scope = outerScope;
            while (scope is not null)
            {
                int? outerHit = TryResolveInScope(scope, identifier);
                if (outerHit.HasValue)
                {
                    // #216：命中某外层作用域 = 相关子查询。置位从起点到命中层（含）路径上的所有探针，
                    // 使这些层判定为相关、不缓存该子查询结果。
                    var probeScope = outerScope;
                    while (probeScope is not null)
                    {
                        probeScope.Probe?.Trip();
                        if (ReferenceEquals(probeScope, scope))
                            break;
                        probeScope = probeScope.Parent;
                    }
                    return scope.Row[outerHit.Value];
                }
                scope = scope.Parent;
            }
            throw new InvalidOperationException(identifier.Qualifier is null
                ? $"引用了未知列 '{identifier.Name}'。"
                : $"引用了未知列 '{identifier.Qualifier}.{identifier.Name}'。");
        }
        if (matches.Count > 1)
            throw new InvalidOperationException($"未限定列名 '{identifier.Name}' 存在歧义，请使用表别名限定。");

        return row[matches[0]];
    }

    /// <summary>在单个外层 scope 中尝试解析列名；命中唯一列返回索引，0/多命中返回 null（多匹配视为该层不可见，留给上层判断）。</summary>
    private static int? TryResolveInScope(RelationalScope scope, IdentifierExpression identifier)
    {
        int matchIndex = -1;
        int matchCount = 0;
        for (int i = 0; i < scope.Columns.Count; i++)
        {
            var column = scope.Columns[i];
            if (!IdentifierNameEquals(column.Name, identifier))
                continue;
            if (identifier.Qualifier is not null
                && !IdentifierQualifierEquals(column.Qualifier, identifier))
                continue;
            matchIndex = i;
            matchCount++;
            if (matchCount > 1)
                return null;
        }
        return matchCount == 1 ? matchIndex : null;
    }

    /// <summary>
    /// 融合 ORDER BY 与分页（#214）：ORDER BY + Fetch 上限时走有界 Top-N，避免全量排序仅取 k 行。
    /// </summary>
    private static SelectExecutionResult ApplyOrderByAndPagination(
        SelectExecutionResult result,
        IReadOnlyList<OrderBySpec> orderBy,
        PaginationSpec? pagination)
    {
        if (orderBy.Count == 0)
            return ApplyPagination(result, pagination);

        var sortItems = orderBy.Select(order =>
        {
            if (order.Expression is not IdentifierExpression id)
                throw new InvalidOperationException("关系型 ORDER BY 当前仅支持结果列名。");

            // ORDER BY 可能以 qualifier.name 形式书写（ORDER BY c.name）；与之匹配的结果列名
            // 可能是 "c.name"（由 FormatExpressionName 生成）或裸 "name"（用户用了 alias）。
            // 两种形式都试一遍，避免相关子查询写法因 ORDER BY 失配而被拒绝。
            string qualified = id.Qualifier is null ? id.Name : $"{id.Qualifier}.{id.Name}";
            int columnIndex = FindResultColumn(result.Columns, qualified, id.IsNameBound || id.IsQuoted);
            if (columnIndex < 0)
                columnIndex = FindResultColumn(result.Columns, id.Name, id.IsNameBound || id.IsQuoted);

            if (columnIndex < 0)
                throw new InvalidOperationException($"ORDER BY 引用了结果集中不存在的列 '{qualified}'。");

            return (ColumnIndex: columnIndex, order.Direction);
        }).ToArray();

        var comparer = new ResultRowSortComparer(sortItems);
        var rows = TopN.OrderByThenPaginate(
            result.Rows,
            comparer,
            pagination?.Offset ?? 0,
            pagination?.Fetch,
            SqlSpillCodecs.ReadOnlyRows);
        return result with { Rows = rows };
    }

    private static SelectExecutionResult ApplyOrderByAndPagination(
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows,
        IReadOnlyList<OrderBySpec> orderBy,
        PaginationSpec? pagination)
    {
        var materializedColumns = columns as string[] ?? columns.ToArray();
        var sortItems = orderBy.Select(order =>
        {
            if (order.Expression is not IdentifierExpression id)
                throw new InvalidOperationException("关系型 ORDER BY 当前仅支持结果列名。");
            string qualified = id.Qualifier is null ? id.Name : $"{id.Qualifier}.{id.Name}";
            int columnIndex = FindResultColumn(materializedColumns, qualified, id.IsNameBound || id.IsQuoted);
            if (columnIndex < 0)
                columnIndex = FindResultColumn(materializedColumns, id.Name, id.IsNameBound || id.IsQuoted);
            if (columnIndex < 0)
                throw new InvalidOperationException($"ORDER BY 引用了结果集中不存在的列 '{qualified}'。");
            return (ColumnIndex: columnIndex, order.Direction);
        }).ToArray();
        var comparer = new ResultRowSortComparer(sortItems);
        IReadOnlyList<IReadOnlyList<object?>> selected = TopN.OrderByThenPaginate(
            RetainBranchRows(rows, retainInsertRows: false),
            comparer,
            pagination?.Offset ?? 0,
            pagination?.Fetch,
            SqlSpillCodecs.ReadOnlyRows);
        return new SelectExecutionResult(materializedColumns, selected);
    }

    private static Relation ApplyRelationOrderByAndPagination(
        Tsdb tsdb,
        Relation relation,
        IReadOnlyList<OrderBySpec> orderBy,
        PaginationSpec? pagination,
        RelationalScope? outerScope,
        SubqueryMemo memo)
    {
        if (orderBy.Count == 0)
            return relation;

        IEnumerable<RelationSortRow> candidates = relation.Rows
            .Select(row =>
            {
                if (SqlRowRetentionBudget.Current is { IsInsertSource: false } budget)
                    budget.Retain(row);
                object?[] sortValues = orderBy
                    .Select(order => EvaluateScalar(tsdb, order.Expression, relation.Columns, row, outerScope, memo))
                    .ToArray();
                SqlRowRetentionBudget.RetainForExecution(sortValues);
                return new RelationSortRow(
                    row,
                    sortValues);
            });
        var comparer = new RelationSortComparer(orderBy.Select(static order => order.Direction).ToArray());
        RelationSortRow[] selected = TopN.OrderByThenPaginate(
            candidates,
            comparer,
            pagination?.Offset ?? 0,
            pagination?.Fetch,
            RelationSortRowSpillCodec);
        IEnumerable<object?[]> rows = selected.Select(static row => row.Row);

        return relation with { Rows = rows };
    }

    private sealed record RelationSortRow(object?[] Row, IReadOnlyList<object?> SortValues);

    private static SqlSpillCodec<RelationSortRow> RelationSortRowSpillCodec { get; } = new(
        static item => [(long)item.Row.Length, .. item.Row, .. item.SortValues],
        static values =>
        {
            int rowLength = checked((int)(long)values[0]!);
            var row = new object?[rowLength];
            Array.Copy(values, 1, row, 0, rowLength);
            var sortValues = new object?[values.Length - rowLength - 1];
            Array.Copy(values, rowLength + 1, sortValues, 0, sortValues.Length);
            return new RelationSortRow(row, sortValues);
        },
        // 两段行估算的第二个固定头正好等于编码中 rowLength 标量的引用和载荷，无需组合数组。
        static item => checked(
            SqlSpillRowCodec.EstimateRowBytes(item.Row)
            + SqlSpillRowCodec.EstimateRowBytes(item.SortValues)));

    private sealed class RelationSortComparer(IReadOnlyList<SortDirection> directions) : IComparer<RelationSortRow>
    {
        public int Compare(RelationSortRow? x, RelationSortRow? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;

            for (int i = 0; i < directions.Count; i++)
            {
                var comparison = ScalarComparer.Instance.Compare(x.SortValues[i], y.SortValues[i]);
                if (comparison != 0)
                    return directions[i] == SortDirection.Descending ? -comparison : comparison;
            }

            return 0;
        }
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

    private static int FindResultColumn(IReadOnlyList<string> columns, string name, bool exact = true)
    {
        int match = -1;
        for (int i = 0; i < columns.Count; i++)
        {
            if (!string.Equals(columns[i], name, exact ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                continue;
            if (match >= 0)
                throw new InvalidOperationException($"结果列 '{name}' 存在歧义。");
            match = i;
        }
        return match;
    }

    private static SelectExecutionResult ApplyPagination(SelectExecutionResult result, PaginationSpec? pagination)
    {
        if (pagination is null)
            return result;
        long offset = pagination.Offset;
        if (offset >= result.Rows.Count)
            return result with { Rows = [] };
        long take = pagination.Fetch ?? (result.Rows.Count - offset);
        if (take <= 0)
            return result with { Rows = [] };
        return result with
        {
            Rows = result.Rows.Skip(offset).Take(Math.Min(take, result.Rows.Count - offset)).ToArray(),
        };
    }

    private static SelectExecutionResult ApplyPagination(
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows,
        PaginationSpec? pagination)
    {
        IEnumerable<IReadOnlyList<object?>> selected = rows;
        if (pagination is not null)
        {
            selected = selected.Skip(pagination.Offset);
            if (pagination.Fetch is long fetch)
                selected = selected.Take(fetch);
        }
        var retained = new List<IReadOnlyList<object?>>();
        foreach (IReadOnlyList<object?> row in selected)
        {
            SqlRowRetentionBudget.Current?.Retain(row);
            retained.Add(row);
        }
        return new SelectExecutionResult(columns, retained);
    }

    private static IEnumerable<T> RetainBranchRows<T>(
        IEnumerable<T> rows,
        bool retainInsertRows = true)
        where T : IReadOnlyList<object?>
        => SqlRowRetentionBudget.Current is { } budget
            && (retainInsertRows || !budget.IsInsertSource)
            ? Retain(rows, budget)
            : rows;

    private static IEnumerable<T> Retain<T>(IEnumerable<T> rows, SqlRowRetentionBudget budget)
        where T : IReadOnlyList<object?>
    {
        foreach (T row in rows)
        {
            budget.Retain(row);
            yield return row;
        }
    }

    private static bool ContainsAggregate(IReadOnlyList<SelectItem> items)
        => items.Any(static item => ContainsAggregate(item.Expression));

    /// <summary>
    /// 递归判断标量表达式树中是否包含聚合函数调用。
    /// </summary>
    private static bool ContainsAggregate(SqlExpression expression)
        => expression switch
        {
            FunctionCallExpression function when function.Over is null && IsAggregateFunction(function.Name) => true,
            FunctionCallExpression function => function.Arguments.Any(ContainsAggregate),
            UnaryExpression unary => ContainsAggregate(unary.Operand),
            CastExpression cast => ContainsAggregate(cast.Operand),
            BinaryExpression binary => ContainsAggregate(binary.Left) || ContainsAggregate(binary.Right),
            CaseExpression caseExpression => caseExpression.WhenClauses.Any(when =>
                    ContainsAggregate(when.Condition) || ContainsAggregate(when.Result))
                || (caseExpression.Else is not null && ContainsAggregate(caseExpression.Else)),
            IsNullExpression isNull => ContainsAggregate(isNull.Operand),
            InExpression inExpression => ContainsAggregate(inExpression.Value)
                || inExpression.Values.Any(ContainsAggregate),
            _ => false,
        };

    /// <summary>
    /// 递归枚举关系投影表达式中的聚合调用，供复合聚合表达式预先确定返回数值类型。
    /// </summary>
    private static IEnumerable<FunctionCallExpression> EnumerateAggregateCalls(SqlExpression expression)
    {
        switch (expression)
        {
            case FunctionCallExpression function when IsAggregateFunction(function.Name):
                yield return function;
                yield break;
            case FunctionCallExpression function:
                foreach (var argument in function.Arguments)
                    foreach (var aggregate in EnumerateAggregateCalls(argument))
                        yield return aggregate;
                yield break;
            case UnaryExpression unary:
                foreach (var aggregate in EnumerateAggregateCalls(unary.Operand))
                    yield return aggregate;
                yield break;
            case CastExpression cast:
                foreach (var aggregate in EnumerateAggregateCalls(cast.Operand))
                    yield return aggregate;
                yield break;
            case BinaryExpression binary:
                foreach (var aggregate in EnumerateAggregateCalls(binary.Left))
                    yield return aggregate;
                foreach (var aggregate in EnumerateAggregateCalls(binary.Right))
                    yield return aggregate;
                yield break;
            case CaseExpression caseExpression:
                foreach (var clause in caseExpression.WhenClauses)
                {
                    foreach (var aggregate in EnumerateAggregateCalls(clause.Condition))
                        yield return aggregate;
                    foreach (var aggregate in EnumerateAggregateCalls(clause.Result))
                        yield return aggregate;
                }
                if (caseExpression.Else is not null)
                    foreach (var aggregate in EnumerateAggregateCalls(caseExpression.Else))
                        yield return aggregate;
                yield break;
            case IsNullExpression isNull:
                foreach (var aggregate in EnumerateAggregateCalls(isNull.Operand))
                    yield return aggregate;
                yield break;
            case InExpression inExpression:
                foreach (var aggregate in EnumerateAggregateCalls(inExpression.Value))
                    yield return aggregate;
                foreach (var value in inExpression.Values)
                    foreach (var aggregate in EnumerateAggregateCalls(value))
                        yield return aggregate;
                yield break;
        }
    }

    internal static bool ContainsSubquery(SelectStatement statement)
    {
        foreach (var item in statement.Projections)
            if (ContainsSubquery(item.Expression))
                return true;
        if (statement.Where is not null && ContainsSubquery(statement.Where))
            return true;
        if (statement.GroupBy.Any(ContainsSubquery))
            return true;
        if (statement.Having is not null && ContainsSubquery(statement.Having))
            return true;
        if (statement.OrderByList.Any(order => ContainsSubquery(order.Expression)))
            return true;
        foreach (var join in statement.JoinClauses)
            if (ContainsSubquery(join.On) || (join.Subquery is not null && ContainsSubquery(join.Subquery)))
                return true;
        return statement.FromSubquery is not null && ContainsSubquery(statement.FromSubquery);
    }

    private static bool ContainsSubquery(SqlExpression expression)
        => expression switch
        {
            SubqueryExpression => true,
            ExistsExpression => true,
            UnaryExpression unary => ContainsSubquery(unary.Operand),
            CastExpression cast => ContainsSubquery(cast.Operand),
            IsNullExpression isNull => ContainsSubquery(isNull.Operand),
            BinaryExpression binary => ContainsSubquery(binary.Left) || ContainsSubquery(binary.Right),
            InExpression inExpression => inExpression.Subquery is not null
                || ContainsSubquery(inExpression.Value)
                || inExpression.Values.Any(ContainsSubquery),
            CaseExpression caseExpression => caseExpression.WhenClauses.Any(when =>
                    ContainsSubquery(when.Condition) || ContainsSubquery(when.Result))
                || (caseExpression.Else is not null && ContainsSubquery(caseExpression.Else)),
            FunctionCallExpression function => function.Arguments.Any(ContainsSubquery),
            NamedArgumentExpression named => ContainsSubquery(named.Value),
            _ => false,
        };

    private static bool IsAggregateFunction(string name)
        => string.Equals(name, "count", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "sum", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "min", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "max", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "avg", StringComparison.OrdinalIgnoreCase)
            || IsRelationalStatisticsFunction(name)
            || StringAggregateFunction.IsBuiltIn(name);

    private static bool MatchesGroupBy(SqlExpression expression, IReadOnlyList<SqlExpression> groupBy)
        => groupBy.Any(group => ExpressionEquals(expression, group));

    private static bool ExpressionEquals(SqlExpression left, SqlExpression right)
        => left switch
        {
            IdentifierExpression l when right is IdentifierExpression r =>
                string.Equals(l.Name, r.Name,
                    (l.IsNameBound || l.IsQuoted) && (r.IsNameBound || r.IsQuoted)
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                && string.Equals(l.Qualifier, r.Qualifier,
                    (l.IsNameBound || l.QualifierIsQuoted) && (r.IsNameBound || r.QualifierIsQuoted)
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase),
            FunctionCallExpression { IsStar: false, IsDistinct: false, Over: null } l
                when right is FunctionCallExpression { IsStar: false, IsDistinct: false, Over: null } r
                    && l.Name.Equals("date_trunc", StringComparison.OrdinalIgnoreCase)
                    && r.Name.Equals("date_trunc", StringComparison.OrdinalIgnoreCase)
                    && FunctionRegistry.GetFunctionKind(l.Name) == FunctionKind.Scalar
                    && UserFunctionRegistry.Current?.TryGetScalar(l.Name, out _) != true
                    && l.Arguments.Count == 2 && r.Arguments.Count == 2 =>
                ExpressionEquals(l.Arguments[0], r.Arguments[0])
                && ExpressionEquals(l.Arguments[1], r.Arguments[1]),
            _ => Equals(left, right),
        };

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

    private static void RequireArgumentCount(FunctionCallExpression function, int count)
    {
        if (function.IsStar || function.Arguments.Count != count)
            throw new InvalidOperationException($"函数 '{function.Name}' 期望 {count} 个参数。");
    }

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

    private static bool IsExactNumeric(object? value) => value is
        byte or sbyte or short or ushort or int or uint or long or ulong or decimal;

    private static bool ValuesEqual(object? left, object? right)
        => SqlScalarComparer.ValuesEqual(left, right);

    private sealed class SqlDistinctValueComparer : IEqualityComparer<object?>
    {
        public static SqlDistinctValueComparer Instance { get; } = new();

        public new bool Equals(object? x, object? y) => SqlScalarComparer.ValuesEqual(x, y);

        public int GetHashCode(object? value)
        {
            if (value is null)
                return 0;
            if (value is byte[] bytes)
            {
                var hash = new HashCode();
                hash.Add(typeof(byte[]));
                foreach (byte item in bytes)
                    hash.Add(item);
                return hash.ToHashCode();
            }
            if (value is float[] vector)
            {
                var hash = new HashCode();
                hash.Add(typeof(float[]));
                foreach (float item in vector)
                    hash.Add(item);
                return hash.ToHashCode();
            }
            if (IsNumeric(value))
                return Convert.ToDouble(value, CultureInfo.InvariantCulture).GetHashCode();
            if (value is DateTime dateTime)
                return new DateTimeOffset(dateTime.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
                    : dateTime.ToUniversalTime()).ToUnixTimeMilliseconds().GetHashCode();
            if (value is DateTimeOffset dateTimeOffset)
                return dateTimeOffset.UtcTicks.GetHashCode();
            return value.GetHashCode();
        }
    }

    private static int? CompareScalar(object? left, object? right)
        => SqlScalarComparer.Compare(left, right);

    private static string FormatExpressionName(SqlExpression expression) => expression switch
    {
        IdentifierExpression identifier => identifier.Qualifier is null ? identifier.Name : $"{identifier.Qualifier}.{identifier.Name}",
        LiteralExpression literal => FormatLiteralColumnName(literal),
        FunctionCallExpression function => FormatFunctionColumnName(function),
        _ => expression.GetType().Name,
    };

    private static string FormatFunctionColumnName(FunctionCallExpression function)
    {
        if (function.IsDistinct)
        {
            if (function.IsStar)
                return $"{function.Name.ToLowerInvariant()}(DISTINCT *)";
            if (function.Arguments.Count == 1 && function.Arguments[0] is IdentifierExpression distinctIdentifier)
                return $"{function.Name.ToLowerInvariant()}(DISTINCT {distinctIdentifier.Name})";
            return $"{function.Name.ToLowerInvariant()}(DISTINCT)";
        }
        if (function.IsStar)
            return $"{function.Name.ToLowerInvariant()}(*)";
        if (function.Arguments.Count == 1 && function.Arguments[0] is IdentifierExpression identifier)
            return $"{function.Name.ToLowerInvariant()}({identifier.Name})";
        return function.Name.ToLowerInvariant();
    }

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

    private static string FormatStarColumnName(RelColumn column, Relation relation)
        => relation.Columns.Count(candidate => NameEquals(candidate.Name, column.Name)) > 1
            ? $"{column.Qualifier}.{column.Name}"
            : column.Name;

    /// <summary>
    /// 标识符在绑定阶段解析为存储的原始拼写；执行阶段精确比较已绑定名称。
    /// </summary>
    private static bool NameEquals(string left, string right)
        => string.Equals(left, right, StringComparison.Ordinal);

    private static bool QualifierEquals(string? left, string? right)
        => string.Equals(left, right, StringComparison.Ordinal);

    private static bool IdentifierNameEquals(string name, IdentifierExpression identifier)
        => string.Equals(name, identifier.Name,
            identifier.IsNameBound || identifier.IsQuoted
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static bool IdentifierQualifierEquals(string? qualifier, IdentifierExpression identifier)
        => string.Equals(qualifier, identifier.Qualifier,
            identifier.IsNameBound || identifier.QualifierIsQuoted
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private sealed record Relation(
        IReadOnlyList<RelColumn> Columns,
        IEnumerable<object?[]> Rows,
        RelationalJoinInputEstimate Estimate,
        TableRelationInput? TableInput = null);

    private sealed record TableRelationInput(
        TableStore Store,
        TableSchema Schema,
        string Alias,
        IReadOnlyList<TableColumn> SelectedColumns,
        RelationInputPlan Plan);

    /// <summary>
    /// 关系列描述。<see cref="StaticType"/> 为该列的 schema 静态类型（关系表列已知；子查询 /
    /// 表达式派生列为 null），用于聚合返回类型判定（Q15），避免额外全量预扫。
    /// </summary>
    private sealed record RelColumn(string Qualifier, string Name, string OutputName, TableColumnType? StaticType = null)
    {
        internal SelectColumnInfo? Info { get; init; }
    }

    private sealed record Projection(string Name, SqlExpression Expression, AggregateSpec? Aggregate = null);

    private sealed record AggregateSpec(FunctionCallExpression Function);

    private sealed class GroupKey : IEquatable<GroupKey>
    {
        private readonly object?[] _values;

        public GroupKey(object?[] values) => _values = values;

        internal object?[] Values => _values;

        public bool Equals(GroupKey? other)
        {
            if (other is null || other._values.Length != _values.Length)
                return false;
            for (int i = 0; i < _values.Length; i++)
                if (!ValuesEqual(_values[i], other._values[i]))
                    return false;
            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as GroupKey);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var value in _values)
                hash.Add(JoinValueKey.GetValueHashCode(value));
            return hash.ToHashCode();
        }
    }

    /// <summary>分组键和组内行的磁盘哈希目录，按首次出现顺序枚举组。</summary>
    private sealed class DiskGroupStore
    {
        private const int BucketCount = 64;
        private readonly SqlQueryResources _resources;
        private readonly string?[] _indexPaths = new string?[BucketCount];
        private readonly string _metadataPath;
        private long _nextGroupId;
        private bool _recordedSpill;

        internal DiskGroupStore(SqlQueryResources resources)
        {
            _resources = resources;
            _metadataPath = resources.GetWorkspace().CreateFilePath("group-metadata");
            using BinaryWriter writer = SqlSpillRowCodec.CreateWriter(_metadataPath);
            writer.Write(0L);
        }

        internal void Add(GroupKey key, object?[] row)
        {
            _resources.ThrowIfCancellationRequested();
            string groupPath = FindGroupPath(key) ?? CreateGroup(key);
            long before = new FileInfo(groupPath).Length;
            using (var stream = new FileStream(groupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 64 * 1024))
            {
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                int count = reader.ReadInt32();
                stream.Position = 0;
                using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                writer.Write(checked(count + 1));
                stream.Position = stream.Length;
                SqlSpillRowCodec.WriteRow(writer, row);
            }
            RecordWrite(new FileInfo(groupPath).Length - before);
        }

        internal IEnumerable<IReadOnlyList<object?[]>> EnumerateGroups()
        {
            using BinaryReader reader = SqlSpillRowCodec.CreateReader(_metadataPath);
            long count = reader.ReadInt64();
            for (long i = 0; i < count; i++)
            {
                _resources.ThrowIfCancellationRequested();
                _ = reader.ReadInt64();
                string path = reader.ReadString();
                yield return new DiskGroupRows(path, _resources);
            }
        }

        private string? FindGroupPath(GroupKey key)
        {
            int bucket = (int)((uint)key.GetHashCode() % BucketCount);
            string? path = _indexPaths[bucket];
            if (path is null)
                return null;
            using BinaryReader reader = SqlSpillRowCodec.CreateReader(path);
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                _resources.ThrowIfCancellationRequested();
                _ = reader.ReadInt64();
                string groupPath = reader.ReadString();
                var candidate = new GroupKey(SqlSpillRowCodec.ReadRow(reader));
                if (candidate.Equals(key))
                    return groupPath;
            }
            return null;
        }

        private string CreateGroup(GroupKey key)
        {
            long id = _nextGroupId++;
            string groupPath = _resources.GetWorkspace().CreateFilePath($"group-{id:D8}");
            using (BinaryWriter writer = SqlSpillRowCodec.CreateWriter(groupPath))
                writer.Write(0);

            int bucket = (int)((uint)key.GetHashCode() % BucketCount);
            string indexPath = _indexPaths[bucket]
                ??= _resources.GetWorkspace().CreateFilePath($"group-index-{bucket:D2}");
            if (!File.Exists(indexPath))
            {
                using BinaryWriter initial = SqlSpillRowCodec.CreateWriter(indexPath);
                initial.Write(0);
            }
            AppendIndex(indexPath, id, groupPath, key.Values);
            AppendMetadata(id, groupPath);
            return groupPath;
        }

        private static void AppendIndex(string path, long id, string groupPath, object?[] key)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 64 * 1024);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            int count = reader.ReadInt32();
            stream.Position = 0;
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(checked(count + 1));
            stream.Position = stream.Length;
            writer.Write(id);
            writer.Write(groupPath);
            SqlSpillRowCodec.WriteRow(writer, key);
        }

        private void AppendMetadata(long id, string groupPath)
        {
            long before = new FileInfo(_metadataPath).Length;
            using (var stream = new FileStream(_metadataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 64 * 1024))
            {
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                long count = reader.ReadInt64();
                stream.Position = 0;
                using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                writer.Write(checked(count + 1));
                stream.Position = stream.Length;
                writer.Write(id);
                writer.Write(groupPath);
            }
            RecordWrite(new FileInfo(_metadataPath).Length - before);
        }

        private void RecordWrite(long bytes)
        {
            if (_recordedSpill)
                SqlExecutionTelemetry.RecordSpillBytes(bytes);
            else
            {
                SqlExecutionTelemetry.RecordSpill(bytes);
                _recordedSpill = true;
            }
        }
    }

    /// <summary>不把超大单组重新物化到内存的只读行列表。</summary>
    private sealed class DiskGroupRows : IReadOnlyList<object?[]>
    {
        private readonly string _path;
        private readonly SqlQueryResources _resources;

        internal DiskGroupRows(string path, SqlQueryResources resources)
        {
            _path = path;
            _resources = resources;
            using BinaryReader reader = SqlSpillRowCodec.CreateReader(path);
            Count = reader.ReadInt32();
        }

        public int Count { get; }

        public object?[] this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                if (index >= Count)
                    throw new ArgumentOutOfRangeException(nameof(index));
                using BinaryReader reader = SqlSpillRowCodec.CreateReader(_path);
                _ = reader.ReadInt32();
                object?[] row = [];
                for (int i = 0; i <= index; i++)
                {
                    _resources.ThrowIfCancellationRequested();
                    row = SqlSpillRowCodec.ReadRow(reader);
                }
                return row;
            }
        }

        public IEnumerator<object?[]> GetEnumerator()
        {
            using BinaryReader reader = SqlSpillRowCodec.CreateReader(_path);
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                _resources.ThrowIfCancellationRequested();
                yield return SqlSpillRowCodec.ReadRow(reader);
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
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

    private static TableSchema? ResolveTable(Tsdb tsdb, SelectStatement statement)
        => statement.SourceQualifiedName is { } qualified
            ? tsdb.Tables.Catalog.Resolve(qualified.SchemaName, qualified.SchemaIsQuoted, qualified.Name, qualified.NameIsQuoted)
            : tsdb.Tables.Catalog.TryGet(statement.Measurement);

    private static TableSchema? ResolveTable(Tsdb tsdb, JoinClause join)
        => join.TableQualifiedName is { } qualified
            ? tsdb.Tables.Catalog.Resolve(qualified.SchemaName, qualified.SchemaIsQuoted, qualified.Name, qualified.NameIsQuoted)
            : tsdb.Tables.Catalog.TryGet(join.TableName);
}

/// <summary>
/// 单表 EXISTS 的 EXPLAIN 描述，字段直接对应运行时快速路径证据。
/// </summary>
/// <param name="Measurement">内层关系表名。</param>
/// <param name="AccessPath">运行时将使用的访问路径。</param>
/// <param name="IndexName">命中的索引名。</param>
/// <param name="EstimatedCandidateRows">基于当前行数上界的候选估算。</param>
/// <param name="EarlyExit">候选复检是否启用首个真值行早停；不表示存储层流式读取。</param>
/// <param name="HasResidualPredicate">是否仍需完整谓词复检。</param>
/// <param name="FallbackReason">索引或快速路径回退原因。</param>
internal sealed record RelationalExistsExplainPlan(
    string Measurement,
    string AccessPath,
    string? IndexName,
    long EstimatedCandidateRows,
    bool EarlyExit,
    bool HasResidualPredicate,
    string? FallbackReason,
    double? EstimatedRowWidth = null,
    long? EstimatedLogicalReads = null,
    double? EstimatedCost = null,
    string? EstimateSource = null,
    long? StatisticsSequence = null,
    long? StatisticsFreshnessMilliseconds = null,
    string? CandidatePlans = null);

/// <summary>非相关 IN/NOT IN 的 Hash membership 物理计划。</summary>
internal sealed record RelationalMembershipExplainPlan(
    string Operator,
    long OuterRows,
    long InnerRows,
    bool NullAware);

/// <summary>
/// 关系 SELECT 子查询记忆化的内部执行指标，仅用于回归测试和性能基准。
/// </summary>
internal sealed class RelationalSelectExecutionMetrics
{
    /// <summary>未命中缓存、实际进入子查询执行器的次数。</summary>
    public int SubqueryExecutionCount { get; private set; }

    /// <summary>非相关子查询结果的缓存命中次数。</summary>
    public int SubqueryCacheHitCount { get; private set; }

    /// <summary>成功进入单表 EXISTS 快速路径的执行次数。</summary>
    public int ExistsFastPathExecutionCount { get; private set; }

    /// <summary>EXISTS 快速路径实际复检的候选行总数。</summary>
    public long ExistsRowsExamined { get; private set; }

    /// <summary>EXISTS 在首个真值候选处提前停止的次数。</summary>
    public int ExistsEarlyExitCount { get; private set; }

    /// <summary>因查询形状不安全而回退完整关系执行器的次数。</summary>
    public int ExistsFallbackExecutionCount { get; private set; }

    /// <summary>最近一次 EXISTS 快速路径实际使用的访问路径。</summary>
    public string? LastExistsAccessPath { get; private set; }

    /// <summary>最近一次 EXISTS 快速路径实际使用的索引名。</summary>
    public string? LastExistsIndexName { get; private set; }

    /// <summary>最近一次 EXISTS 访问是否仍需执行残余谓词。</summary>
    public bool? LastExistsHasResidualPredicate { get; private set; }

    /// <summary>最近一次 EXISTS 回退完整关系执行器的稳定原因。</summary>
    public string? LastExistsFallbackReason { get; private set; }

    /// <summary>实际收到单表 WHERE 谓词的关系输入数。</summary>
    public int InputPredicatePushdownCount { get; private set; }

    /// <summary>实际裁剪了至少一列的关系输入数。</summary>
    public int InputProjectionPushdownCount { get; private set; }

    /// <summary>实际收到安全 LIMIT 窗口的关系输入数。</summary>
    public int InputLimitPushdownCount { get; private set; }

    /// <summary>关系输入访问路径返回的候选行总数。</summary>
    public long InputCandidateRows { get; private set; }

    /// <summary>关系输入谓词复检及安全 LIMIT 后保留的行总数。</summary>
    public long InputRetainedRows { get; private set; }

    /// <summary>关系输入裁剪前的列数总和。</summary>
    public long InputSourceColumns { get; private set; }

    /// <summary>关系输入裁剪后的列数总和。</summary>
    public long InputProjectedColumns { get; private set; }

    /// <summary>实际执行的 Hash Join 次数。</summary>
    public int HashJoinExecutionCount { get; private set; }

    /// <summary>选择左侧作为 Hash build 输入的次数。</summary>
    public int HashJoinLeftBuildCount { get; private set; }

    /// <summary>选择右侧作为 Hash build 输入的次数。</summary>
    public int HashJoinRightBuildCount { get; private set; }

    /// <summary>最近一次 Hash Join 的 build side。</summary>
    public string? LastHashJoinBuildSide { get; private set; }

    /// <summary>最近一次 Hash Join 的估算 build 行数。</summary>
    public long LastHashJoinEstimatedBuildRows { get; private set; }

    /// <summary>最近一次 Hash Join 的估算 build 字节数。</summary>
    public double LastHashJoinEstimatedBuildBytes { get; private set; }

    /// <summary>最近一次 Hash Join 实际枚举的 build 行数。</summary>
    public long LastHashJoinActualBuildRows { get; private set; }

    /// <summary>最近一次 Hash Join 实际枚举的 probe 行数。</summary>
    public long LastHashJoinActualProbeRows { get; private set; }

    /// <summary>最近一次关系 JOIN 使用的物理算子。</summary>
    public string? LastJoinOperator { get; private set; }

    /// <summary>最近一次索引或有序 JOIN 使用的索引名。</summary>
    public string? LastJoinIndexName { get; private set; }

    /// <summary>最近一次非 Hash JOIN 实际枚举的 probe/比较行数。</summary>
    public long LastJoinProbeRows { get; private set; }

    /// <summary>最近一次 index nested-loop 的索引探测次数。</summary>
    public long LastJoinLookupCount { get; private set; }

    /// <summary>最近一次非 Hash JOIN 读取或生成的候选行数。</summary>
    public long LastJoinCandidateRows { get; private set; }

    /// <summary>非相关 IN 子查询 Hash membership 的 probe 次数。</summary>
    public long SemiJoinProbeCount { get; private set; }

    /// <summary>非相关 NOT IN 子查询 Hash membership 的 probe 次数。</summary>
    public long AntiJoinProbeCount { get; private set; }

    /// <summary>最近一次 membership Hash 构建读取的内表行数。</summary>
    public long LastMembershipBuildRows { get; private set; }

    /// <summary>最近一次有限枚举选出的输入别名顺序。</summary>
    public string? LastJoinOrder { get; private set; }

    /// <summary>最近一次 join-order 枚举评估的有效候选数。</summary>
    public int LastJoinOrderCandidateCount { get; private set; }

    /// <summary>最近一次 join-order 是否改变声明顺序。</summary>
    public bool LastJoinOrderReordered { get; private set; }

    /// <summary>join-order 未枚举或回退时的稳定原因。</summary>
    public string? LastJoinOrderFallbackReason { get; private set; }

    /// <summary>记录一次实际子查询执行。</summary>
    internal void RecordSubqueryExecution() => SubqueryExecutionCount++;

    /// <summary>记录一次非相关子查询缓存命中。</summary>
    internal void RecordSubqueryCacheHit() => SubqueryCacheHitCount++;

    /// <summary>记录一次 EXISTS 快速路径及其候选检查证据。</summary>
    internal void RecordExistsFastPath(TableExistsAccessPlan plan, int examinedRows, bool earlyExit)
    {
        ExistsFastPathExecutionCount++;
        ExistsRowsExamined += examinedRows;
        if (earlyExit)
            ExistsEarlyExitCount++;
        LastExistsAccessPath = plan.AccessPath;
        LastExistsIndexName = plan.IndexName;
        LastExistsHasResidualPredicate = plan.HasResidualPredicate;
        LastExistsFallbackReason = plan.FallbackReason;
    }

    /// <summary>记录一次无法证明等价的 EXISTS 回退。</summary>
    internal void RecordExistsFallback(string reason, bool hasResidualPredicate)
    {
        ExistsFallbackExecutionCount++;
        LastExistsAccessPath = "relational_fallback";
        LastExistsIndexName = null;
        LastExistsHasResidualPredicate = hasResidualPredicate;
        LastExistsFallbackReason = reason;
    }

    /// <summary>累加一次关系输入下推的执行证据。</summary>
    internal void RecordRelationInput(
        bool predicatePushed,
        bool limitPushed,
        int sourceColumns,
        int projectedColumns,
        long candidateRows,
        long retainedRows)
    {
        if (predicatePushed)
            InputPredicatePushdownCount++;
        if (projectedColumns < sourceColumns)
            InputProjectionPushdownCount++;
        if (limitPushed)
            InputLimitPushdownCount++;
        InputCandidateRows += candidateRows;
        InputRetainedRows += retainedRows;
        InputSourceColumns += sourceColumns;
        InputProjectedColumns += projectedColumns;
    }

    /// <summary>记录一次 Hash Join build side 选择及实际输入规模。</summary>
    internal void RecordHashJoin(
        RelationalHashBuildSide buildSide,
        RelationalJoinInputEstimate buildEstimate,
        long actualBuildRows,
        long actualProbeRows)
    {
        HashJoinExecutionCount++;
        if (buildSide == RelationalHashBuildSide.Left)
            HashJoinLeftBuildCount++;
        else
            HashJoinRightBuildCount++;
        LastHashJoinBuildSide = buildSide == RelationalHashBuildSide.Left ? "left" : "right";
        LastHashJoinEstimatedBuildRows = buildEstimate.Rows;
        LastHashJoinEstimatedBuildBytes = buildEstimate.EstimatedBytes;
        LastHashJoinActualBuildRows = actualBuildRows;
        LastHashJoinActualProbeRows = actualProbeRows;
        LastJoinOperator = "hash_join";
        LastJoinIndexName = null;
        LastJoinProbeRows = actualProbeRows;
        LastJoinLookupCount = 0;
        LastJoinCandidateRows = actualBuildRows;
    }

    /// <summary>记录 index nested-loop 或 merge join 的实际输入证据。</summary>
    internal void RecordJoinOperator(
        string operatorName,
        string? indexName,
        long probeRows,
        long lookupCount,
        long candidateRows)
    {
        LastJoinOperator = operatorName;
        LastJoinIndexName = indexName;
        LastJoinProbeRows = probeRows;
        LastJoinLookupCount = lookupCount;
        LastJoinCandidateRows = candidateRows;
    }

    /// <summary>记录一次 semijoin/antijoin membership probe。</summary>
    internal void RecordMembershipJoin(bool negated, bool built, int buildRows)
    {
        if (negated)
            AntiJoinProbeCount++;
        else
            SemiJoinProbeCount++;
        if (built)
            LastMembershipBuildRows = buildRows;
    }

    /// <summary>记录有限 join-order 搜索的决策。</summary>
    internal void RecordJoinOrder(
        string order,
        int candidateCount,
        bool reordered,
        string? fallbackReason)
    {
        LastJoinOrder = order;
        LastJoinOrderCandidateCount = candidateCount;
        LastJoinOrderReordered = reordered;
        LastJoinOrderFallbackReason = fallbackReason;
    }
}
