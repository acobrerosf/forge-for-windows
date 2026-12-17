namespace Forge.Core.Model;

/// <summary>The three files a site's Config tab reads and edits.</summary>
public enum ConfigFile { Environment, DeployScript, Nginx }

/// <summary>
/// One file as Forge holds it. <see cref="AutoSource"/> is the deploy script's flag, and
/// <see cref="EnvOptions"/> the environment file's Cache and Queues, when Forge reports them.
/// </summary>
public sealed record ConfigDocument(string Content, bool? AutoSource = null, EnvSaveOptions? EnvOptions = null);

/// <summary>
/// The environment page's two toggles, which Forge applies after an environment save: <see cref="Cache"/>
/// runs <c>php artisan config:cache</c>, <see cref="Queues"/> restarts the queue workers and Horizon.
/// A save that leaves them out turns both off on the website, so every save of a site that has them
/// (see <see cref="ConfigFiles.OffersEnvHooks"/>) sends them. Both start on.
/// </summary>
public sealed record EnvSaveOptions(bool Cache = true, bool Queues = true)
{
    public static EnvSaveOptions Default { get; } = new();

    /// <summary>What happens after the save, for the confirm text.</summary>
    public string AfterSave() => (Cache, Queues) switch
    {
        (true, true) => "After saving, Forge will cache the config and restart queues.",
        (true, false) => "After saving, Forge will cache the config but won't restart queues, so running workers keep the old values.",
        (false, true) => "After saving, Forge will restart queues but won't cache the config.",
        _ => "After saving, Forge won't cache the config or restart queues, so running workers keep the old values.",
    };
}

/// <summary>
/// Everything that differs between the three files, in one table: the label,
/// the body key a PUT takes, and the scope a 403 names. Forge has no separate
/// view scope for any of them, so a refused read names the same scope as a refused save.
/// </summary>
public static class ConfigFiles
{
    public sealed record Info(ConfigFile File, string Key, string Label, string Detail, string Scope, string BodyKey);

    public static readonly IReadOnlyList<Info> All =
    [
        new(ConfigFile.Environment, "environment", "Environment file", ".env", "site:manage-environment", "environment"),
        new(ConfigFile.DeployScript, "deploy-script", "Deploy script", "runs on every deploy", "site:manage-deploys", "content"),
        new(ConfigFile.Nginx, "nginx", "Nginx config", "the site's server block", "site:manage-nginx", "config"),
    ];

    public static Info Of(ConfigFile file) => All.First(i => i.File == file);

    public static ConfigFile? FromKey(string key) => All.FirstOrDefault(i => i.Key == key)?.File;

    /// <summary>
    /// Whether Forge offers Cache and Queues after saving this site's environment file: a site Forge
    /// types as Laravel or Statamic, or one whose file is a Laravel app's (it sets <c>APP_KEY</c>). The
    /// second is for a site created as Custom: Forge's site page shows it as Framework Laravel and
    /// offers both toggles, but the API reports only <c>app_type</c> "Custom" and no framework.
    /// </summary>
    public static bool OffersEnvHooks(Site site, string environment) =>
        site.SupportsEnvHooks
        || environment.Split('\n').Any(line => line.TrimStart().StartsWith("APP_KEY=", StringComparison.Ordinal));

    /// <summary>"Environment file" mid-sentence: "the environment file".</summary>
    public static string Lower(ConfigFile file)
    {
        var label = Of(file).Label;
        return char.ToLowerInvariant(label[0]) + label[1..];
    }

    public static string ReadScopeMessage(ConfigFile file) =>
        $"Your token can't read the {Lower(file)} — that needs the {Of(file).Scope} scope";

    public static string WriteScopeMessage(ConfigFile file) =>
        $"Your token can't change the {Lower(file)} — that needs the {Of(file).Scope} scope";

    public static string Path(string org, Site site, ConfigFile file) => file switch
    {
        ConfigFile.Environment => Paths.SiteEnvironment(org, site.ServerId, site.Id),
        ConfigFile.DeployScript => Paths.DeploymentScript(org, site.ServerId, site.Id),
        _ => Paths.SiteNginx(org, site.ServerId, site.Id),
    };
}
