using System.Diagnostics;
using Microsoft.UI.Dispatching;
using smodr.Models;
using Windows.Foundation.Collections;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Devices;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace smodr.Services;

public partial class AudioService : IRadioPlayer, IDisposable, IAsyncDisposable
{
    private readonly BackgroundWorkScope _background = new();
    private readonly RadioAudioEngineCoordinator _engines;
    private readonly PlaybackEnvironmentPolicy _environmentPolicy = new();
    private readonly RadioPlaybackProgressWatchdog _mediaProgress = new();
    private readonly RadioPlaybackPreferences? _preferences;
    private readonly RadioStreamPrewarmer? _prewarmer;
    private readonly LiveRadioRecovery _recovery;
    private readonly List<TimedMetadataTrack> _timedTracks = [];
    private readonly IcyTrackMonitor _trackMonitor;
    private Uri? _currentArtworkUri;
    private string? _defaultRenderDeviceId;
    private DispatcherQueue? _dispatcher;
    private int _disposed;
    private WindowsPlaybackEnvironment? _environment;
    private long _intentVersion;
    private bool _isInitialized;
    private MediaPlayerRadioEngine? _mediaEngine;
    private DispatcherQueueTimer? _mediaProgressTimer;
    private bool _networkConnected = true;
    private bool _observingDefaultRenderDevice;
    private MediaPlaybackItem? _playbackItem;
    private bool _radioEnded;
    private long _sourceVersion;
    private bool _systemSuspended;

    public AudioService(IcyTrackMonitor trackMonitor, RadioPlaybackPreferences? preferences = null,
        RadioStreamPrewarmer? prewarmer = null, PlaylistResolver? playlists = null)
    {
        _preferences = preferences;
        _prewarmer = prewarmer;
        _playlists = playlists;
        _engines = new RadioAudioEngineCoordinator(RunOnPlayerThread);
        _engines.StateChanged += Engine_StateChanged;
        _engines.Completed += Engine_Completed;
        _engines.Failed += Engine_Failed;
        _trackMonitor = trackMonitor;
        _trackMonitor.TrackChanged += TrackMonitor_TrackChanged;
        _trackMonitor.TrackInvalidated += TrackMonitor_TrackInvalidated;
        _recovery = new LiveRadioRecovery(RestartCurrentRadio, ReportRadioFailure,
            beforeRetry: RetireCurrentRadio);
    }

    private MediaPlayer? SystemPlayer => _mediaEngine?.Player;

    public MediaPlaybackState PlaybackState => _dsp is not null || _dspStart is not null
        ? _dspState
        : _engines.Current?.State ?? MediaPlaybackState.None;

    public TimeSpan Duration => _engines.Duration;
    public bool IsPlaying => PlaybackState == MediaPlaybackState.Playing;
    public bool IsPaused => PlaybackState == MediaPlaybackState.Paused;

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _environment?.Dispose();
        _environment = null;
        _environmentPolicy.UserIntent(false);
        if (_observingDefaultRenderDevice)
        {
            try { MediaDevice.DefaultAudioRenderDeviceChanged -= MediaDevice_DefaultAudioRenderDeviceChanged; }
            catch (Exception exception) { AppDiagnostics.Record("station.audio-device-unwatch", exception); }

            _observingDefaultRenderDevice = false;
        }

