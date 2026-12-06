using CommunityToolkit.Mvvm.ComponentModel;
using StratoTrace.App.Services;

namespace StratoTrace.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty]
    private string _placeholder = "Station location, decoder paths, SondeHub and rotator settings land here.";

    [ObservableProperty]
    private double _receiverLatitude;

    [ObservableProperty]
    private double _receiverLongitude;

    public void ApplySettings(AppSettings settings)
    {
        ReceiverLatitude = settings.ReceiverLatitude ?? ReceiverLatitude;
        ReceiverLongitude = settings.ReceiverLongitude ?? ReceiverLongitude;
    }

    public AppSettings CaptureSettings(AppSettings settings) => settings with
    {
        ReceiverLatitude = ReceiverLatitude,
        ReceiverLongitude = ReceiverLongitude,
    };
}
