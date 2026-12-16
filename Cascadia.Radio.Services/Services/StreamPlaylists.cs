namespace smodr.Services;

/// <summary>A playlist body reduced to what may be played.</summary>
/// <param name="IsHls">The body is an HLS playlist: its URL is a stream, not a list.</param>
/// <param name="Urls">Absolute http(s) URLs without credentials, in playlist order, deduplicated.</param>
public sealed record PlaylistEntries(bool IsHls, IReadOnlyList<Uri> Urls);

/// <summary>How a stream URL has to be handled before the player can be given it.</summary>
public enum StreamUrlKind
{
    /// <summary>A progressive stream, or a file, the player opens as it is.</summary>
    Direct,

    /// <summary>An HLS playlist (<c>.m3u8</c>), which the player also opens as it is.</summary>
    Hls,

    /// <summary>A playlist (<c>.pls</c>, <c>.m3u</c>, <c>.xspf</c>, <c>.asx</c>) whose entries name the real stream.</summary>
    Playlist
}

/// <summary>
///     Decides what in a station playlist may be played. Ported from the browser extension's <c>playlist.ts</c>
///     (shoutkit-browser-extension#287), shoutkit-android#383 and shoutkit#327 so every client accepts and refuses the
///     same entries; the body formats themselves are <see cref="PlaylistParsers" />.
/// </summary>
/// <remarks>
///     Every body is treated as hostile. The format is read from the body, not the name, because servers mislabel
///     playlists (a bare URL list at <c>listen.pls</c>). Every entry must be an http(s) URL with a host and no
///     credentials; relative entries resolve against the playlist's own URL after redirects, but only when they look
///     like a path.
/// </remarks>
public static class StreamPlaylists
{
    /// <summary>Largest playlist body read. Real ones are a few hundred bytes.</summary>
    public const int MaximumBytes = 64 * 1024;

    /// <summary>Entries kept from one body; the rest are never looked at.</summary>
    public const int MaximumParsedEntries = 100;

    /// <summary>Longest entry, before and after resolving, in UTF-16 code units as the extension counts them.</summary>
    public const int MaximumEntryLength = 2000;

    private static readonly Dictionary<string, PlaylistFormat> _extensions = new(StringComparer.Ordinal)
    {
        ["pls"] = PlaylistFormat.Pls,
        ["m3u"] = PlaylistFormat.M3u,
        ["xspf"] = PlaylistFormat.Xspf,
        ["asx"] = PlaylistFormat.Asx,
        ["wax"] = PlaylistFormat.Asx,
        ["wvx"] = PlaylistFormat.Asx
    };

    private static readonly Dictionary<string, PlaylistFormat> _contentTypes = new(StringComparer.Ordinal)
    {
        ["audio/x-scpls"] = PlaylistFormat.Pls,
        ["audio/scpls"] = PlaylistFormat.Pls,
        ["application/pls+xml"] = PlaylistFormat.Pls,
        ["audio/x-mpegurl"] = PlaylistFormat.M3u,
        ["audio/mpegurl"] = PlaylistFormat.M3u,
        ["application/x-mpegurl"] = PlaylistFormat.M3u,
        ["application/vnd.apple.mpegurl"] = PlaylistFormat.M3u,
        ["application/xspf+xml"] = PlaylistFormat.Xspf,
        ["video/x-ms-asf"] = PlaylistFormat.Asx,
        ["video/x-ms-asx"] = PlaylistFormat.Asx,
        ["audio/x-ms-asx"] = PlaylistFormat.Asx,
        ["audio/x-ms-wax"] = PlaylistFormat.Asx,
        ["video/x-ms-wvx"] = PlaylistFormat.Asx
    };

    // Audio files named by extension, as the extension lists them. A station URL ending in
    // one is never checked for being an unnamed playlist.
    private static readonly HashSet<string> _audioExtensions = new(StringComparer.Ordinal)
    {
        "aac", "aacp", "flac", "m4a", "mp3", "mp4", "oga", "ogg", "opus", "wav", "weba", "webm"
    };

    /// <summary>The playlist format <paramref name="url" />'s file extension names, ignoring query, fragment and case. <c>.m3u8</c> is HLS and names none.</summary>
    public static PlaylistFormat? FormatOf(Uri url)
    {
        return _extensions.TryGetValue(PathExtension(url), out var format) ? format : null;
    }

    /// <summary>The playlist format a Content-Type header names, ignoring parameters and case.</summary>
    public static PlaylistFormat? FormatOfContentType(string? contentType)
    {
        return MediaType(contentType) is { } type && _contentTypes.TryGetValue(type, out var format) ? format : null;
    }

    /// <summary>
    ///     Audio or video that is not a playlist type: the server is sending the stream itself. <c>application/ogg</c>
    ///     counts, as Icecast serves Ogg under it.
    /// </summary>
    public static bool IsMediaContentType(string? contentType)
    {
        return MediaType(contentType) is { } type && !_contentTypes.ContainsKey(type)
                                                  && (type.StartsWith("audio/", StringComparison.Ordinal)
                                                      || type.StartsWith("video/", StringComparison.Ordinal)
                                                      || type == "application/ogg");
    }

    /// <summary><c>text/html</c>: a login or error page where the playlist should have been.</summary>
    public static bool IsHtmlContentType(string? contentType)
    {
        return MediaType(contentType) == "text/html";
    }

    /// <summary>Whether <paramref name="url" /> may be handed to the player: absolute http(s), a host, and no credentials.</summary>
    public static bool IsPlayableStreamUrl(Uri? url)
    {
        return url is { IsAbsoluteUri: true, Scheme: "http" or "https" } && url.Host.Length != 0
                                                                       && url.UserInfo.Length == 0;
    }

