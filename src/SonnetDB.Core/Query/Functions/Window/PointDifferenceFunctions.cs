using SonnetDB.Catalog;
using SonnetDB.Model;
using SonnetDB.Sql.Ast;

namespace SonnetDB.Query.Functions.Window;

// ────────────────────────────────────────────────────────────────────────────
// 差分类窗口函数：difference / delta / derivative / non_negative_derivative
// / rate / irate / increase。
// 全部为 (current - previous) 的变体；首行输出 null。
// ────────────────────────────────────────────────────────────────────────────

internal sealed class DifferenceFunction : IWindowFunction
{
    public string Name => "difference";

    public IWindowEvaluator CreateEvaluator(FunctionCallExpression call, MeasurementSchema schema)
    {
        WindowFunctionBinder.RequireArgumentCount(call, Name, 1, 1);
        var col = WindowFunctionBinder.ResolveFieldArgument(call, schema, Name, 0);
        return new DifferenceEvaluator(col.Name, scale: 1.0, nonNegative: false);
    }
}

/// <summary>
/// <c>delta</c>：在行级窗口里语义等同于 <see cref="DifferenceFunction"/>（当前行减上一行）。
/// </summary>
internal sealed class DeltaFunction : IWindowFunction
{
    public string Name => "delta";

    public IWindowEvaluator CreateEvaluator(FunctionCallExpression call, MeasurementSchema schema)
    {
        WindowFunctionBinder.RequireArgumentCount(call, Name, 1, 1);
        var col = WindowFunctionBinder.ResolveFieldArgument(call, schema, Name, 0);
        return new DifferenceEvaluator(col.Name, scale: 1.0, nonNegative: false);
    }
}

/// <summary>
/// <c>increase</c>：相邻有效值的增量，负差输出 null。
/// </summary>
internal sealed class IncreaseFunction : IWindowFunction
{
    public string Name => "increase";

    public IWindowEvaluator CreateEvaluator(FunctionCallExpression call, MeasurementSchema schema)
    {
        WindowFunctionBinder.RequireArgumentCount(call, Name, 1, 1);
        var col = WindowFunctionBinder.ResolveFieldArgument(call, schema, Name, 0);
        return new DifferenceEvaluator(col.Name, scale: 1.0, nonNegative: true);
    }
}

/// <summary>
/// <c>derivative(field [, unit])</c>：按时间差归一化的差分，单位默认 1 秒。
/// 当 dt == 0 时输出 null。
/// </summary>
internal sealed class DerivativeFunction : IWindowFunction
{
    public string Name => "derivative";

    public IWindowEvaluator CreateEvaluator(FunctionCallExpression call, MeasurementSchema schema)
    {
        WindowFunctionBinder.RequireArgumentCount(call, Name, 1, 2);
        var col = WindowFunctionBinder.ResolveFieldArgument(call, schema, Name, 0);
        long unitMs = WindowFunctionBinder.ResolveUnitMillisecondsArgument(call, 1, Name);
        return new DerivativeEvaluator(col.Name, unitMs, nonNegative: false);
    }
}

/// <summary>
/// <c>non_negative_derivative(field [, unit])</c>：与 <see cref="DerivativeFunction"/> 相同，
/// 但负差（counter reset）输出 null。
/// </summary>
internal sealed class NonNegativeDerivativeFunction : IWindowFunction
{
    public string Name => "non_negative_derivative";

    public IWindowEvaluator CreateEvaluator(FunctionCallExpression call, MeasurementSchema schema)
    {
        WindowFunctionBinder.RequireArgumentCount(call, Name, 1, 2);
        var col = WindowFunctionBinder.ResolveFieldArgument(call, schema, Name, 0);
        long unitMs = WindowFunctionBinder.ResolveUnitMillisecondsArgument(call, 1, Name);
        return new DerivativeEvaluator(col.Name, unitMs, nonNegative: true);
    }
}

/// <summary><c>rate(field [, unit])</c>：等价于 <see cref="NonNegativeDerivativeFunction"/>。</summary>
internal sealed class RateFunction : IWindowFunction
{
    public string Name => "rate";

