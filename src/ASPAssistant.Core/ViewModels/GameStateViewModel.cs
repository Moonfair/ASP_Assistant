using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ASPAssistant.Core.GameModes.GarrisonProtocol;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;

namespace ASPAssistant.Core.ViewModels;

public partial class GameStateViewModel : ObservableObject
{
    [ObservableProperty]
    private GarrisonHud _hud;

    [ObservableProperty]
    private GarrisonHud _screenHud;
    private bool _usesWindowsMemory;
    private GarrisonHud _memoryHud;

    // The scanner can skip the expensive numeric OCR only after all three native numbers are available.
    public bool NeedsScreenNumbers => !_usesWindowsMemory || _memoryHud is not { Round: not null, ShopLevel: not null, Gold: not null };

    public void SetHudSource(GameTargetKind? kind, bool memoryReadingAllowed, bool targetChanged = true)
    {
        _usesWindowsMemory = memoryReadingAllowed && kind == GameTargetKind.Windows;
        _memoryHud = default;
        if (targetChanged) ScreenHud = default;
        RefreshHud();
    }

    public void UpdateMemoryHud(GarrisonSnapshot? snapshot)
    {
        if (!_usesWindowsMemory) return;
        _memoryHud = GarrisonHud.FromMemory(snapshot) with { UpgradeCost = snapshot?.Shop?.UpgradeCost is >= 0
            ? snapshot.Shop.UpgradeCost : null };
        RefreshHud();
    }

    private void RefreshHud()
    {
        if (!_usesWindowsMemory) { Hud = ScreenHud; return; }
        // A screen captured just before a round transition cannot fill holes in the new round.
        var screen = _memoryHud.Round is int m && ScreenHud.Round is int r && m != r ? default : ScreenHud;
        Hud = new(_memoryHud.Round ?? screen.Round, _memoryHud.ShopLevel ?? screen.ShopLevel,
            _memoryHud.Gold ?? screen.Gold, screen.UpgradeCost ?? _memoryHud.UpgradeCost);
    }

    [ObservableProperty]
    private ObservableCollection<string> _fieldOperatorSummary = [];

    [ObservableProperty]
    private ObservableCollection<string> _benchOperatorSummary = [];

    [ObservableProperty]
    private ObservableCollection<ShopItem> _shopItems = [];

    [ObservableProperty]
    private ObservableCollection<string> _trackingAlerts = [];

    public void UpdateFromGameState(Core.GameState.GameState state)
    {
        ScreenHud = state.Hud;
        RefreshHud();

        FieldOperatorSummary = new ObservableCollection<string>(
            state.FieldOperators.Select(o => $"{o.Name}×{o.Count}"));

        BenchOperatorSummary = new ObservableCollection<string>(
            state.BenchOperators.Select(o => $"{o.Name}×{o.Count}"));

        ShopItems = new ObservableCollection<ShopItem>(state.ShopItems);

        TrackingAlerts = new ObservableCollection<string>(
            state.ShopItems.Where(s => s.IsTracked).Select(s => $"⚠ {s.Name} 在商店!"));
    }
}
