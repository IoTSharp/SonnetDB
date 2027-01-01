using System.Diagnostics.CodeAnalysis;

namespace SonnetDB.Data.Internal;

/// <summary>持有已经按顺序执行的多语句结果，并通过 NextResult 切换当前结果。</summary>
internal sealed class MaterializedBatchExecutionResult : IExecutionResult
{
    private readonly IReadOnlyList<IExecutionResult> _results;
    private int _index;
    private bool _currentDisposed;
    private bool _disposed;

    internal MaterializedBatchExecutionResult(IReadOnlyList<IExecutionResult> results)
    {
        if (results.Count == 0)
            throw new ArgumentException("批次结果不能为空。", nameof(results));
        _results = results;
    }

    private IExecutionResult Current => _results[_index];

    public int RecordsAffected => Current.RecordsAffected;
    public bool Truncated => Current.Truncated;
    public IReadOnlyList<string> Columns => Current.Columns;
    public bool DisposeOnReadFailure => Current.DisposeOnReadFailure;
    public bool ReadNextRow() => !_disposed && !_currentDisposed && Current.ReadNextRow();
    public ValueTask<bool> ReadNextRowAsync(CancellationToken cancellationToken)
        => _disposed || _currentDisposed
            ? ValueTask.FromResult(false)
            : Current.ReadNextRowAsync(cancellationToken);
    public object? GetValue(int ordinal) => Current.GetValue(ordinal);

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
    public Type GetFieldType(int ordinal) => Current.GetFieldType(ordinal);

    public ExecutionColumnMetadata? GetColumnMetadata(int ordinal) => Current.GetColumnMetadata(ordinal);

    public ValueTask<bool> NextResultAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || _index + 1 >= _results.Count)
            return ValueTask.FromResult(false);

        DisposeCurrent();
        _index++;
        _currentDisposed = false;
        return ValueTask.FromResult(true);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (int index = _index; index < _results.Count; index++)
            _results[index].Dispose();
        _currentDisposed = true;
    }

    private void DisposeCurrent()
    {
        if (_currentDisposed)
            return;
        _currentDisposed = true;
        Current.Dispose();
    }
}
