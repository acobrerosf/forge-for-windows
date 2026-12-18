using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Core.Model;

namespace Forge.Core.Updates;

public enum HandoffOutcome
{
    /// <summary>No marker, or one that can't be read or doesn't fit the running version.</summary>
    Unknown,
    /// <summary>The running version is the one the setup was to install (or later).</summary>
    Updated,
    /// <summary>The version that started the setup is still running: the install didn't finish.</summary>
    NotInstalled,
}

/// <summary>
/// The note an app leaves just before it starts a setup and quits (<see cref="FileName"/>, in the data
/// folder): which version it was and which one it is installing. The next start reads it, deletes it and
/// learns whether the update happened, even when the setup died before it could say anything itself.
/// </summary>
public static class UpdateHandoff
{
    public const string FileName = "update-pending.json";

    public static string ToJson(string from, string to) =>
        new JsonObject { ["from"] = from, ["to"] = to }.ToJsonString();

    /// <summary>The marker's two versions, or null when it isn't one.</summary>
    public static (string From, string To)? Parse(string? json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "null" : json); }
        catch (JsonException) { return null; }
        if (root is not JsonObject) return null;
        var from = Json.Str(Json.Get(root, "from")).Trim();
        var to = Json.Str(Json.Get(root, "to")).Trim();
        return from == "" || to == "" ? null : (from, to);
    }

    /// <summary>What became of the update from <paramref name="from"/> to <paramref name="to"/>, seen by <paramref name="current"/>.</summary>
    public static HandoffOutcome Outcome(string? from, string? to, string? current)
    {
        if (Releases.CompareVersions(current, to) is not { } reached || Releases.CompareVersions(current, from) is not { } stayed)
            return HandoffOutcome.Unknown;
        if (reached >= 0) return HandoffOutcome.Updated;
        return stayed == 0 ? HandoffOutcome.NotInstalled : HandoffOutcome.Unknown;
    }

    /// <summary>The outcome straight from the marker's text (null when there is no marker).</summary>
    public static HandoffOutcome Outcome(string? json, string? current) =>
        Parse(json) is { } marker ? Outcome(marker.From, marker.To, current) : HandoffOutcome.Unknown;
}
