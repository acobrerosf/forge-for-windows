using System.Windows.Input;
using Forge.App.Services;
using Forge.Core.Model;
using Forge.Core.Service;
using Forge.Core.Updates;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Forge.App.Tray;

/// <summary>
/// One tray icon for every watched organization — the Windows counterpart of
/// the Omarchy bar widget. Left click toggles the panel; right click is a menu.
/// </summary>
internal sealed class TrayIconController : IDisposable
{
    private readonly TaskbarIcon _icon;
    private readonly DispatcherQueueTimer _pulse;
    private readonly ToggleMenuFlyoutItem _notifyItem;
    private readonly MenuFlyout _menu;
    /// <summary>"Restart to update to X", above Settings while an update is offered; out of the menu otherwise.</summary>
    private readonly MenuFlyoutItem _updateItem;
    private readonly Func<bool> _notifying;
    private Badge _badge = Badge.Warn;
    private bool _lit = true;

    /// <param name="notifying">Whether deployment toasts are on.</param>
    /// <param name="setNotifying">Turns them on or off, as the Notifications switch in Settings does.</param>
    /// <param name="applyUpdate">Installs the downloaded update, or opens its page for a portable copy.</param>
    public TrayIconController(Action toggle, Action openWindow, Action settings, Action refresh, Action quit,
        Func<bool> notifying, Action<bool> setNotifying, Action applyUpdate)
    {
        _notifying = notifying;
        // The Windows tray convention: the default action first, then quick switches, then Quit last.
        // (The menu is drawn natively, which ignores font weight, so the default item can't be bold.)
        var menu = _menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = "Open Forge", Command = new RelayCommand(toggle) });
        menu.Items.Add(new MenuFlyoutItem { Text = "Open in a window", Command = new RelayCommand(openWindow) });
        menu.Items.Add(new MenuFlyoutItem { Text = "Refresh now", Command = new RelayCommand(refresh) });
        menu.Items.Add(new MenuFlyoutSeparator());
        _notifyItem = new ToggleMenuFlyoutItem
        {
            Text = "Deployment notifications",
            IsChecked = notifying(),
            // Mute and unmute without opening Settings.
            Command = new RelayCommand(() =>
            {
                setNotifying(!_notifying());
                _notifyItem!.IsChecked = _notifying();
            }),
        };
        menu.Items.Add(_notifyItem);
        _updateItem = new MenuFlyoutItem { Command = new RelayCommand(applyUpdate) };
        menu.Items.Add(new MenuFlyoutItem { Text = "Settings", Command = new RelayCommand(settings) });
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = "Quit Forge", Command = new RelayCommand(quit) });

        _icon = new TaskbarIcon
        {
            ToolTipText = "Forge",
            NoLeftClickDelay = true,
            ContextMenuMode = ContextMenuMode.PopupMenu,
            ContextFlyout = menu,
            LeftClickCommand = new RelayCommand(toggle),
            Icon = IconFactory.Get(_badge, true),
            MenuActivation = PopupActivationMode.RightClick,
        };
        _icon.ForceCreate(enablesEfficiencyMode: false);

        _pulse = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _pulse.Interval = TimeSpan.FromMilliseconds(650);
        _pulse.Tick += (_, _) =>
        {
            _lit = !_lit;
            _icon.UpdateIcon(IconFactory.Get(_badge, _lit));
        };
    }

    public void Update(ForgeSnapshot snapshot)
    {
        // The service reports several times a refresh, mostly with nothing new. Each write to the
        // tray icon is a call to the shell, which can redraw it, so only what changed is sent.
        // Settings can change the same switch; keep the menu's tick in step with it.
        var notifying = _notifying();
        if (_notifyItem.IsChecked != notifying) _notifyItem.IsChecked = notifying;
        var badge = snapshot.NeedsSetup ? Badge.Warn : Status.BadgeFor(snapshot.Health);
        var tip = Forge.Core.Setup.AppProfile.IsDefault ? snapshot.Summary : $"[{Forge.Core.Setup.AppProfile.Name}] {snapshot.Summary}";
        // The shell truncates tray tooltips at 127 characters.
        tip = tip.Length > 120 ? tip[..119] + "…" : tip;
        if (_icon.ToolTipText != tip) _icon.ToolTipText = tip;
        if (badge == _badge) return;
        _badge = badge;
        _lit = true;
        _icon.UpdateIcon(IconFactory.Get(badge, true));
        if (badge == Badge.Busy) _pulse.Start();
        else _pulse.Stop();
    }

    /// <summary>
    /// Adds, renames or removes the update item. The menu is drawn natively from the flyout's items, so
    /// the item is taken out rather than hidden.
    /// </summary>
    public void ShowUpdate(UpdateState state)
    {
        var text = (state.Stage, state.Release) switch
        {
            (UpdateStage.Ready, { } release) => $"Restart to update to {release.Version}",
            (UpdateStage.Available, { } release) => $"Download version {release.Version}",
            _ => "",
        };
        var index = _menu.Items.IndexOf(_updateItem);
        if (text == "")
        {
            if (index >= 0) _menu.Items.RemoveAt(index);
            return;
        }
        _updateItem.Text = text;
        if (index < 0) _menu.Items.Insert(_menu.Items.IndexOf(_notifyItem) + 1, _updateItem);
    }

    public void Dispose()
    {
        _pulse.Stop();
        _icon.Dispose();
    }
}

internal sealed class RelayCommand(Action run) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => run();
}
