namespace SonnetDB.Exceptions;

/// <summary>区分暂时额度不足和单批点数永久超过上限。</summary>
internal sealed class BackfillRateException(bool oversized) : Exception
{
    internal bool Oversized { get; } = oversized;
}
