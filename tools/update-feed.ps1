<#
.SYNOPSIS
  Makes a local release feed for trying the in-app updater in Windows Sandbox
  (tools\sandbox.ps1 -Build -TestFeed <folder>).

.DESCRIPTION
  A test-feed build (-p:UpdateTestFeed=true) reads C:\ForgeFeed\latest.json instead of GitHub's
  releases/latest, and each setup from C:\ForgeFeed\<file name>. This script fills a folder with both:
  one test-feed build and one setup per version, and latest.json in GitHub's shape (its download
  addresses are still this repository's, which the app insists on; only the bytes come from the folder).

  The folder is mapped live into the sandbox, so running the script again with only -Latest switches the
  "latest release" while the sandbox runs. Nothing here installs anything on this PC.

  Release builds never contain the test feed. Needs the .NET SDK and Inno Setup 6 to build setups.

.PARAMETER Out
  The feed folder (created if needed).

.PARAMETER Versions
  Versions to build, e.g. 0.9.0,0.9.1,0.9.2. Leave out to only rewrite latest.json.

.PARAMETER FailSetup
  Versions whose setup fails on purpose (compiled with /DFailForTest: PrepareToInstall returns an
  error). Built even when not in -Versions; build one again with -Versions to get a working setup back.

.PARAMETER BadDigest
  Versions whose digest in latest.json is deliberately wrong, so the download never matches it.

.PARAMETER Latest
  The version latest.json offers. Default: the highest version with a setup in the folder.

.PARAMETER NoSetup
  latest.json lists no setup for the release: the app can only offer its page.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\update-feed.ps1 -Out D:\ForgeFeed -Versions 0.9.0,0.9.1,0.9.2 -Latest 0.9.1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\update-feed.ps1 -Out D:\ForgeFeed -Latest 0.9.2 -BadDigest 0.9.2
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\update-feed.ps1 -Out D:\ForgeFeed -FailSetup 0.9.1 -Latest 0.9.1
#>
param(
    [Parameter(Mandatory)][string]$Out,
    [string[]]$Versions = @(),
    [string[]]$FailSetup = @(),
    [string[]]$BadDigest = @(),
    [string]$Latest,
    [switch]$NoSetup
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$repo = 'acobrerosf/forge-for-windows'

# "powershell -File" passes "0.9.0,0.9.1" as one string; take both forms.
function Split-List([string[]]$list) { @($list | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ }) }
$Versions = Split-List $Versions
$FailSetup = Split-List $FailSetup
$BadDigest = Split-List $BadDigest

foreach ($v in @($Versions + $FailSetup + $BadDigest + @($Latest) | Where-Object { $_ })) {
    if ($v -notmatch '^\d+(\.\d+){1,3}$') { throw "'$v' isn't a release version like 0.9.1." }
}

New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path

# ---------------------------------------------------------------- builds

$build = @($Versions + $FailSetup | Select-Object -Unique)
if ($build.Count -gt 0) {
    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw 'Inno Setup 6 is not installed (winget install JRSoftware.InnoSetup).' }

    foreach ($v in $build) {
        # Its own folder, never publish\win-x64: a test-feed build must not end up installed for real.
        $publish = Join-Path $root "publish\feed\$v"
        Write-Host "Publishing test-feed build $v..."
        dotnet publish (Join-Path $root 'Forge.App') -c Release -r win-x64 -p:Platform=x64 -p:UpdateTestFeed=true "-p:Version=$v" `
            -o $publish -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $v" }

        # Compiled next to the build and then copied in: Inno Setup's resource update fails (error 32) on a
        # file in a folder that a running sandbox has mapped.
        $staging = Join-Path $root "publish\feed\setup-$v"
        New-Item -ItemType Directory -Force $staging | Out-Null
        $arguments = @('/Q', "/DAppVersion=$v", '/DArch=x64', "/DSourceDir=$publish", "/O$staging")
        if ($FailSetup -contains $v) {
            $arguments += '/DFailForTest'
            Write-Host "Compiling the setup for $v (fails on purpose)..."
        }
        else {
            Write-Host "Compiling the setup for $v..."
        }
        & $iscc @arguments (Join-Path $root 'tools\installer.iss')
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for $v" }
        Copy-Item (Join-Path $staging "ForgeForWindows-$v-x64-setup.exe") $Out -Force
    }
}

# ---------------------------------------------------------------- latest.json

if (-not $Latest) {
    $Latest = Get-ChildItem $Out -Filter 'ForgeForWindows-*-x64-setup.exe' |
        ForEach-Object { if ($_.Name -match '^ForgeForWindows-(\d+(\.\d+){1,3})-x64-setup\.exe$') { $Matches[1] } } |
        Sort-Object { [version]$_ } -Descending | Select-Object -First 1
    if (-not $Latest) { throw "No setups in $Out yet: build some with -Versions, or name one with -Latest." }
}

$name = "ForgeForWindows-$Latest-x64-setup.exe"
$assets = @()
if (-not $NoSetup) {
    $setup = Join-Path $Out $name
    if (-not (Test-Path $setup)) { throw "There is no $name in $Out. Build it with -Versions $Latest." }
    $hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($BadDigest -contains $Latest) {
        # Still a well-formed SHA-256, so the app downloads it and only then finds it doesn't match.
        $hash = $hash.Substring(0, 63) + $(if ($hash[63] -eq '0') { '1' } else { '0' })
    }
    $assets += [ordered]@{
        name                 = $name
        state                = 'uploaded'
        size                 = (Get-Item $setup).Length
        digest               = "sha256:$hash"
        browser_download_url = "https://github.com/$repo/releases/download/v$Latest/$name"
    }
}

$release = [ordered]@{
    tag_name   = "v$Latest"
    name       = "v$Latest (test feed)"
    draft      = $false
    prerelease = $false
    html_url   = "https://github.com/$repo/releases/tag/v$Latest"
    body       = 'A test-feed release made by tools\update-feed.ps1.'
    assets     = $assets
}
$json = ConvertTo-Json $release -Depth 5
# Overwritten in place: while a sandbox has the folder mapped, Windows refuses to rename files in it. The file
# is small and written in one call; a check that reads it half-written fails once and the next one gets it.
$target = Join-Path $Out 'latest.json'
Remove-Item "$target.tmp" -ErrorAction SilentlyContinue
[IO.File]::WriteAllText($target, $json)

$notes = @()
if ($NoSetup) { $notes += 'no setup' }
if ($BadDigest -contains $Latest) { $notes += 'wrong digest' }
if ($FailSetup -contains $Latest) { $notes += 'setup fails' }
$suffix = if ($notes) { " ($($notes -join ', '))" } else { '' }
Write-Host "latest.json now offers $Latest$suffix."
