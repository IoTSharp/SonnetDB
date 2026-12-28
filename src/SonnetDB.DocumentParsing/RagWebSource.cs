using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SonnetDB.DocumentParsing;

/// <summary>网页读取结果。正文已在读取阶段受限，不包含凭据、Cookie 或响应头集合。</summary>
public sealed record RagWebFetchResult(
    string DocumentId,
    string Source,
    string MimeType,
    byte[] Bytes);

/// <summary>
/// 受限的公开网页正文读取器。
/// 不执行脚本，不加载图片、样式、iframe 或外部资源，只允许公网 HTTP(S) 默认端口。
/// </summary>
public static class RagWebSource
{
    /// <summary>读取一个公开网页或纯文本 URL。</summary>
    /// <param name="url">无凭据、无自定义端口的 HTTP(S) 地址。</param>
    /// <param name="maxBytes">解压后的最大响应正文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>固定 URL 身份、最终地址、响应媒体类型和正文。</returns>
    public static Task<RagWebFetchResult> ReadAsync(
        string url,
        int maxBytes,
        CancellationToken cancellationToken = default)
        => ReadCoreAsync(url, maxBytes, cancellationToken);

    private static async Task<RagWebFetchResult> ReadCoreAsync(
        string url,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        if (url.Length > 4096 || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            throw new InvalidDataException("网页地址无效。");

        string documentId = "web:" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(uri.GetLeftPart(UriPartial.Query))));
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip
                | DecompressionMethods.Deflate
                | DecompressionMethods.Brotli,
            MaxResponseHeadersLength = 32,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            ConnectCallback = ConnectAsync,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        CancellationToken token = deadline.Token;
        try
        {
            for (int hop = 0; hop <= 3; hop++)
            {
                token.ThrowIfCancellationRequested();
                ValidatePublicUri(uri);
                using HttpResponseMessage response = await client.GetAsync(
                    uri,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Moved
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { } location)
                        throw new InvalidDataException("网页重定向缺少目标。");
                    Uri next = new(uri, location);
                    if (uri.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                        throw new InvalidDataException("拒绝网页重定向降级。");
                    uri = next;
                    continue;
                }

                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException($"网页请求返回 HTTP {(int)response.StatusCode}。");
                string? mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (mediaType is not ("text/html"
                    or "application/xhtml+xml"
                    or "text/plain"
                    or "text/markdown")
                    || response.Content.Headers.ContentLength > maxBytes)
                    throw new InvalidDataException("网页媒体类型不受支持或超过字节预算。");

                await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var body = new MemoryStream();
                byte[] buffer = new byte[32 * 1024];
                int total = 0;
                while (true)
                {
                    int count = await stream.ReadAsync(
                        buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes - total + 1)),
                        token).ConfigureAwait(false);
                    if (count == 0)
                        break;
                    total = checked(total + count);
                    if (total > maxBytes)
                        throw new InvalidDataException("网页解压后超过字节预算。");
                    body.Write(buffer, 0, count);
                }

                return new(documentId, uri.GetLeftPart(UriPartial.Path), mediaType!, body.ToArray());
            }

            throw new InvalidDataException("网页重定向次数超过上限。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("网页读取超时。");
        }
        catch (HttpRequestException exception)
        {
            throw new InvalidDataException("网页连接、地址或响应验证失败。", exception);
        }
    }

    private static void ValidatePublicUri(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https")
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
            || uri.IsLoopback
            || uri.AbsoluteUri.Length > 4096
            || IPAddress.TryParse(uri.IdnHost, out IPAddress? literal) && !IsPublic(literal))
            throw new InvalidDataException("只允许使用默认端口、无凭据的公网 HTTP(S) 地址。");
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(
            context.DnsEndPoint.Host,
            cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0 || !addresses.All(IsPublic))
            throw new HttpRequestException("网页主机解析到非公网地址。");

        foreach (IPAddress address in addresses.Take(4))
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(
                    new IPEndPoint(address, context.DnsEndPoint.Port),
                    cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
            }
        }

        throw new HttpRequestException("网页主机不可达。");
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        byte[] bytes = address.GetAddressBytes();
        if (bytes.Length == 16)
        {
            return (bytes[0] & 0xe0) == 0x20
                && address.ScopeId == 0
                && bytes is not ([0x20, 0x01, 0x0d, 0xb8, ..]
                    or [0x20, 0x02, ..]
                    or [0x3f, 0xff, <= 0x0f, ..]);
        }

        return bytes is not (
            [0 or 10 or 127 or >= 224, ..]
            or [100, >= 64 and <= 127, ..]
            or [169, 254, ..]
            or [172, >= 16 and <= 31, ..]
            or [192, 168, ..]
            or [192, 0, 0 or 2, ..]
            or [192, 88, 99, ..]
            or [198, 18 or 19, ..]
            or [198, 51, 100, ..]
            or [203, 0, 113, ..]);
    }
}
