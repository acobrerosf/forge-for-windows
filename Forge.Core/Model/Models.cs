namespace Forge.Core.Model;

public enum ServerState { Unknown, Ready, Provisioning, Unreachable, Revoked }

/// <summary>Three tones and a fourth drawn by shape: quiet, fine, happening, parked, broken.</summary>
public enum Tone { Idle, Ok, Busy, Warn, Bad }

/// <summary>
/// One precedence, inside an organization and across them. Ordered by rank:
/// a broken server or deploy is a reason to act; a token or request problem is
/// a reason to look; maintenance is not a thing that has gone wrong.
/// </summary>
public enum Health { Ok = 0, Maintenance = 1, Busy = 2, Setup = 3, Error = 4, Bad = 5 }

/// <summary>How a health rank is drawn on the tray icon.</summary>
public enum Badge { None, Maintenance, Busy, Warn, Bad }

public sealed record Server
{
    public required string Id { get; init; }
    public string Key => Id;
    public string Name { get; init; } = "server";
    /// <summary>Assigned at creation and not changed by a rename — the dashboard addresses servers by it.</summary>
    public string Slug { get; init; } = "";
    /// <summary>Forge's server type: app, web, worker, loadbalancer, database, cache…</summary>
    public string Kind { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Region { get; init; } = "";
    public string Ip { get; init; } = "";
    public int SshPort { get; init; } = 22;
    /// <summary>The enum word, e.g. <c>php84</c>.</summary>
    public string PhpVersion { get; init; } = "";
    /// <summary><c>mysql8</c>, <c>mariadb1011</c>, <c>postgres17</c> or empty.</summary>
    public string DatabaseType { get; init; } = "";
    public ServerState State { get; init; } = ServerState.Unknown;
}

public sealed record Site
{
    public required string Id { get; init; }
    public required string ServerId { get; init; }
    public string Key => ServerId + ":" + Id;
    public string Name { get; init; } = "site";
    public string Url { get; init; } = "";
    public bool Https { get; init; }
    public string SiteStatus { get; init; } = "";
    /// <summary>The live status when there is one, else the latest deployment record's.</summary>
    public string DeploymentStatus { get; init; } = "";
    public string DeploymentId { get; init; } = "";
    public string Branch { get; init; } = "";
    public string RepoUrl { get; init; } = "";
    public bool QuickDeploy { get; init; }
    public string DeployedAt { get; init; } = "";
    public string CommitHash { get; init; } = "";
    public string CommitMessage { get; init; } = "";
    /// <summary>A display string, e.g. <c>PHP 8.4</c> — not the server's enum word.</summary>
    public string PhpVersion { get; init; } = "";
    public string AppType { get; init; } = "";
    /// <summary>
    /// Forge offers Cache (<c>config:cache</c>) and Queues (restart workers) after an environment save
    /// only for Laravel and Statamic sites; any other site's save sends neither. A Custom site running
    /// Laravel has them too, which only its environment file shows: see <see cref="ConfigFiles.OffersEnvHooks"/>.
    /// </summary>
    public bool SupportsEnvHooks =>
        AppType.Equals("laravel", StringComparison.OrdinalIgnoreCase) || AppType.Equals("statamic", StringComparison.OrdinalIgnoreCase);
    public bool Isolated { get; init; }
    public bool ZeroDowntime { get; init; }
    public bool UsesEnvoyer { get; init; }
    public bool Wildcards { get; init; }
    public int DeploymentRetention { get; init; }
    public string HealthcheckUrl { get; init; } = "";
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public bool Maintenance { get; init; }
    /// <summary><c>enabling</c>/<c>disabling</c> while Forge is flipping maintenance mode on the box.</summary>
    public string MaintenanceStatus { get; init; } = "";
}

public sealed record ForgeEvent(string Id, string Description, string RanAs, string SiteName, string CreatedAt);

public sealed record Recipe(string Id, string Name, string User, string FirstLine, string UpdatedAt);

public sealed record ServerMonitor
{
    public required string Id { get; init; }
    public string Type { get; init; } = "";
    public string Operator { get; init; } = "";
    public double Threshold { get; init; }
    public int Minutes { get; init; }
    public string Notify { get; init; } = "";
    public string Status { get; init; } = "";
    public string State { get; init; } = "";
    public string StateChangedAt { get; init; } = "";
}

/// <summary>A site's dead-man switch. <c>ping_url</c> is deliberately not kept: it is the token that marks the site alive.</summary>
public sealed record Heartbeat
{
    public required string Id { get; init; }
    public string Name { get; init; } = "heartbeat";
    public string Status { get; init; } = "";
    public int GracePeriod { get; init; }
    public int Frequency { get; init; }
    public string CustomFrequency { get; init; } = "";
}

/// <summary>A URL Forge calls after each deploy. It may carry a token (Slack, Discord), so it is treated as a secret.</summary>
public sealed record Webhook(string Id, string Url, string CreatedAt);

/// <summary>A key that may sign in to a server as <see cref="User"/>. <see cref="Status"/> is installing, installed or removing.</summary>
public sealed record SshKey(string Id, string Name, string User, string Status, string CreatedBy, string CreatedAt);

/// <summary>
/// One rule of the server's firewall. <see cref="Port"/> is one port or a <c>from:to</c> range;
/// <see cref="IpAddress"/> is "" for any address, or a comma-separated list. <see cref="Type"/> is allow or deny.
/// </summary>
public sealed record FirewallRule(string Id, string Name, string Port, string IpAddress, string Type, string Status, string CreatedAt);

/// <summary>A name the site answers to. <see cref="Type"/> is primary or alias.</summary>
public sealed record SiteDomain(string Id, string Name, string Status, string Type);

/// <summary>
/// A domain's active certificate. <see cref="RequestStatus"/> reports the last issue or renewal
/// request (Let's Encrypt renews by itself, so a failed request is what needs attention).
/// <see cref="ExpiresAt"/> is "" when Forge doesn't report it.
/// </summary>
public sealed record Certificate(string Id, string Type, string Status, string RequestStatus, string KeyType, bool Active, string ExpiresAt);

/// <summary>One row of the SSL tab: the domain, and its active certificate once read (null when it has none).</summary>
public sealed record DomainCertificate(SiteDomain Domain, Certificate? Certificate, string Error);

/// <summary>One row of a site's deployment history.</summary>
public sealed record Deployment
{
    public required string Id { get; init; }
    public string Status { get; init; } = "";
    /// <summary>How it was started: manual, push, api…</summary>
    public string Type { get; init; } = "";
    public string CommitHash { get; init; } = "";
    /// <summary>First line only.</summary>
    public string CommitMessage { get; init; } = "";
    public string CommitAuthor { get; init; } = "";
    public string Branch { get; init; } = "";
    public string StartedAt { get; init; } = "";
    public string EndedAt { get; init; } = "";
    public string CreatedAt { get; init; } = "";
}

/// <summary>A supervisor program on the server (what Forge used to call a daemon).</summary>
public sealed record BackgroundProcess
{
    public required string Id { get; init; }
    public string Command { get; init; } = "";
    public string User { get; init; } = "";
    public string Directory { get; init; } = "";
    public int Processes { get; init; }
    public string Status { get; init; } = "";
}

/// <summary>A cron entry, on the server or on one of its sites.</summary>
public sealed record ScheduledJob
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public string User { get; init; } = "";
    public string Frequency { get; init; } = "";
    public string Cron { get; init; } = "";
    public string NextRunTime { get; init; } = "";
    public string Status { get; init; } = "";
}

public sealed record Organization(string Slug, string Name);

public sealed record ForgeUser(string Email, string Name);

public readonly record struct StatusText(string Label, Tone Tone, bool Timed);
