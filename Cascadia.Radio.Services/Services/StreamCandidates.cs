namespace smodr.Services;

/// <summary>
///     The streams one station resolved to, tried in order until one plays. The rule of shoutkit-android#383's and
///     shoutkit#327's <c>StreamCandidates</c>.
/// </summary>
/// <remarks>
///     A playlist usually lists a primary and its mirrors (SomaFM lists five). While nothing has played yet, a
///     failure moves to the next entry without spending the reconnect budget. After the last entry the list rewinds
///     to where it started and <see cref="Next" /> returns <see langword="null" />: the caller then spends one
///     reconnect on the failure, and that reconnect tries the list again. Once an entry has played, the list stays on
///     it, and later drops go to the reconnect budget alone. Pure bookkeeping, not thread-safe: the owner serializes it.
/// </remarks>
public sealed class StreamCandidates
{
    private readonly int _start;
    private int _index;

    /// <param name="urls">Never empty.</param>
    /// <param name="isFromPlaylist">Whether the URLs came out of a playlist, rather than being the station's own URL.</param>
    /// <param name="isProvisional">
    ///     The playlist could not be loaded, so <paramref name="urls" /> is the station's own URL as a stand-in: a
    ///     reconnect reads the playlist again rather than reusing this.
    /// </param>
    /// <param name="start">The entry tried first, and the one a rewound list returns to: the one that last played, on a resume.</param>
    public StreamCandidates(IReadOnlyList<Uri> urls, bool isFromPlaylist = false, bool isProvisional = false,
        int start = 0)
    {
        ArgumentNullException.ThrowIfNull(urls);
        if (urls.Count == 0)
        {
            throw new ArgumentException("A station has at least one stream to try.", nameof(urls));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(start, urls.Count);
        Urls = urls;
        IsFromPlaylist = isFromPlaylist;
        IsProvisional = isProvisional;
        _start = start;
        _index = start;
    }

    public IReadOnlyList<Uri> Urls { get; }
    public bool IsFromPlaylist { get; }
    public bool IsProvisional { get; }

    /// <summary>The entry the player should be given.</summary>
    public Uri Current => Urls[_index];

    /// <summary>Where <see cref="Current" /> is in <see cref="Urls" />.</summary>
    public int Index => _index;

    /// <summary>Whether an entry has played, which ends the fall-over for this station.</summary>
    public bool HasPlayed { get; private set; }

    /// <summary>The station's own URL, needing no playlist.</summary>
    public static StreamCandidates Of(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return new StreamCandidates([url]);
    }

    /// <summary>
    ///     What to play for <paramref name="url" /> once it has been read. Anything that yields no stream falls back to
    ///     the URL itself: playing it is no worse than before playlists were read, and the player then says why it
    ///     can't. An unreachable playlist is provisional, so a reconnect reads it again.
    /// </summary>
    public static StreamCandidates FromResolution(Uri url, PlaylistResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(resolution);
        return resolution is PlaylistResolution.Streams streams
            ? new StreamCandidates(streams.Urls, true)
            : new StreamCandidates([url], isProvisional: resolution is PlaylistResolution.Failed
            {
                Reason: PlaylistFailure.Unreachable
            });
    }

    /// <summary>The same entries, starting from <paramref name="start" />, with nothing played yet: for a resume.</summary>
    public StreamCandidates StartingAt(int start)
    {
        return new StreamCandidates(Urls, IsFromPlaylist, IsProvisional, Math.Clamp(start, 0, Urls.Count - 1));
    }

    /// <summary>The current entry is playing: it is the station's stream from now on.</summary>
    public void MarkPlayed()
    {
        HasPlayed = true;
    }

    /// <summary>
    ///     The current entry failed. Returns the next entry to try, or <see langword="null" /> when there is none: an
    ///     entry already played, there is only one, or every entry failed, in which case <see cref="Current" /> is the
    ///     first again.
    /// </summary>
    public Uri? Next()
    {
        if (HasPlayed || Urls.Count < 2)
        {
            return null;
        }

        _index = (_index + 1) % Urls.Count;
        return _index == _start ? null : Current;
    }
}
