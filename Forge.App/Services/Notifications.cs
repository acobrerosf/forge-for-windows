using Forge.Core.Model;
using Forge.Core.Service;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Forge.App.Services;

/// <summary>
/// Deployment toasts. Clicking the toast opens the site; its buttons open the
/// deployment log, the site or the site in Forge. Every address is re-validated
/// on the way out. Also the toast for a new version of the app.
/// </summary>
internal static class Notifications
{
    private static bool _registered;

    /// <param name="invoked">Gets the toast's or the clicked button's arguments.</param>
    public static void Initialize(Action<IDictionary<string, string>> invoked)
    {
        var manager = AppNotificationManager.Default;
        manager.NotificationInvoked += (_, e) => invoked(e.Arguments);
        try
        {
            manager.Register();
            _registered = true;
        }
        catch (Exception e)
        {
            Log.Write("Toast registration failed: " + e.Message);
        }
    }

    public static void ShowDeployment(DeploymentNotice notice)
    {
        if (!_registered) return;
        var headline = ForgeText.NotifyText(notice.Headline);
        var builder = new AppNotificationBuilder()
            .AddText(headline == "" ? "Forge" : headline)
            .AddText(ForgeText.PlainText(notice.Description));
        var url = ForgeText.ExternalUrl(notice.Url);
        if (url != "") builder.AddArgument("url", url);

        AppNotificationButton Button(string text, string action)
        {
            var button = new AppNotificationButton(text)
                .AddArgument("action", action)
                .AddArgument("org", notice.Org)
                .AddArgument("site", notice.Site.Key);
            if (url != "") button.AddArgument("url", url);
            return button;
        }

        // A finished deploy is usually checked by looking at the site; a failed one by reading why.
        if (notice.Failed)
        {
            builder.AddButton(Button("View log", "log"));
            builder.AddButton(Button("Open in Forge", "forge"));
        }
        else
        {
            if (url != "") builder.AddButton(Button("Open site", "open"));
            builder.AddButton(Button("View log", "log"));
        }

        try
        {
            AppNotificationManager.Default.Show(builder.BuildNotification());
#if DEBUG
            Log.Write($"Toast: {headline} — {notice.Description}");
#endif
        }
        catch (Exception e)
        {
            Log.Write("Toast failed: " + e.Message);
        }
    }

    /// <summary>
    /// A newer version. <paramref name="ready"/>: downloaded and checked, so the main button installs it
    /// (and the app restarts); otherwise (a portable copy) it opens the release page to download it.
    /// The toast itself opens the release page; nothing installs without the button. Independent of the
    /// deployment-notifications switch.
    /// </summary>
    public static void ShowUpdate(string version, bool ready)
    {
        if (!_registered) return;
        var builder = new AppNotificationBuilder()
            .AddArgument("action", "releasenotes")
            .AddText(ready ? $"Forge for Windows {version} is ready" : $"Forge for Windows {version} is available")
            .AddText(ready
                ? "Restart to update. Your accounts, settings and tokens are kept."
                : "Download it from GitHub to update this copy.");
        if (ready)
        {
            // The version goes along: clicked in a later run, the app installs only the version this toast offered.
            builder.AddButton(new AppNotificationButton("Restart and update").AddArgument("action", "update").AddArgument("version", version));
            // A typographic apostrophe: AppNotificationBuilder puts button labels in a single-quoted XML attribute
            // without escaping them, so "What's new" made BuildNotification throw and the toast never showed.
            builder.AddButton(new AppNotificationButton("What’s new").AddArgument("action", "releasenotes"));
        }
        else
        {
            builder.AddButton(new AppNotificationButton("Download").AddArgument("action", "releasenotes"));
        }

        try
        {
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception e)
        {
            Log.Write("Toast failed: " + e.Message);
        }
    }
}
