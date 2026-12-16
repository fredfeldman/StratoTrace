using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using StratoTrace.App.Services;

namespace StratoTrace.App.ViewModels;

/// <summary>
/// Listen, volume and mute, shared by the Radio and Decode tabs: plays whatever is at the tuning
/// frequency, and follows it as it is tuned with the mouse or a decoder is picked.
/// </summary>
public sealed partial class ListenViewModel : ObservableObject
{
    private readonly SondeAudioService _audio;
    private readonly SondeTuningService _tuning;
    private readonly ILogger<ListenViewModel> _logger;

    public ListenViewModel(SondeAudioService audio, SondeTuningService tuning, ILogger<ListenViewModel> logger)
    {
        _audio = audio;
        _tuning = tuning;
        _logger = logger;
        _audio.Volume = Volume / 100;
        _audio.Ended += (_, reason) => App.Current?.Dispatcher.InvokeAsync(() =>
        {
            _ending = true;
            IsListening = false;
            _ending = false;
            Status = reason;
        });

        _tuning.TuningChanged += (_, mhz) =>
        {
            if (IsListening)
            {
                _audio.SetFrequency(mhz);
                Status = $"Listening to {mhz:F4} MHz";
            }
        };
    }

    private bool _ending;

    /// <summary>Plays the tuning frequency on the sound device.</summary>
    [ObservableProperty]
    private bool _isListening;

    /// <summary>0-100.</summary>
    [ObservableProperty]
    private double _volume = 50;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private string _status = string.Empty;

    partial void OnVolumeChanged(double value) => _audio.Volume = value / 100;

    partial void OnIsMutedChanged(bool value) => _audio.IsMuted = value;

    partial void OnIsListeningChanged(bool value)
    {
        if (!_ending)
        {
            _ = UpdateAsync(value);
        }
    }

    private async Task UpdateAsync(bool listen)
    {
        if (!listen)
        {
            await _audio.StopAsync();
            Status = string.Empty;
            return;
        }

        try
        {
            await _audio.ListenAsync(_tuning.TuningMhz);
            Status = $"Listening to {_tuning.TuningMhz:F4} MHz";
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not listen");
            Status = $"Can't listen: {ex.Message}";
            _ending = true;
            IsListening = false;
            _ending = false;
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        Volume = settings.AudioVolume is { } volume ? Math.Clamp(volume, 0, 100) : Volume;
        IsMuted = settings.AudioMuted ?? IsMuted;
    }

    public AppSettings CaptureSettings(AppSettings settings) => settings with
    {
        AudioVolume = Volume,
        AudioMuted = IsMuted,
    };
}