        _trackMonitor.TrackChanged -= TrackMonitor_TrackChanged;
        _trackMonitor.TrackInvalidated -= TrackMonitor_TrackInvalidated;
        _trackMonitor.Dispose();
        _recovery.Dispose();
        CancelPlaylistRead();
        try
        {
            if (SystemPlayer is not null)
            {
                ReleasePlayer();
            }
        }
        finally
        {
            try { _engines.Dispose(); }
            finally
            {
                _background.Dispose();
                _isInitialized = false;
                GC.SuppressFinalize(this);
            }
        }
    }

    public RadioStation? CurrentStation { get; private set; }
    public RadioTrackInfo? CurrentTrack { get; private set; }

    public bool IsPlaybackRequested => CurrentStation is not null
                                       && (_recovery.IsRequested || _environmentPolicy.IsResumePending);

    public bool IsReconnecting => CurrentStation is not null && _recovery.IsReconnecting;

    public event EventHandler<RadioStation?>? StationChanged;
    public event EventHandler<RadioTrackUpdate?>? TrackChanged;
    public event EventHandler<string>? PlaybackFailed;
    public event EventHandler? UserPlaybackStarted;
    public event EventHandler<MediaPlaybackState>? PlaybackStateChanged;

    public Task PlayStationAsync(RadioStation station)
    {
        _intentVersion++;
        if (!_isInitialized)
        {
            Initialize();
        }

        if (!Uri.TryCreate(station.StreamUrl, UriKind.Absolute, out var streamUri)
            || streamUri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Station has no valid stream URL to play.", nameof(station));
        }

        ReleasePlayer();
        ForgetStreams();
        var epoch = _recovery.Begin();
        _radioEnded = false;
        CurrentStation = station;
        _currentArtworkUri = ParseArtworkUri(station.ArtworkUrl);
        ClearTrack();
        StationChanged?.Invoke(this, station);
        _environmentPolicy.UserIntent(true);
        try
        {
            if (_environmentPolicy.IsBlocked)
            {
                HoldForEnvironment();
                return Task.CompletedTask;
            }

            StartStation(station, streamUri, epoch);
        }
        catch
        {
            _environmentPolicy.UserIntent(false);
            _recovery.Pause();
            ReleasePlayer();
            CurrentStation = null;
            ClearTrack();
            StationChanged?.Invoke(this, null);
            throw;
        }

        Debug.WriteLine($"Started playing station: {station.Name}");
        return Task.CompletedTask;
    }

    public void Play()
    {
        _intentVersion++;
        _environmentPolicy.UserIntent(CurrentStation is not null);
        if (_environmentPolicy.IsBlocked)
        {
            return;
        }

        if (CurrentStation is { } station)
        {
            var preset = _preferences?.Current.Equalizer ?? RadioEqualizerPreset.Off;
            if (_dsp is { } dsp && !_radioEnded && dsp.Preset == preset)
            {
                _recovery.ResumePending();
                _engines.Play();
                return;
            }

            if (_radioEnded || _dsp is not null || SystemPlayer?.Source is null || preset != RadioEqualizerPreset.Off)
            {
                var epoch = _recovery.Begin(ResumeCandidates());
                _radioEnded = false;
                try
                {
                    StartStation(station, new Uri(station.StreamUrl), epoch);
                }
                catch
                {
                    _recovery.Pause();
                    throw;
                }

                return;
            }

            _recovery.ResumePending();
        }

        _engines.Play();
    }

    public void Pause()
    {
        _intentVersion++;
        _environmentPolicy.UserIntent(false);
        _prewarmer?.Clear();
        CancelPlaylistRead();
        _dspStart?.Cancel();
        _engines.Pause();
        _trackMonitor.Stop();
        _recovery.Pause();
        if (_dspStart is not null)
        {
            PublishDspState(MediaPlaybackState.Paused);
        }

        if (CurrentStation is not null)
        {
            PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Paused);
        }
    }

    public void StopStation()
    {
        _intentVersion++;
        _environmentPolicy.UserIntent(false);
        _prewarmer?.Clear();
        if (CurrentStation is null)
        {
            return;
        }

        _recovery.Pause();
        _radioEnded = false;
        ReleasePlayer();

        CurrentStation = null;
        _currentArtworkUri = null;
        ClearTrack();
        StationChanged?.Invoke(this, null);
    }

    public void SetNowPlayingArtwork(RadioStation station, Uri? artworkUrl)
    {
        if (!ReferenceEquals(CurrentStation, station))
        {
            return;
        }

        _currentArtworkUri = artworkUrl;
        if (_manualControls is not null)
        {
            UpdateManualMetadata();
            return;
        }

        if (SystemPlayer?.Source is not MediaPlaybackItem item)
        {
            return;
        }

        try
        {
            var display = item.GetDisplayProperties();
            display.Thumbnail = artworkUrl is { Scheme: "https" or "http" }
                ? RandomAccessStreamReference.CreateFromUri(artworkUrl)
                : null;
            item.ApplyDisplayProperties(display);
        }
        catch (Exception exception) { AppDiagnostics.Record("artwork.system-media", exception); }
    }

    public Task ShutdownAsync()
    {
#pragma warning disable CA1849 // Native release must run on the owner thread; Dispose never waits on async work.
        Dispose();
#pragma warning restore CA1849
        return Task.WhenAll(_background.StopAsync(), _trackMonitor.ShutdownAsync());
    }

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_isInitialized)
        {
            return;
        }

        _dispatcher = DispatcherQueue.GetForCurrentThread();
        CreatePlayer();
        try
        {
            _defaultRenderDeviceId = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
        }
        catch (Exception exception) { AppDiagnostics.Record("station.audio-device-current", exception); }

        try
        {
            MediaDevice.DefaultAudioRenderDeviceChanged += MediaDevice_DefaultAudioRenderDeviceChanged;
            _observingDefaultRenderDevice = true;
        }
        catch (Exception exception) { AppDiagnostics.Record("station.audio-device-watch", exception); }

        _isInitialized = true;
        _environment = new WindowsPlaybackEnvironment(EnvironmentChanged);
        _environment.Start();
    }

    private void CreatePlayer(PreparedRadioSource? prepared = null)
    {
        ReleasePlayer();
        var engine = new MediaPlayerRadioEngine(prepared);
        _engines.Replace(engine);
        _mediaEngine = engine;
        if (prepared is not null)
        {
            _playbackItem = (MediaPlaybackItem)SystemPlayer!.Source;
            _playbackItem.TimedMetadataTracksChanged += PlaybackItem_TimedMetadataTracksChanged;
            RegisterTimedTracks(_playbackItem);
        }

        SystemPlayer!.CommandManager.PlayReceived += CommandManager_PlayReceived;
        SystemPlayer.CommandManager.PauseReceived += CommandManager_PauseReceived;
        CreateMediaProgressTimer();
    }

    private void ReleasePlayer()
    {
        _sourceVersion++;
        CancelPlaylistRead();
        StopMediaProgressTimer();
        ReleaseDsp();
        _trackMonitor.Stop();
        DetachTimedTracks();
        if (_mediaEngine is not { } engine)
        {
            return;
        }

        var player = engine.Player;
        _mediaEngine = null;
        player.CommandManager.PlayReceived -= CommandManager_PlayReceived;
        player.CommandManager.PauseReceived -= CommandManager_PauseReceived;
        // A DSP engine has already been retired above; its source-less SMTC bridge is owned here.
        if (ReferenceEquals(_engines.Current, engine))
        {
            _engines.Replace(null);
        }
        else
        {
            engine.Dispose();
        }
    }

    private void StartRadioSource(RadioStation station, Uri streamUri)
    {
        try { _defaultRenderDeviceId = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default); }
        catch (Exception exception) { AppDiagnostics.Record("station.audio-device-current", exception); }

        // A fresh player gives each stream its own event source. Late callbacks
        // from a retired stream cannot be attributed to a different station.
        var preset = _preferences?.Current.Equalizer ?? RadioEqualizerPreset.Off;
        // A source prepared at launch is for the station's own URL, never a playlist entry.
        using var prepared = preset == RadioEqualizerPreset.Off
                             && string.Equals(streamUri.OriginalString, station.StreamUrl, StringComparison.Ordinal)
            ? _prewarmer?.Take(station)
            : null;
        CreatePlayer(prepared);
        if (preset != RadioEqualizerPreset.Off)
        {
            _ = _background.RunAsync(_ => StartDspAsync(station, streamUri, preset));
            return;
        }

        var metadata = NowPlayingMetadata.ForPlayback(station, CurrentTrack);
        if (prepared is null)
        {
            SetPlayerSource(streamUri, metadata);
        }

        SetNowPlayingArtwork(station, _currentArtworkUri);
        _engines.Play();
    }

    private void SetPlayerSource(Uri uri, NowPlayingMetadata metadata)
    {
        var source = MediaSource.CreateFromUri(uri);
        try
        {
            var item = CreatePlaybackItem(source, metadata);
            if (CurrentStation is not null)
            {
                _playbackItem = item;
                item.TimedMetadataTracksChanged += PlaybackItem_TimedMetadataTracksChanged;
                RegisterTimedTracks(item);
            }

            _mediaEngine!.AdoptSource(source, item);
        }
        catch
        {
            DetachTimedTracks();
            source.Dispose();
            throw;
        }
    }

    private void DetachTimedTracks()
    {
        if (_playbackItem is null)
        {
            return;
        }

        _playbackItem.TimedMetadataTracksChanged -= PlaybackItem_TimedMetadataTracksChanged;
        foreach (var track in _timedTracks)
        {
            track.CueEntered -= TimedTrack_CueEntered;
        }

        _timedTracks.Clear();
        _playbackItem = null;
    }

    internal static MediaPlaybackItem CreatePlaybackItem(MediaSource mediaSource, NowPlayingMetadata metadata)
    {
        var item = new MediaPlaybackItem(mediaSource);
        var display = item.GetDisplayProperties();
        display.Type = MediaPlaybackType.Music;
        display.MusicProperties.Title = metadata.Title;
        display.MusicProperties.Artist = metadata.Artist;
        display.MusicProperties.AlbumTitle = metadata.AlbumTitle;
        item.ApplyDisplayProperties(display);
        return item;
    }

    public void SetVolume(double volume)
    {
        _engines.SetVolume(volume);
    }

    public double GetVolume()
    {
        return _engines.Volume;
    }

    private void EnvironmentChanged(bool? suspended, bool? connected)
    {
        RunOnPlayerThread(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (suspended is { } sleeping)
            {
                _systemSuspended = sleeping;
            }

            if (connected is { } available)
            {
                _networkConnected = available;
            }

            var options = _preferences?.Current ?? new RadioPlaybackOptions();
            switch (_environmentPolicy.Update(_systemSuspended, _networkConnected, IsPlaybackRequested,
                        options.ResumeAfterSleep, options.ResumeAfterNetworkLoss))
            {
                case PlaybackEnvironmentAction.Hold:
                    HoldForEnvironment();
                    break;
                case PlaybackEnvironmentAction.Resume when CurrentStation is not null:
                    try { Play(); }
                    catch (Exception exception) { AppDiagnostics.Record("playback.environment-resume", exception); }

                    break;
            }
        });
    }

    private void HoldForEnvironment()
    {
        // Retire stale sockets/metadata and cancel retry timers without canceling
        // the independent user intent stored in the environment policy.
        _intentVersion++;
        _prewarmer?.Clear();
        _recovery.Pause();
        _radioEnded = true;
        ReleasePlayer();
        ClearTrack();
        if (CurrentStation is not null)
        {
            PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Paused);
        }
    }

    private static Uri? ParseArtworkUri(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? uri
            : null;
    }

    private void Engine_StateChanged(object? sender, MediaPlaybackState state)
    {
        if (_engines.Current?.Kind == RadioAudioEngineKind.AudioGraph)
        {
            if (!_recovery.IsRequested && state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering
                    or MediaPlaybackState.Opening)
            {
                return;
            }

            PublishDspState(state);
            return;
        }

        if (_dspStart is not null || _manualControls is not null)
        {
            return;
        }

        if (CurrentStation is not null && !_recovery.IsRequested && state != MediaPlaybackState.Paused)
        {
            return;
        }

        if (CurrentStation is not null)
        {
            switch (state)
            {
                case MediaPlaybackState.Buffering:
                case MediaPlaybackState.Opening:
                    _mediaProgressTimer?.Stop();
                    _trackMonitor.Stop();
                    _recovery.Buffering();
                    break;
                case MediaPlaybackState.Playing:
                    if (_engines.Current is { Kind: RadioAudioEngineKind.MediaPlayer } mediaEngine)
                    {
                        _mediaProgress.Reset(mediaEngine.Position);
                        _mediaProgressTimer?.Start();
                    }

                    _recovery.Playing();
                    if (CurrentStation is { } station)
                    {
                        OnStreamPlaying(station);
                    }

                    break;
                default:
                    _mediaProgressTimer?.Stop();
                    _trackMonitor.Stop();
                    break;
            }
        }

        PlaybackStateChanged?.Invoke(this, state);
    }

    private void Engine_Failed(object? sender, EventArgs args)
    {
        _mediaProgressTimer?.Stop();
        RuntimeDiagnostics.Counters.Increment(RuntimeCounter.NativeMediaFailed);
        AppDiagnostics.Record("station.engine-failed",
            new InvalidOperationException(_engines.Current?.Kind.ToString()));
        if (CurrentStation is { } failedStation && _recovery.IsRequested)
        {
            if (TryCheckForPlaylist(failedStation, args))
            {
                return;
            }

            if (_dsp is not null)
            {
                PublishDspState(MediaPlaybackState.Buffering);
            }

            _recovery.Fail();
            if (_recovery.IsRequested)
            {
                PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Buffering);
            }

            return;
        }

        if (CurrentStation is null)
        {
            PlaybackFailed?.Invoke(this, "This stream could not be played. Try another station.");
        }
    }

    private void CreateMediaProgressTimer()
    {
        if (_dispatcher is null || _mediaProgressTimer is not null)
        {
            return;
        }

        var timer = _dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.IsRepeating = true;
        timer.Tick += MediaProgressTimer_Tick;
        _mediaProgressTimer = timer;
    }

    private void StopMediaProgressTimer()
    {
        if (_mediaProgressTimer is not { } timer)
        {
            return;
        }

        timer.Stop();
        timer.Tick -= MediaProgressTimer_Tick;
        _mediaProgressTimer = null;
    }

    private void MediaProgressTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (!ReferenceEquals(sender, _mediaProgressTimer)
            || _engines.Current is not { Kind: RadioAudioEngineKind.MediaPlayer } engine
            || !_recovery.IsRequested || engine.State != MediaPlaybackState.Playing)
        {
            return;
        }

        try
        {
            if (!_mediaProgress.IsStalled(engine.Position))
            {
                return;
            }

            sender.Stop();
            RuntimeDiagnostics.Counters.Increment(RuntimeCounter.MediaPlaybackStalled);
            _trackMonitor.Stop();
            _recovery.Fail();
            if (_recovery.IsRequested)
            {
                PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Buffering);
            }
        }
        catch (Exception exception)
        {
            sender.Stop();
            AppDiagnostics.Record("station.media-progress", exception);
            RuntimeDiagnostics.Counters.Increment(RuntimeCounter.MediaPlaybackStalled);
            _recovery.Fail();
        }
    }

    private void Engine_Completed(object? sender, EventArgs args)
    {
        if (_engines.Current is not { } engine)
        {
            return;
        }

        if (CurrentStation is not null && _recovery.IsRequested)
        {
            var loop = FinishedBroadcastPolicy.ShouldLoop(_preferences?.Current.LoopFinishedBroadcasts == true,
                _recovery.IsRequested, Duration);
            var intent = _intentVersion;
            var version = _sourceVersion;
            // A finite programme ended normally. Reopen only under explicit opt-in.
            _radioEnded = true;
            _engines.Pause();
            _trackMonitor.Stop();
            _recovery.Pause();
            if (_dsp is not null)
            {
                PublishDspState(MediaPlaybackState.Paused);
            }

            PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Paused);
            if (loop)
            {
                RunOnPlayerThread(() =>
                {
                    if (intent != _intentVersion || version != _sourceVersion ||
                        !ReferenceEquals(engine, _engines.Current))
                    {
                        return;
                    }

                    try { Play(); }
                    catch (Exception exception) { AppDiagnostics.Record("station.loop", exception); }
                });
            }
        }

        Debug.WriteLine("Media playback ended");
    }

    private void CommandManager_PlayReceived(MediaPlaybackCommandManager sender,
        MediaPlaybackCommandManagerPlayReceivedEventArgs args)
    {
        if (!ReferenceEquals(sender, SystemPlayer?.CommandManager) || CurrentStation is null)
        {
            return;
        }

        var deferral = args.GetDeferral();
        args.Handled = true;
        if (_dispatcher?.TryEnqueue(() =>
            {
                try
                {
                    if (ReferenceEquals(sender, SystemPlayer?.CommandManager) && !IsPlaybackRequested)
                    {
                        Play();
                        UserPlaybackStarted?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch (Exception exception) { AppDiagnostics.Record("station.system-play", exception); }
                finally { deferral.Complete(); }
            }) != true)
        {
            deferral.Complete();
        }
    }

    private void CommandManager_PauseReceived(MediaPlaybackCommandManager sender,
        MediaPlaybackCommandManagerPauseReceivedEventArgs args)
    {
        if (!ReferenceEquals(sender, SystemPlayer?.CommandManager) || CurrentStation is null)
        {
            return;
        }

        var deferral = args.GetDeferral();
        args.Handled = true;
        if (_dispatcher?.TryEnqueue(() =>
            {
                try
                {
                    if (ReferenceEquals(sender, SystemPlayer?.CommandManager))
                    {
                        Pause();
                    }
                }
                catch (Exception exception) { AppDiagnostics.Record("station.system-pause", exception); }
                finally { deferral.Complete(); }
            }) != true)
        {
            deferral.Complete();
        }
    }

    private void RestartCurrentRadio(long epoch)
    {
        RunOnPlayerThread(() =>
        {
            if (!_recovery.IsCurrent(epoch) || CurrentStation is not { } station)
            {
                return;
            }

            try
            {
                // A playlist that could not be reached is read again, rather than replaying its own URL.
                StartStation(station, new Uri(station.StreamUrl), epoch, _streams is { IsProvisional: true });
                PlaybackStateChanged?.Invoke(this, MediaPlaybackState.Buffering);
            }
            catch (Exception exception)
            {
                AppDiagnostics.Record("station.reconnect", exception);
                _recovery.Fail();
            }
        });
    }

    private void RetireCurrentRadio(long epoch)
    {
        RunOnPlayerThread(() =>
        {
            if (_recovery.IsCurrent(epoch) && CurrentStation is not null)
            {
                ReleasePlayer();
            }
        });
    }

    private void ReportRadioFailure(long epoch)
    {
        RunOnPlayerThread(() =>
        {
            if (!_recovery.IsEpoch(epoch) || CurrentStation is null)
            {
                return;
            }

            ReleasePlayer();
            PlaybackFailed?.Invoke(this, "The stream stopped responding. Select Retry or Play to try again.");
        });
    }

    private void RunOnPlayerThread(Action action)
    {
        // Always enqueue: MediaFailed can run on this same thread, and tearing
        // down its MediaPlayer inside the native callback is unsafe.
        _dispatcher?.TryEnqueue(() => action());
    }

    private void MediaDevice_DefaultAudioRenderDeviceChanged(object sender,
        DefaultAudioRenderDeviceChangedEventArgs args)
    {
        var nextDeviceId = args.Id;
        var isDefaultRole = args.Role == AudioDeviceRole.Default;
        var playerAtEvent = SystemPlayer;
        RunOnPlayerThread(() =>
        {
            if (!_observingDefaultRenderDevice || !ReferenceEquals(playerAtEvent, SystemPlayer))
            {
                return;
            }

            var previous = _defaultRenderDeviceId;
            _defaultRenderDeviceId = nextDeviceId;
            if (AudioOutputChangePolicy.ShouldPause(previous, nextDeviceId,
                    isDefaultRole, CurrentStation is not null && _recovery.IsRequested))
            {
                try { Pause(); }
                catch (Exception exception) { AppDiagnostics.Record("station.audio-device-pause", exception); }
            }
        });
    }

    private void TrackMonitor_TrackChanged(object? sender, RadioTrackUpdate update)
    {
        DispatchTrackCallback(() => ApplyTrack(update));
    }

    private void TrackMonitor_TrackInvalidated(object? sender, RadioStation station)
    {
        DispatchTrackCallback(() => ClearSongForStation(station));
    }

    private void DispatchTrackCallback(Action action)
    {
        var source = Interlocked.Read(ref _sourceVersion);
        var intent = Interlocked.Read(ref _intentVersion);
        RunOnPlayerThread(() =>
        {
            if (Volatile.Read(ref _disposed) == 0 && source == _sourceVersion && intent == _intentVersion)
            {
                action();
            }
        });
    }

    private void ClearSongForStation(RadioStation station)
    {
        if (!ReferenceEquals(CurrentStation, station) || !_recovery.IsRequested)
        {
            return;
        }

        ClearTrack();
        UpdateManualMetadata();
        SetNowPlayingArtwork(station, ParseArtworkUri(station.ArtworkUrl));
        if (SystemPlayer?.Source is not MediaPlaybackItem item)
        {
            return;
        }

        try
        {
            var metadata = NowPlayingMetadata.ForStation(station);
            var display = item.GetDisplayProperties();
            display.MusicProperties.Title = metadata.Title;
            display.MusicProperties.Artist = metadata.Artist;
            display.MusicProperties.AlbumTitle = metadata.AlbumTitle;
            item.ApplyDisplayProperties(display);
        }
        catch (Exception exception) { AppDiagnostics.Record("track.clear-system-media", exception); }
    }

    private void PlaybackItem_TimedMetadataTracksChanged(MediaPlaybackItem sender,
        IVectorChangedEventArgs args)
    {
        RunOnPlayerThread(() =>
        {
            if (ReferenceEquals(sender, _playbackItem))
            {
                RegisterTimedTracks(sender);
            }
        });
    }

    private void RegisterTimedTracks(MediaPlaybackItem item)
    {
        const string id3DispatchType = "15260DFFFF49443320FF49443320000F";
        for (var index = 0; index < item.TimedMetadataTracks.Count; index++)
        {
            var track = item.TimedMetadataTracks[index];
            if (!string.Equals(track.DispatchType, id3DispatchType, StringComparison.OrdinalIgnoreCase)
                || _timedTracks.Contains(track))
            {
                continue;
            }

            try
            {
                track.CueEntered += TimedTrack_CueEntered;
                item.TimedMetadataTracks.SetPresentationMode((uint)index,
                    TimedMetadataTrackPresentationMode.ApplicationPresented);
                _timedTracks.Add(track);
            }
            catch (Exception exception)
            {
                track.CueEntered -= TimedTrack_CueEntered;
                AppDiagnostics.Record("track.hls-register", exception);
            }
        }
    }

    private void TimedTrack_CueEntered(TimedMetadataTrack sender, MediaCueEventArgs args)
    {
        try
        {
            if (args.Cue is not DataCue { Data: { } data } || data.Length is < 20 or > 65_536)
            {
                return;
            }

            var bytes = new byte[data.Length];
            using var reader = DataReader.FromBuffer(data);
            reader.ReadBytes(bytes);
            RunOnPlayerThread(() =>
            {
                if (!ReferenceEquals(sender.PlaybackItem, _playbackItem)
                    || CurrentStation is not { } station)
                {
                    return;
                }

                var track = HlsId3TrackParser.Parse(bytes, station.Name, out var damaged);
                if (track is not null)
                {
                    ApplyTrack(new RadioTrackUpdate(station, track));
                }
                else if (damaged)
                {
                    AppDiagnostics.Record("track.damaged-hls-cue", new InvalidDataException());
                    ClearSongForStation(station);
                }
            });
        }
        catch (Exception exception) { AppDiagnostics.Record("track.hls-cue", exception); }
    }

    private void ApplyTrack(RadioTrackUpdate update)
    {
        if (!ReferenceEquals(CurrentStation, update.Station) || !_recovery.IsRequested
                                                             || PlaybackState != MediaPlaybackState.Playing ||
                                                             CurrentTrack == update.Track
                                                             || IcyTrackParser.IsAlbumEcho(CurrentTrack, update.Track))
        {
            return;
        }

        CurrentTrack = update.Track;
        UpdateManualMetadata();
        // Never pair a new title with the previous song's cover while its
        // catalog lookup is still in flight.
        SetNowPlayingArtwork(update.Station, ParseArtworkUri(update.Station.ArtworkUrl));
        try
        {
            if (SystemPlayer?.Source is MediaPlaybackItem item)
            {
                var display = item.GetDisplayProperties();
                display.Type = MediaPlaybackType.Music;
                display.MusicProperties.Title = update.Track.Title;
                display.MusicProperties.Artist = update.Track.Artist ?? update.Station.Name;
                display.MusicProperties.AlbumTitle = update.Station.Name;
                item.ApplyDisplayProperties(display);
            }
        }
        catch (Exception exception) { AppDiagnostics.Record("track.system-media", exception); }

        TrackChanged?.Invoke(this, update);
    }

    private void ClearTrack()
    {
        if (CurrentTrack is null)
        {
            return;
        }

        CurrentTrack = null;
        TrackChanged?.Invoke(this, null);
    }
}
