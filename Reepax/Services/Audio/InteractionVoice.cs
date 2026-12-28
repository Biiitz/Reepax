using Reepax.Services.Storage;

namespace Reepax.Services.Audio;

// Keep a single player per short effect. Clicks must never queue behind downloads or previews.
internal sealed class InteractionVoice(Func<IAudioNotificationVoice> createVoice, Uri source) : IDisposable
{
    private IAudioNotificationVoice? _voice;
    private Func<double>? _volume;
    private bool _ready;
    private bool _disposed;

    internal void Play(Func<double> volume)
    {
        if (_disposed) return;
        _volume = volume;
        if (_ready) Restart();
        else if (_voice == null)
        {
            try
            {
                _voice = createVoice();
                _voice.Opened += Restart;
                _voice.Failed += Failed;
                _voice.Open(source);
            }
            catch (Exception) { Failed(); }
        }
    }

    private void Restart()
    {
        if (_disposed || _voice == null) return;
        _ready = true;
        try
        {
            _voice.Volume = _volume!();
            if (_voice.Volume > 0) _voice.Play();
        }
        catch (Exception) { Failed(); }
    }

    private void Failed()
    {
        Release();
        AppLogger.Warn("[Audio] Could not play interaction sound.");
    }

    private void Release()
    {
        if (_voice == null) return;
        _ready = false;
        _voice.Opened -= Restart;
        _voice.Failed -= Failed;
        try { _voice.Dispose(); }
        catch (Exception) { AppLogger.Warn("[Audio] Could not release an audio player."); }
        _voice = null;
        _volume = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Release();
    }
}
