using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using smodr.Models;
using smodr.Services;
using Windows.Media.Playback;

namespace smodr.ViewModels;

public partial class RadioMainViewModel : ObservableObject, IDisposable
{
    private static readonly string[] _warmGenres =
        ["alternative", "classical", "electronic", "hip hop", "jazz", "news", "rock"];

    private readonly IAlbumArtworkLookup? _albumArtworkLookup;
    private readonly IRadioPlayer _audio;
    private readonly BackgroundWorkScope _background = new();
    private readonly IRadioDirectorySnapshotCache? _cache;
    private readonly Func<bool> _canPrefetch;
    private readonly IRadioDirectoryService _directory;
    private readonly Action<Action> _dispatch;
    private readonly FailedListRetry _failedLists = new();
    private readonly IRadioLibraryService _library;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly IStationPlayReporter? _playReporter;
    private readonly IRadioPrivacySettings? _privacySettings;
    private readonly PlaybackSleepTimer _sleepTimer;
    private readonly IStationStreamResolver? _streamResolver;
    private readonly ITrackHistoryService? _trackHistory;
    private CancellationTokenSource? _artworkCancellation;
    private int _artworkVersion;
    private Task<Guid?>? _currentHistoryRecord;
    private int _disposed;
    private bool _loadingPopular;
    private bool _loadingSearch;
    private RadioStation? _playedForm;
    private int _removedFavoriteIndex = -1;
    private bool _reportCurrentStation;
    private CancellationTokenSource? _searchCancellation;
    private int _searchVersion;
    private RadioStation? _selectedStation;
    private CancellationTokenSource? _selectionCancellation;
    private int _selectionVersion;
    private Task? _shutdown;

    public RadioMainViewModel(
        IRadioPlayer audio,
        IRadioDirectoryService directory,
        IRadioLibraryService library,
        Action<Action>? dispatch = null,
        IRadioDirectorySnapshotCache? cache = null,
        IStationPlayReporter? playReporter = null,
        IRadioPrivacySettings? privacySettings = null,
        PlaybackSleepTimer? sleepTimer = null,
        ITrackHistoryService? trackHistory = null,
        IAlbumArtworkLookup? albumArtworkLookup = null,
        Func<bool>? canPrefetch = null,
        IStationStreamResolver? streamResolver = null)
    {
        if (dispatch is null)
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            _dispatch = action => queue.TryEnqueue(() => action());
        }
        else
        {
            _dispatch = dispatch;
        }

