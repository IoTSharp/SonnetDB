using System.Diagnostics.CodeAnalysis;
using System.Text;
using SonnetDB.Catalog;
using SonnetDB.Documents;
using SonnetDB.Model;
using SonnetDB.Query.Functions.Aggregates;
using SonnetDB.Query.Functions.Control;
using SonnetDB.Query.Functions.Window;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;
using SonnetDB.Storage.Format;

namespace SonnetDB.Query.Functions;

/// <summary>
/// 内置函数注册表；当前承载聚合函数、标量函数与窗口函数。
/// </summary>
public static class FunctionRegistry
{
    private const int MaxPaddingResultLength = 1_048_576;
    private static readonly UTF8Encoding _paddingUtf8Encoding = new(false, true);

    private static readonly IAggregateFunction[] _aggregateFunctionList = CreateAggregateFunctionList();
    private static readonly IScalarFunction[] _scalarFunctionList = CreateScalarFunctionList();
    private static readonly IWindowFunction[] _windowFunctionList = CreateWindowFunctionList();

    private static readonly IReadOnlyDictionary<string, IAggregateFunction> _aggregateFunctions =
        CreateFunctionsByName(_aggregateFunctionList);

    private static readonly IReadOnlyDictionary<string, IScalarFunction> _scalarFunctions =
        CreateFunctionsByName(_scalarFunctionList);

    private static readonly IReadOnlyDictionary<string, IWindowFunction> _windowFunctions =
        CreateFunctionsByName(_windowFunctionList);

    private static readonly IReadOnlyDictionary<Aggregator, IAggregateFunction> _aggregateFunctionsByLegacy =
        CreateAggregateFunctionsByLegacy(_aggregateFunctionList);

    /// <summary>返回所有已注册内置聚合函数。</summary>
    public static IReadOnlyCollection<IAggregateFunction> AggregateFunctions => _aggregateFunctionList;

    /// <summary>返回所有已注册内置标量函数。</summary>
    public static IReadOnlyCollection<IScalarFunction> ScalarFunctions => _scalarFunctionList;

    /// <summary>返回所有已注册内置窗口函数。</summary>
    public static IReadOnlyCollection<IWindowFunction> WindowFunctions => _windowFunctionList;

