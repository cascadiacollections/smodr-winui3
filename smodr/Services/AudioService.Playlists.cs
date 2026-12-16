using smodr.Models;
using Windows.Media.Playback;

namespace smodr.Services;

// Playlist station URLs (.pls, .m3u, .xspf, .asx): reading them into the streams they list,
// trying those in order until one plays (LiveRadioRecovery), and checking once whether a URL
// with no playlist name that the player could not read is a playlist anyway. The rules are
// shoutkit-android#383's and shoutkit#327's; the parsing and its limits are PlaylistResolver.
// Media Foundation plays HLS but not these lists, so the player is only ever given a stream.
public partial class AudioService
{
    private readonly PlaylistResolver? _playlists;
    private bool _playlistChecked;
    private CancellationTokenSource? _playlistRead;
    private int _playedStream;
    private StreamCandidates? _streams;

    /// <summary>A new selection: nothing is known about its streams yet.</summary>
    private void ForgetStreams()
    {
        CancelPlaylistRead();
        _streams = null;
        _playedStream = 0;
        _playlistChecked = false;
    }

    /// <summary>What a resume starts from: the station's streams, from the entry that last played.</summary>
    private StreamCandidates? ResumeCandidates()
    {
        return _streams is { IsProvisional: false } streams ? streams.StartingAt(_playedStream) : null;
    }

    /// <summary>
    ///     Gives the player the station's current stream, reading its playlist first when its name says it is one
    ///     (or when an earlier read could not reach it, on a reconnect).
    /// </summary>
    private void StartStation(RadioStation station, Uri stationUri, long epoch, bool reread = false)
    {
        if (!reread && _recovery.CurrentStream is { } stream)
        {
            StartRadioSource(station, stream);
            return;
        }

        if (_playlists is not null && (reread || StreamPlaylists.KindOf(stationUri) == StreamUrlKind.Playlist))
        {
            ReadPlaylist(station, stationUri, epoch, false);
            return;
        }

        // The recovery walks its own copy; this one keeps what a resume starts from.
        _streams = StreamCandidates.Of(stationUri);
        _recovery.UseCandidates(epoch, _streams.StartingAt(0));
        StartRadioSource(station, stationUri);
    }

    /// <summary>
    ///     A stream with no playlist name that Media Foundation could not read, before anything played: read it as a
    ///     playlist once per selection, showing as reconnecting meanwhile. Returns false when the failure should go
    ///     to the reconnect budget as usual.
    /// </summary>
    private bool TryCheckForPlaylist(RadioStation station, EventArgs args)
    {
        if (_playlists is null || _playlistChecked || args is not RadioEngineFailedEventArgs { IsUnreadable: true }
            || _streams is not { IsFromPlaylist: false, IsProvisional: false, Urls.Count: 1 } streams
            || !StreamPlaylists.MayBeUnnamedPlaylist(streams.Current)
            || _recovery.BeginPlaylistCheck() is not { } epoch)
        {
            return false;
        }

        _playlistChecked = true;
        ReleasePlayer();
        PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Buffering);
        ReadPlaylist(station, streams.Current, epoch, true);
        return true;
    }

    private void ReadPlaylist(RadioStation station, Uri url, long epoch, bool check)
    {
        // Also cancels an earlier read: the player is given nothing until this one ends.
        ReleasePlayer();
        var resolver = _playlists!;
        var cancellation = new CancellationTokenSource();
        _playlistRead = cancellation;
        if (!check)
        {
            PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Opening);
        }

        _ = _background.RunAsync(async lifetime =>
        {
            PlaylistResolution resolution;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, lifetime);
                resolution = await resolver.ResolveAsync(url, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            RunOnPlayerThread(() => FinishPlaylistRead(station, url, epoch, check, cancellation, resolution));
        });
    }

    private void FinishPlaylistRead(RadioStation station, Uri url, long epoch, bool check,
        CancellationTokenSource cancellation, PlaylistResolution resolution)
    {
        if (!ReferenceEquals(_playlistRead, cancellation))
        {
            return;
        }

        _playlistRead = null;
        cancellation.Dispose();
        if (!ReferenceEquals(CurrentStation, station) || !_recovery.IsCurrent(epoch))
        {
            return;
        }

        if (check && resolution is not PlaylistResolution.Streams)
        {
            // Not a playlist after all: the player's failure spends the reconnect budget as usual.
            _recovery.Fail();
            if (_recovery.IsRequested)
            {
                PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Buffering);
            }

            return;
        }

        var candidates = StreamCandidates.FromResolution(url, resolution);
        if (!_recovery.UseCandidates(epoch, candidates.StartingAt(0)))
        {
            return;
        }

        _streams = candidates;
        try
        {
            StartRadioSource(station, candidates.Current);
        }
        catch (Exception exception)
        {
            AppDiagnostics.Record("station.playlist-start", exception);
            _recovery.Fail();
        }
    }

    private void CancelPlaylistRead()
    {
        var pending = _playlistRead;
        _playlistRead = null;
        pending?.Cancel();
    }

    /// <summary>The current entry is audible: resumes start from it, and its ICY metadata is read.</summary>
    private void OnStreamPlaying(RadioStation station)
    {
        _playedStream = _recovery.CurrentStreamIndex;
        _trackMonitor.Start(station, _recovery.CurrentStream);
    }
}
