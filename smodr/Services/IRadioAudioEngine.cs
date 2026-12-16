using Windows.Media.Playback;

namespace smodr.Services;

internal enum RadioAudioEngineKind { MediaPlayer, AudioGraph }

/// <summary>A failure the engine could tell was about the stream's content rather than the network.</summary>
internal sealed class RadioEngineFailedEventArgs(bool isUnreadable) : EventArgs
{
    /// <summary>The source opened but is not audio Media Foundation can read: perhaps a playlist without a playlist name.</summary>
    public bool IsUnreadable { get; } = isUnreadable;
}

/// <summary>Decoder lifecycle only. Station metadata, user intent, SMTC and retry policy belong to AudioService.</summary>
internal interface IRadioAudioEngine : IDisposable
{
    RadioAudioEngineKind Kind { get; }
    RadioEqualizerPreset Preset { get; }
    MediaPlaybackState State { get; }
    TimeSpan Duration { get; }
    TimeSpan Position { get; }
    event EventHandler<MediaPlaybackState>? StateChanged;
    event EventHandler? Completed;
    event EventHandler? Failed;
    void Play();
    void Pause();
    void SetVolume(double volume);
}
