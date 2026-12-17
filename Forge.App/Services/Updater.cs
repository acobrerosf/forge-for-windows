using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Forge.Core.Setup;
using Forge.Core.Updates;

namespace Forge.App.Services;

internal enum UpdateStage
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
}

internal sealed record UpdateState(
    UpdateStage Stage,
    ReleaseInfo? Release = null,
    string SetupPath = "",
    string Error = "",
    int Percent = -1,
    DateTimeOffset? CheckedAt = null)
{
    public static UpdateState Initial { get; } = new(UpdateStage.Idle);

    /// <summary>A newer version the user can act on now.</summary>
    public bool Offers => Stage is UpdateStage.Ready or UpdateStage.Available && Release is not null;

    /// <summary>The release's own page ("What's new"), or the list of releases before one is known.</summary>
    public string ReleasePage => Release?.HtmlUrl ?? Releases.ReleasesPage;
}

/// <summary>
/// Keeps the app up to date from GitHub Releases. It asks <see cref="Releases.LatestApi"/> a minute after
/// start and then every six hours (or when asked), never in a development profile. An installed copy
/// downloads the setup for this PC in the background and checks its SHA-256, then waits: nothing installs
/// until <see cref="InstallAsync"/>, which runs the setup quietly and has it start the app again.
/// A portable copy is only told there is a newer version. The only hosts it talks to are api.github.com
/// and github.com (whose downloads redirect to GitHub's file storage).
/// </summary>
internal sealed partial class Updater : IDisposable
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    /// <summary>How often the loop wakes to see whether a check is due; the wall clock decides, so sleep doesn't stretch the six hours.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(10);
    private const long MaxSetupBytes = 512L * 1024 * 1024;

    /// <summary>The PC's own processor, not this process's: an x64 copy on an ARM PC moves to the ARM64 setup.</summary>
    private static readonly Architecture Native = NativeArchitecture();

    private static readonly string[] SetupArguments = ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCANCEL", "/RELAUNCH=1"];

    private static readonly HttpClient Http = CreateClient();

    private readonly Func<bool> _automatic;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>
    /// Held while the updates folder is cleared together with the state that follows, and while
    /// <see cref="InstallAsync"/> reads the state and opens its setup: a check never deletes the file a click is about to run.
    /// </summary>
    private readonly object _files = new();
    private DateTimeOffset? _lastAttempt;
    private bool _lastFailed;
    /// <summary>Downloads that failed in a row; each one waits longer before the next timed try (see <see cref="UpdateSchedule"/>).</summary>
    private int _downloadFailures;
    /// <summary>The SHA-256 of a setup whose download didn't match it: timed checks don't fetch it again, only a click on Check for updates.</summary>
    private string _badDigest = "";
    /// <summary>1 once a setup has started (or while one is being checked), so a second click can't start another.</summary>
    private int _installing;
    private volatile UpdateState _state = UpdateState.Initial;

    /// <param name="automatic">Whether the "Check for updates automatically" setting is on; read before each timed check.</param>
    public Updater(Func<bool> automatic)
    {
        _automatic = automatic;
        IsInstalled = Releases.IsInstalledCopy(AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    }

    /// <summary>Only the default profile updates; a development build never asks GitHub anything.</summary>
    public static bool Enabled => AppProfile.IsDefault;

    /// <summary>Installed by the setup or tools\install.ps1, so it may download and install; otherwise portable.</summary>
    public bool IsInstalled { get; }

    public UpdateState State => _state;

    /// <summary>Raised on a background thread whenever <see cref="State"/> changes.</summary>
    public event Action? Changed;

    internal static string Folder => Path.Combine(AppProfile.DataDirectory, "updates");

    public void Start()
    {
        if (!Enabled) return;
        Log.Write($"Update: {AppVersion.Current}, {(IsInstalled ? "installed" : "portable")}, {Native}");
        _ = Task.Run(() => RunAsync(_stop.Token));
    }

    public void Dispose()
    {
        _stop.Cancel();
        Changed = null;
    }

    /// <summary>The "Check for updates" button: checks now, whether or not automatic checks are on.</summary>
    public Task CheckNowAsync() => Enabled ? CheckAsync(manual: true, _stop.Token) : Task.CompletedTask;

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (IsInstalled) ClearStaleDownloads();
            await Task.Delay(FirstCheck, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (_automatic() && IsDue()) await CheckAsync(manual: false, ct).ConfigureAwait(false);
                await Task.Delay(Tick, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Write("Update loop: " + e.Message);
        }
    }

    private bool IsDue() => UpdateSchedule.IsDue(_lastAttempt, DateTimeOffset.UtcNow, _lastFailed, _downloadFailures);

    private void Set(UpdateState state)
    {
        _state = state;
        Changed?.Invoke();
    }

    // ------------------------------------------------------------ check and download

    /// <param name="manual">Asked for (Check for updates, or a setup that changed): retries a setup whose checksum failed before.</param>
    private async Task CheckAsync(bool manual, CancellationToken ct)
    {
        // One at a time: a click on "Check for updates" during a timed check (or a download) waits for nothing.
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        var before = _state;
        try
        {
            _lastAttempt = DateTimeOffset.UtcNow;
            // An update already offered stays offered while it is checked again, so its button doesn't blink.
            if (!before.Offers) Set(new UpdateState(UpdateStage.Checking, before.Release));

            var (release, error) = await FetchLatestAsync(ct).ConfigureAwait(false);
            if (release is null)
            {
                Fail(error ?? "Unknown error", before);
                return;
            }
            _lastFailed = false;

            if (!Releases.IsNewer(AppVersion.Current, release.Version))
            {
                _downloadFailures = 0;
                lock (_files)
                {
                    if (IsInstalled) ClearDownloads(keep: null);
                    Set(new UpdateState(UpdateStage.Idle, CheckedAt: DateTimeOffset.Now));
                }
                return;
            }

            if (!IsInstalled)
            {
                Offer(release, "portable copy");
                return;
            }
            var asset = Releases.PickSetup(release, Native);
            if (asset is null || asset.Sha256 == "")
            {
                // Nothing this PC can install without guessing; say there is a new version and link to it.
                Offer(release, asset is null ? "no setup for " + Native : "the setup has no checksum");
                return;
            }

            var path = Path.Combine(Folder, asset.Name);
            if (File.Exists(path) && await Task.Run(() => Releases.HasDigest(path, asset.Sha256), ct).ConfigureAwait(false))
            {
                Ready(release, path);
                return;
            }

            // On failure an update already offered (a ready setup, still on disk) is offered again.
            var fallback = before.Offers ? before : new UpdateState(UpdateStage.Idle, release);
            if (!manual && asset.Sha256 == _badDigest)
            {
                Fail("The setup's download didn't match its checksum last time, so it isn't downloaded again until you check for updates", fallback);
                return;
            }

            Set(new UpdateState(UpdateStage.Downloading, release, Percent: 0));
            var failure = await DownloadAsync(asset, path, release, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                _downloadFailures++;
                Fail(failure, fallback);
                return;
            }
            Ready(release, path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Log.Write("Update check: " + e);
            Fail(e.Message, before);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Offer(ReleaseInfo release, string why)
    {
        _downloadFailures = 0;
        if (_state.Stage != UpdateStage.Available || _state.Release?.Version != release.Version)
            Log.Write($"Update: {release.Version} is available ({why}); offering its page");
        Set(new UpdateState(UpdateStage.Available, release, CheckedAt: DateTimeOffset.Now));
    }

    /// <summary>Only now, with the new setup downloaded and checked, are older ones deleted.</summary>
    private void Ready(ReleaseInfo release, string path)
    {
        _downloadFailures = 0;
        _badDigest = "";
        if (_state.Stage != UpdateStage.Ready || _state.SetupPath != path)
            Log.Write($"Update: {release.Version} is ready ({path})");
        lock (_files)
        {
            ClearDownloads(keep: path);
            Set(new UpdateState(UpdateStage.Ready, release, path, CheckedAt: DateTimeOffset.Now));
        }
    }

    /// <summary>A failed check doesn't take back an update already offered; it is only logged and tried again later (see <see cref="UpdateSchedule"/>).</summary>
    private void Fail(string error, UpdateState before)
    {
        _lastFailed = true;
        Log.Write("Update: " + error);
        if (before.Stage == UpdateStage.Ready && File.Exists(before.SetupPath) || before.Stage == UpdateStage.Available)
            Set(before);
        else
            Set(new UpdateState(UpdateStage.Failed, before.Release, Error: error));
    }

    private static HttpClient CreateClient()
    {
        // No overall timeout: each request sets its own, since a 70 MB download takes far longer than a check.
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        if (!http.DefaultRequestHeaders.UserAgent.TryParseAdd("ForgeForWindows/" + AppVersion.Current))
            http.DefaultRequestHeaders.UserAgent.TryParseAdd("ForgeForWindows");
        return http;
    }

    private static async Task<(ReleaseInfo? Release, string? Error)> FetchLatestAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Releases.LatestApi);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    return (null, "No release is published on GitHub yet");
                case HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests:
                    return (null, "GitHub's limit for checks was reached; the app tries again later");
            }
            if (!response.IsSuccessStatusCode) return (null, $"GitHub answered {(int)response.StatusCode}");
            var release = Releases.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            return release is null ? (null, "GitHub's answer wasn't a release the app can read") : (release, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "GitHub didn't answer in time");
        }
        catch (HttpRequestException e)
        {
            return (null, "Could not reach GitHub: " + e.Message);
        }
    }

    /// <summary>Into a .part file, then checked against the release's SHA-256 and only then given its name. Null when it worked.</summary>
    private async Task<string?> DownloadAsync(ReleaseAsset asset, string path, ReleaseInfo release, CancellationToken ct)
    {
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) || !Releases.IsTrustedDownload(uri))
            return "The setup's address isn't this app's GitHub releases";

        // Older setups stay until this one is downloaded and checked (see Ready), so a failure keeps a ready update.
        Directory.CreateDirectory(Folder);
        var part = path + ".part";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            // GitHub redirects to its file storage; the bytes are vouched for by the digest, not by the host.
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return $"The download failed: GitHub answered {(int)response.StatusCode}";
            var expected = asset.Size > 0 ? asset.Size : response.Content.Headers.ContentLength ?? 0;
            var limit = expected > 0 ? expected : MaxSetupBytes;
            if (limit > MaxSetupBytes) return "The setup is larger than any the app would expect";

            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long done = 0;
                var shown = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    done += read;
                    if (done > limit) return "The download was larger than GitHub said it would be, so it was thrown away";
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    var percent = expected > 0 ? (int)(done * 100 / expected) : -1;
                    if (percent != shown && percent >= 0)
                    {
                        shown = percent;
                        Set(new UpdateState(UpdateStage.Downloading, release, Percent: percent));
                    }
                }
            }

            if (!Releases.HasDigest(part, asset.Sha256))
            {
                _badDigest = asset.Sha256;
                return "The download didn't match its checksum, so it was thrown away";
            }
            File.Move(part, path, overwrite: true);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "The download took too long";
        }
        catch (HttpRequestException e)
        {
            return "The download failed: " + e.Message;
        }
        catch (IOException e)
        {
            return "Could not save the download: " + e.Message;
        }
        finally
        {
            TryDelete(part);
        }
    }

    // ------------------------------------------------------------ install

    /// <summary>
    /// Runs the downloaded setup quietly, after checking once more that it is the file GitHub vouched for
    /// (and holding it open, so it can't change between the check and the start). True when the setup
    /// started: the caller then quits, and the setup starts the new version when it is done.
    /// A file that changed is thrown away and downloaded again.
    /// </summary>
    public async Task<bool> InstallAsync()
    {
        if (!Enabled || !IsInstalled || _state.Stage != UpdateStage.Ready) return false;
        if (Interlocked.Exchange(ref _installing, 1) == 1) return false;

        var started = false;
        ReleaseInfo? release = null;
        FileStream? held = null;
        try
        {
            UpdateState state;
            // Read and opened together, so a check can't delete the setup in between (it clears the folder under the same lock).
            lock (_files)
            {
                state = _state;
                if (state.Stage != UpdateStage.Ready || state.Release is null) return false;
                release = state.Release;
                held = new FileStream(state.SetupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            var asset = Releases.PickSetup(release, Native);
            var file = held;
            if (asset is null || !await Task.Run(() => Releases.HasDigest(file, asset.Sha256)).ConfigureAwait(false))
            {
                held.Dispose();
                held = null;
                Log.Write("Update: the downloaded setup no longer matches its checksum; downloading it again");
                TryDelete(state.SetupPath);
                Set(new UpdateState(UpdateStage.Failed, release, Error: "The downloaded setup had changed, so it was thrown away. Downloading it again…"));
                _ = CheckAsync(manual: true, _stop.Token);
                return false;
            }

            var start = new ProcessStartInfo(state.SetupPath) { UseShellExecute = false, WorkingDirectory = Folder };
            foreach (var argument in SetupArguments) start.ArgumentList.Add(argument);
            Process.Start(start)?.Dispose();
            started = true;
            Log.Write($"Update: installing {release.Version}");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Write("Update: could not start the setup: " + e.Message);
            Set(new UpdateState(UpdateStage.Failed, release, Error: "Could not start the setup: " + e.Message));
            // A setup that went missing is fetched again at the next check.
            _lastFailed = true;
            return false;
        }
        finally
        {
            held?.Dispose();
            if (!started) Interlocked.Exchange(ref _installing, 0);
        }
    }

    // ------------------------------------------------------------ the updates folder

    /// <summary>At start: a setup for this version or older has done its job (or never will), and a .part is a download cut short.</summary>
    private static void ClearStaleDownloads()
    {
        foreach (var file in Files())
        {
            var version = Releases.SetupVersion(file);
            if (version is null || !Releases.IsNewer(AppVersion.Current, version)) TryDelete(file);
        }
    }

    private static void ClearDownloads(string? keep)
    {
        foreach (var file in Files())
            if (keep is null || !string.Equals(file, keep, StringComparison.OrdinalIgnoreCase)) TryDelete(file);
    }

    private static string[] Files()
    {
        try { return Directory.Exists(Folder) ? Directory.GetFiles(Folder) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>A setup still running (just after an update) can't be deleted; the next start tries again.</summary>
    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------ architecture

    private static Architecture NativeArchitecture()
    {
        try
        {
            if (IsWow64Process2(GetCurrentProcess(), out _, out var native))
            {
                switch (native)
                {
                    case 0x8664: return Architecture.X64;
                    case 0xAA64: return Architecture.Arm64;
                    case 0x014C: return Architecture.X86;
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
        }
        return RuntimeInformation.OSArchitecture;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();
}
