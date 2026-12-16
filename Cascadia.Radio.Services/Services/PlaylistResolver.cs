namespace smodr.Services;

/// <summary>What one playlist request answered with.</summary>
public abstract record PlaylistResponse
{
    private PlaylistResponse() { }

    /// <summary>The server sent audio (a media Content-Type, or binary first bytes): the URL is the stream.</summary>
    public static PlaylistResponse Media { get; } = new MediaResponse();

    /// <summary>Larger than <see cref="StreamPlaylists.MaximumBytes" />, by Content-Length or by what was read.</summary>
    public static PlaylistResponse TooLarge { get; } = new TooLargeResponse();

    /// <summary>No answer, an HTTP error, an HTML page, or the deadline passed.</summary>
    public static PlaylistResponse Unreachable { get; } = new UnreachableResponse();

    /// <summary>A text body of at most <see cref="StreamPlaylists.MaximumBytes" />, and the URL it came from after redirects.</summary>
    public sealed record Body(string Text, Uri FinalUrl) : PlaylistResponse;

    private sealed record MediaResponse : PlaylistResponse;

    private sealed record TooLargeResponse : PlaylistResponse;

    private sealed record UnreachableResponse : PlaylistResponse;
}

/// <summary>Fetches a playlist.</summary>
public interface IPlaylistSource
{
    /// <summary>Requests <paramref name="url" />; <paramref name="cancellationToken" /> carries the resolution's deadline.</summary>
    Task<PlaylistResponse> FetchAsync(Uri url, CancellationToken cancellationToken);
}

/// <summary>Why a playlist gave the player nothing to try.</summary>
public enum PlaylistFailure
{
    /// <summary>Every entry was refused (scheme, credentials, not a URL) or led nowhere.</summary>
    NoStream,

    /// <summary>The playlist was over <see cref="StreamPlaylists.MaximumBytes" />.</summary>
    TooLarge,

    /// <summary>The playlist, or every nested one, could not be loaded in time.</summary>
    Unreachable
}

/// <summary>What a station URL turned out to be once its playlist was read.</summary>
public abstract record PlaylistResolution
{
    private PlaylistResolution() { }

    /// <summary>The server answered with audio: the URL is the stream itself.</summary>
    public static PlaylistResolution NotPlaylist { get; } = new NotPlaylistResolution();

    /// <summary>The body is HLS (<c>#EXT-X-</c> tags): the URL is an HLS stream.</summary>
    public static PlaylistResolution Hls { get; } = new HlsResolution();

    /// <summary>Stream URLs to try in order, at most <see cref="PlaylistResolver.MaximumEntries" />. Never empty.</summary>
    public sealed record Streams : PlaylistResolution
    {
        public Streams(IReadOnlyList<Uri> urls)
        {
            ArgumentNullException.ThrowIfNull(urls);
            if (urls.Count == 0)
            {
                throw new ArgumentException("A playlist resolution has at least one stream.", nameof(urls));
            }

            Urls = urls;
        }

        public IReadOnlyList<Uri> Urls { get; }

        public bool Equals(Streams? other)
        {
            return other is not null && Urls.SequenceEqual(other.Urls);
        }

        public override int GetHashCode()
        {
            return Urls.Count;
        }
    }

    /// <summary>The playlist yielded nothing to try.</summary>
    public sealed record Failed(PlaylistFailure Reason) : PlaylistResolution;

    private sealed record NotPlaylistResolution : PlaylistResolution;

    private sealed record HlsResolution : PlaylistResolution;
}

/// <summary>
///     Turns a station's playlist URL into the stream URLs to try, following nested playlists.
/// </summary>
/// <remarks>
///     The limits are the browser extension's and Android's (shoutkit-browser-extension#287, shoutkit-android#383):
///     nesting at most <see cref="MaximumNesting" /> levels below the station's own playlist;
///     <see cref="MaximumEntries" /> entries tried in all, nested ones included, so at most
///     <c>1 + MaximumEntries</c> requests; one 10 s deadline for every request together; a playlist that points to
///     itself, or a loop between playlists, is skipped. HLS plays here, unlike in the extension: an <c>.m3u8</c> entry
///     is a stream without a request, and a nested playlist whose body is HLS is played by its URL. A plain list is
///     never treated as HLS, and HLS is never read as a plain list.
/// </remarks>
public sealed class PlaylistResolver
{
    /// <summary>Entries tried per play, nested playlists included.</summary>
    public const int MaximumEntries = 5;

    /// <summary>A playlist may point to a playlist that points to a playlist; no deeper.</summary>
    public const int MaximumNesting = 2;

    private readonly TimeProvider _clock;
    private readonly int _maximumEntries;
    private readonly IPlaylistSource _source;
    private readonly TimeSpan _timeout;