    public IWindowEvaluator CreateEvaluator(FunctionCallExpression call, MeasurementSchema schema)
    {
        WindowFunctionBinder.RequireArgumentCount(call, Name, 1, 2);
        var col = WindowFunctionBinder.ResolveFieldArgument(call, schema, Name, 0);
        long unitMs = WindowFunctionBinder.ResolveUnitMillisecondsArgument(call, 1, Name);
        return new DerivativeEvaluator(col.Name, unitMs, nonNegative: true);
    }
}

/// <summary>
/// <c>irate(field [, unit])</c>：与 <see cref="RateFunction"/> 一样，按相邻有效点计算，负差输出 null。
/// </summary>
internal sealed class IrateFunction : IWindowFunction
{
    public string Name => "irate";

    public IWindowEvaluator CreateEvaluator(FunctionCallExpression call, MeasurementSchema schema)
    {
        WindowFunctionBinder.RequireArgumentCount(call, Name, 1, 2);
        var col = WindowFunctionBinder.ResolveFieldArgument(call, schema, Name, 0);
        long unitMs = WindowFunctionBinder.ResolveUnitMillisecondsArgument(call, 1, Name);
        return new DerivativeEvaluator(col.Name, unitMs, nonNegative: true);
    }
}

/// <summary>相邻有效值的差分。缺失字段不打断差分链。</summary>
internal sealed class DifferenceEvaluator(string fieldName, double scale, bool nonNegative) : IWindowStreamingEvaluator
{
    public string FieldName => fieldName;

    public IWindowState CreateState() => new DifferenceState(scale, nonNegative);

    public object?[] Compute(long[] timestamps, FieldValue?[] values)
    {
        var output = new object?[timestamps.Length];
        var state = new DifferenceState(scale, nonNegative);
        for (int i = 0; i < timestamps.Length; i++)
            output[i] = state.Update(timestamps[i], values[i]).ToObject();
        return output;
    }

    private struct DifferenceState(double scale, bool nonNegative) : IWindowState
    {
        private double? _previous;

        public WindowStateOutput Update(long timestamp, FieldValue? value)
        {
            if (!WindowFunctionBinder.TryToDouble(value, out var current))
                return WindowStateOutput.Null();

            var previous = _previous;
            _previous = current;
            if (!previous.HasValue)
                return WindowStateOutput.Null();

            double diff = (current - previous.Value) * scale;
            return nonNegative && diff < 0 ? WindowStateOutput.Null() : WindowStateOutput.FromDouble(diff);
        }
    }
}

/// <summary>按相邻有效值的时间间隔归一化，下降或同戳仍更新下一点的基准。</summary>
internal sealed class DerivativeEvaluator(string fieldName, long unitMs, bool nonNegative) : IWindowStreamingEvaluator
{
    public string FieldName => fieldName;

    public IWindowState CreateState() => new DerivativeState(unitMs, nonNegative);

    public object?[] Compute(long[] timestamps, FieldValue?[] values)
    {
        var output = new object?[timestamps.Length];
        var state = new DerivativeState(unitMs, nonNegative);
        for (int i = 0; i < timestamps.Length; i++)
            output[i] = state.Update(timestamps[i], values[i]).ToObject();
        return output;
    }

    private struct DerivativeState(long unitMs, bool nonNegative) : IWindowState
    {
        private double? _previous;
        private long _previousTimestamp;

        public WindowStateOutput Update(long timestamp, FieldValue? value)
        {
            if (!WindowFunctionBinder.TryToDouble(value, out var current))
                return WindowStateOutput.Null();

            var previous = _previous;
            long elapsed = timestamp - _previousTimestamp;
            _previous = current;
            _previousTimestamp = timestamp;
            if (!previous.HasValue || elapsed <= 0)
                return WindowStateOutput.Null();

            double rate = (current - previous.Value) * unitMs / elapsed;
            return nonNegative && rate < 0 ? WindowStateOutput.Null() : WindowStateOutput.FromDouble(rate);
        }
    }
}
