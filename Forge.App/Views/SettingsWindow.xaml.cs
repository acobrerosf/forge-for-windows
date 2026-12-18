using System.Runtime.InteropServices;
using Forge.App.Services;
using Forge.Core.Model;
using Forge.Core.Secrets;
using Forge.Core.Service;
using Forge.Core.Setup;
using Forge.Core.Updates;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;

namespace Forge.App.Views;

/// <summary>
/// Settings laid out like Windows' own: sections on the left, cards on the
/// right, and every change applied as it is made.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private readonly ForgeService _service;
    private readonly Updater _updater;
    /// <summary>Installs the ready update, or opens its page for a portable copy.</summary>
    private readonly Action _applyUpdate;
    private ForgeUser? _verifiedUser;
    private string _verifiedToken = "";
    private bool _loading;
    /// <summary>Which account cards are open, so a background refresh redrawing them doesn't fold them shut.</summary>
    private readonly HashSet<string> _openAccounts = new(StringComparer.Ordinal);

    internal SettingsWindow(ForgeService service, Updater updater, Action applyUpdate)
    {
        _service = service;
        _updater = updater;
        _applyUpdate = applyUpdate;
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        SystemBackdrop = new MicaBackdrop();
        Title = AppTitle.Text = "Forge for Windows" + AppProfile.Label + " · Settings";
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "forge.ico");
        if (File.Exists(icon))
        {
            AppWindow.SetIcon(icon);
            TitleIcon.Source = new BitmapImage(new Uri(icon));
        }
        // XAML decodes only an .ico's first (16 px) frame, which blurs when stretched; the larger marks use the PNG.
        var mark = Path.Combine(AppContext.BaseDirectory, "Assets", "forge.png");
        if (File.Exists(mark))
            foreach (var image in new[] { PaneIcon, AboutIcon })
                image.Source = new BitmapImage(new Uri(mark));

        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(980 * scale), (int)(720 * scale)));
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Move(new PointInt32(
            work.X + Math.Max(0, (work.Width - AppWindow.Size.Width) / 2),
            work.Y + Math.Max(0, (work.Height - AppWindow.Size.Height) / 2)));

        // Braces would be read as markup extensions in XAML.
        TemplateHelp.Text = "Used by Open in Forge. {org} is the organization slug, {server} the server's slug, "
                            + "{serverId} its id and {site} the site id. A server's link drops the {site} part.";
        VersionText.Text = "Version " + AppVersion.Current + (Updater.IsTestFeedBuild ? " · test feed build" : "");
        AutoUpdateHelp.Text = !Updater.Enabled
            ? $"Not available in the {AppProfile.Name} profile: a development build never updates."
            : _updater.IsInstalled
                ? "Looks at GitHub every 6 hours and downloads a new version in the background. Nothing installs until you choose Restart and update."
                : "Looks at GitHub every 6 hours. This copy isn't installed, so a new version is only announced, for you to download.";
        // The Check for updates button follows the state in RenderUpdate.
        AutoUpdateSwitch.IsEnabled = Updater.Enabled;
        AddPath("Settings", _service.SetupPath);
        AddPath("Log", Log.Path);
        AddPath("Tokens", $"Credential Manager › Windows Credentials › {WindowsCredentialStore.TargetPrefix}<account>");
        if (Updater.Enabled && _updater.IsInstalled) AddPath("Downloaded updates", Updater.Folder);
        AddPath("Start-up entry", AppProfile.IsDefault
            ? @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ForgeForWindows"
            : $"None: the {AppProfile.Name} profile never starts with Windows");
        if (!AppProfile.IsDefault)
        {
            // Only the installed app may own the start-up entry.
            StartupSwitch.IsEnabled = false;
            ToolTipService.SetToolTip(StartupSwitch, $"Not available in the {AppProfile.Name} profile");
        }

        LoadSettings();
        RenderAccounts();
        RenderUpdate();
        Nav.SelectedItem = AccountsItem;
    }

    /// <param name="about">Open on About, where the update is shown (the update toast's button when there is nothing to install yet).</param>
    public void ShowAndFocus(bool about = false)
    {
        if (about) Nav.SelectedItem = AboutItem;
        // Nothing set up yet: the only useful thing here is adding a token, so open straight onto it.
        else if (_service.Setup.Accounts.Count == 0)
        {
            Nav.SelectedItem = AccountsItem;
            AddExpander.IsExpanded = true;
        }
        AppWindow.Show();
        Activate();
    }

    public void OnServiceChanged()
    {
        RenderAccounts();
        // The tray menu can flip notifications; follow it. Text fields are left alone so a refresh never eats typing.
        _loading = true;
        try
        {
            NotifySwitch.IsOn = _service.Setup.Settings.NotifyDeployments;
            StartupSwitch.IsOn = _service.Setup.Settings.StartWithWindows;
            AutoUpdateSwitch.IsOn = _service.Setup.Settings.CheckForUpdates;
        }
        finally
        {
            _loading = false;
        }
        // Before the first check the update line depends on the automatic-checks setting.
        RenderUpdate();
    }

    public void OnUpdateChanged() => RenderUpdate();

    // ------------------------------------------------------------ sections

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "accounts";
        AccountsPage.Visibility = tag == "accounts" ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        NotificationsPage.Visibility = tag == "notifications" ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddPath(string label, string value)
    {
        var row = PathsGrid.RowDefinitions.Count;
        PathsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var name = Caption(label);
        var path = new TextBlock
        {
            Text = value,
            FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        Grid.SetRow(name, row);
        Grid.SetRow(path, row);
        Grid.SetColumn(path, 1);
        PathsGrid.Children.Add(name);
        PathsGrid.Children.Add(path);
    }

    // ------------------------------------------------------------ settings

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            var s = _service.Setup.Settings;
            IntervalBox.Value = s.RefreshIntervalSec;
            NotifySwitch.IsOn = s.NotifyDeployments;
            StartupSwitch.IsOn = s.StartWithWindows;
            AutoUpdateSwitch.IsOn = s.CheckForUpdates;
            TemplateBox.Text = s.DashboardUrlTemplate;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Every control writes through at once, the way Windows Settings does; there is no Save button.</summary>
    private void ApplySettings()
    {
        if (_loading) return;
        var current = _service.Setup.Settings;
        var interval = double.IsNaN(IntervalBox.Value) ? current.RefreshIntervalSec : (int)IntervalBox.Value;
        // "with" keeps what this window doesn't show (each site's environment-save choices).
        var settings = (current with
        {
            RefreshIntervalSec = interval,
            NotifyDeployments = NotifySwitch.IsOn,
            StartWithWindows = StartupSwitch.IsOn,
            CheckForUpdates = AutoUpdateSwitch.IsOn,
            DashboardUrlTemplate = TemplateBox.Text,
        }).Normalized();
        _service.UpdateSettings(settings);
        // Before the first check the update line follows the automatic-checks switch; don't wait for the service to publish.
        RenderUpdate();
        if (settings.StartWithWindows != current.StartWithWindows) StartupRegistration.Sync(settings.StartWithWindows);
        // Normalizing can change what was typed (an interval out of range, a blank template); show what was kept.
        LoadSettings();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e) => ApplySettings();

    private void IntervalBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => ApplySettings();

    private void TemplateBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (TemplateBox.Text != _service.Setup.Settings.DashboardUrlTemplate) ApplySettings();
    }

    private void TemplateBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        ApplySettings();
    }

    // ------------------------------------------------------------ updates

    /// <summary>The About card's update line and its one button, which checks, installs or downloads as the state allows.</summary>
    private void RenderUpdate()
    {
        var state = _updater.State;
        var version = state.Release?.Version ?? "";
        UpdateStatusText.Text = !Updater.Enabled ? $"Updates are off in the {AppProfile.Name} profile"
            : state.Offer is { } offer ? OfferLine(state, offer)
            : state.Stage switch
            {
                UpdateStage.Checking => "Checking for updates…",
                UpdateStage.Downloading => $"Downloading {version}…{Percent(state)}",
                UpdateStage.Installing => $"Installing {version}…",
                UpdateStage.Failed => state.Error,
                _ when state.CheckedAt is { } at => $"Up to date (checked at {at:t})",
                _ => _service.Setup.Settings.CheckForUpdates ? "Checks for updates shortly after the app starts" : "Not checked yet",
            };
        UpdateStatusText.Foreground = state.Stage == UpdateStage.Failed ? Palette.For(Tone.Bad)
            : state.InstallFailed ? Palette.For(Tone.Warn)
            : state.Offers ? Palette.Accent : Palette.Secondary;
        // With an offer, an error (a newer download that failed, a setup that wouldn't start) is a second line under it.
        var error = Updater.Enabled && state.Offers ? state.Error : "";
        UpdateErrorText.Text = error;
        UpdateErrorText.Foreground = Palette.For(Tone.Bad);
        UpdateErrorText.Visibility = error != "" ? Visibility.Visible : Visibility.Collapsed;
        WhatsNewLink.Visibility = state.Release is not null && state.Stage != UpdateStage.Failed ? Visibility.Visible : Visibility.Collapsed;
        UpdateRing.IsActive = state.Busy;
        UpdateButton.Content = state.Stage switch
        {
            UpdateStage.Ready => "Restart and update",
            UpdateStage.Available => "Download",
            _ => "Check for updates",
        };
        UpdateButton.Style = (Style)Application.Current.Resources[state.Offers ? "AccentButtonStyle" : "DefaultButtonStyle"];
        // An offer stays usable while a check or a newer download runs (installing cancels them); never twice, though.
        UpdateButton.IsEnabled = Updater.Enabled && (state.Offers ? state.Activity != UpdateStage.Installing : !state.Busy);
    }

    /// <summary>The offered update, and what the updater is doing beside it: "0.6.1 is ready · downloading 0.6.2… 40%".</summary>
    private static string OfferLine(UpdateState state, UpdateOffer offer)
    {
        var version = offer.Release.Version;
        if (state.Activity == UpdateStage.Installing) return $"Installing {version}…";
        if (state.Activity == UpdateStage.Downloading && state.Working is { } next && next.Version != version)
            return $"{version} is {(offer.Installable ? "ready" : "available")} · downloading {next.Version}…{Percent(state)}";
        return state.InstallFailed ? $"The last try to install {version} didn't finish. Try again, or download it from GitHub."
            : offer.Installable ? $"{version} is ready. Restart to install it."
            : $"{version} is available on GitHub";
    }

    private static string Percent(UpdateState state) => state.Percent >= 0 ? $" {state.Percent}%" : "";

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updater.State.Offers) _applyUpdate();
        else await _updater.CheckNowAsync();
    }

    private void WhatsNewLink_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl(_updater.State.ReleasePage);

    // ------------------------------------------------------------ accounts

    private void RenderAccounts()
    {
        AccountsPanel.Children.Clear();
        var setup = _service.Setup;
        PaneSummary.Text = setup.Accounts.Count == 0 ? "Not set up yet"
            : $"{ForgeText.Pluralize(setup.Accounts.Count, "account")} · {ForgeText.Pluralize(setup.Organizations.Count, "organization")}";
        AddTitle.Text = setup.Accounts.Count == 0 ? "Add your Forge account" : "Add a Forge account";
        if (setup.Accounts.Count == 0)
        {
            AddExpander.IsExpanded = true;
            return;
        }
        foreach (var account in setup.Accounts) AccountsPanel.Children.Add(AccountCard(account, setup));
    }

    /// <summary>One account as an expander: who it is and how it is in the header, what it watches and what to do with it inside.</summary>
    private Expander AccountCard(AccountInfo account, SetupState setup)
    {
        var orgs = setup.Organizations.Where(o => o.Account == account.Name).Select(o => o.DisplayName).ToList();
        var hasToken = _service.HasToken(account.Name);
        var title = account.Label == account.Name ? account.Name : $"{account.Label} ({account.Name})";

        var header = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 10, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var initial = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(16),
            Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            Child = new TextBlock
            {
                Text = (account.Label != "" ? account.Label : account.Name)[..1].ToUpperInvariant(),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextOnAccentFillColorPrimaryBrush"],
            },
        };
        header.Children.Add(initial);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title });
        var line = string.Join(" · ", new[]
        {
            account.User,
            orgs.Count == 0 ? "watching nothing" : "watching " + string.Join(", ", orgs),
        }.Where(s => s != ""));
        text.Children.Add(Caption(line));
        Grid.SetColumn(text, 1);
        header.Children.Add(text);

        var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var tone = hasToken ? Tone.Ok : Tone.Bad;
        state.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 8, Height = 8, Fill = Palette.For(tone), VerticalAlignment = VerticalAlignment.Center });
        state.Children.Add(new TextBlock
        {
            Text = hasToken ? "Token stored" : "Token missing",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = hasToken ? Palette.Secondary : Palette.For(Tone.Bad),
        });
        Grid.SetColumn(state, 2);
        header.Children.Add(state);

        var body = new StackPanel { Spacing = 12, Padding = new Thickness(48, 4, 0, 8) };
        var watched = new StackPanel { Spacing = 4 };
        watched.Children.Add(new TextBlock { Text = "Organizations watched", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        if (orgs.Count == 0) watched.Children.Add(Caption("None. Replace the token to choose some."));
        foreach (var org in orgs) watched.Children.Add(new TextBlock { Text = org });
        body.Children.Add(watched);
        if (!hasToken)
            body.Children.Add(Caption("Credential Manager has no token for this account. Replace it to start watching again.", Palette.For(Tone.Bad)));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var replace = new Button { Content = "Replace token" };
        replace.Click += (_, _) =>
        {
            // The add form doubles as the update form: a token for an existing account updates it.
            AccountNameBox.Text = account.Label;
            AddExpander.IsExpanded = true;
            AddExpander.StartBringIntoView();
            TokenBox.Focus(FocusState.Programmatic);
        };
        var remove = new Button { Content = "Remove account", Foreground = Palette.For(Tone.Bad) };
        remove.Click += (_, _) => ConfirmRemove(account.Name, title);
        buttons.Children.Add(replace);
        buttons.Children.Add(remove);
        body.Children.Add(buttons);

        var expander = new Expander
        {
            Header = header,
            Content = body,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = !hasToken || _openAccounts.Contains(account.Name),
        };
        expander.Expanding += (_, _) => _openAccounts.Add(account.Name);
        expander.Collapsed += (_, _) => _openAccounts.Remove(account.Name);
        return expander;
    }

    /// <summary>Removing deletes the stored token, which can't be read back, so it asks first.</summary>
    private async void ConfirmRemove(string name, string title)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Remove {title}?",
            Content = "Its token is deleted from Credential Manager and its organizations stop being watched. Nothing changes in Forge itself.",
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ((FrameworkElement)Content).ActualTheme,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) _service.RemoveAccount(name);
    }

    private static TextBlock Caption(string text, Brush? brush = null) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        Foreground = brush ?? Palette.Secondary,
    };

    private void ShowInfo(InfoBarSeverity severity, string title, string message)
    {
        VerifyInfo.Severity = severity;
        VerifyInfo.Title = title;
        VerifyInfo.Message = message;
        VerifyInfo.IsOpen = true;
    }

    private async void VerifyButton_Click(object sender, RoutedEventArgs e)
    {
        var token = TokenBox.Password.Trim();
        OrgPicker.Visibility = Visibility.Collapsed;
        _verifiedUser = null;
        VerifyButton.IsEnabled = false;
        VerifyRing.IsActive = true;
        try
        {
            var (user, orgs, error) = await _service.VerifyTokenAsync(token);
            if (user is null)
            {
                ShowInfo(InfoBarSeverity.Error, "Token not accepted", error ?? "Unknown error");
                return;
            }

            _verifiedUser = user;
            _verifiedToken = token;
            var existing = _service.Setup.Accounts.FirstOrDefault(a => a.User != "" && a.User == user.Email);
            ShowInfo(error is null ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                $"Token belongs to {user.Name}" + (user.Email != "" ? $" <{user.Email}>" : ""),
                error ?? (existing is not null
                    ? $"That is the account '{existing.Name}', already set up — saving updates it."
                    : $"It can see {ForgeText.Pluralize(orgs.Count, "organization")}."));

            OrgChecks.Children.Clear();
            foreach (var org in orgs)
            {
                // An organization is reached through exactly one account; say so when another one has it.
                var entry = _service.Setup.Org(org.Slug);
                var other = entry is not null && entry.Account != existing?.Name ? entry.Account : null;
                var label = org.Name == org.Slug ? org.Slug : $"{org.Name}  ({org.Slug})";
                OrgChecks.Children.Add(new CheckBox
                {
                    Content = label + (other is null ? "" : $" — now watched through '{other}'"),
                    Tag = org,
                    // An existing account keeps what it watches; a new one starts with everything nobody else watches.
                    IsChecked = existing is not null ? entry?.Account == existing.Name : other is null,
                });
            }
            if (orgs.Count == 0) OrgChecks.Children.Add(Caption("This token cannot see any organizations."));
            OrgPicker.Visibility = Visibility.Visible;
            if (existing is not null && AccountNameBox.Text.Trim() == "") AccountNameBox.Text = existing.Label;
        }
        finally
        {
            VerifyButton.IsEnabled = true;
            VerifyRing.IsActive = false;
        }
    }

    private void SaveAccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (_verifiedUser is null || _verifiedToken == "") return;
        if (TokenBox.Password.Trim() != _verifiedToken)
        {
            ShowInfo(InfoBarSeverity.Warning, "The token changed", "Check it again before saving.");
            OrgPicker.Visibility = Visibility.Collapsed;
            return;
        }
        var chosen = OrgChecks.Children.OfType<CheckBox>()
            .Where(c => c.IsChecked == true && c.Tag is Organization)
            .Select(c => (Organization)c.Tag)
            .Select(o => new OrgEntry(o.Slug, "", o.Name))
            .ToList();
        try
        {
            var name = _service.SaveAccount(AccountNameBox.Text, _verifiedToken, _verifiedUser, chosen);
            ShowInfo(InfoBarSeverity.Success, "Saved", $"Account '{name}' is watching {ForgeText.Pluralize(chosen.Count, "organization")}.");
            TokenBox.Password = "";
            AccountNameBox.Text = "";
            OrgPicker.Visibility = Visibility.Collapsed;
            _verifiedToken = "";
            _verifiedUser = null;
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "Could not save", ex.Message);
        }
    }

    private void TokenLink_Click(object sender, RoutedEventArgs e) => Shell.OpenUrl("https://forge.laravel.com/profile/api");

    /// <summary>
    /// The scopes the app uses, so a token is made with those and nothing more: the three it needs to
    /// watch anything, then the opt-in ones grouped by what they change.
    /// </summary>
    private async void ScopesLink_Click(object sender, RoutedEventArgs e)
    {
        var list = new StackPanel { Spacing = 4 };
        void Heading(string text, string caption)
        {
            list.Children.Add(new TextBlock
            {
                Text = text,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 14, 0, 0),
            });
            if (caption != "") list.Children.Add(Caption(caption));
        }
        void Row(ScopeInfo scope)
        {
            var row = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            row.Children.Add(new TextBlock
            {
                Text = scope.Name,
                FontFamily = (FontFamily)Application.Current.Resources["MonoFont"],
                IsTextSelectionEnabled = true,
            });
            row.Children.Add(Caption(scope.Use));
            list.Children.Add(row);
        }

        Heading("Needed", "Without these the token check fails, or there is nothing to watch.");
        foreach (var scope in Scopes.Required) Row(scope);
        foreach (var (group, scopes) in Scopes.Optional)
        {
            Heading(group, group == Scopes.Optional[0].Group
                ? "Optional. Each one turns on one kind of change; leave out what you won't use."
                : "");
            foreach (var scope in scopes) Row(scope);
        }
        var closing = Caption("The app uses nothing else, so there is no need for any other scope.");
        closing.Margin = new Thickness(0, 14, 0, 0);
        list.Children.Add(closing);

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Token scopes",
            Content = new ScrollViewer { Content = list, MaxHeight = 460, Padding = new Thickness(0, 0, 12, 0) },
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ((FrameworkElement)Content).ActualTheme,
        };
        await dialog.ShowAsync();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Shell.RevealFolder(Path.GetDirectoryName(_service.SetupPath)!);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);
}
