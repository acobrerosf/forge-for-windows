#if UPDATE_TEST_FEED
using Forge.Core.Updates;

namespace Forge.App.Services;

/// <summary>
/// A build made with <c>-p:UpdateTestFeed=true</c> (tools\sandbox.ps1 -TestFeed, tools\update-feed.ps1) takes its
/// releases from <see cref="FeedFolder"/> instead of GitHub, so Windows Sandbox can try setups that were never
/// published: one that fails, a wrong checksum, two releases in a row. <c>latest.json</c> there has GitHub's
/// shape (its download addresses still have to be this repository's), and each setup is read from the file
/// of the asset's name, through the same .part, checksum and rename as a real download.
/// <c>FORGE_TEST_SLOW_DOWNLOAD=1</c> stretches a download to about 45 seconds.
/// Release builds never contain any of this.
/// </summary>
internal sealed partial class Updater
{
    private const string FeedFolder = @"C:\ForgeFeed";
    private static readonly TimeSpan SlowDownload = TimeSpan.FromSeconds(45);
    private static readonly bool Slow = Environment.GetEnvironmentVariable("FORGE_TEST_SLOW_DOWNLOAD") == "1";

    private static async Task<(ReleaseInfo? Release, string? Error)> FetchLatestAsync(CancellationToken ct)
    {
        var path = Path.Combine(FeedFolder, "latest.json");
        try
        {
            if (!File.Exists(path)) return (null, $"The test feed has no {path}");
            var release = Releases.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            return release is null ? (null, "The test feed's latest.json isn't a release the app can read") : (release, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, "Could not read the test feed: " + e.Message);
        }
    }

    private static Task<(Stream? Content, long Length, IDisposable? Owner, string? Error)> OpenSetupAsync(
        Uri uri, ReleaseAsset asset, CancellationToken ct)
    {
        _ = uri;
        ct.ThrowIfCancellationRequested();
        // PickSetup has already made sure the name is a plain file name.
        var path = Path.Combine(FeedFolder, asset.Name);
        if (!File.Exists(path))
            return Task.FromResult<(Stream?, long, IDisposable?, string?)>((null, 0, null, "The test feed has no " + asset.Name));
        var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<(Stream?, long, IDisposable?, string?)>((content, content.Length, null, null));
    }

    /// <summary>With FORGE_TEST_SLOW_DOWNLOAD=1, waits after each chunk so the whole setup takes about <see cref="SlowDownload"/>.</summary>
    private static Task PaceAsync(int read, long expected, CancellationToken ct) =>
        Slow && expected > 0 ? Task.Delay(TimeSpan.FromTicks(SlowDownload.Ticks * read / expected), ct) : Task.CompletedTask;
}
#endif