        _audio = audio;
        _directory = directory;
        _library = library;
        _cache = cache;
        _playReporter = playReporter;
        _privacySettings = privacySettings;
        _sleepTimer = sleepTimer ?? new PlaybackSleepTimer();
        _trackHistory = trackHistory;
        _albumArtworkLookup = albumArtworkLookup;
        _streamResolver = streamResolver;
        _canPrefetch = canPrefetch ?? WindowsWarmupPolicy.CanPrefetch;
        _sleepTimer.Elapsed += SleepTimer_Elapsed;
        _audio.StationChanged += Audio_StationChanged;
        _audio.TrackChanged += Audio_TrackChanged;
        _audio.PlaybackStateChanged += Audio_PlaybackStateChanged;
        _audio.PlaybackFailed += Audio_PlaybackFailed;
        _audio.UserPlaybackStarted += Audio_UserPlaybackStarted;
        RefreshLibraryCollections();
        if (_trackHistory is not null)
        {
            RefreshTrackCollections();
        }
    }

    [ObservableProperty] public partial MediaPlaybackState CurrentPlaybackState { get; set; }

    public ObservableCollection<RadioStation> PopularStations { get; } = [];
    public ObservableCollection<RadioStation> SearchResults { get; } = [];
    public ObservableCollection<RadioStation> Favorites { get; } = [];
    public ObservableCollection<RadioStation> Recents { get; } = [];
    public ObservableCollection<HeardTrack> HeardTracks { get; } = [];
    public ObservableCollection<TopTrack> TopTracks { get; } = [];
    public TopTracksTimeframe SelectedTopTracksTimeframe { get; private set; } = TopTracksTimeframe.Week;

    [ObservableProperty] public partial RadioStation? CurrentStation { get; set; }
    [ObservableProperty] public partial RadioTrackInfo? CurrentTrack { get; set; }
    [ObservableProperty] public partial string CurrentArtworkUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string CurrentAppleMusicUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsPlaying { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }

    /// <summary>An automatic rejoin is underway; the UI says Reconnecting rather than Buffering.</summary>
    [ObservableProperty]
    public partial bool IsReconnecting { get; set; }

    /// <summary>Automatic recovery gave up on the current station; offer an explicit Retry.</summary>
    [ObservableProperty]
    public partial bool CanRetry { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "Tuning in…";
    public bool IsPlayReportingEnabled => _privacySettings?.IsPlayReportingEnabled ?? false;

    public DateTimeOffset? SleepTimerEndsAt => _sleepTimer.EndsAt;
    public TimeSpan? SleepTimerRemaining => _sleepTimer.Remaining;

    /// <summary>The most recently removed favorite, offered for undo until restored, dismissed, or replaced.</summary>
    [ObservableProperty]
    public partial RadioStation? RemovedFavorite { get; set; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _audio.StationChanged -= Audio_StationChanged;
        _audio.TrackChanged -= Audio_TrackChanged;
        _audio.PlaybackStateChanged -= Audio_PlaybackStateChanged;
        _audio.PlaybackFailed -= Audio_PlaybackFailed;
        _audio.UserPlaybackStarted -= Audio_UserPlaybackStarted;
        _sleepTimer.Elapsed -= SleepTimer_Elapsed;
        _sleepTimer.Dispose();
        CancelPendingSelection();
        CancelArtworkLookup();
        _lifetimeCancellation.Cancel();
        var currentSearch = Interlocked.Exchange(ref _searchCancellation, null);
        try
        {
            currentSearch?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A completed search may dispose its token concurrently.
        }

        _background.Dispose();
        _ = DisposeLifetimeAfterDrainAsync();
        GC.SuppressFinalize(this);
    }

    public Task SetPlayReportingEnabledAsync(bool enabled)
    {
        return _privacySettings?.SetPlayReportingEnabledAsync(enabled) ?? Task.CompletedTask;
    }

    public async Task SetAlbumArtworkEnabledAsync(bool enabled)
    {
        if (_privacySettings is null)
        {
            return;
        }

        try
        {
            await _privacySettings.SetAlbumArtworkEnabledAsync(enabled);
        }
        finally
        {
            _dispatch(() =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (CurrentStation is { } station && CurrentTrack is { } track)
                {
                    StartArtworkLookup(station, track);
                }
                else
                {
                    CurrentArtworkUrl = CurrentStation?.ArtworkUrl ?? string.Empty;
                    CurrentAppleMusicUrl = string.Empty;
                    if (CurrentStation is { } current)
                    {
                        _audio.SetNowPlayingArtwork(current, ParseArtworkUrl(current.ArtworkUrl));
                    }
                }
            });
        }
    }

    public Task FlushPrivacySettingsAsync()
    {
        return _privacySettings?.FlushAsync() ?? Task.CompletedTask;
    }

    public void StartSleepTimer(TimeSpan duration)
    {
        _sleepTimer.Start(duration);
        OnPropertyChanged(nameof(SleepTimerEndsAt));
    }

    public void CancelSleepTimer()
    {
        _sleepTimer.Cancel();
        OnPropertyChanged(nameof(SleepTimerEndsAt));
    }

    public Task LoadPopularAsync()
    {
        return RunTracked(() => LoadPopularCoreAsync(false));
    }

    private async Task LoadPopularCoreAsync(bool reload)
    {
        if (_lifetimeCancellation.IsCancellationRequested || (PopularStations.Count > 0 && !reload))
        {
            return;
        }

        _loadingPopular = true;
        UpdateLoading();
        Status = "Tuning in…";
        try
        {
            var cached = await GetCachedAsync(RadioDirectorySnapshotCache.PopularKey(60), TimeSpan.FromDays(30));
            var showedCache = cached is { Count: > 0 } && !_lifetimeCancellation.IsCancellationRequested;
            if (showedCache)
            {
                Replace(PopularStations, cached!);
                Status = "Showing saved stations · Refreshing…";
            }

            var stations = await _directory.GetPopularStationsAsync(60, _lifetimeCancellation.Token);
            if (_lifetimeCancellation.IsCancellationRequested)
            {
                return;
            }

            _failedLists.Loaded(DirectoryList.Popular);
            Replace(PopularStations, stations);
            Status = PopularStations.Count == 0 ? "Nothing here yet" : string.Empty;
            await StoreCachedAsync(RadioDirectorySnapshotCache.PopularKey(60), stations);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!_lifetimeCancellation.IsCancellationRequested)
            {
                AppDiagnostics.Record("popular.load", ex);
                _failedLists.Failed(DirectoryList.Popular, () => RunTracked(() => LoadPopularCoreAsync(true)));
                Status = PopularStations.Count > 0
                    ? "Showing saved stations · Directory offline"
                    : $"Directory unavailable: {ex.Message}";
            }
        }
        finally
        {
            _loadingPopular = false;
            UpdateLoading();
        }
    }

    /// <summary>Filters applied by the next <see cref="SearchAsync" /> or <see cref="SearchGenreAsync" />.</summary>
    public SearchFiltersViewModel SearchFilters { get; } = new();

    public Task SearchAsync(string query)
    {
        var filters = SearchFilters.Current;
        return filters.IsActive
            ? FilteredSearchAsync(query, filters, "Searching…")
            : SearchCoreAsync(
                token => _directory.SearchAsync(query, cancellationToken: token),
                string.IsNullOrWhiteSpace(query) ? "Browse by genre" : "Searching…",
                string.IsNullOrWhiteSpace(query)
                    ? RadioDirectorySnapshotCache.PopularKey(50)
                    : RadioDirectorySnapshotCache.SearchKey(query));
    }

    public Task SearchGenreAsync(string genre)
    {
        // A genre is a tag; any country or bitrate filter still applies to it.
        var filters = SearchFilters.Current.WithTag(genre);
        return filters.MinimumBitrate is not null || filters.CountryCode is not null
            ? FilteredSearchAsync(string.Empty, filters, $"Browsing {genre}…")
            : SearchCoreAsync(
                token => _directory.SearchGenreAsync(genre, cancellationToken: token),
                $"Browsing {genre}…",
                RadioDirectorySnapshotCache.GenreKey(genre));
    }

    private Task FilteredSearchAsync(string query, RadioSearchFilters filters, string loadingStatus)
    {
        return SearchCoreAsync(
            token => _directory.SearchAsync(query, filters, cancellationToken: token),
            loadingStatus,
            RadioDirectorySnapshotCache.SearchKey(filters.CacheIdentity(query)));
    }

    public Task WarmGenresAsync()
    {
        return RunTracked(WarmGenresCoreAsync);
    }

    private async Task WarmGenresCoreAsync()
    {
        if (_cache is null)
        {
            return;
        }

        foreach (var genre in _warmGenres)
        {
            // A network can become metered or Energy Saver can turn on while
            // the previous genre request is in flight.
            if (_lifetimeCancellation.IsCancellationRequested || !_canPrefetch())
            {
                return;
            }

            var key = RadioDirectorySnapshotCache.GenreKey(genre);
            if (await GetCachedAsync(key, TimeSpan.FromDays(7)) is not null)
            {
                continue;
            }

            try
            {
                var stations = await _directory.SearchGenreAsync(genre, cancellationToken: _lifetimeCancellation.Token);
                await StoreCachedAsync(key, stations);
            }
            catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                AppDiagnostics.Record("directory.warmup", exception);
                return; // No more speculative requests if the directory is down.
            }
        }
    }

    private Task SearchCoreAsync(Func<CancellationToken, Task<IReadOnlyList<RadioStation>>> search,
        string loadingStatus, string cacheKey)
    {
        return RunTracked(() => SearchWorkAsync(search, loadingStatus, cacheKey));
    }

    private async Task SearchWorkAsync(
        Func<CancellationToken, Task<IReadOnlyList<RadioStation>>> search,
        string loadingStatus,
        string cacheKey)
    {
        var version = Interlocked.Increment(ref _searchVersion);
        if (_lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        var previousSearch = Interlocked.Exchange(ref _searchCancellation, cancellation);
        try
        {
            if (previousSearch is not null)
            {
                await previousSearch.CancelAsync();
            }
        }
        catch (ObjectDisposedException)
        {
            // An earlier search may complete and dispose its token concurrently.
        }

        if (version != Volatile.Read(ref _searchVersion) || cancellation.IsCancellationRequested)
        {
            Interlocked.CompareExchange(ref _searchCancellation, null, cancellation);
            cancellation.Dispose();
            return;
        }

        // A new search replaces one that failed: coming back retries this one, not that.
        _failedLists.Loaded(DirectoryList.Search);
        _loadingSearch = true;
        UpdateLoading();
        Status = loadingStatus;
        SearchResults.Clear();
        try
        {
            var cached = await GetCachedAsync(cacheKey, TimeSpan.FromDays(7));
            if (cached is { Count: > 0 }
                && !cancellation.IsCancellationRequested
                && version == Volatile.Read(ref _searchVersion))
            {
                Replace(SearchResults, cached);
                Status = "Showing saved stations · Refreshing…";
            }

            var stations = await search(cancellation.Token);
            if (cancellation.IsCancellationRequested || version != Volatile.Read(ref _searchVersion))
            {
                return;
            }

            Replace(SearchResults, stations);
            Status = SearchResults.Count == 0 ? "No matching stations" : string.Empty;
            await StoreCachedAsync(cacheKey, stations);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!cancellation.IsCancellationRequested && version == Volatile.Read(ref _searchVersion))
            {
                AppDiagnostics.Record("directory.search", ex);
                _failedLists.Failed(DirectoryList.Search, () => SearchCoreAsync(search, loadingStatus, cacheKey));
                Status = SearchResults.Count > 0
                    ? "Showing saved stations · Directory offline"
                    : $"Search unavailable: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _searchCancellation, null, cancellation), cancellation))
            {
                _loadingSearch = false;
                UpdateLoading();
            }

            cancellation.Dispose();
        }
    }

    public Task TogglePlaybackAsync(RadioStation station)
    {
        return PlayStationCoreAsync(station, true);
    }

    private Task PlayStationCoreAsync(RadioStation station, bool reportPlay)
    {
        return RunTracked(() => PlayStationWorkAsync(station, reportPlay));
    }

    private async Task PlayStationWorkAsync(RadioStation station, bool reportPlay)
    {
        CancelPendingSelection();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _selectionCancellation = cancellation;
        var version = _selectionVersion;
        try
        {
            // The player changes station synchronously, while the UI property may
            // still be waiting on the dispatcher after a fast second click.
            var activeStation = _audio.CurrentStation ?? CurrentStation;
            if (activeStation is not null && RadioStationIdentity.Matches(activeStation, station))
            {
                if (_audio.IsPlaybackRequested)
                {
                    _audio.Pause();
                }
                else
                {
                    _audio.Play();
                    if (reportPlay)
                    {
                        _reportCurrentStation = true;
                    }

                    if (reportPlay)
                    {
                        ReportExplicitPlay(station);
                    }
                }

                return;
            }

            _reportCurrentStation = false;
            var resolved = _streamResolver is null
                ? station
                : await _streamResolver.ResolveAsync(station, cancellation.Token);
            if (cancellation.IsCancellationRequested || version != _selectionVersion ||
                Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _selectedStation = station;
            _playedForm = resolved;
            await _audio.PlayStationAsync(resolved);
            if (cancellation.IsCancellationRequested || version != _selectionVersion ||
                Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _reportCurrentStation = reportPlay;
            if (reportPlay)
            {
                ReportExplicitPlay(station);
            }

            try
            {
                await _library.LogRecentAsync(station);
                if (Volatile.Read(ref _disposed) == 0)
                {
                    RefreshLibraryCollections();
                }
            }
            catch (Exception exception)
            {
                AppDiagnostics.Record("library.recent-save", exception);
                if (version == _selectionVersion && Volatile.Read(ref _disposed) == 0)
                {
                    Status = "Playing, but recent stations could not be saved.";
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (version == _selectionVersion && Volatile.Read(ref _disposed) == 0)
            {
                ReportPlaybackFailure(ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_selectionCancellation, cancellation))
            {
                _selectionCancellation = null;
            }
        }
    }

    public Task PlaySavedStationAsync(RadioStation station)
    {
        var active = _audio.CurrentStation ?? CurrentStation;
        if (active is not null && RadioStationIdentity.Matches(active, station) && _audio.IsPlaybackRequested)
        {
            CancelPendingSelection();
            return Task.CompletedTask;
        }

        return PlayStationCoreAsync(station, true);
    }

    private void CancelPendingSelection()
    {
        _selectionVersion++;
        var pending = _selectionCancellation;
        _selectionCancellation = null;
        try { pending?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public Task PlayStationFromLinkAsync(RadioStation station)
    {
        var activeStation = _audio.CurrentStation ?? CurrentStation;
        if (activeStation is null || !RadioStationIdentity.Matches(activeStation, station))
        {
            return PlayStationCoreAsync(station, false);
        }

        if (!_audio.IsPlaybackRequested)
        {
            PlayPauseCore(false);
        }
        else
        {
            CancelPendingSelection();
        }

        return Task.CompletedTask;
    }

    public void PlayPause()
    {
        PlayPauseCore(true);
    }

    public void RetryPlayback()
    {
        if (!CanRetry)
        {
            return;
        }

        CanRetry = false;
        if (!_audio.IsPlaybackRequested)
        {
            PlayPauseCore(true);
        }
    }

    private void PlayPauseCore(bool reportPlay)
    {
        CancelPendingSelection();
        try
        {
            if (_audio.IsPlaybackRequested)
            {
                _audio.Pause();
            }
            else
            {
                _audio.Play();
                if (reportPlay && _reportCurrentStation && (_audio.CurrentStation ?? CurrentStation) is { } station)
                {
                    ReportExplicitPlay(station);
                }
            }
        }
        catch (Exception ex)
        {
            ReportPlaybackFailure(ex);
        }
    }

    private void Audio_UserPlaybackStarted(object? sender, EventArgs args)
    {
        if (_reportCurrentStation && _audio.CurrentStation is { } station)
        {
            ReportExplicitPlay(station);
        }
    }

    private void ReportExplicitPlay(RadioStation station)
    {
        if (Volatile.Read(ref _disposed) == 0 && _privacySettings?.IsPlayReportingEnabled == true &&
            _playReporter is not null)
        {
            _ = _background.RunAsync(_ => ReportPlayBestEffortAsync(station.Id));
        }
    }

    public void Stop()
    {
        CancelPendingSelection();
        try
        {
            _audio.StopStation();
            CurrentStation = null;
            IsPlaying = false;
            CanRetry = false;
            IsReconnecting = false;
        }
        catch (Exception ex)
        {
            ReportPlaybackFailure(ex);
        }
    }

    public Task ToggleFavoriteAsync(RadioStation station)
    {
        var saved = SavedForm(station);
        return RunTracked(() => ToggleFavoriteCoreAsync(saved));
    }

    /// <summary>
    ///     The station as the listener picked it. The player is given a resolved form (a SHOUTcast tune-in's stream,
    ///     whose URL can carry a <c>?token=</c>), and the now-playing favorite button sees that form; saving it would
    ///     keep an entry that expires (shoutkit#328, shoutkit-browser-extension#290).
    /// </summary>
    private RadioStation SavedForm(RadioStation station)
    {
        return _selectedStation is { } selected && ReferenceEquals(station, _playedForm) ? selected : station;
    }

    /// <summary>The window was activated: reload the directory lists whose last load failed.</summary>
    public Task RetryFailedListsOnReturnAsync()
    {
        return RunReloads(_failedLists.Returned());
    }

    /// <summary>The network status changed: reload failed directory lists when it came back.</summary>
    public Task RetryFailedListsOnNetworkAsync(bool connected)
    {
        return RunReloads(_failedLists.NetworkChanged(connected));
    }

    private Task RunReloads(IReadOnlyList<Func<Task>> reloads)
    {
        return reloads.Count == 0 || Volatile.Read(ref _disposed) != 0
            ? Task.CompletedTask
            : Task.WhenAll(reloads.Select(reload => reload()));
    }

    private async Task ToggleFavoriteCoreAsync(RadioStation station)
    {
        try
        {
            if (_library.IsFavorite(station))
            {
                var index = await _library.RemoveFavoriteAsync(station);
                if (index >= 0 && Volatile.Read(ref _disposed) == 0)
                {
                    _removedFavoriteIndex = index;
                    RemovedFavorite = station;
                }
            }
            else
            {
                await _library.ToggleFavoriteAsync(station);
                if (RemovedFavorite is { } removed && RadioStationIdentity.Matches(removed, station))
                {
                    RemovedFavorite = null;
                }
            }

            if (Volatile.Read(ref _disposed) == 0)
            {
                RefreshLibraryCollections();
                OnPropertyChanged(nameof(CurrentStation));
            }
        }
        catch (Exception exception)
        {
            AppDiagnostics.Record("library.favorite-save", exception);
            Status = "Favorites could not be saved.";
        }
    }

    public Task UndoRemoveFavoriteAsync()
    {
        return RunTracked(UndoRemoveFavoriteCoreAsync);
    }

    private async Task UndoRemoveFavoriteCoreAsync()
    {
        if (RemovedFavorite is not { } station)
        {
            return;
        }

        RemovedFavorite = null;
        await SaveLibraryChangeAsync(() => _library.RestoreFavoriteAsync(station, _removedFavoriteIndex),
            "library.favorite-restore");
        if (Volatile.Read(ref _disposed) == 0)
        {
            OnPropertyChanged(nameof(CurrentStation));
        }
    }

    public void DismissRemovedFavorite()
    {
        RemovedFavorite = null;
    }

    /// <summary>Persists the order the user produced by dragging rows in <see cref="Favorites" />.</summary>
    public Task SaveFavoriteOrderAsync()
    {
        return RunTracked(() =>
        {
            RadioStation[] order = [.. Favorites];
            return SaveLibraryChangeAsync(() => _library.ReorderFavoritesAsync(order), "library.favorite-reorder");
        });
    }

    /// <summary>Keyboard and screen-reader alternative to dragging: moves a favorite by <paramref name="offset" /> rows.</summary>
    public Task MoveFavoriteAsync(RadioStation station, int offset)
    {
        var from = Favorites.IndexOf(station);
        var to = Math.Clamp(from + offset, 0, Favorites.Count - 1);
        if (from < 0 || from == to)
        {
            return Task.CompletedTask;
        }

        Favorites.Move(from, to);
        return SaveFavoriteOrderAsync();
    }

    public Task ClearRecentsAsync()
    {
        return RunTracked(() =>
            SaveLibraryChangeAsync(_library.ClearRecentsAsync, "library.recents-clear"));
    }

    public Task ClearHeardTracksAsync()
    {
        return RunTracked(ClearHeardTracksCoreAsync);
    }

    private async Task ClearHeardTracksCoreAsync()
    {
        if (_trackHistory is null)
        {
            return;
        }

        try
        {
            // Entries recorded before the clear must not regain artwork from a lookup already in flight.
            _currentHistoryRecord = null;
            await _trackHistory.ClearAsync();
        }
        catch (Exception exception)
        {
            AppDiagnostics.Record("track-history.clear", exception);
            if (Volatile.Read(ref _disposed) == 0)
            {
                Status = "Listening history could not be saved.";
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                RefreshTrackCollections();
            }
        }
    }

    private async Task SaveLibraryChangeAsync(Func<Task> change, string diagnostic)
    {
        try
        {
            await change();
        }
        catch (Exception exception)
        {
            AppDiagnostics.Record(diagnostic, exception);
            if (Volatile.Read(ref _disposed) == 0)
            {
                Status = "Favorites could not be saved.";
            }
        }
        finally
        {
            // Always resynchronize with durable state so a failed save cannot leave a phantom UI order.
            if (Volatile.Read(ref _disposed) == 0)
            {
                RefreshLibraryCollections();
            }
        }
    }

    public bool IsFavorite(RadioStation station)
    {
        return _library.IsFavorite(station);
    }

    public Task FlushLibraryAsync()
    {
        return _library.FlushAsync();
    }

    public Task FlushTrackHistoryAsync()
    {
        return _trackHistory?.FlushAsync() ?? Task.CompletedTask;
    }

    public void SetTopTracksTimeframe(TopTracksTimeframe timeframe)
    {
        SelectedTopTracksTimeframe = timeframe;
        RefreshTopTracks();
    }

    public Task FlushDirectoryCacheAsync()
    {
        return _cache?.FlushAsync() ?? Task.CompletedTask;
    }

    public Task ShutdownAsync()
    {
        return _shutdown ??= ShutdownCoreAsync();
    }

    private Task RunTracked(Func<Task> operation)
    {
        return Volatile.Read(ref _disposed) != 0
            ? Task.CompletedTask
            : _background.RunAsync(_ => operation());
    }

    private async Task DisposeLifetimeAfterDrainAsync()
    {
        await _background.StopAsync().ConfigureAwait(false);
        _lifetimeCancellation.Dispose();
    }

    private async Task ShutdownCoreAsync()
    {
        Dispose();
        // Invoke native teardown on the owner thread before awaiting. The awaited work never requires a live window.
        var artwork = (_albumArtworkLookup as IAsyncDisposable)?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        var audio = (_audio as IAsyncDisposable)?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        await Task.WhenAll(_background.StopAsync(), artwork, audio).ConfigureAwait(false);
        await Task.WhenAll(FlushTrackHistoryAsync(), FlushLibraryAsync(), FlushDirectoryCacheAsync())
            .ConfigureAwait(false);
    }

    private void Audio_StationChanged(object? sender, RadioStation? station)
    {
        _dispatch(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(_audio.CurrentStation, station))
            {
                return;
            }

            CurrentPlaybackState = MediaPlaybackState.None;
            CancelArtworkLookup();
            _currentHistoryRecord = null;
            CanRetry = false;
            IsReconnecting = false;
            CurrentStation = station;
            CurrentTrack = null;
            CurrentArtworkUrl = station?.ArtworkUrl ?? string.Empty;
            CurrentAppleMusicUrl = string.Empty;
        });
    }

    private void Audio_TrackChanged(object? sender, RadioTrackUpdate? update)
    {
        var receivedAt = DateTimeOffset.UtcNow;
        _dispatch(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (update is null)
            {
                if (_audio.CurrentTrack is not null)
                {
                    return;
                }

                CancelArtworkLookup();
                _currentHistoryRecord = null;
                CurrentTrack = null;
                CurrentArtworkUrl = CurrentStation?.ArtworkUrl ?? string.Empty;
                CurrentAppleMusicUrl = string.Empty;
                if (CurrentStation is { } station)
                {
                    _audio.SetNowPlayingArtwork(station, ParseArtworkUrl(station.ArtworkUrl));
                }

                return;
            }

            if (!ReferenceEquals(_audio.CurrentStation, update.Station) || _audio.CurrentTrack != update.Track)
            {
                return;
            }

            CurrentTrack = update.Track;
            _currentHistoryRecord = _trackHistory is null
                ? null
                : _background.RunAsync(_ => RecordTrackBestEffortAsync(update, receivedAt));
            StartArtworkLookup(update.Station, update.Track);
        });
    }

    public Task<string> ExportHistoryAsync()
    {
        return _trackHistory is { } history
            ? LocalDataExport.HistoryAsync(history)
            : Task.FromException<string>(new InvalidOperationException("Listening history is unavailable."));
    }

    public Task<string> ExportFavoritesAsync()
    {
        return LocalDataExport.FavoritesAsync(_library);
    }

    /// <summary>Validates a picked backup against the saved library; nothing is saved.</summary>
    public Task<FavoritesImportPreview> PreviewFavoritesImportAsync(Stream utf8)
    {
        return FavoritesTransfer.PreviewAsync(utf8, _library.Favorites, _lifetimeCancellation.Token);
    }

    /// <summary>Appends a confirmed preview's new stations. Returns how many were added, or -1 when saving failed.</summary>
    public async Task<int> ImportFavoritesAsync(FavoritesImportPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.CanImport)
        {
            return 0;
        }

        var added = -1;
        await RunTracked(async () => added = await ImportFavoritesCoreAsync(preview));
        return added;
    }

    private async Task<int> ImportFavoritesCoreAsync(FavoritesImportPreview preview)
    {
        var added = -1;
        await SaveLibraryChangeAsync(async () => added = await _library.AddFavoritesAsync(preview.StationsToAdd),
            "library.favorite-import");
        if (added > 0 && Volatile.Read(ref _disposed) == 0)
        {
            // Refresh favorite glyphs for a now-playing station that the backup just saved.
            OnPropertyChanged(nameof(CurrentStation));
        }

        return added;
    }

    private void StartArtworkLookup(RadioStation station, RadioTrackInfo track)
    {
        CancelArtworkLookup();
        CurrentArtworkUrl = station.ArtworkUrl;
        CurrentAppleMusicUrl = string.Empty;
        _audio.SetNowPlayingArtwork(station, ParseArtworkUrl(station.ArtworkUrl));
        if (_albumArtworkLookup is null || _privacySettings?.IsAlbumArtworkEnabled != true
                                        || string.IsNullOrWhiteSpace(track.Artist))
        {
            return;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _artworkCancellation = cancellation;
        var version = _artworkVersion;
        _ = _background.RunAsync(_ =>
            ResolveArtworkAsync(station, track, _currentHistoryRecord, cancellation, version));
    }

    private async Task ResolveArtworkAsync(RadioStation station, RadioTrackInfo track,
        Task<Guid?>? historyRecord, CancellationTokenSource cancellation, int version)
    {
        try
        {
            var match = await _albumArtworkLookup!.FindAsync(track, cancellation.Token);
            if (match is null || cancellation.IsCancellationRequested)
            {
                return;
            }

            _dispatch(() =>
            {
                if (Volatile.Read(ref _disposed) == 0 && !cancellation.IsCancellationRequested
                                                      && version == _artworkVersion
                                                      && ReferenceEquals(_audio.CurrentStation, station) &&
                                                      CurrentTrack == track
                                                      && _privacySettings?.IsAlbumArtworkEnabled == true)
                {
                    CurrentArtworkUrl = match.ArtworkUrl.AbsoluteUri;
                    CurrentAppleMusicUrl = match.StoreUrl?.AbsoluteUri ?? string.Empty;
                    _audio.SetNowPlayingArtwork(station, match.ArtworkUrl);
                    if (_trackHistory is not null && historyRecord is not null)
                    {
                        _ = _background.RunAsync(_ => UpdateHistoryArtworkBestEffortAsync(historyRecord, match));
                    }
                }
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) { AppDiagnostics.Record("artwork.lookup", exception); }
        finally
        {
            Interlocked.CompareExchange(ref _artworkCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private void CancelArtworkLookup()
    {
        _artworkVersion++;
        var previous = Interlocked.Exchange(ref _artworkCancellation, null);
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static Uri? ParseArtworkUrl(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? uri
            : null;
    }

    private async Task UpdateHistoryArtworkBestEffortAsync(Task<Guid?> historyRecord,
        AlbumArtworkMatch artwork)
    {
        try
        {
            var entryId = await historyRecord;
            if (entryId is not { } id)
            {
                return;
            }

            await _trackHistory!.UpdateArtworkAsync(id, artwork);
            _dispatch(() =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    RefreshTrackCollections();
                }
            });
        }
        catch (Exception exception) { AppDiagnostics.Record("track-history.artwork", exception); }
    }

    private async Task<Guid?> RecordTrackBestEffortAsync(RadioTrackUpdate update, DateTimeOffset receivedAt)
    {
        try
        {
            var entryId = await _trackHistory!.RecordAtAsync(update.Station, update.Track, receivedAt);
            _dispatch(() =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    RefreshTrackCollections();
                }
            });
            return entryId;
        }
        catch (Exception exception)
        {
            AppDiagnostics.Record("track-history.write", exception);
            return null;
        }
    }

    private void Audio_PlaybackStateChanged(object? sender, MediaPlaybackState state)
    {
        _dispatch(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // Buffering/reconnect still represents an active listening intent;
            // the transport button must offer Pause, not start another Play.
            CurrentPlaybackState = state;
            IsPlaying = _audio.IsPlaybackRequested;
            IsReconnecting = _audio.IsReconnecting;
            if (state is MediaPlaybackState.Opening or MediaPlaybackState.Buffering or MediaPlaybackState.Playing)
            {
                CanRetry = false;
            }

            Status = state switch
            {
                MediaPlaybackState.Opening or MediaPlaybackState.Buffering when IsReconnecting => "Reconnecting…",
                MediaPlaybackState.Opening => "Loading…",
                MediaPlaybackState.Buffering => "Buffering…",
                MediaPlaybackState.Paused => "Paused",
                MediaPlaybackState.Playing => string.Empty,
                _ => Status
            };
        });
    }

    private void Audio_PlaybackFailed(object? sender, string message)
    {
        _dispatch(() =>
        {
            IsPlaying = false;
            IsReconnecting = false;
            CanRetry = _audio.CurrentStation is not null;
            Status = $"Unable to play this station: {message}";
        });
    }

    private void SleepTimer_Elapsed(object? sender, EventArgs args)
    {
        _dispatch(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || _sleepTimer.EndsAt is not null)
            {
                return;
            }

            CancelPendingSelection();
            OnPropertyChanged(nameof(SleepTimerEndsAt));
            if (_audio.CurrentStation is null || !_audio.IsPlaybackRequested)
            {
                return;
            }

            try { _audio.Pause(); }
            catch (Exception exception) { ReportPlaybackFailure(exception); }
        });
    }

    private void RefreshLibraryCollections()
    {
        Replace(Favorites, _library.Favorites);
        Replace(Recents, _library.Recents);
    }

    private void RefreshTrackCollections()
    {
        if (_trackHistory is null)
        {
            return;
        }

        Replace(HeardTracks, _trackHistory.Entries);
        RefreshTopTracks();
    }

    private void RefreshTopTracks()
    {
        Replace(TopTracks,
            TopTracksAggregator.Aggregate(HeardTracks, SelectedTopTracksTimeframe, DateTimeOffset.Now));
    }

    private static void Replace(ObservableCollection<RadioStation> target, IEnumerable<RadioStation> values)
    {
        target.Clear();
        foreach (var value in values)
        {
            target.Add(value);
        }
    }

    private static void Replace(ObservableCollection<HeardTrack> target, IEnumerable<HeardTrack> values)
    {
        target.Clear();
        foreach (var value in values)
        {
            target.Add(value);
        }
    }

    private static void Replace(ObservableCollection<TopTrack> target, IEnumerable<TopTrack> values)
    {
        target.Clear();
        foreach (var value in values)
        {
            target.Add(value);
        }
    }

    private void UpdateLoading()
    {
        IsLoading = _loadingPopular || _loadingSearch;
    }

    private async Task<IReadOnlyList<RadioStation>?> GetCachedAsync(string key, TimeSpan maxAge)
    {
        if (_cache is null)
        {
            return null;
        }

        try { return await _cache.GetAsync(key, maxAge); }
        catch (Exception exception)
        {
            AppDiagnostics.Record("directory.cache-read", exception);
            return null;
        }
    }

    private async Task StoreCachedAsync(string key, IReadOnlyList<RadioStation> stations)
    {
        if (_cache is null)
        {
            return;
        }

        try { await _cache.StoreAsync(key, stations); }
        catch (Exception exception) { AppDiagnostics.Record("directory.cache-write", exception); }
    }

    private void ReportPlaybackFailure(Exception exception)
    {
        AppDiagnostics.Record("station.control", exception);
        Status = "Unable to play this station. Try another station.";
    }

    private async Task ReportPlayBestEffortAsync(string stationId)
    {
        try { await _playReporter!.ReportPlayAsync(stationId, _lifetimeCancellation.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0) { }
        catch (Exception exception) { AppDiagnostics.Record("directory.play-report", exception); }
    }
}
