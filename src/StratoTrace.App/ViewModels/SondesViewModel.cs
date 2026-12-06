using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StratoTrace.App.Services;
using StratoTrace.Core;
using StratoTrace.Data;

namespace StratoTrace.App.ViewModels;

public sealed partial class SondesViewModel : ObservableObject
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SondeTuningService _tuning;
    private readonly ILogger<SondesViewModel> _logger;

    public SondesViewModel(
        IServiceScopeFactory scopeFactory,
        SondeTuningService tuning,
        ILogger<SondesViewModel> logger)
    {
        _scopeFactory = scopeFactory;
        _tuning = tuning;
        _logger = logger;

        TypeFilters.Add("All");
        foreach (var type in Enum.GetValues<SondeType>().Where(type => type != SondeType.Unknown))
        {
            TypeFilters.Add(type.ToString());
        }

        SelectedTypeFilter = "All";
    }

    public ObservableCollection<Sonde> Sondes { get; } = [];

    public ObservableCollection<FrequencyPlanEntry> FrequencyPlan { get; } = [];

    public ObservableCollection<string> Regions { get; } = [];

    public ObservableCollection<string> TypeFilters { get; } = [];

    [ObservableProperty]
    private Sonde? _selectedSonde;

    [ObservableProperty]
    private FrequencyPlanEntry? _selectedPlanEntry;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedTypeFilter = "All";

    [ObservableProperty]
    private string? _selectedRegion;

    [ObservableProperty]
    private bool _recentOnly;

    [ObservableProperty]
    private string _status = "Loading...";

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<SondeCatalog>();

            SondeType? type = SelectedTypeFilter is not "All" && Enum.TryParse<SondeType>(SelectedTypeFilter, out var parsed)
                ? parsed
                : null;

            var sondes = await catalog.GetSondesAsync(
                search: SearchText,
                type: type,
                heardWithin: RecentOnly ? TimeSpan.FromHours(24) : null);

            Sondes.Clear();
            foreach (var sonde in sondes)
            {
                Sondes.Add(sonde);
            }

            if (Regions.Count == 0)
            {
                foreach (var region in await catalog.GetRegionsAsync())
                {
                    Regions.Add(region);
                }

                SelectedRegion ??= Regions.FirstOrDefault();
            }

            var plan = await catalog.GetFrequencyPlanAsync(SelectedRegion);
            FrequencyPlan.Clear();
            foreach (var entry in plan)
            {
                FrequencyPlan.Add(entry);
            }

            Status = $"{Sondes.Count} sonde(s) heard  |  {FrequencyPlan.Count} channel(s) in plan";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the sonde catalogue");
            Status = $"Load failed: {ex.Message}";
        }
    }

    /// <summary>Points the radio and decoder at the selected sonde's last known frequency.</summary>
    [RelayCommand]
    private void TuneToSonde()
    {
        if (SelectedSonde is null)
        {
            return;
        }

        if (SelectedSonde.FrequencyKhz <= 0)
        {
            Status = $"{SelectedSonde.SerialNumber} has no recorded frequency.";
            return;
        }

        _tuning.RequestTune(SelectedSonde.FrequencyKhz / 1000.0, SelectedSonde.Type);
        Status = $"Tuned to {SelectedSonde.SerialNumber} at {SelectedSonde.FrequencyMhz:F3} MHz";
    }

    [RelayCommand]
    private void TuneToPlanEntry()
    {
        if (SelectedPlanEntry is null)
        {
            return;
        }

        _tuning.RequestTune(
            SelectedPlanEntry.FrequencyKhz / 1000.0,
            SelectedPlanEntry.ExpectedType ?? SondeType.Rs41);

        Status = $"Tuned to {SelectedPlanEntry.FrequencyMhz:F3} MHz";
    }

    partial void OnSearchTextChanged(string value) => _ = RefreshAsync();

    partial void OnSelectedTypeFilterChanged(string value) => _ = RefreshAsync();

    partial void OnRecentOnlyChanged(bool value) => _ = RefreshAsync();

    partial void OnSelectedRegionChanged(string? value) => _ = RefreshAsync();
}
