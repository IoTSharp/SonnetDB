using SonnetDB.Model;
using SonnetDB.Query;

namespace SonnetDB.Engine;

public sealed partial class Tsdb
{
    /// <summary>
    /// 在同一读视图中，分别读取指定序列各字段在闭区间内的最新可见点。
    /// 同一字段的最大时间戳有多个可见点时，取该读视图原始降序点流中的最后一个并列点。
    /// 这与原始行归并的并列规则一致，跨段顺序不代表全局提交顺序。
    /// </summary>
    /// <param name="seriesId">目录中的序列标识。</param>
    /// <param name="fieldNames">按原名精确匹配的字段。去重前的数量受当前库的单个 measurement 列数上限约束。</param>
    /// <param name="range">各字段共用的时间闭区间。</param>
    /// <param name="cancellationToken">取消读视图等待和各字段的读取。取消时不返回部分结果。</param>
    /// <returns>按字段原名索引的时间戳和值。重复字段只返回一次，区间内无可见点的字段省略。</returns>
    /// <exception cref="ArgumentException">字段列表为空引用或包含空引用、空串、空白名称。</exception>
    /// <exception cref="ArgumentOutOfRangeException">字段数量超过单个 measurement 的列数上限。</exception>
    /// <exception cref="OperationCanceledException">读取已取消。</exception>
    /// <exception cref="ObjectDisposedException">数据库正在关闭或已关闭。</exception>
    /// <exception cref="TimeoutException">等待读视图超时。</exception>
    public IReadOnlyDictionary<string, DataPoint> GetLatestPoints(
        ulong seriesId, IReadOnlyList<string> fieldNames, TimeRange range, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fieldNames);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfWriteLifecycleClosing();
        int count = fieldNames.Count;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _measurementSchemaPolicy.MaxColumnsPerMeasurement, nameof(fieldNames));
        var fields = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string field = fieldNames[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(field, nameof(fieldNames));
            fields.Add(field);
        }

        var result = new Dictionary<string, DataPoint>(fields.Count, StringComparer.Ordinal);
        if (fields.Count == 0)
            return result;

        using var view = CaptureMeasurementReadView(() =>
        {
            ThrowIfWriteLifecycleClosing();
            return Query.CaptureMeasurementReadView(
                new HashSet<ulong> { seriesId }, fields, range, cancellationToken, cancellationToken.ThrowIfCancellationRequested);
        }, cancellationToken);

        foreach (string field in fields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var query = new PointQuery(seriesId, field, range) { Direction = QueryDirection.Descending };
            using var points = view.Execute(query).GetEnumerator();
            if (!points.MoveNext())
                continue;
            DataPoint latest = points.Current;
            while (points.MoveNext() && points.Current.Timestamp == latest.Timestamp)
                latest = points.Current;
            result.Add(field, latest);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