    /// <summary>按函数名查找聚合函数（大小写不敏感）。</summary>
    public static bool TryGetAggregate(string name, [MaybeNullWhen(false)] out IAggregateFunction function)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (SqlSequenceRuntime.IsNext(name)) { function = null; return false; }
        var udf = UserFunctionRegistry.Current;
        if (udf is not null && udf.TryGetAggregate(name, out function))
            return true;
        return _aggregateFunctions.TryGetValue(name, out function);
    }

    /// <summary>按函数名查找标量函数（大小写不敏感）。</summary>
    public static bool TryGetScalar(string name, [MaybeNullWhen(false)] out IScalarFunction function)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (SqlSequenceRuntime.IsNext(name))
            return _scalarFunctions.TryGetValue(name, out function);
        var udf = UserFunctionRegistry.Current;
        if (udf is not null && udf.TryGetScalar(name, out function))
            return true;
        return _scalarFunctions.TryGetValue(name, out function);
    }

    /// <summary>按函数名查找窗口函数（大小写不敏感）。</summary>
    public static bool TryGetWindow(string name, [MaybeNullWhen(false)] out IWindowFunction function)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (SqlSequenceRuntime.IsNext(name)) { function = null; return false; }
        var udf = UserFunctionRegistry.Current;
        if (udf is not null && udf.TryGetWindow(name, out function))
            return true;
        return _windowFunctions.TryGetValue(name, out function);
    }

    /// <summary>判断函数名属于哪一类内置函数。</summary>
    public static FunctionKind GetFunctionKind(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (SqlSequenceRuntime.IsNext(name)) return FunctionKind.Scalar;
        var udf = UserFunctionRegistry.Current;
        if (udf is not null)
        {
            if (udf.TryGetAggregate(name, out _)) return FunctionKind.Aggregate;
            if (udf.TryGetScalar(name, out _)) return FunctionKind.Scalar;
            if (udf.TryGetWindow(name, out _)) return FunctionKind.Window;
            if (udf.TryGetTableValuedFunction(name, out _)) return FunctionKind.TableValued;
        }
        if (_aggregateFunctions.ContainsKey(name)) return FunctionKind.Aggregate;
        if (_scalarFunctions.ContainsKey(name)) return FunctionKind.Scalar;
        if (_windowFunctions.ContainsKey(name)) return FunctionKind.Window;
        return FunctionKind.Unknown;
    }

    /// <summary>按 legacy 聚合枚举查找内置聚合函数。</summary>
    public static IAggregateFunction GetAggregate(Aggregator aggregator)
        => _aggregateFunctionsByLegacy.TryGetValue(aggregator, out var function)
            ? function
            : throw new InvalidOperationException($"未找到与 {aggregator} 对应的内置聚合函数。");

    private static IAggregateFunction[] CreateAggregateFunctionList() =>
    [
        new BuiltInAggregateFunction(
            "count", Aggregator.Count, AggregateFieldTypes.All, allowsStarArgument: true),
        new BuiltInAggregateFunction(
            "sum", Aggregator.Sum, AggregateFieldTypes.Numeric | AggregateFieldTypes.Boolean),
        new BuiltInAggregateFunction(
            "min", Aggregator.Min, AggregateFieldTypes.Categorical),
        new BuiltInAggregateFunction(
            "max", Aggregator.Max, AggregateFieldTypes.Categorical),
        new BuiltInAggregateFunction(
            "avg", Aggregator.Avg, AggregateFieldTypes.Numeric | AggregateFieldTypes.Boolean),
        new BuiltInAggregateFunction(
            "first", Aggregator.First, AggregateFieldTypes.All),
        new BuiltInAggregateFunction(
            "last", Aggregator.Last, AggregateFieldTypes.All),
        new StringAggregateFunction("string_agg"),
        new StringAggregateFunction("group_concat"),
        // Tier 2 — 扩展聚合（PR #52）
        new StddevFunction(),
        new VarianceFunction(),
        new SpreadFunction(),
        new ModeFunction(),
        new FixedPercentileFunction("median", 0.5),
        new PercentileFunction(),
        new FixedPercentileFunction("p50", 0.50),
        new FixedPercentileFunction("p90", 0.90),
        new FixedPercentileFunction("p95", 0.95),
        new FixedPercentileFunction("p99", 0.99),
        new TDigestAggFunction(),
        new DistinctCountFunction(),
        new HistogramFunction(),
        new CentroidFunction(),
        new TrajectoryLengthFunction(),
        new TrajectoryCentroidFunction(),
        new TrajectoryBboxFunction(),
        new TrajectorySpeedMaxFunction(),
        new TrajectorySpeedAvgFunction(),
        new TrajectorySpeedP95Function(),
        // Tier 4 — PID 控制律（PR #54）
        new PidAggregateFunction(),
        new PidEstimateFunction(),
    ];

    private static IScalarFunction[] CreateScalarFunctionList() =>
    [
        new BuiltInScalarFunction("nextval", 1, 1, SqlSequenceRuntime.Next),
        new BuiltInScalarFunction("abs", 1, 1, static args => Math.Abs(RequireDouble(args[0], "abs"))),
        new BuiltInScalarFunction("round", 1, 2, EvaluateRound),
        new BuiltInScalarFunction("sqrt", 1, 1, static args => Math.Sqrt(RequireDouble(args[0], "sqrt"))),
        new BuiltInScalarFunction("log", 1, 2, EvaluateLog),
        new BuiltInScalarFunction("ceil", 1, 1, EvaluateCeil),
        new BuiltInScalarFunction("ceiling", 1, 1, EvaluateCeiling),
        new BuiltInScalarFunction("floor", 1, 1, EvaluateFloor),
        new BuiltInScalarFunction("exp", 1, 1, EvaluateExp),
        new BuiltInScalarFunction("power", 2, 2, EvaluatePower),
        new BuiltInScalarFunction("pow", 2, 2, EvaluatePow),
        new BuiltInScalarFunction("shift_left", 2, 2, static args => EvaluateShift(args, left: true)),
        new BuiltInScalarFunction("shift_right", 2, 2, static args => EvaluateShift(args, left: false)),
        new BuiltInScalarFunction("parse_uint64", 1, 1, SqlUnsignedIntegerFunctions.ParseUInt64),
        new BuiltInScalarFunction("bit_and_uint64", 2, 2, SqlUnsignedBitwiseFunctions.BitAnd),
        new BuiltInScalarFunction("bit_or_uint64", 2, 2, SqlUnsignedBitwiseFunctions.BitOr),

        new BuiltInScalarFunction("uuid", 0, 0, static _ => Guid.NewGuid().ToString("D")),
        new BuiltInScalarFunction("sin", 1, 1, static args => EvaluateTrigonometric(args, "sin")),
        new BuiltInScalarFunction("cos", 1, 1, static args => EvaluateTrigonometric(args, "cos")),
        new BuiltInScalarFunction("tan", 1, 1, static args => EvaluateTrigonometric(args, "tan")),
        new BuiltInScalarFunction("asin", 1, 1, static args => EvaluateTrigonometric(args, "asin")),
        new BuiltInScalarFunction("acos", 1, 1, static args => EvaluateTrigonometric(args, "acos")),
        new BuiltInScalarFunction("atan", 1, 1, static args => EvaluateTrigonometric(args, "atan")),
        new BuiltInScalarFunction("atan2", 2, 2, static args => EvaluateTrigonometric(args, "atan2")),
        new BuiltInScalarFunction("coalesce", 1, int.MaxValue, EvaluateCoalesce),
        new BuiltInScalarFunction("nullif", 2, 2, EvaluateNullIf),
        new BuiltInScalarFunction("concat", 1, int.MaxValue, EvaluateConcat),
        new BuiltInScalarFunction("lower", 1, 1, EvaluateLower),
        new BuiltInScalarFunction("upper", 1, 1, EvaluateUpper),
        new BuiltInScalarFunction("trim", 1, 2, EvaluateTrim),
        new BuiltInScalarFunction("btrim", 1, 2, EvaluateBTrim),
        new BuiltInScalarFunction("ltrim", 1, 2, EvaluateLTrim),
        new BuiltInScalarFunction("rtrim", 1, 2, EvaluateRTrim),
        new BuiltInScalarFunction("length", 1, 1, EvaluateLength),
        new BuiltInScalarFunction("char_length", 1, 1, EvaluateLength),
        new BuiltInScalarFunction("lpad", 2, 3, static args => EvaluatePadding(args, left: true)),
        new BuiltInScalarFunction("rpad", 2, 3, static args => EvaluatePadding(args, left: false)),
        new BuiltInScalarFunction("substring", 2, 3, EvaluateSubstring),
        new BuiltInScalarFunction("substr", 2, 3, EvaluateSubstring),
        new BuiltInScalarFunction("position", 2, 2, EvaluatePosition),
        new BuiltInScalarFunction("replace", 3, 3, EvaluateReplace),
        new BuiltInScalarFunction("left", 2, 2, EvaluateLeft),
        new BuiltInScalarFunction("right", 2, 2, EvaluateRight),
        new BuiltInScalarFunction("starts_with", 2, 2, EvaluateStartsWith),
        new BuiltInScalarFunction("startswith", 2, 2, EvaluateStartsWith),
        new BuiltInScalarFunction("ends_with", 2, 2, EvaluateEndsWith),
        new BuiltInScalarFunction("endswith", 2, 2, EvaluateEndsWith),
        new BuiltInScalarFunction("contains", 2, 2, EvaluateContains),
        new BuiltInScalarFunction("json_value", 2, 2, JsonDynamicSqlFunctions.Value),
        new BuiltInScalarFunction("json_object", 0, 4096, JsonDynamicSqlFunctions.CreateObject),
        new BuiltInScalarFunction("json_exists", 2, 2, JsonSqlFunctions.Exists),
        new BuiltInScalarFunction("json_array_length", 2, 2, JsonSqlFunctions.ArrayLength),
        new BuiltInScalarFunction("json_contains", 3, 3, JsonSqlFunctions.Contains),
        new BuiltInScalarFunction("json_set_value", 3, 4, JsonSqlFunctions.SetValue),
        new BuiltInScalarFunction("regexp_like", 2, 3, static args =>
            RegexPatternMatcher.IsMatch(args[0], args[1], args.Count == 3 ? args[2] : null)),
        new BuiltInScalarFunction("current_datetime", 0, 0, SqlDateTimeFunctions.CurrentDateTime),
        new BuiltInScalarFunction("current_utc_datetime", 0, 0, SqlDateTimeFunctions.CurrentUtcDateTime),
        new BuiltInScalarFunction("current_datetime_offset", 0, 0, SqlDateTimeFunctions.CurrentDateTimeOffset),
        new BuiltInScalarFunction("current_utc_datetime_offset", 0, 0, SqlDateTimeFunctions.CurrentUtcDateTimeOffset),
        new BuiltInScalarFunction("date_only", 1, 1, SqlDateTimeFunctions.DateOnly),
        new BuiltInScalarFunction("date_part", 2, 2, SqlDateTimeFunctions.DatePart),
        new BuiltInScalarFunction("date_trunc", 2, 2, SqlDateTimeFunctions.DateTrunc),
        new BuiltInScalarFunction("date_add", 3, 3, SqlDateTimeFunctions.DateAdd),
        new BuiltInScalarFunction("date_diff", 3, 3, SqlDateTimeFunctions.DateDiff),
        new BuiltInScalarFunction("datediff", 3, 3, SqlDateTimeFunctions.DateDiff),
        new BuiltInScalarFunction("date_format", 2, 2, SqlDateTimeFunctions.DateFormat),
        new BuiltInScalarFunction("format_datetime", 2, 2, SqlDateTimeFunctions.DateFormat),
        new BuiltInScalarFunction("strftime", 2, 2, SqlDateTimeFunctions.Strftime),
        new BuiltInScalarFunction("to_char", 2, 2, SqlDateTimeFunctions.DateFormat),
        new BuiltInScalarFunction("date_add_datetime", 3, 3, SqlDateTimeFunctions.DateAddDateTime),
        new BuiltInScalarFunction("date_add_datetime_offset", 3, 3, SqlDateTimeFunctions.DateAddDateTimeOffset),
        new BuiltInScalarFunction("to_unix_milliseconds", 1, 1, SqlDateTimeFunctions.ToUnixTimeMilliseconds),
        new BuiltInScalarFunction("to_unix_seconds", 1, 1, SqlDateTimeFunctions.ToUnixTimeSeconds),
        new BuiltInScalarFunction("to_datetime", 1, 1, SqlDateTimeFunctions.ToDateTime),
        new BuiltInScalarFunction("to_utc_datetime", 1, 1, SqlDateTimeFunctions.ToUtcDateTime),
        new BuiltInScalarFunction("to_local_datetime", 1, 1, SqlDateTimeFunctions.ToLocalDateTime),
        new BuiltInScalarFunction("modbus_int32", 3, 3, ModbusRegisterFunctions.DecodeInt32),
        new BuiltInScalarFunction("modbus_uint32", 3, 3, ModbusRegisterFunctions.DecodeUInt32),
        new BuiltInScalarFunction("modbus_float32", 3, 3, ModbusRegisterFunctions.DecodeFloat32),
        new BuiltInScalarFunction("cosine_distance", 2, 2, EvaluateCosineDistance),
        new BuiltInScalarFunction("l2_distance", 2, 2, EvaluateL2Distance),
        new BuiltInScalarFunction("inner_product", 2, 2, EvaluateInnerProduct),
        new BuiltInScalarFunction("vector_norm", 1, 1, EvaluateVectorNorm),
        new BuiltInScalarFunction("lat", 1, 1, static args => RequireGeoPoint(args[0], "lat").Lat),
        new BuiltInScalarFunction("lon", 1, 1, static args => RequireGeoPoint(args[0], "lon").Lon),
        new BuiltInScalarFunction("geo_distance", 2, 2, EvaluateGeoDistance),
        new BuiltInScalarFunction("geo_bearing", 2, 2, EvaluateGeoBearing),
        new BuiltInScalarFunction("geo_within", 4, 4, EvaluateGeoWithin),
        new BuiltInScalarFunction("geo_bbox", 5, 5, EvaluateGeoBbox),
        new BuiltInScalarFunction("geo_speed", 3, 3, EvaluateGeoSpeed),
        new BuiltInScalarFunction("geo_transform", 3, 3, EvaluateGeoTransform),
        new BuiltInScalarFunction("geo_wgs84_to_gcj02", 1, 1, static args => GeoCoordinateTransforms.Wgs84ToGcj02(RequireGeoPoint(args[0], "geo_wgs84_to_gcj02"))),
        new BuiltInScalarFunction("geo_gcj02_to_wgs84", 1, 1, static args => GeoCoordinateTransforms.Gcj02ToWgs84(RequireGeoPoint(args[0], "geo_gcj02_to_wgs84"))),
        new BuiltInScalarFunction("geo_gcj02_to_bd09", 1, 1, static args => GeoCoordinateTransforms.Gcj02ToBd09(RequireGeoPoint(args[0], "geo_gcj02_to_bd09"))),
        new BuiltInScalarFunction("geo_bd09_to_gcj02", 1, 1, static args => GeoCoordinateTransforms.Bd09ToGcj02(RequireGeoPoint(args[0], "geo_bd09_to_gcj02"))),
        new BuiltInScalarFunction("geo_wgs84_to_bd09", 1, 1, static args => GeoCoordinateTransforms.Transform(RequireGeoPoint(args[0], "geo_wgs84_to_bd09"), GeoCoordinateSystem.Wgs84, GeoCoordinateSystem.Bd09)),
        new BuiltInScalarFunction("geo_bd09_to_wgs84", 1, 1, static args => GeoCoordinateTransforms.Transform(RequireGeoPoint(args[0], "geo_bd09_to_wgs84"), GeoCoordinateSystem.Bd09, GeoCoordinateSystem.Wgs84)),
        new BuiltInScalarFunction("st_distance", 2, 2, EvaluateGeoDistance),
        new BuiltInScalarFunction("st_within", 4, 4, EvaluateGeoWithin),
        new BuiltInScalarFunction("st_dwithin", 4, 4, EvaluateGeoWithin),
    ];

    private static IWindowFunction[] CreateWindowFunctionList() =>
    [
        // Tier 3 — 差分类（PR #53）
        new DifferenceFunction(),
        new DeltaFunction(),
        new IncreaseFunction(),
        new DerivativeFunction(),
        new NonNegativeDerivativeFunction(),
        new RateFunction(),
        new IrateFunction(),
        // Tier 3 — 累计 / 积分
        new CumulativeSumFunction(),
        new RunningSumFunction(),
        new RunningMinFunction(),
        new RunningMaxFunction(),
        new IntegralFunction(),
        // Tier 3 — 平滑 / 预测
        new MovingAverageFunction(),
        new EwmaFunction(),
        new HoltWintersFunction(),
        // Tier 3 — 缺失值处理
        new FillFunction(),
        new LocfFunction(),
        new InterpolateFunction(),
        // Tier 3 — 状态分析
        new StateChangesFunction(),
        new StateDurationFunction(),
        // Tier 4 — PID 行级控制律（PR #54）
        new PidSeriesFunction(),
        // Tier 4 — 异常 / 变点检测（PR #55）
        new AnomalyFunction(),
        new ChangepointFunction(),
        new RowNumberFunction(),
    ];

    private static IReadOnlyDictionary<string, TFunction> CreateFunctionsByName<TFunction>(TFunction[] functions)
        where TFunction : class, ISqlFunction
    {
        var dict = new Dictionary<string, TFunction>(functions.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var function in functions)
            dict.Add(function.Name, function);
        return dict;
    }

    private static IReadOnlyDictionary<Aggregator, IAggregateFunction> CreateAggregateFunctionsByLegacy(
        IAggregateFunction[] functions)
    {
        var dict = new Dictionary<Aggregator, IAggregateFunction>(functions.Length);
        foreach (var function in functions)
        {
            if (function.LegacyAggregator is { } aggregator)
                dict.Add(aggregator, function);
        }

        return dict;
    }

    private static object? EvaluateRound(IReadOnlyList<object?> args)
    {
        if (args[0] is decimal decimalValue)
        {
            long decimalDigits = args.Count == 1 ? 0 : RequireInt64(args[1], "round", "digits");
            if (decimalDigits is < 0 or > 28)
                throw new InvalidOperationException("函数 round 的 DECIMAL digits 参数必须在 0..28 范围内。");
            return Math.Round(decimalValue, (int)decimalDigits, MidpointRounding.ToEven);
        }

        double value = RequireDouble(args[0], "round");
        if (args.Count == 1)
            return Math.Round(value);

        int digits = checked((int)RequireDouble(args[1], "round"));
        return Math.Round(value, digits);
    }

    private static object? EvaluateLog(IReadOnlyList<object?> args)
    {
        double value = RequireDouble(args[0], "log");
        if (args.Count == 1)
            return Math.Log(value);

        double newBase = RequireDouble(args[1], "log");
        return Math.Log(value, newBase);
    }

    /// <summary>
    /// 计算向上取整；NULL 继续传播，数值结果统一为 Float64。
    /// </summary>
    private static object? EvaluateCeil(IReadOnlyList<object?> args)
    {
        double? value = RequireNullableDouble(args[0], "ceil");
        return value is null ? null : Math.Ceiling(value.Value);
    }

    private static object? EvaluateCeiling(IReadOnlyList<object?> args)
    {
        double? value = RequireNullableDouble(args[0], "ceiling");
        return value is null ? null : Math.Ceiling(value.Value);
    }

    /// <summary>
    /// 计算向下取整；NULL 继续传播，数值结果统一为 Float64。
    /// </summary>
    private static object? EvaluateFloor(IReadOnlyList<object?> args)
    {
        double? value = RequireNullableDouble(args[0], "floor");
        return value is null ? null : Math.Floor(value.Value);
    }

    /// <summary>
    /// 计算自然指数；NULL 继续传播，NaN、无穷和溢出遵循 IEEE-754 的 Math.Exp 结果。
    /// </summary>
    private static object? EvaluateExp(IReadOnlyList<object?> args)
    {
        double? value = RequireNullableDouble(args[0], "exp");
        return value is null ? null : Math.Exp(value.Value);
    }

    /// <summary>
    /// 计算幂；任一参数为 NULL 时返回 NULL，域错误和溢出遵循 IEEE-754 的 Math.Pow 结果。
    /// </summary>
    private static object? EvaluatePower(IReadOnlyList<object?> args)
    {
        return EvaluatePower(args, "power");
    }

    private static object? EvaluatePow(IReadOnlyList<object?> args)
        => EvaluatePower(args, "pow");

    private static object? EvaluatePower(IReadOnlyList<object?> args, string functionName)
    {
        double? @base = RequireNullableDouble(args[0], functionName);
        double? exponent = RequireNullableDouble(args[1], functionName);
        return @base is null || exponent is null
            ? null
            : Math.Pow(@base.Value, exponent.Value);
    }

    private static object? EvaluateCoalesce(IReadOnlyList<object?> args)
    {
        foreach (var arg in args)
        {
            if (arg is not null)
                return arg;
        }

        return null;
    }

    /// <summary>
    /// 按参数顺序连接 invariant 字符串表示；NULL 参数按空字符串处理。
    /// </summary>
    private static object EvaluateConcat(IReadOnlyList<object?> args)
        => string.Concat(args.Select(static value =>
            Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty));

    private static object? EvaluateLower(IReadOnlyList<object?> args)
    {
        string? value = RequireNullableString(args[0], "lower");
        return value?.ToLowerInvariant();
    }

    private static object? EvaluateUpper(IReadOnlyList<object?> args)
    {
        string? value = RequireNullableString(args[0], "upper");
        return value?.ToUpperInvariant();
    }

    private static object? EvaluateNullIf(IReadOnlyList<object?> args)
    {
        object? value = args[0];
        object? comparison = args[1];
        return value is not null && comparison is not null
            && SqlScalarComparer.ValuesEqual(value, comparison)
            ? null
            : value;
    }

    private static object? EvaluateTrim(IReadOnlyList<object?> args)
        => EvaluateTrim(args, "trim", static value => value.Trim());

    private static object? EvaluateBTrim(IReadOnlyList<object?> args)
        => EvaluateTrim(args, "btrim", static value => value.Trim());

    private static object? EvaluateLTrim(IReadOnlyList<object?> args)
        => EvaluateTrim(args, "ltrim", static value => value.TrimStart());

    private static object? EvaluateRTrim(IReadOnlyList<object?> args)
        => EvaluateTrim(args, "rtrim", static value => value.TrimEnd());

    private static object? EvaluateTrim(
        IReadOnlyList<object?> args,
        string functionName,
        Func<string, string> defaultTrim)
    {
        string? value = RequireNullableString(args[0], functionName);
        if (value is null)
            return null;

        if (args.Count == 1)
            return defaultTrim(value);

        string? trimCharacters = RequireNullableString(args[1], functionName);
        if (trimCharacters is null)
            return null;

        char[] characters = trimCharacters.ToCharArray();
        return functionName switch
        {
            "trim" or "btrim" => value.Trim(characters),
            "ltrim" => value.TrimStart(characters),
            "rtrim" => value.TrimEnd(characters),
            _ => throw new InvalidOperationException($"未知字符串裁剪函数 {functionName}。"),
        };
    }

    private static object? EvaluateLength(IReadOnlyList<object?> args)
    {
        string? value = RequireNullableString(args[0], "length");
        return value is null ? null : (long)value.Length;
    }

    /// <summary>
    /// 按 UTF-16 单元填充至目标宽度；较小宽度保留原串，结果最多 1,048,576 个单元。
    /// </summary>
    private static object? EvaluatePadding(IReadOnlyList<object?> args, bool left)
    {
        if (args[0] is null || args[1] is null || (args.Count == 3 && args[2] is null))
            return null;

        string functionName = left ? "lpad" : "rpad";
        string value = RequireNullableString(args[0], functionName)!;
        string padding = args.Count == 3 ? RequireNullableString(args[2], functionName)! : " ";
        if (padding.Length == 0)
            throw new InvalidOperationException($"函数 {functionName} 的填充串不能为空。");
        if (args[1] is not (byte or sbyte or short or ushort or int or uint or long or ulong))
            throw new InvalidOperationException($"函数 {functionName} 的 width 参数需要整数，不隐式转换 FLOAT、DECIMAL 或字符串。");

        long width = RequireInt64(args[1], functionName, "width");
        if (width < 0)
            throw new InvalidOperationException($"函数 {functionName} 的 width 参数不能为负数。");
        if (Math.Max(width, value.Length) > MaxPaddingResultLength)
            throw new InvalidOperationException($"函数 {functionName} 的结果最多支持 {MaxPaddingResultLength} 个 UTF-16 单元。");

        try
        {
            _paddingUtf8Encoding.GetByteCount(value);
            int paddingLength = (int)Math.Max(0, width - value.Length);
            if (paddingLength > 0)
            {
                int prefixLength = Math.Min(paddingLength, padding.Length);
                _paddingUtf8Encoding.GetByteCount(padding.AsSpan(0, prefixLength));
                int tailLength = paddingLength % padding.Length;
                if (tailLength > 0 && prefixLength == padding.Length)
                    _paddingUtf8Encoding.GetByteCount(padding.AsSpan(0, tailLength));
            }
        }
        catch (EncoderFallbackException exception)
        {
            throw new InvalidOperationException(
                $"函数 {functionName} 的输出包含不完整的 UTF-16 代理项，或截断填充串会切开代理对。", exception);
        }

        if (width <= value.Length)
            return value;

        return string.Create((int)width, (Value: value, Padding: padding, Left: left), static (result, state) =>
        {
            int paddingLength = result.Length - state.Value.Length;
            Span<char> target = state.Left ? result[..paddingLength] : result[state.Value.Length..];
            int prefixLength = Math.Min(target.Length, state.Padding.Length);
            state.Padding.AsSpan(0, prefixLength).CopyTo(target);
            RepeatPaddingPrefix(target, prefixLength);
            state.Value.AsSpan().CopyTo(state.Left ? result[paddingLength..] : result[..state.Value.Length]);
        });
    }

    /// <summary>倍增已有填充前缀；受输出预算约束，最多执行 20 次倍增。</summary>
    private static void RepeatPaddingPrefix(Span<char> target, int filledLength)
    {
        if (filledLength >= target.Length)
            return;
        int copyLength = Math.Min(filledLength, target.Length - filledLength);
        target[..copyLength].CopyTo(target[filledLength..]);
        RepeatPaddingPrefix(target, filledLength + copyLength);
    }

    private static object? EvaluateSubstring(IReadOnlyList<object?> args)
    {
        const string functionName = "substring";
        string? value = RequireNullableString(args[0], functionName);
        long? start = RequireNullableInt64(args[1], functionName, "start");
        if (value is null || start is null)
            return null;
        if (start < 1)
            throw new InvalidOperationException("函数 substring 的 start 参数必须大于等于 1。");

        long? requestedLength = args.Count == 3
            ? RequireNullableInt64(args[2], functionName, "length")
            : null;
        if (requestedLength < 0)
            throw new InvalidOperationException("函数 substring 的 length 参数不能为负数。");

        long offset = start.Value - 1;
        if (offset >= value.Length)
            return string.Empty;

        int startIndex = (int)offset;
        if (requestedLength is null)
            return value[startIndex..];

        int count = (int)Math.Min(requestedLength.Value, value.Length - startIndex);
        return value.Substring(startIndex, count);
    }

    private static object? EvaluateReplace(IReadOnlyList<object?> args)
    {
        const string functionName = "replace";
        string? value = RequireNullableString(args[0], functionName);
        string? search = RequireNullableString(args[1], functionName);
        string? replacement = RequireNullableString(args[2], functionName);
        if (value is null || search is null || replacement is null)
            return null;

        // SQL REPLACE with an empty search expression is a no-op; this also avoids
        // the surprising insertion behavior of .NET String.Replace for empty values.
        return search.Length == 0
            ? value
            : value.Replace(search, replacement, StringComparison.Ordinal);
    }

    private static object? EvaluatePosition(IReadOnlyList<object?> args)
    {
        string? search = RequireNullableString(args[0], "position");
        string? value = RequireNullableString(args[1], "position");
        return search is null || value is null
            ? null
            : (long)value.IndexOf(search, StringComparison.Ordinal) + 1;
    }

    private static object? EvaluateLeft(IReadOnlyList<object?> args)
        => EvaluateSlice(args, "left", takeFromLeft: true);

    private static object? EvaluateRight(IReadOnlyList<object?> args)
        => EvaluateSlice(args, "right", takeFromLeft: false);

    private static object? EvaluateSlice(
        IReadOnlyList<object?> args,
        string functionName,
        bool takeFromLeft)
    {
        string? value = RequireNullableString(args[0], functionName);
        long? count = RequireNullableInt64(args[1], functionName, "count");
        if (value is null || count is null)
            return null;
        if (count < 0)
            throw new InvalidOperationException($"函数 {functionName} 的 count 参数不能为负数。");
        if (count == 0)
            return string.Empty;

        int length = (int)Math.Min(count.Value, value.Length);
        return takeFromLeft
            ? value[..length]
            : value[^length..];
    }

    private static object? EvaluateStartsWith(IReadOnlyList<object?> args)
        => EvaluateStringPredicate(args, "starts_with", static (value, pattern) =>
            value.StartsWith(pattern, StringComparison.Ordinal));

    private static object? EvaluateEndsWith(IReadOnlyList<object?> args)
        => EvaluateStringPredicate(args, "ends_with", static (value, pattern) =>
            value.EndsWith(pattern, StringComparison.Ordinal));

    private static object? EvaluateContains(IReadOnlyList<object?> args)
        => EvaluateStringPredicate(args, "contains", static (value, pattern) =>
            value.Contains(pattern, StringComparison.Ordinal));

    private static object? EvaluateStringPredicate(
        IReadOnlyList<object?> args,
        string functionName,
        Func<string, string, bool> predicate)
    {
        string? value = RequireNullableString(args[0], functionName);
        string? pattern = RequireNullableString(args[1], functionName);
        return value is null || pattern is null ? null : predicate(value, pattern);
    }

    private static object? EvaluateCosineDistance(IReadOnlyList<object?> args)
    {
        var left = RequireVector(args[0], "cosine_distance");
        var right = RequireVector(args[1], "cosine_distance");
        EnsureSameVectorDimension(left, right, "cosine_distance");
        double leftNormSquared = 0;
        double rightNormSquared = 0;
        double dot = 0;
        for (int i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftNormSquared += left[i] * left[i];
            rightNormSquared += right[i] * right[i];
        }

        if (leftNormSquared == 0 || rightNormSquared == 0)
            throw new InvalidOperationException("函数 cosine_distance 不接受零向量参数。");

        double cosineSimilarity = dot / (Math.Sqrt(leftNormSquared) * Math.Sqrt(rightNormSquared));
        return 1.0 - cosineSimilarity;
    }

    private static object? EvaluateL2Distance(IReadOnlyList<object?> args)
    {
        var left = RequireVector(args[0], "l2_distance");
        var right = RequireVector(args[1], "l2_distance");
        EnsureSameVectorDimension(left, right, "l2_distance");
        double sumSquared = 0;
        for (int i = 0; i < left.Length; i++)
        {
            double delta = left[i] - right[i];
            sumSquared += delta * delta;
        }

        return Math.Sqrt(sumSquared);
    }

    private static object? EvaluateInnerProduct(IReadOnlyList<object?> args)
    {
        var left = RequireVector(args[0], "inner_product");
        var right = RequireVector(args[1], "inner_product");
        EnsureSameVectorDimension(left, right, "inner_product");
        double dot = 0;
        for (int i = 0; i < left.Length; i++)
            dot += left[i] * right[i];
        return dot;
    }

    private static object? EvaluateVectorNorm(IReadOnlyList<object?> args)
    {
        var vector = RequireVector(args[0], "vector_norm");
        double sumSquared = 0;
        for (int i = 0; i < vector.Length; i++)
            sumSquared += vector[i] * vector[i];
        return Math.Sqrt(sumSquared);
    }

    private static object? EvaluateGeoDistance(IReadOnlyList<object?> args)
    {
        var left = RequireGeoPoint(args[0], "geo_distance");
        var right = RequireGeoPoint(args[1], "geo_distance");
        return HaversineMeters(left, right);
    }

    private static object? EvaluateGeoBearing(IReadOnlyList<object?> args)
    {
        var left = RequireGeoPoint(args[0], "geo_bearing");
        var right = RequireGeoPoint(args[1], "geo_bearing");
        double lat1 = DegreesToRadians(left.Lat);
        double lat2 = DegreesToRadians(right.Lat);
        double deltaLon = DegreesToRadians(right.Lon - left.Lon);
        double y = Math.Sin(deltaLon) * Math.Cos(lat2);
        double x = Math.Cos(lat1) * Math.Sin(lat2)
            - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(deltaLon);
        double degrees = RadiansToDegrees(Math.Atan2(y, x));
        return (degrees + 360d) % 360d;
    }

    private static object? EvaluateGeoWithin(IReadOnlyList<object?> args)
    {
        var point = RequireGeoPoint(args[0], "geo_within");
        var center = GeoPoint.Create(
            RequireDouble(args[1], "geo_within"),
            RequireDouble(args[2], "geo_within"));
        double radiusMeters = RequireDouble(args[3], "geo_within");
        if (radiusMeters < 0 || double.IsNaN(radiusMeters))
            throw new InvalidOperationException("函数 geo_within 的 radius_m 必须 >= 0。");
        return HaversineMeters(point, center) <= radiusMeters;
    }

    private static object? EvaluateGeoBbox(IReadOnlyList<object?> args)
    {
        var point = RequireGeoPoint(args[0], "geo_bbox");
        double latMin = RequireDouble(args[1], "geo_bbox");
        double lonMin = RequireDouble(args[2], "geo_bbox");
        double latMax = RequireDouble(args[3], "geo_bbox");
        double lonMax = RequireDouble(args[4], "geo_bbox");
        if (latMin > latMax || lonMin > lonMax)
            throw new InvalidOperationException("函数 geo_bbox 要求 lat_min <= lat_max 且 lon_min <= lon_max。");
        _ = GeoPoint.Create(latMin, lonMin);
        _ = GeoPoint.Create(latMax, lonMax);
        return point.Lat >= latMin && point.Lat <= latMax && point.Lon >= lonMin && point.Lon <= lonMax;
    }

    private static object? EvaluateGeoSpeed(IReadOnlyList<object?> args)
    {
        var left = RequireGeoPoint(args[0], "geo_speed");
        var right = RequireGeoPoint(args[1], "geo_speed");
        double elapsedMs = RequireDouble(args[2], "geo_speed");
        if (elapsedMs <= 0 || double.IsNaN(elapsedMs))
            throw new InvalidOperationException("函数 geo_speed 的 elapsed_ms 必须 > 0。");
        return HaversineMeters(left, right) / (elapsedMs / 1000d);
    }

    private static object? EvaluateGeoTransform(IReadOnlyList<object?> args)
    {
        var point = RequireGeoPoint(args[0], "geo_transform");
        var from = GeoCoordinateTransforms.ParseCoordinateSystem(RequireString(args[1], "geo_transform"), "geo_transform", "from_system");
        var to = GeoCoordinateTransforms.ParseCoordinateSystem(RequireString(args[2], "geo_transform"), "geo_transform", "to_system");
        return GeoCoordinateTransforms.Transform(point, from, to);
    }

    private static double HaversineMeters(GeoPoint left, GeoPoint right)
    {
        const double EarthRadiusMeters = 6_371_008.8d;
        double lat1 = DegreesToRadians(left.Lat);
        double lat2 = DegreesToRadians(right.Lat);
        double deltaLat = DegreesToRadians(right.Lat - left.Lat);
        double deltaLon = DegreesToRadians(right.Lon - left.Lon);
        double sinLat = Math.Sin(deltaLat / 2d);
        double sinLon = Math.Sin(deltaLon / 2d);
        double a = sinLat * sinLat + Math.Cos(lat1) * Math.Cos(lat2) * sinLon * sinLon;
        double c = 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
        return EarthRadiusMeters * c;
    }

    private static double DegreesToRadians(double degrees) => degrees * (Math.PI / 180d);

    private static double RadiansToDegrees(double radians) => radians * (180d / Math.PI);

    private static object? EvaluateTrigonometric(IReadOnlyList<object?> args, string functionName)
    {
        if (args[0] is null || args.Count == 2 && args[1] is null)
            return null;

        double first = RequireFiniteDouble(args[0], functionName);
        double second = args.Count == 2 ? RequireFiniteDouble(args[1], functionName) : 0d;
        if (functionName is "asin" or "acos" && (first < -1d || first > 1d))
            throw new InvalidOperationException($"函数 {functionName} 的参数必须在 [-1, 1] 范围内。");

        double result = functionName switch
        {
            "sin" => Math.Sin(first),
            "cos" => Math.Cos(first),
            "tan" => Math.Tan(first),
            "asin" => Math.Asin(first),
            "acos" => Math.Acos(first),
            "atan" => Math.Atan(first),
            "atan2" => Math.Atan2(first, second),
            _ => throw new InvalidOperationException($"未知三角函数 {functionName}。"),
        };
        if (!double.IsFinite(result))
            throw new InvalidOperationException($"函数 {functionName} 的结果必须是有限数值。");
        return result;
    }

    private static double RequireFiniteDouble(object? value, string functionName)
    {
        double number = RequireDouble(value, functionName);
        if (!double.IsFinite(number))
            throw new InvalidOperationException($"函数 {functionName} 需要有限数值参数。");
        return number;
    }

    private static double RequireDouble(object? value, string functionName)
    {
        return value switch
        {
            byte b => b,
            sbyte sb => sb,
            short s => s,
            ushort us => us,
            int i => i,
            uint ui => ui,
            long l => l,
            ulong ul => ul,
            float f => f,
            double d => d,
            decimal m => (double)m,
            null => throw new InvalidOperationException($"函数 {functionName} 不接受 NULL 参数。"),
            _ => throw new InvalidOperationException($"函数 {functionName} 需要数值参数。"),
        };
    }

    /// <summary>
    /// 将 SQL 数值参数转换为 Float64；NULL 由调用方按标量函数合同传播。
    /// </summary>
    private static double? RequireNullableDouble(object? value, string functionName)
        => value is null ? null : RequireDouble(value, functionName);

    private static string? RequireNullableString(object? value, string functionName)
    {
        return value switch
        {
            null => null,
            string text => text,
            _ => throw new InvalidOperationException($"函数 {functionName} 需要字符串参数。"),
        };
    }

    private static long RequireInt64(object? value, string functionName, string parameterName)
    {
        return value switch
        {
            byte b => b,
            sbyte sb => sb,
            short s => s,
            ushort us => us,
            int i => i,
            uint ui => ui,
            long l => l,
            ulong ul when ul <= long.MaxValue => (long)ul,
            float f when float.IsFinite(f) && f == MathF.Truncate(f)
                && f >= long.MinValue && f <= long.MaxValue => (long)f,
            double d when double.IsFinite(d) && d == Math.Truncate(d)
                && d >= long.MinValue && d <= long.MaxValue => (long)d,
            decimal m when decimal.Truncate(m) == m
                && m >= long.MinValue && m <= long.MaxValue => (long)m,
            null => throw new InvalidOperationException(
                $"函数 {functionName} 的 {parameterName} 参数不能为 NULL。"),
            _ => throw new InvalidOperationException(
                $"函数 {functionName} 的 {parameterName} 参数需要整数。"),
        };
    }

    private static long? RequireNullableInt64(
        object? value,
        string functionName,
        string parameterName)
        => value is null ? null : RequireInt64(value, functionName, parameterName);

    /// <summary>
    /// 对有符号 Int64 执行 64 位移位；左移丢弃移出位，右移保留符号，计数限定为 0..63。
    /// </summary>
    private static object? EvaluateShift(IReadOnlyList<object?> args, bool left)
    {
        if (args[0] is null || args[1] is null)
            return null;

        string functionName = left ? "shift_left" : "shift_right";
        if (args[0] is not (byte or sbyte or short or ushort or int or uint or long or ulong)
            || args[1] is not (byte or sbyte or short or ushort or int or uint or long or ulong))
        {
            throw new InvalidOperationException($"函数 {functionName} 只支持整数参数，不隐式转换 FLOAT、DECIMAL 或字符串。");
        }

        long value = RequireInt64(args[0], functionName, "value");
        long count = RequireInt64(args[1], functionName, "count");
        if (count is < 0 or > 63)
            throw new InvalidOperationException($"函数 {functionName} 的 count 参数必须在 0..63 范围内。");

        return left ? value << (int)count : value >> (int)count;
    }

    private static ReadOnlySpan<float> RequireVector(object? value, string functionName)
    {
        return value switch
        {
            float[] vector when vector.Length > 0 => vector,
            float[] => throw new InvalidOperationException($"函数 {functionName} 不接受空向量。"),
            null => throw new InvalidOperationException($"函数 {functionName} 不接受 NULL 参数。"),
            _ => throw new InvalidOperationException($"函数 {functionName} 需要 VECTOR 参数。"),
        };
    }

    private static GeoPoint RequireGeoPoint(object? value, string functionName)
    {
        return value switch
        {
            GeoPoint point => point,
            null => throw new InvalidOperationException($"函数 {functionName} 不接受 NULL 参数。"),
            _ => throw new InvalidOperationException($"函数 {functionName} 需要 GEOPOINT 参数。"),
        };
    }

    private static string RequireString(object? value, string functionName)
    {
        return value switch
        {
            string text when !string.IsNullOrWhiteSpace(text) => text,
            null => throw new InvalidOperationException($"函数 {functionName} 不接受 NULL 参数。"),
            _ => throw new InvalidOperationException($"函数 {functionName} 需要字符串参数。"),
        };
    }

    private static void EnsureSameVectorDimension(
        ReadOnlySpan<float> left, ReadOnlySpan<float> right, string functionName)
    {
        if (left.Length != right.Length)
        {
            throw new InvalidOperationException(
                $"函数 {functionName} 的两个向量参数维度必须一致：left={left.Length}, right={right.Length}。");
        }
    }

    private sealed class BuiltInAggregateFunction : IAggregateFunction
    {
        private readonly bool _allowsStarArgument;

        public BuiltInAggregateFunction(
            string name,
            Aggregator legacyAggregator,
            AggregateFieldTypes acceptedFieldTypes,
            bool allowsStarArgument = false)
        {
            Name = name;
            LegacyAggregator = legacyAggregator;
            AcceptedFieldTypes = acceptedFieldTypes;
            _allowsStarArgument = allowsStarArgument;
        }

        public string Name { get; }

        public Aggregator? LegacyAggregator { get; }

        public AggregateFieldTypes AcceptedFieldTypes { get; }

        public string? ResolveFieldName(FunctionCallExpression call, MeasurementSchema schema)
        {
            ArgumentNullException.ThrowIfNull(call);
            ArgumentNullException.ThrowIfNull(schema);

            if (call.IsDistinct && call.IsStar)
                throw new InvalidOperationException("聚合 DISTINCT 不支持 '*' 参数。");

            if (call.IsStar)
            {
                if (!_allowsStarArgument)
                    throw new InvalidOperationException(
                        $"仅 count(*) 允许 '*' 作为参数，{call.Name}(*) 非法。");
                return null;
            }

            if (LegacyAggregator == Aggregator.Count
                && call.Arguments.Count == 1
                && call.Arguments[0] is LiteralExpression { Kind: SqlLiteralKind.Integer, IntegerValue: 1 })
            {
                if (call.IsDistinct)
                    throw new InvalidOperationException("COUNT(DISTINCT 1) 当前不支持；请指定 FIELD 列。");
                return null;
            }

            if (call.Arguments.Count != 1 || call.Arguments[0] is not IdentifierExpression id)
                throw new InvalidOperationException(
                    $"{call.Name}(...) 必须接收一个列名作为参数；count 额外支持 count(*) 与 count(1)。");

            var col = schema.TryGetColumn(id.Name)
                ?? throw new InvalidOperationException(
                    $"聚合函数 {call.Name}({id.Name}) 引用了未知列。");
            if (col.Role != MeasurementColumnRole.Field)
                throw new InvalidOperationException(
                    $"聚合函数 {call.Name}({id.Name}) 只能作用于 FIELD 列。");
            if (!AcceptedFieldTypes.Supports(col.DataType))
            {
                string requirement = AcceptedFieldTypes
                    == (AggregateFieldTypes.Numeric | AggregateFieldTypes.Boolean)
                    ? "需要数值字段"
                    : $"不支持 {col.DataType} 字段";
                throw new InvalidOperationException(
                    $"聚合函数 {call.Name} {requirement}，'{id.Name}' 的类型为 {col.DataType}。");
            }
            return col.Name;
        }

        public IAggregateAccumulator? CreateAccumulator(
            FunctionCallExpression call, MeasurementSchema schema)
        {
            string? fieldName = ResolveFieldName(call, schema);
            if (fieldName is null)
                return null;

            return LegacyAggregator switch
            {
                Aggregator.First => new SelectorAccumulator(selectFirst: true),
                Aggregator.Last => new SelectorAccumulator(selectFirst: false),
                Aggregator.Min or Aggregator.Max
                    when schema.TryGetColumn(fieldName)!.DataType is FieldType.String or FieldType.Boolean
                    => new CategoricalMinMaxAccumulator(
                        schema.TryGetColumn(fieldName)!.DataType,
                        selectMinimum: LegacyAggregator == Aggregator.Min),
                _ => null,
            };
        }
    }

    private sealed class BuiltInScalarFunction : IScalarFunction
    {
        private readonly Func<IReadOnlyList<object?>, object?> _evaluator;

        public BuiltInScalarFunction(string name, int minArgumentCount, int maxArgumentCount,
            Func<IReadOnlyList<object?>, object?> evaluator)
        {
            Name = name;
            MinArgumentCount = minArgumentCount;
            MaxArgumentCount = maxArgumentCount;
            _evaluator = evaluator;
        }

        public string Name { get; }

        public int MinArgumentCount { get; }

        public int MaxArgumentCount { get; }

        public object? Evaluate(IReadOnlyList<object?> args)
        {
            ArgumentNullException.ThrowIfNull(args);
            if (args.Count < MinArgumentCount || args.Count > MaxArgumentCount)
            {
                string expected = MinArgumentCount == MaxArgumentCount
                    ? MinArgumentCount.ToString()
                    : $"{MinArgumentCount}~{MaxArgumentCount}";
                throw new InvalidOperationException(
                    $"函数 {Name} 需要 {expected} 个参数，实际为 {args.Count}。");
            }

            return _evaluator(args);
        }
    }
}
