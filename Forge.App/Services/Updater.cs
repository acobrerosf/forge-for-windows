using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Forge.Core.Setup;
using Forge.Core.Updates;

namespace Forge.App.Services;

/// <summary>
/// Keeps the app up to date from GitHub Releases. It asks <see cref="Releases.LatestApi"/> a minute after
/// start and then every six hours (or when asked), never in a development profile. An installed copy
/// downloads the setup for this PC in the background and checks its SHA-256, then waits: nothing installs
/// until <see cref="InstallAsync"/>, which runs the setup quietly and has it start the app again.
/// A portable copy is only told there is a newer version. The only hosts it talks to are api.github.com
/// and github.com (whose downloads redirect to GitHub's file storage).
/// <para>
/// The rules for what is offered live in <see cref="UpdateState"/>; this class does the IO and the ordering.
/// One gate covers the updates folder and the offer: a check (with its download) and an install never run
/// together, and an install cancels a check or download under way rather than wait for it.
/// </para>
/// </summary>
internal sealed partial class Updater : IDisposable
{
#if UPDATE_TEST_FEED
    // A test-feed build (see Updater.TestFeed.cs) runs the whole schedule fast: an hour lasts ten seconds.
    private static readonly TimeSpan Unit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstCheck = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
#else
    private static readonly TimeSpan Unit = TimeSpan.FromHours(1);
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    /// <summary>How often the loop wakes to see whether a check is due; the wall clock decides, so sleep doesn't stretch the six hours.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(10);
#endif
    private const long MaxSetupBytes = 512L * 1024 * 1024;

    /// <summary>The PC's own processor, not this process's: an x64 copy on an ARM PC moves to the ARM64 setup.</summary>
    private static readonly Architecture Native = NativeArchitecture();

    private static readonly string[] SetupArguments = ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCANCEL", "/RELAUNCH=1"];

    private readonly Func<bool> _automatic;
    private readonly CancellationTokenSource _stop = new();
    /// <summary>
    /// Held by a check (with its download) or an install, for the updates folder and the offer together. A check
    /// that finds it taken is skipped; an install cancels <see cref="_work"/> and waits. Once a setup has started
    /// it is never released: the app is about to quit.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>Guards <see cref="_work"/>, <see cref="_running"/> and <see cref="_installsWaiting"/>.</summary>
    private readonly object _sync = new();
    /// <summary>The running check's cancellation, linked to <see cref="_stop"/>: an install cancels it to go first.</summary>
    private CancellationTokenSource? _work;
    /// <summary>The check under way, so <see cref="CheckNowAsync"/> can hand it to a caller who wants its result.</summary>
    private Task? _running;
    /// <summary>Installs waiting for the gate: a check that gets it first steps aside.</summary>
    private int _installsWaiting;
    private DateTimeOffset? _lastAttempt;
    private bool _lastFailed;
    /// <summary>Downloads that failed in a row; each one waits longer before the next timed try (see <see cref="UpdateSchedule"/>).</summary>
    private int _downloadFailures;
    /// <summary>The SHA-256 of a setup whose download didn't match it: timed checks don't fetch it again, only a click on Check for updates.</summary>
    private string _badDigest = "";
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

    /// <summary>Built with <c>-p:UpdateTestFeed=true</c>: releases come from a local folder, for Windows Sandbox only.</summary>
    public static bool IsTestFeedBuild =>
#if UPDATE_TEST_FEED
        true;
#else
        false;
#endif

    /// <summary>Installed by the setup or tools\install.ps1, so it may download and install; otherwise portable.</summary>
    public bool IsInstalled { get; }

    public UpdateState State => _state;

    /// <summary>Raised on a background thread whenever <see cref="State"/> changes.</summary>
    public event Action? Changed;

    internal static string Folder => Path.Combine(AppProfile.DataDirectory, "updates");

    /// <summary>Outside <see cref="Folder"/>, so clearing downloads never takes it.</summary>
    private static string HandoffPath => Path.Combine(AppProfile.DataDirectory, UpdateHandoff.FileName);

