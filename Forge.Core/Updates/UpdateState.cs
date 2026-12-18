namespace Forge.Core.Updates;

public enum UpdateStage
{
    /// <summary>Nothing to do: not checked yet, or (with <see cref="UpdateState.CheckedAt"/>) up to date.</summary>
    Idle,
    Checking,
    Downloading,
    /// <summary>Installed copy: the setup is downloaded and checked, waiting for Restart and update.</summary>
    Ready,
    /// <summary>Portable copy (or no setup to fetch): there is a newer version, and only its page to offer.</summary>
    Available,
    Failed,
    Installing,
}

/// <summary>A newer version the user can act on: a downloaded and checked setup, or (<see cref="SetupPath"/> "") only its page.</summary>
public sealed record UpdateOffer(ReleaseInfo Release, string SetupPath = "")
{
    public bool Installable => SetupPath != "";
}

/// <summary>
/// What the updater offers and, apart from that, what it is doing. The two are kept apart so that
/// work (a check, a download of a newer release, a failure) never takes back an update already offered:
/// only <see cref="Verified"/>, <see cref="PageOnly"/>, <see cref="UpToDate"/> and <see cref="Dropped"/>
/// change <see cref="Offer"/>. Each transition returns a new state; nothing here does any IO.
/// </summary>
/// <param name="Offer">The update offered, if any.</param>
/// <param name="Activity">What the updater is doing: Idle, Checking, Downloading or Installing.</param>
/// <param name="Working">The release being checked or downloaded, when there is no offer to name.</param>
/// <param name="Percent">The download's progress, or -1.</param>
/// <param name="Error">Why the last check, download or install failed, or "".</param>
/// <param name="FailedInstall">The version whose last install didn't finish (the setup failed or was stopped), or "".</param>
/// <param name="CheckedAt">When a check last found the app up to date.</param>
public sealed record UpdateState(
    UpdateOffer? Offer = null,
    UpdateStage Activity = UpdateStage.Idle,
    ReleaseInfo? Working = null,
    int Percent = -1,
    string Error = "",
    string FailedInstall = "",
    DateTimeOffset? CheckedAt = null)
{
    public static UpdateState Initial { get; } = new();

    /// <summary>
    /// One word for the tray, the panel and the toast: Ready or Available while there is an offer,
    /// whatever else is going on; otherwise Failed after an error, or the activity.
    /// </summary>
    public UpdateStage Stage => Offer is { } offer ? offer.Installable ? UpdateStage.Ready : UpdateStage.Available
        : Error != "" ? UpdateStage.Failed
        : Activity;

    /// <summary>The release offered, or else the one being worked on.</summary>
    public ReleaseInfo? Release => Offer?.Release ?? Working;

    /// <summary>A newer version the user can act on now.</summary>
    public bool Offers => Offer is not null;

    public string SetupPath => Offer?.SetupPath ?? "";

    /// <summary>The release's own page ("What's new"), or the list of releases before one is known.</summary>
    public string ReleasePage => Release?.HtmlUrl ?? Releases.ReleasesPage;

    /// <summary>Checking, downloading or installing.</summary>
    public bool Busy => Activity is UpdateStage.Checking or UpdateStage.Downloading or UpdateStage.Installing;

    /// <summary>The version offered is one whose last install didn't finish: say so, and offer to try again.</summary>
    public bool InstallFailed => FailedInstall != "" && Offer?.Release.Version == FailedInstall;

    // ------------------------------------------------------------ transitions

    public UpdateState Checking() => this with { Activity = UpdateStage.Checking, Percent = -1, Error = "" };

    public UpdateState Downloading(ReleaseInfo release, int percent) =>
        this with { Activity = UpdateStage.Downloading, Working = release, Percent = percent, Error = "" };

    /// <summary>A setup downloaded and checked: it replaces whatever was offered.</summary>
    public UpdateState Verified(ReleaseInfo release, string setupPath) => Offering(new UpdateOffer(release, setupPath));

    /// <summary>A newer version with nothing to install: offered as a page, unless a setup is already ready (an installable update beats a page).</summary>
    public UpdateState PageOnly(ReleaseInfo release) => Offer is { Installable: true }
        ? Settled()
        : Offering(new UpdateOffer(release));

    /// <summary>Nothing newer: everything is cleared, including an offer whose release was withdrawn.</summary>
    public UpdateState UpToDate(DateTimeOffset now) => new() { CheckedAt = now };

    /// <summary>A check, download or install that failed: the offer stays, and <see cref="Error"/> says why.</summary>
    public UpdateState Failed(string error) => this with { Activity = UpdateStage.Idle, Percent = -1, Error = error };

    /// <summary>The offered setup is gone or no longer matches its checksum, so it is no longer offered.</summary>
    public UpdateState Dropped(string error) => this with
    {
        Offer = null,
        Working = Offer?.Release ?? Working,
        Activity = UpdateStage.Idle,
        Percent = -1,
        Error = error,
    };

    public UpdateState Installing() => this with { Activity = UpdateStage.Installing, Percent = -1, Error = "" };

    /// <summary>Work given up without a result (a download cancelled so an install can go first).</summary>
    public UpdateState Stopped() => this with { Activity = UpdateStage.Idle, Percent = -1 };

    /// <summary>The app was restarted for an update to <paramref name="version"/> that didn't happen.</summary>
    public UpdateState InstallDidNotFinish(string version) => this with { FailedInstall = version };

    /// <summary>Settles on <paramref name="offer"/>, keeping the failed-install note only if it is about the same version.</summary>
    private UpdateState Offering(UpdateOffer offer) => Settled() with
    {
        Offer = offer,
        FailedInstall = offer.Release.Version == FailedInstall ? FailedInstall : "",
    };

    private UpdateState Settled() => this with { Activity = UpdateStage.Idle, Working = null, Percent = -1, Error = "" };
}
