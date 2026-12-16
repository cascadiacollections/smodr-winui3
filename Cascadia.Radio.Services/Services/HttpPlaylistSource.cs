using System.Text;

namespace smodr.Services;

/// <summary>
///     <see cref="IPlaylistSource" /> over <see cref="HttpClient" />. The response is judged before its body is read:
///     an HTTP error or an HTML page is unreachable, and a media Content-Type that is not a playlist type is the stream
///     itself. The body is then read up to the cap and no further, checked against Content-Length first; if its first
///     bytes are binary, it is a stream mislabelled as a playlist.
/// </summary>
/// <remarks>
///     The host configures redirects and cookies on the client's handler; relative entries resolve against the URL
///     the response finally came from. The resolution's deadline arrives as the cancellation token.
/// </remarks>
public sealed class HttpPlaylistSource(HttpClient client, string? userAgent = null,
    int maximumBytes = StreamPlaylists.MaximumBytes) : IPlaylistSource
{
    /// <summary>A NUL in this many first bytes means audio, not text.</summary>
    public const int BinarySniffBytes = 512;

    private readonly HttpClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly int _maximumBytes = maximumBytes > 0
        ? maximumBytes
        : throw new ArgumentOutOfRangeException(nameof(maximumBytes));

    public async Task<PlaylistResponse> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!StreamPlaylists.IsPlayableStreamUrl(url))
        {
            return PlaylistResponse.Unreachable;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                request.Headers.UserAgent.ParseAdd(userAgent);
            }

            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            var contentType = response.Content.Headers.TryGetValues("Content-Type", out var values)
                ? string.Join(",", values)
                : null;
            if (Verdict((int)response.StatusCode, contentType, response.Content.Headers.ContentLength) is { } verdict)
            {
                return verdict;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var body = new byte[_maximumBytes + 1];
            var length = 0;
            var checkedBinary = false;
            while (length < body.Length)
            {
                var read = await stream.ReadAsync(body.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
                if (!checkedBinary && length >= BinarySniffBytes)
                {
                    checkedBinary = true;
                    if (HasBinaryStart(body, length))
                    {
                        return PlaylistResponse.Media;
                    }
                }
            }

            if (HasBinaryStart(body, length))
            {
                return PlaylistResponse.Media;
            }

            if (length > _maximumBytes)
            {
                return PlaylistResponse.TooLarge;
            }

            var final = response.RequestMessage?.RequestUri;
            // Playlists are short text; decode totally. The parsers refuse anything that names no stream.
            return new PlaylistResponse.Body(Encoding.UTF8.GetString(body, 0, length),
                StreamPlaylists.IsPlayableStreamUrl(final) ? final! : url);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
                                              or OperationCanceledException or InvalidOperationException)
        {
            // Transport messages can carry the station URL; the resolver needs only the verdict.
            return PlaylistResponse.Unreachable;
        }
    }

    /// <summary>The verdict from the status line and headers alone, or <see langword="null" /> when the body has to be read.</summary>
    private PlaylistResponse? Verdict(int statusCode, string? contentType, long? contentLength)
    {
        var typed = StreamPlaylists.FormatOfContentType(contentType) is not null;
        if (statusCode is < 200 or > 299)
        {
            return PlaylistResponse.Unreachable;
        }

        if (!typed && StreamPlaylists.IsMediaContentType(contentType))
        {
            return PlaylistResponse.Media;
        }

        if (!typed && StreamPlaylists.IsHtmlContentType(contentType))
        {
            return PlaylistResponse.Unreachable;
        }

        return contentLength > _maximumBytes ? PlaylistResponse.TooLarge : null;
    }

    private static bool HasBinaryStart(byte[] body, int length)
    {
        return body.AsSpan(0, Math.Min(length, BinarySniffBytes)).Contains((byte)0);
    }
}