    /// <summary>How <paramref name="url" /> has to be handled before the player can be given it.</summary>
    public static StreamUrlKind KindOf(Uri url)
    {
        var extension = PathExtension(url);
        return _extensions.ContainsKey(extension) ? StreamUrlKind.Playlist
            : extension == "m3u8" ? StreamUrlKind.Hls
            : StreamUrlKind.Direct;
    }

    /// <summary>
    ///     Whether <paramref name="url" /> names neither a playlist, HLS, nor an audio file by its extension, so it could
    ///     be a playlist served under a plain name (<c>/listen</c> sent as <c>audio/x-scpls</c>).
    /// </summary>
    public static bool MayBeUnnamedPlaylist(Uri url)
    {
        var extension = PathExtension(url);
        return !_extensions.ContainsKey(extension) && extension != "m3u8" && !_audioExtensions.Contains(extension);
    }

    /// <summary>
    ///     One entry as an absolute stream URL, or <see langword="null" />. Relative entries resolve against
    ///     <paramref name="baseUrl" />, the playlist's own URL after redirects, but only when they look like a path: an
    ///     HTML error page or a stray <c>key=value</c> line read as M3U would otherwise become a URL on the playlist's
    ///     host. As on iOS, a bare word with no <c>/</c> or <c>.</c> (the last line of an error page) is not a path.
    /// </summary>
    public static Uri? EntryUrl(string raw, Uri? baseUrl)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var value = raw.Trim();
        if (value.Length is 0 or > MaximumEntryLength || !IsSafe(value))
        {
            return null;
        }

        Uri? url = null;
        if (HasScheme(value))
        {
            _ = Uri.TryCreate(value, UriKind.Absolute, out url);
        }
        else if (IsPlayableStreamUrl(baseUrl) && LooksLikePath(value)
                                              && Uri.TryCreate(value, UriKind.Relative, out var relative))
        {
            // An explicitly relative URI: on Unix a leading '/' would otherwise read as a file path.
            _ = Uri.TryCreate(baseUrl, relative, out url);
        }

        // Read back from its own text, so what is returned is what a later parse (a saved
        // favorite, a launch link) will see.
        return url is not null && IsPlayableStreamUrl(url) && url.AbsoluteUri is { Length: <= MaximumEntryLength } text
               && IsSafe(text) && Uri.TryCreate(text, UriKind.Absolute, out var resolved) &&
               IsPlayableStreamUrl(resolved)
            ? resolved
            : null;
    }

    /// <summary>Parses <paramref name="text" /> and keeps only entries that may be played, resolved against <paramref name="baseUrl" />.</summary>
    public static PlaylistEntries Entries(string text, Uri? baseUrl)
    {
        ArgumentNullException.ThrowIfNull(text);
        var format = PlaylistParsers.SniffFormat(text);
        if (format == PlaylistFormat.M3u && PlaylistParsers.IsHls(text))
        {
            return new PlaylistEntries(true, []);
        }

        var urls = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in PlaylistParsers.Parse(text, format))
        {
            if (urls.Count >= MaximumParsedEntries)
            {
                break;
            }

            if (EntryUrl(raw, baseUrl) is { } url && seen.Add(url.AbsoluteUri))
            {
                urls.Add(url);
            }
        }

        return new PlaylistEntries(false, urls);
    }

    /// <summary><paramref name="url" /> without its fragment, so <c>list.pls</c> and <c>list.pls#again</c> are the same playlist.</summary>
    public static string KeyOf(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri ? url.GetLeftPart(UriPartial.Query) : url.OriginalString;
    }

    /// <summary>The lowercased extension of the last path segment, or "".</summary>
    private static string PathExtension(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
        {
            return string.Empty;
        }

        var path = url.AbsolutePath;
        var name = path[(path.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot < 0 ? string.Empty : name[(dot + 1)..].ToLowerInvariant();
    }

    private static string? MediaType(string? contentType)
    {
        if (contentType is null)
        {
            return null;
        }

        var semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        var type = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim().ToLowerInvariant();
        return type.Length == 0 ? null : type;
    }

    /// <summary>No white space (the extension's Unicode <c>\s</c>, byte-order mark included), and none of <c>&lt;&gt;"'`\</c>.</summary>
    private static bool IsSafe(string value)
    {
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || character is '\uFEFF' or '<' or '>' or '"' or '\'' or '`' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>^[a-z][a-z0-9+.-]*:</c>, ignoring case.</summary>
    private static bool HasScheme(string value)
    {
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        if (colon < 1 || !char.IsAsciiLetter(value[0]))
        {
            return false;
        }

        foreach (var character in value.AsSpan(0, colon))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>^(?:/|\.{1,2}/|[A-Za-z0-9_~-])</c>, no <c>://</c>, no <c>=</c> before any of <c>/?#</c>, and a <c>/</c> or <c>.</c> somewhere.</summary>
    private static bool LooksLikePath(string value)
    {
        var first = value[0];
        var startsLikePath = first == '/' || value.StartsWith("./", StringComparison.Ordinal)
                                          || value.StartsWith("../", StringComparison.Ordinal)
                                          || char.IsAsciiLetterOrDigit(first) || first is '_' or '~' or '-';
        var keyEnd = value.AsSpan().IndexOfAny('/', '?', '#');
        var key = keyEnd < 0 ? value.AsSpan() : value.AsSpan(0, keyEnd);
        return startsLikePath && !value.Contains("://", StringComparison.Ordinal) && !key.Contains('=')
               && (value.Contains('/', StringComparison.Ordinal) || value.Contains('.', StringComparison.Ordinal));
    }
}
