using System.Globalization;
using System.Net.Http.Headers;
using System.Text;

namespace smodr.Services;

/// <summary>Reads a bounded set of ICY blocks so empty preroll cues do not hide the song.</summary>
public sealed class IcyMetadataProbe(HttpClient httpClient) : ITrackMetadataProbe
{
    private const int MaxMetadataInterval = 65_536;
    private const int MaxMetadataLength = 255 * 16;
    private const int MaxAudioBytes = 512 * 1024;

    // Windows-1252 characters for bytes 0x80–0x9F; the rest of the code page matches Latin-1.
    private const string Windows1252C1 =
        "\u20AC\u0081\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u008D\u017D\u008F"
        + "\u0090\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u009D\u017E\u0178";
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);

    public async Task<IcyProbeResult> ProbeAsync(Uri streamUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamUri);
        if (!streamUri.IsAbsoluteUri || streamUri.Scheme is not ("http" or "https"))
        {
            return IcyProbeResult.Unsupported;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, streamUri);
        request.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
        request.Headers.UserAgent.ParseAdd("ShoutkitWindows/0.1");
        using var response = await httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (!TryGetInterval(response.Headers, response.Content.Headers, out var interval))
        {
            return IcyProbeResult.Unsupported;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[4096];
        var audioBytesRead = 0;
        string? damagedCue = null;
        while (audioBytesRead + interval <= MaxAudioBytes)
        {
            var remaining = interval;
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return new IcyProbeResult(true, damagedCue);
                }

                remaining -= read;
            }

            audioBytesRead += interval;

            var lengthByte = new byte[1];
            if (await stream.ReadAsync(lengthByte, cancellationToken).ConfigureAwait(false) == 0)
            {
                return new IcyProbeResult(true, damagedCue);
            }

            var metadataLength = lengthByte[0] * 16;
            if (metadataLength == 0)
            {
                continue;
            }

            if (metadataLength > MaxMetadataLength)
            {
                return new IcyProbeResult(true, null);
            }

            // A stream that ends inside a block ends the probe like one that ends inside audio.
            var metadata = new byte[metadataLength];
            if (await stream.ReadAtLeastAsync(metadata, metadata.Length, false, cancellationToken)
                    .ConfigureAwait(false) < metadata.Length)
            {
                return new IcyProbeResult(true, damagedCue);
            }

            var raw = Decode(metadata).TrimEnd('\0').Trim();
            if (IcyTrackParser.Parse(raw, string.Empty) is not null)
            {
                return new IcyProbeResult(true, raw);
            }

            if (IcyTrackParser.IsDamagedSongCue(raw, string.Empty))
            {
                damagedCue = raw;
            }
        }

        return new IcyProbeResult(true, damagedCue);
    }

    internal static bool TryGetInterval(HttpResponseHeaders responseHeaders,
        HttpContentHeaders contentHeaders, out int interval)
    {
        interval = 0;
        var values = responseHeaders.TryGetValues("icy-metaint", out var responseValues)
            ? responseValues
            : contentHeaders.TryGetValues("icy-metaint", out var contentValues)
                ? contentValues
                : null;
        if (values is null)
        {
            return false;
        }

        // Every header must be 1 to 15 plain ASCII digits and agree: "+16", "0x10", "1.6e1", other scripts' digits
        // or two different values mean no metadata, so no audio bytes are read as a title (shoutkit#328).
        long? agreed = null;
        foreach (var value in values)
        {
            if (value.Length is < 1 or > 15 || !value.All(char.IsAsciiDigit)
                                            || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                                                out var parsed)
                                            || (agreed is { } earlier && earlier != parsed))
            {
                return false;
            }

            agreed = parsed;
        }

        if (agreed is not { } found || found is < 1 or > MaxMetadataInterval)
        {
            return false;
        }

        interval = (int)found;
        return true;
    }

    internal static string Decode(byte[] bytes)
    {
        try { return _strictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return DecodeWindows1252(bytes); }
    }

    /// <summary>
    ///     Legacy ICY bytes come from Windows broadcast tools as Windows-1252, a Latin-1 superset. Its
    ///     0x80–0x9F bytes are punctuation such as ’ “ ” – …, which Latin-1 would read as C1 control
    ///     characters that reject the cue as damaged. The five unassigned bytes stay controls.
    /// </summary>
    private static string DecodeWindows1252(byte[] bytes)
    {
        return string.Create(bytes.Length, bytes, static (characters, source) =>
        {
            for (var index = 0; index < source.Length; index++)
            {
                var value = source[index];
                characters[index] = value is >= 0x80 and <= 0x9F ? Windows1252C1[value - 0x80] : (char)value;
            }
        });
    }
}