    public PlaylistResolver(IPlaylistSource source, TimeProvider? clock = null, TimeSpan? timeout = null,
        int maximumEntries = MaximumEntries)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_timeout, TimeSpan.Zero, nameof(timeout));
        _maximumEntries = Math.Max(maximumEntries, 1);
    }

    /// <summary>Deadline for the whole resolution, every request included. The extension allows 8 s; the apps keep Android's 10 s.</summary>
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Resolves playlist <paramref name="url" />. Throws <see cref="OperationCanceledException" /> only when
    ///     <paramref name="cancellationToken" /> is cancelled, which is checked between requests.
    /// </summary>
    public async Task<PlaylistResolution> ResolveAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!StreamPlaylists.IsPlayableStreamUrl(url))
        {
            return PlaylistResolution.NotPlaylist;
        }

        var walk = new Walk(this, _clock.GetTimestamp(), cancellationToken);
        var response = await walk.FetchAsync(url).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return response switch
        {
            PlaylistResponse.Body body => await walk.RootAsync(url, body).ConfigureAwait(false),
            _ when ReferenceEquals(response, PlaylistResponse.Media) => PlaylistResolution.NotPlaylist,
            _ when ReferenceEquals(response, PlaylistResponse.TooLarge) =>
                new PlaylistResolution.Failed(PlaylistFailure.TooLarge),
            _ => new PlaylistResolution.Failed(PlaylistFailure.Unreachable)
        };
    }

    /// <summary>The state of one resolution's walk through nested playlists.</summary>
    private sealed class Walk(PlaylistResolver resolver, long started, CancellationToken cancellationToken)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly List<Uri> _streams = [];
        private int _budget = resolver._maximumEntries;
        private bool _tooLarge;
        private bool _unreachable;

        private TimeSpan Remaining => resolver._timeout - resolver._clock.GetElapsedTime(started);

        public async Task<PlaylistResolution> RootAsync(Uri url, PlaylistResponse.Body body)
        {
            var entries = StreamPlaylists.Entries(body.Text, body.FinalUrl);
            if (entries.IsHls)
            {
                return PlaylistResolution.Hls;
            }

            _seen.Add(StreamPlaylists.KeyOf(url));
            _seen.Add(StreamPlaylists.KeyOf(body.FinalUrl));
            await VisitAsync(entries.Urls, 1).ConfigureAwait(false);
            if (_streams.Count != 0)
            {
                return new PlaylistResolution.Streams(_streams);
            }

            return new PlaylistResolution.Failed(_unreachable || Remaining <= TimeSpan.Zero
                ? PlaylistFailure.Unreachable
                : _tooLarge
                    ? PlaylistFailure.TooLarge
                    : PlaylistFailure.NoStream);
        }

        private async Task VisitAsync(IReadOnlyList<Uri> urls, int depth)
        {
            foreach (var url in urls)
            {
                if (_budget <= 0 || Remaining <= TimeSpan.Zero)
                {
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();
                // The playlist itself, or one that led here.
                if (!_seen.Add(StreamPlaylists.KeyOf(url)))
                {
                    continue;
                }

                _budget--;
                switch (StreamPlaylists.KindOf(url))
                {
                    case StreamUrlKind.Direct or StreamUrlKind.Hls:
                        _streams.Add(url);
                        break;
                    case StreamUrlKind.Playlist when depth <= MaximumNesting:
                        await FollowAsync(url, depth).ConfigureAwait(false);
                        break;
                }
            }
        }

        private async Task FollowAsync(Uri url, int depth)
        {
            var response = await FetchAsync(url).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            switch (response)
            {
                case PlaylistResponse.Body body:
                    _seen.Add(StreamPlaylists.KeyOf(body.FinalUrl));
                    var entries = StreamPlaylists.Entries(body.Text, body.FinalUrl);
                    if (entries.IsHls)
                    {
                        _streams.Add(url);
                    }
                    else
                    {
                        await VisitAsync(entries.Urls, depth + 1).ConfigureAwait(false);
                    }

                    break;
                case var _ when ReferenceEquals(response, PlaylistResponse.Media):
                    _streams.Add(url);
                    break;
                case var _ when ReferenceEquals(response, PlaylistResponse.TooLarge):
                    _tooLarge = true;
                    break;
                default:
                    _unreachable = true;
                    break;
            }
        }

        /// <summary>One request, bounded by the deadline even if the source ignores cancellation.</summary>
        public async Task<PlaylistResponse> FetchAsync(Uri url)
        {
            var remaining = Remaining;
            if (remaining <= TimeSpan.Zero)
            {
                return PlaylistResponse.Unreachable;
            }

            using var deadline = new CancellationTokenSource(remaining, resolver._clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                return await resolver._source.FetchAsync(url, linked.Token)
                    .WaitAsync(remaining, resolver._clock, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return PlaylistResponse.Unreachable;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return PlaylistResponse.Unreachable;
            }
        }
    }
}
