using System.Runtime.InteropServices;
using Forge.Core.Setup;
using Forge.Core.Updates;

namespace Forge.Core.Tests;

public class UpdateTests
{
    private static string FixtureText(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static ReleaseInfo Latest() => Releases.Parse(FixtureText("release-latest.json"))!;

    // ------------------------------------------------------------ parse

    [Fact]
    public void Parse_reads_the_version_page_and_digests_of_a_real_answer()
    {
        var release = Latest();
        Assert.Equal("0.5.1", release.Version);
        Assert.Equal("v0.5.1", release.Tag);
        Assert.Equal("https://github.com/acobrerosf/forge-for-windows/releases/tag/v0.5.1", release.HtmlUrl);
        Assert.Contains("What's new", release.Notes);
        Assert.Equal(4, release.Assets.Count);

        var x64 = release.Assets.Single(a => a.Name == "ForgeForWindows-0.5.1-x64-setup.exe");
        Assert.Equal("https://github.com/acobrerosf/forge-for-windows/releases/download/v0.5.1/ForgeForWindows-0.5.1-x64-setup.exe", x64.Url);
        Assert.Equal("ab94973394ec0e0a519f863e7d5b2c4e39eb4431671848df417b5219a651ab10", x64.Sha256);
        Assert.Equal(66800052, x64.Size);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"message":"Not Found"}""")]
    [InlineData("""{"tag_name":"latest"}""")]
    [InlineData("""{"tag_name":"v0.6.0","draft":true}""")]
    [InlineData("""{"tag_name":"v0.6.0","prerelease":true}""")]
    [InlineData("""{"tag_name":"v0.6.0-rc.1"}""")]
    public void Parse_refuses_what_is_not_a_published_release(string json) => Assert.Null(Releases.Parse(json));

    [Fact]
    public void Parse_tolerates_missing_and_odd_fields()
    {
        var release = Releases.Parse("""
            {
              "tag_name": "v0.6",
              "html_url": "https://evil.example/releases/tag/v0.6",
              "body": null,
              "assets": [
                null,
                { "name": "no-url.exe" },
                { "browser_download_url": "https://github.com/x" },
                { "name": "half.exe", "browser_download_url": "https://github.com/acobrerosf/forge-for-windows/releases/download/v0.6/half.exe", "state": "starter" },
                { "name": "md5.exe", "browser_download_url": "https://github.com/acobrerosf/forge-for-windows/releases/download/v0.6/md5.exe", "digest": "md5:abc", "size": "12" },
                { "name": "short.exe", "browser_download_url": "https://github.com/acobrerosf/forge-for-windows/releases/download/v0.6/short.exe", "digest": "sha256:abc" },
                { "name": "UPPER.exe", "browser_download_url": "https://github.com/acobrerosf/forge-for-windows/releases/download/v0.6/UPPER.exe", "digest": "SHA256:AB94973394EC0E0A519F863E7D5B2C4E39EB4431671848DF417B5219A651AB10" }
              ]
            }
            """)!;
        Assert.Equal("0.6.0", release.Version);
        Assert.Equal("", release.Notes);
        // An address that isn't this repository's falls back to the list of releases.
        Assert.Equal(Releases.ReleasesPage, release.HtmlUrl);
        Assert.Equal(["md5.exe", "short.exe", "UPPER.exe"], release.Assets.Select(a => a.Name));
        Assert.Equal("", release.Assets[0].Sha256);
        Assert.Equal(12, release.Assets[0].Size);
        Assert.Equal("", release.Assets[1].Sha256);
        Assert.Equal("ab94973394ec0e0a519f863e7d5b2c4e39eb4431671848df417b5219a651ab10", release.Assets[2].Sha256);
    }

    // ------------------------------------------------------------ versions

    [Theory]
    [InlineData("0.5.1", "v0.6.0", true)]
    [InlineData("0.5.1", "0.5.2", true)]
    [InlineData("0.5.1", "v1.0.0", true)]
    [InlineData("0.9.0", "0.10.0", true)]
    [InlineData("0.5.0+abc123", "v0.5.1", true)]
    [InlineData("0.6.0-rc.1", "0.6.0", true)]
    [InlineData("0.0.0-sandbox", "0.5.1", true)]
    [InlineData("0.5.1", "v0.5.1", false)]
    [InlineData("0.5.1", "0.5.1.0", false)]
    [InlineData("0.5.1", "v0.5.0", false)]
    [InlineData("1.0.0", "0.9.9", false)]
    [InlineData("0.0.0-dev.12", "v0.6.0", false)]
    [InlineData("0.0.0-DEV.3", "v9.0.0", false)]
    [InlineData("0.5.1", "v0.6.0-rc.1", false)]
    [InlineData("0.5.1", "latest", false)]
    [InlineData("0.5.1", "", false)]
    [InlineData("0.5.1", null, false)]
    [InlineData("", "0.6.0", false)]
    [InlineData("garbage", "0.6.0", false)]
    [InlineData("0.5.1", "0..6", false)]
    [InlineData("0.5.1", "0.6.0-", false)]
    [InlineData("0.5.1", "1.2.3.4.5", false)]
    [InlineData("0.5.1", "99999999999.0.0", false)]
    public void IsNewer_compares_versions(string? current, string? candidate, bool newer) =>
        Assert.Equal(newer, Releases.IsNewer(current, candidate));

    // ------------------------------------------------------------ the setup

    [Fact]
    public void PickSetup_takes_the_installer_for_the_architecture()
    {
        var release = Latest();
        Assert.Equal("ForgeForWindows-0.5.1-x64-setup.exe", Releases.PickSetup(release, Architecture.X64)?.Name);
        Assert.Equal("ForgeForWindows-0.5.1-arm64-setup.exe", Releases.PickSetup(release, Architecture.Arm64)?.Name);
        Assert.Null(Releases.PickSetup(release, Architecture.X86));
    }

    [Fact]
    public void PickSetup_is_null_when_the_asset_is_missing_or_hosted_elsewhere()
    {
        var release = Latest();
        Assert.Null(Releases.PickSetup(release with { Assets = release.Assets.Where(a => !a.Name.Contains("arm64")).ToList() }, Architecture.Arm64));
        Assert.Null(Releases.PickSetup(release with { Assets = [] }, Architecture.X64));

        var elsewhere = release.Assets.Select(a => a with { Url = a.Url.Replace("github.com", "evil.example") }).ToList();
        Assert.Null(Releases.PickSetup(release with { Assets = elsewhere }, Architecture.X64));

        var sneaky = new ReleaseAsset(@"..\ForgeForWindows-9.0.0-x64-setup.exe",
            "https://github.com/acobrerosf/forge-for-windows/releases/download/v9/x-x64-setup.exe", new string('a', 64), 1);
        Assert.Null(Releases.PickSetup(release with { Assets = [sneaky] }, Architecture.X64));
    }

    [Theory]
    [InlineData("https://github.com/acobrerosf/forge-for-windows/releases/download/v0.5.1/ForgeForWindows-0.5.1-x64-setup.exe", true)]
    [InlineData("https://GitHub.com/acobrerosf/Forge-For-Windows/releases/download/v0.5.1/a.exe", true)]
    [InlineData("http://github.com/acobrerosf/forge-for-windows/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://github.com:8443/acobrerosf/forge-for-windows/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://user@github.com/acobrerosf/forge-for-windows/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://evil.example/acobrerosf/forge-for-windows/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://github.com.evil.example/acobrerosf/forge-for-windows/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://objects.githubusercontent.com/acobrerosf/forge-for-windows/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://github.com/someone/forge-for-windows/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://github.com/acobrerosf/forge-for-windows-fork/releases/download/v0.5.1/a.exe", false)]
    [InlineData("https://github.com/acobrerosf/forge-for-windows/releases/download/../../../evil/x.exe", false)]
    [InlineData("https://github.com/acobrerosf/forge-for-windows/archive/main.zip", false)]
    [InlineData("https://github.com/acobrerosf/forge-for-windows/releases/download/", false)]
    public void IsTrustedDownload_allows_only_this_repositorys_release_files(string url, bool trusted) =>
        Assert.Equal(trusted, Releases.IsTrustedDownload(new Uri(url)));

    [Fact]
    public void IsTrustedDownload_refuses_nothing_and_relative_addresses()
    {
        Assert.False(Releases.IsTrustedDownload(null));
        Assert.False(Releases.IsTrustedDownload(new Uri("/acobrerosf/forge-for-windows/releases/download/v1/a.exe", UriKind.Relative)));
    }

    [Theory]
    [InlineData("ForgeForWindows-0.5.1-x64-setup.exe", "0.5.1")]
    [InlineData(@"C:\x\updates\ForgeForWindows-0.6.0-arm64-setup.exe", "0.6.0")]
    [InlineData("ForgeForWindows-0.0.0-dev.12-x64-setup.exe", "0.0.0-dev.12")]
    [InlineData("ForgeForWindows-0.5.1-x64-setup.exe.part", null)]
    [InlineData("ForgeForWindows-x64-setup.exe", null)]
    [InlineData("Other-0.5.1-x64-setup.exe", null)]
    public void SetupVersion_reads_the_version_from_the_file_name(string name, string? version) =>
        Assert.Equal(version, Releases.SetupVersion(name));

    [Fact]
    public void HasDigest_checks_the_file_against_its_sha256()
    {
        var path = Path.Combine(Path.GetTempPath(), "forge-digest-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(path, "hello");
            const string hello = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
            Assert.True(Releases.HasDigest(path, hello));
            Assert.True(Releases.HasDigest(path, hello.ToUpperInvariant()));
            Assert.False(Releases.HasDigest(path, ""));
            File.WriteAllText(path, "hellO");
            Assert.False(Releases.HasDigest(path, hello));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\ForgeForWindows\", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\ForgeForWindows", true)]
    [InlineData(@"c:\users\ME\appdata\local\programs\forgeforwindows\", true)]
    [InlineData(@"C:\Users\me\Downloads\ForgeForWindows-0.5.1-x64-portable\", false)]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\ForgeForWindows\sub\", false)]
    [InlineData(@"D:\src\forge\Forge.App\bin\x64\Release\", false)]
    [InlineData("", false)]
    public void IsInstalledCopy_is_only_the_setups_folder(string baseDirectory, bool installed) =>
        Assert.Equal(installed, Releases.IsInstalledCopy(baseDirectory, @"C:\Users\me\AppData\Local"));

    // ------------------------------------------------------------ schedule

    [Fact]
    public void Schedule_checks_every_six_hours_and_an_hour_after_a_failed_check()
    {
        Assert.Equal(TimeSpan.FromHours(6), UpdateSchedule.Wait(lastFailed: false, downloadFailures: 0));
        Assert.Equal(TimeSpan.FromHours(1), UpdateSchedule.Wait(lastFailed: true, downloadFailures: 0));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 24)]
    [InlineData(50, 24)]
    public void Schedule_backs_off_after_downloads_that_fail_in_a_row(int failures, int hours) =>
        Assert.Equal(TimeSpan.FromHours(hours), UpdateSchedule.Wait(lastFailed: true, downloadFailures: failures));

    [Fact]
    public void Schedule_is_due_at_once_and_then_after_the_wait()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        Assert.True(UpdateSchedule.IsDue(null, now, lastFailed: false, downloadFailures: 0));
        Assert.False(UpdateSchedule.IsDue(now.AddHours(-5), now, lastFailed: false, downloadFailures: 0));
        Assert.True(UpdateSchedule.IsDue(now.AddHours(-6), now, lastFailed: false, downloadFailures: 0));
        Assert.True(UpdateSchedule.IsDue(now.AddHours(-1), now, lastFailed: true, downloadFailures: 0));
        // A third failed download in a row waits four hours, not one: the whole setup isn't fetched every hour.
        Assert.False(UpdateSchedule.IsDue(now.AddHours(-1), now, lastFailed: true, downloadFailures: 3));
        Assert.True(UpdateSchedule.IsDue(now.AddHours(-4), now, lastFailed: true, downloadFailures: 3));
    }

    // ------------------------------------------------------------ setting

    [Fact]
    public void CheckForUpdates_defaults_to_on_and_round_trips()
    {
        Assert.True(new AppSettings().CheckForUpdates);
        Assert.True(SetupState.FromJson("{}").Settings.CheckForUpdates);
        Assert.True(SetupState.FromJson("""{"settings":{"checkForUpdates":"no"}}""").Settings.CheckForUpdates);
        Assert.False(SetupState.FromJson("""{"settings":{"checkForUpdates":false}}""").Settings.CheckForUpdates);

        var off = SetupState.Empty with { Settings = new AppSettings { CheckForUpdates = false } };
        Assert.Contains("\"checkForUpdates\": false", off.ToJson());
        Assert.False(SetupState.FromJson(off.ToJson()).Settings.CheckForUpdates);
        Assert.True(SetupState.FromJson(SetupState.Empty.ToJson()).Settings.CheckForUpdates);
    }
}
