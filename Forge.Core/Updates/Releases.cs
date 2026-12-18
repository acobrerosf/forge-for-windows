using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Core.Model;

namespace Forge.Core.Updates;

/// <summary>One file attached to a release. <see cref="Sha256"/> is lower-case hex, or "" when GitHub gave none.</summary>
public sealed record ReleaseAsset(string Name, string Url, string Sha256, long Size);

/// <summary>A published release: <see cref="Version"/> is the tag without its "v" (0.6.0 for v0.6.0).</summary>
public sealed record ReleaseInfo(string Version, string Tag, string HtmlUrl, string Notes, IReadOnlyList<ReleaseAsset> Assets);

/// <summary>
/// The rules for updating from GitHub Releases: reading <c>releases/latest</c>, deciding whether it
/// is newer, picking the setup for this PC and refusing to fetch it from anywhere else.
/// Nothing here touches the network or the disk beyond hashing a file it is given.
/// </summary>
public static class Releases
{
    public const string Repo = "acobrerosf/forge-for-windows";
    public const string LatestApi = "https://api.github.com/repos/" + Repo + "/releases/latest";
    public const string ReleasesPage = "https://github.com/" + Repo + "/releases";
    private const string DownloadPath = "/" + Repo + "/releases/download/";

    /// <summary>
    /// The latest release from GitHub's answer, or null when the answer isn't one (bad JSON, a draft,
    /// a prerelease, no usable version). Assets without a name or address are left out, and so is a
    /// digest that isn't a SHA-256.
    /// </summary>
    public static ReleaseInfo? Parse(string? json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "null" : json); }
        catch (JsonException) { return null; }
        if (root is not JsonObject) return null;
        if (Json.IsTrue(Json.Get(root, "draft")) || Json.IsTrue(Json.Get(root, "prerelease"))) return null;

        var tag = Json.Str(Json.Get(root, "tag_name")).Trim();
        if (ParseVersion(tag) is not { Pre: "" } parsed) return null;
        var version = string.Join('.', parsed.Parts);

        var assets = new List<ReleaseAsset>();
        foreach (var a in Json.Items(root, "assets"))
        {
            var name = Json.Str(Json.Get(a, "name")).Trim();
            var url = Json.Str(Json.Get(a, "browser_download_url")).Trim();
            if (name == "" || url == "") continue;
            // Only "uploaded" assets are complete; a missing state is taken on trust, like any other field.
            var state = Json.Str(Json.Get(a, "state"));
            if (state != "" && state != "uploaded") continue;
            assets.Add(new ReleaseAsset(name, url, Sha256Of(Json.Str(Json.Get(a, "digest"))), (long)Json.Num(Json.Get(a, "size"))));
        }

        // The page "What's new" opens: GitHub's own, if it is this repository's, else the list of releases.
        var html = Json.Str(Json.Get(root, "html_url")).Trim();
        if (!IsReleasePage(html)) html = ReleasesPage;

        return new ReleaseInfo(version, tag, html, Json.Str(Json.Get(root, "body")), assets);
    }

    /// <summary>"sha256:ab…" → "ab…" (64 hex digits, lower case); anything else → "".</summary>
    private static string Sha256Of(string digest)
    {
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
        var hex = digest[prefix.Length..].Trim().ToLowerInvariant();
        return hex.Length == 64 && hex.All(char.IsAsciiHexDigit) ? hex : "";
    }

    private static bool IsReleasePage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo == "" && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/" + Repo + "/releases", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------ versions

    /// <summary>
    /// Whether <paramref name="candidate"/> is a later version than the running <paramref name="current"/>.
    /// A development build (<c>0.0.0-dev.N</c>, from a manual workflow run) is never offered one, and
    /// anything that isn't a version is never newer.
    /// </summary>
    public static bool IsNewer(string? current, string? candidate)
    {
        if (ParseVersion(current) is not { } now || ParseVersion(candidate) is not { Pre: "" } next) return false;
        if (now.Pre.StartsWith("dev", StringComparison.OrdinalIgnoreCase)) return false;
        var order = Compare(now.Parts, next.Parts);
        // 0.6.0-rc1 comes before 0.6.0.
        return order < 0 || order == 0 && now.Pre != "";
    }

    /// <summary>
    /// The order of two versions: negative when <paramref name="a"/> comes first, 0 when they are the same
    /// release, positive when it comes later; null when either isn't a version. A pre-release comes before its release.
    /// </summary>
    public static int? CompareVersions(string? a, string? b)
    {
        if (ParseVersion(a) is not { } x || ParseVersion(b) is not { } y) return null;
        var order = Compare(x.Parts, y.Parts);
        if (order != 0) return order;
        if (x.Pre == y.Pre) return 0;
        if (x.Pre == "") return 1;
        if (y.Pre == "") return -1;
        return string.CompareOrdinal(x.Pre, y.Pre);
    }

    private sealed record SemVer(int[] Parts, string Pre);

    /// <summary>"v1.2.3", "1.2", "1.2.3-dev.4+abc": up to four numeric parts, an optional pre-release, build metadata ignored.</summary>
    private static SemVer? ParseVersion(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        var pre = dash >= 0 ? s[(dash + 1)..] : "";
        var core = dash >= 0 ? s[..dash] : s;
        if (dash >= 0 && pre == "") return null;

        var pieces = core.Split('.');
        if (pieces.Length is < 1 or > 4) return null;
        var parts = new int[Math.Max(3, pieces.Length)];
        for (var i = 0; i < pieces.Length; i++)
        {
            // NumberStyles.None: ASCII digits only, no sign, space or empty piece.
            if (!int.TryParse(pieces[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i])) return null;
        }
        return new SemVer(parts, pre);
    }

    private static int Compare(int[] a, int[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    // ------------------------------------------------------------ the setup

    /// <summary>
    /// The installer for <paramref name="arch"/> (<c>…-x64-setup.exe</c> or <c>…-arm64-setup.exe</c>),
    /// only when it is downloaded from this repository's releases; null otherwise.
    /// </summary>
    public static ReleaseAsset? PickSetup(ReleaseInfo release, Architecture arch)
    {
        var suffix = arch switch
        {
            Architecture.X64 => "-x64-setup.exe",
            Architecture.Arm64 => "-arm64-setup.exe",
            _ => null,
        };
        if (suffix is null) return null;
        return release.Assets.FirstOrDefault(a =>
            a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && IsSafeFileName(a.Name) &&
            Uri.TryCreate(a.Url, UriKind.Absolute, out var uri) && IsTrustedDownload(uri));
    }

    /// <summary>The name becomes a file in the updates folder, so it must be a plain file name.</summary>
    private static bool IsSafeFileName(string name) =>
        name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        name.IndexOfAny(['/', '\\', ':']) < 0 && !name.StartsWith('.');

    /// <summary>An address the app will download an update from: https, github.com, this repository's release files only.</summary>
    public static bool IsTrustedDownload(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo == "" &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith(DownloadPath, StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.Length > DownloadPath.Length;

    /// <summary>The version in a setup's file name (ForgeForWindows-0.6.0-x64-setup.exe → 0.6.0), or null.</summary>
    public static string? SetupVersion(string fileName)
    {
        const string prefix = "ForgeForWindows-";
        var name = Path.GetFileName(fileName);
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var middle = name[prefix.Length..^"-setup.exe".Length];
        var arch = middle.LastIndexOf('-');
        if (arch <= 0) return null;
        var version = middle[..arch];
        return ParseVersion(version) is null ? null : version;
    }

    /// <summary>Whether the file's SHA-256 is <paramref name="sha256"/> (hex). An empty expectation never matches.</summary>
    public static bool HasDigest(string path, string sha256)
    {
        using var file = File.OpenRead(path);
        return HasDigest(file, sha256);
    }

    /// <summary>Hashes <paramref name="content"/> from where it is to its end.</summary>
    public static bool HasDigest(Stream content, string sha256)
    {
        if (sha256.Length != 64) return false;
        var actual = Convert.ToHexStringLower(SHA256.HashData(content));
        return actual == sha256.ToLowerInvariant();
    }

    // ------------------------------------------------------------ install kind

    /// <summary>Where the setup and <c>tools\install.ps1</c> both put the app.</summary>
    public static string InstallDirectory(string localAppData) => Path.Combine(localAppData, "Programs", "ForgeForWindows");

    /// <summary>
    /// Whether the app running from <paramref name="baseDirectory"/> is the installed copy, which may update
    /// itself; anything else (an unzipped portable copy, a build folder) is only told about new versions.
    /// </summary>
    public static bool IsInstalledCopy(string baseDirectory, string localAppData)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory) || string.IsNullOrWhiteSpace(localAppData)) return false;
        try
        {
            static string Clean(string p) => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(Clean(baseDirectory), Clean(InstallDirectory(localAppData)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