    public void Start()
    {
        if (!Enabled) return;
        Log.Write($"Update: {AppVersion.Current}, {(IsInstalled ? "installed" : "portable")}, {Native}{(IsTestFeedBuild ? ", test feed build" : "")}");
        // Before any check can start (one from a toast may come at once), so it needs no gate.
        if (IsInstalled) ClearStaleDownloads();
        var unfinished = ReadHandoff();
        if (unfinished is not null) Set(_state.InstallDidNotFinish(unfinished));
        _ = Task.Run(() => RunAsync(checkAtOnce: unfinished is not null, _stop.Token));
    }

    public void Dispose()
    {
        _stop.Cancel();
        Changed = null;
    }

    /// <summary>
    /// The "Check for updates" button: checks now, whether or not automatic checks are on. A check already
    /// under way isn't doubled: its task is returned, so the caller still sees its result.
    /// </summary>
    public Task CheckNowAsync() => Enabled ? StartCheck(manual: true) : Task.CompletedTask;

    private async Task RunAsync(bool checkAtOnce, CancellationToken ct)
    {
        try
        {
            // An update that didn't finish: its setup is still on disk, so offer it again at once, whatever the setting.
            if (checkAtOnce) await StartCheck(manual: false).ConfigureAwait(false);
            await Task.Delay(FirstCheck, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (_automatic() && IsDue()) await StartCheck(manual: false).ConfigureAwait(false);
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

    private bool IsDue() => UpdateSchedule.IsDue(_lastAttempt, DateTimeOffset.UtcNow, _lastFailed, _downloadFailures, Unit);

    /// <summary>Only the holder of <see cref="_gate"/> (or <see cref="Start"/>, before any work) moves the state on.</summary>
    private void Set(UpdateState state)
    {
        _state = state;
        Changed?.Invoke();
    }

    // ------------------------------------------------------------ check and download

    /// <param name="gateHeld">
    /// The caller holds <see cref="_gate"/> and hands it over: this check always runs, even beside one under way
    /// (which will find the gate taken and stop at once), and it is the one <see cref="CheckNowAsync"/> waits for.
    /// </param>
    private Task StartCheck(bool manual, bool gateHeld = false)
    {
        lock (_sync)
        {
            if (!gateHeld && _running is { IsCompleted: false } running) return running;
            return _running = Task.Run(() => CheckAsync(manual, gateHeld));
        }
    }

    /// <param name="manual">Asked for (Check for updates, or a setup that changed): retries a setup whose checksum failed before.</param>
    /// <param name="gateHeld">Handed the gate by an install whose setup was dropped (see <see cref="InstallAsync"/>).</param>
    private async Task CheckAsync(bool manual, bool gateHeld = false)
    {
        // One at a time, and never during an install: a check that finds the gate taken isn't needed.
        if (!gateHeld && !_gate.Wait(0)) return;
        CancellationTokenSource work;
        lock (_sync)
        {
            // A waiting install goes first, except after a dropped setup: until this check has run there is nothing to install.
            if ((!gateHeld && _installsWaiting > 0) || _stop.IsCancellationRequested)
            {
                _gate.Release();
                return;
            }
            _work = work = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        }
        var ct = work.Token;
        try
        {
            _lastAttempt = DateTimeOffset.UtcNow;
            // An update already offered stays offered (see UpdateState): only the activity changes.
            Set(_state.Checking());

            var (release, error) = await FetchLatestAsync(ct).ConfigureAwait(false);
            if (release is null)
            {
                Fail(error ?? "Unknown error");
                return;
            }
            _lastFailed = false;

            if (!Releases.IsNewer(AppVersion.Current, release.Version))
            {
                _downloadFailures = 0;
                if (IsInstalled) ClearDownloads(keep: null);
                Set(_state.UpToDate(DateTimeOffset.Now));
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
                Ready(release, path, ct);
                return;
            }

            if (!manual && asset.Sha256 == _badDigest)
            {
                Fail("The setup's download didn't match its checksum last time, so it isn't downloaded again until you check for updates");
                return;
            }

            // A setup already ready stays offered (and installable) while a newer one downloads.
            Set(_state.Downloading(release, 0));
            var failure = await DownloadAsync(asset, path, release, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                _downloadFailures++;
                Fail(failure);
                return;
            }
            Ready(release, path, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Quitting, or an install went first (see InstallAsync): not a failure, and nothing to back off from.
            if (!_stop.IsCancellationRequested)
            {
                Log.Write("Update: the check gave way to an install");
                Set(_state.Stopped());
            }
        }
        catch (Exception e)
        {
            Log.Write("Update check: " + e);
            Fail(e.Message);
        }
        finally
        {
            lock (_sync)
            {
                if (_work == work) _work = null;
            }
            work.Dispose();
            _gate.Release();
        }
    }

    private void Offer(ReleaseInfo release, string why)
    {
        _downloadFailures = 0;
        var before = _state.Offer;
        var next = _state.PageOnly(release);
        // PageOnly keeps an installable offer, so a page offer only replaces nothing or another page.
        if (next.Offer is { Installable: false } offer && before?.Release.Version != offer.Release.Version)
            Log.Write($"Update: {release.Version} is available ({why}); offering its page");
        Set(next);
    }

    /// <summary>
    /// Only now, with the new setup downloaded and checked, are older ones deleted. Not once an install has
    /// cancelled the check: the hash before this ignores the token, and the setup clicked must stay the one
    /// offered (a newer one left on disk is found again by the next check).
    /// </summary>
    private void Ready(ReleaseInfo release, string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _downloadFailures = 0;
        _badDigest = "";
        if (_state.SetupPath != path) Log.Write($"Update: {release.Version} is ready ({path})");
        ClearDownloads(keep: path);
        Set(_state.Verified(release, path));
    }

    /// <summary>A failed check doesn't take back an update already offered; it is logged, shown, and tried again later (see <see cref="UpdateSchedule"/>).</summary>
    private void Fail(string error)
    {
        _lastFailed = true;
        Log.Write("Update: " + error);
        Set(_state.Failed(error));
    }

#if !UPDATE_TEST_FEED
    private static readonly HttpClient Http = CreateClient();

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

    /// <summary>The setup's bytes, the length GitHub gives for them (0 when it gives none) and what to dispose afterwards; or why not.</summary>
    private static async Task<(Stream? Content, long Length, IDisposable? Owner, string? Error)> OpenSetupAsync(
        Uri uri, ReleaseAsset asset, CancellationToken ct)
    {
        // GitHub redirects to its file storage; the bytes are vouched for by the digest, not by the host.
        var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                response.Dispose();
                return (null, 0, null, $"The download failed: GitHub answered {code}");
            }
            var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return (content, response.Content.Headers.ContentLength ?? 0, response, null);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
#endif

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
            var (input, reported, owner, error) = await OpenSetupAsync(uri, asset, timeout.Token).ConfigureAwait(false);
            if (input is null) return error;
            using var _ = owner;
            await using (input)
            {
                var expected = asset.Size > 0 ? asset.Size : reported;
                var limit = expected > 0 ? expected : MaxSetupBytes;
                if (limit > MaxSetupBytes) return "The setup is larger than any the app would expect";

                await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                long done = 0;
                var shown = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    done += read;
                    if (done > limit) return "The download was larger than GitHub said it would be, so it was thrown away";
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
#if UPDATE_TEST_FEED
                    await PaceAsync(read, expected, timeout.Token).ConfigureAwait(false);
#endif
                    var percent = expected > 0 ? (int)(done * 100 / expected) : -1;
                    if (percent != shown && percent >= 0)
                    {
                        shown = percent;
                        Set(_state.Downloading(release, percent));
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
    /// A check or download under way is cancelled first, so the update clicked installs at once; a newer
    /// release is offered after the restart. A setup that changed or went missing is downloaded again,
    /// and this waits for that check, so its result is in <see cref="State"/> when it returns.
    /// Only the offer clicked is installed: if another took its place while this waited (a second click
    /// waiting behind a setup that was dropped and fetched again), nothing starts.
    /// </summary>
    public async Task<bool> InstallAsync()
    {
        if (!Enabled || !IsInstalled || _state.Stage != UpdateStage.Ready || _state.Activity == UpdateStage.Installing) return false;
        var clicked = _state.Offer;

        lock (_sync)
        {
            _installsWaiting++;
            _work?.Cancel();
        }
        try
        {
            await _gate.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            lock (_sync) _installsWaiting--;
        }

        var started = false;
        var recheck = false;
        try
        {
            (started, recheck) = await RunSetupAsync(clicked).ConfigureAwait(false);
        }
        finally
        {
            // Once the setup has started the gate stays shut: the app quits, and no check may follow. After a
            // dropped setup the check gets the gate straight from here, so another install waiting for the gate
            // can't take it first and leave "Downloading it again…" on screen with nothing running.
            if (!started && !recheck) _gate.Release();
        }
        if (recheck) await StartCheck(manual: true, gateHeld: true).ConfigureAwait(false);
        return started;
    }

    /// <summary>
    /// With the gate held. Started: the setup is running. Recheck: the offered setup was dropped, so fetch it again
    /// (the caller hands the gate to that check). <paramref name="clicked"/> is compared by reference: the
    /// transitions that only change the activity keep the offer, and a new one (even of the same version) is a new object.
    /// </summary>
    private async Task<(bool Started, bool Recheck)> RunSetupAsync(UpdateOffer? clicked)
    {
        var state = _state;
        if (state.Offer is not { Installable: true } offer || !ReferenceEquals(offer, clicked))
        {
            if (state.Offer is not null && !ReferenceEquals(state.Offer, clicked))
                Log.Write("Update: the offer changed while the install waited; nothing was started");
            Set(state.Stopped());
            return (false, false);
        }
        var release = offer.Release;
        Set(state.Installing());

        FileStream? held = null;
        try
        {
            held = new FileStream(offer.SetupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var asset = Releases.PickSetup(release, Native);
            var file = held;
            if (asset is null || !await Task.Run(() => Releases.HasDigest(file, asset.Sha256)).ConfigureAwait(false))
            {
                held.Dispose();
                held = null;
                Log.Write("Update: the downloaded setup no longer matches its checksum; downloading it again");
                TryDelete(offer.SetupPath);
                Set(_state.Dropped("The downloaded setup had changed, so it was thrown away. Downloading it again…"));
                return (false, true);
            }

            var start = new ProcessStartInfo(offer.SetupPath) { UseShellExecute = false, WorkingDirectory = Folder };
            foreach (var argument in SetupArguments) start.ArgumentList.Add(argument);
            // The next start reads it to learn whether the update happened, even if the setup dies without a word.
            WriteHandoff(release.Version);
            try
            {
                Process.Start(start)?.Dispose();
            }
            catch
            {
                TryDelete(HandoffPath);
                throw;
            }
            Log.Write($"Update: installing {release.Version}");
            return (true, false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            Log.Write("Update: the downloaded setup is gone; downloading it again");
            Set(_state.Dropped("The downloaded setup was missing. Downloading it again…"));
            return (false, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Write("Update: could not start the setup: " + e.Message);
            _lastFailed = true;
            Set(_state.Failed("Could not start the setup: " + e.Message));
            return (false, false);
        }
        finally
        {
            held?.Dispose();
        }
    }

    // ------------------------------------------------------------ hand-off

    private static void WriteHandoff(string version)
    {
        try
        {
            Directory.CreateDirectory(AppProfile.DataDirectory);
            File.WriteAllText(HandoffPath, UpdateHandoff.ToJson(AppVersion.Current, version));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only the report after the restart is lost; the update itself goes ahead.
            Log.Write("Update: could not write the hand-off note: " + e.Message);
        }
    }

    /// <summary>
    /// Reads and deletes the note a previous run left before starting a setup. Returns the version whose
    /// install didn't finish, or null. A setup that dies before its own code runs can't start the app again,
    /// so the app stays closed until the user starts it; this note is what makes that failure visible then.
    /// </summary>
    private static string? ReadHandoff()
    {
        string json;
        try
        {
            if (!File.Exists(HandoffPath)) return null;
            json = File.ReadAllText(HandoffPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        TryDelete(HandoffPath);

        if (UpdateHandoff.Parse(json) is { } marker)
        {
            switch (UpdateHandoff.Outcome(marker.From, marker.To, AppVersion.Current))
            {
                case HandoffOutcome.Updated:
                    Log.Write($"Update: updated from {marker.From}");
                    return null;
                case HandoffOutcome.NotInstalled:
                    Log.Write($"Update: the install of {marker.To} didn't finish; still on {AppVersion.Current}");
                    return marker.To;
            }
        }
        Log.Write("Update: ignored a hand-off note that doesn't fit this version");
        return null;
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
