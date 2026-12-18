<#
.SYNOPSIS
  Tries Forge for Windows in Windows Sandbox: a clean, throwaway Windows that is
  wiped when you close it. Nothing touches your own install, settings or tokens.

.DESCRIPTION
  By default it installs the newest dist\*-x64-setup.exe (build one with -Build) and
  starts the app, so you see exactly what a new user sees. The sandbox has no Forge
  token: add one in Settings. Use a token WITHOUT write scopes (no
  site:manage-deploys, server:manage-services, site:manage-commands) so nothing you
  click in the sandbox can deploy or restart anything for real.

  Needs Windows Sandbox, which Windows 11 Pro and Enterprise include but leave off.
  Turn it on in "Turn Windows features on or off" > Windows Sandbox (admin), then restart.

.PARAMETER Setup
  The installer to try. Default: the newest dist\*-x64-setup.exe.

.PARAMETER Build
  Publish a Release build and compile the installer first (needs the .NET SDK and Inno Setup 6).

.PARAMETER Portable
  Run publish\win-x64 directly instead of installing (run tools\install.ps1 -Build or a publish first,
  or add -Build).

.PARAMETER Version
  With -Build: the version to build, e.g. 0.5.0. Building one older than the latest release tries the
  in-app updater end to end: the app finds the release, downloads its setup and offers to restart.
  Without it the app keeps its own version and the installer is labelled 0.0.0-sandbox.

.PARAMETER FromGitHub
  Download and install the latest published release from GitHub inside the sandbox.

.PARAMETER TestFeed
  With -Build: a feed folder made by tools\update-feed.ps1. The build is a test-feed build: it reads its
  releases from that folder (mapped read-only, and live, to C:\ForgeFeed) instead of GitHub, on a fast
  clock (an hour lasts ten seconds: the first check comes after 5 s, the next after a minute). Its About
  page and log say "test feed build". Such a build is published and compiled apart from the normal ones
  (publish\win-x64-testfeed, and its setup stays in the sandbox's folder), so it never gets installed for real.

.PARAMETER SlowDownload
  With -TestFeed: sets FORGE_TEST_SLOW_DOWNLOAD=1 in the sandbox, so each download takes about 45 seconds.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\sandbox.ps1 -Build
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\sandbox.ps1 -FromGitHub
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\sandbox.ps1 -Build -Version 0.5.0
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\sandbox.ps1 -Build -Version 0.8.0 -TestFeed D:\ForgeFeed
#>
param(
    [string]$Setup,
    [switch]$Build,
    [switch]$Portable,
    [switch]$FromGitHub,
    [string]$Version,
    [string]$TestFeed,
    [switch]$SlowDownload
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')

# The arguments are checked before anything is built or started.
if ($Version -and -not $Build) { throw '-Version needs -Build: it sets the version of the build.' }
if ($Version -and $FromGitHub) { throw '-Version and -FromGitHub do not go together: -FromGitHub installs the latest release, not a build.' }
if ($TestFeed -and $FromGitHub) { throw '-TestFeed and -FromGitHub do not go together: -FromGitHub installs the latest release, which reads GitHub.' }
if ($TestFeed -and -not $Build) { throw '-TestFeed needs -Build: only a test-feed build reads the feed.' }
if ($SlowDownload -and -not $TestFeed) { throw '-SlowDownload needs -TestFeed: only a test-feed build slows its downloads.' }
if ($TestFeed) {
    if (-not (Test-Path (Join-Path $TestFeed 'latest.json'))) {
        throw "No latest.json in $TestFeed. Make the feed with tools\update-feed.ps1 -Out $TestFeed -Versions ..."
    }
    $TestFeed = (Resolve-Path $TestFeed).Path
}

$sandbox = Join-Path $env:windir 'System32\WindowsSandbox.exe'
if (-not (Test-Path $sandbox)) {
    throw ("Windows Sandbox isn't turned on. Open 'Turn Windows features on or off', tick 'Windows Sandbox', " +
           "and restart. (Or, as admin: Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM)")
}
if (Get-Process WindowsSandboxRemoteSession, WindowsSandboxServer -ErrorAction SilentlyContinue) {
    throw 'A Windows Sandbox is already open. Only one can run at a time; close it first.'
}

# Everything the sandbox sees goes in one throwaway folder, shared read-only.
$work = Join-Path $env:TEMP 'forge-sandbox'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null

$installed = '$env:LOCALAPPDATA\Programs\ForgeForWindows\ForgeForWindows.exe'
# A test-feed build goes to its own folder, and its setup into the throwaway folder, never dist\.
$app = Join-Path $root $(if ($TestFeed) { 'publish\win-x64-testfeed' } else { 'publish\win-x64' })
$dist = if ($TestFeed) { $work } else { Join-Path $root 'dist' }
if ($Build -and -not $FromGitHub) {
    Write-Host $(if ($TestFeed) { 'Publishing a Release build that reads the test feed...' } else { 'Publishing a Release build...' })
    $publish = @((Join-Path $root 'Forge.App'), '-c', 'Release', '-r', 'win-x64', '-p:Platform=x64',
        '-o', $app, '-nologo', '-v', 'q')
    if ($Version) { $publish += "-p:Version=$Version" }
    if ($TestFeed) { $publish += '-p:UpdateTestFeed=true' }
    dotnet publish @publish
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
}
if ($FromGitHub) {
    $script = @"
`$release = Invoke-RestMethod 'https://api.github.com/repos/acobrerosf/forge-for-windows/releases/latest'
`$asset = `$release.assets | Where-Object name -like '*x64-setup.exe' | Select-Object -First 1
if (-not `$asset) { Write-Host 'The latest release has no x64 setup.'; Read-Host 'Press Enter'; exit 1 }
Write-Host "Downloading `$(`$asset.name)..."
Invoke-WebRequest `$asset.browser_download_url -OutFile "`$env:TEMP\setup.exe" -UseBasicParsing
Start-Process "`$env:TEMP\setup.exe" -ArgumentList '/SILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
Start-Process "$installed"
"@
}
elseif ($Portable) {
    if (-not (Test-Path (Join-Path $app 'ForgeForWindows.exe'))) {
        throw "No build at $app. Run tools\install.ps1 -Build, or publish first (see README)."
    }
    Copy-Item $app (Join-Path $work 'app') -Recurse
    $script = "Start-Process 'C:\forge\app\ForgeForWindows.exe'"
}
else {
    if ($Build) {
        $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
            Where-Object { Test-Path $_ } | Select-Object -First 1
        if (-not $iscc) { throw 'Inno Setup 6 is not installed (winget install JRSoftware.InnoSetup).' }
        Write-Host 'Compiling the installer...'
        $label = if ($Version) { $Version } else { '0.0.0-sandbox' }
        & $iscc /Q "/DAppVersion=$label" '/DArch=x64' "/DSourceDir=$app" "/O$dist" (Join-Path $root 'tools\installer.iss')
        if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }
    }
    if (-not $Setup -and $Build) { $Setup = Join-Path $dist "ForgeForWindows-$label-x64-setup.exe" }
    if (-not $Setup) {
        $Setup = Get-ChildItem (Join-Path $root 'dist') -Filter '*-x64-setup.exe' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $Setup -or -not (Test-Path $Setup)) {
        throw 'No installer found in dist\. Run again with -Build, or pass -Setup <path>.'
    }
    Write-Host "Installer: $Setup"
    Copy-Item $Setup (Join-Path $work 'setup.exe')
    # /SILENT shows the progress window, so you can watch it install.
    $script = @"
Start-Process 'C:\forge\setup.exe' -ArgumentList '/SILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
Start-Process "$installed"
"@
}
if ($SlowDownload) {
    # For the user too, so the app is slow again when started from the Start menu or relaunched by a setup.
    $script = "[Environment]::SetEnvironmentVariable('FORGE_TEST_SLOW_DOWNLOAD', '1', 'User')`n`$env:FORGE_TEST_SLOW_DOWNLOAD = '1'`n" + $script
}
Set-Content -Path (Join-Path $work 'start.ps1') -Value $script -Encoding ASCII

$feedFolder = if ($TestFeed) { @"

    <MappedFolder>
      <HostFolder>$TestFeed</HostFolder>
      <SandboxFolder>C:\ForgeFeed</SandboxFolder>
      <ReadOnly>true</ReadOnly>
    </MappedFolder>
"@ } else { '' }

$config = @"
<Configuration>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$work</HostFolder>
      <SandboxFolder>C:\forge</SandboxFolder>
      <ReadOnly>true</ReadOnly>
    </MappedFolder>$feedFolder
  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\forge\start.ps1</Command>
  </LogonCommand>
  <MemoryInMB>4096</MemoryInMB>
</Configuration>
"@
$wsb = Join-Path $work 'forge.wsb'
Set-Content -Path $wsb -Value $config -Encoding ASCII

Write-Host 'Starting Windows Sandbox. Forge appears in its tray once it has installed.'
Write-Host 'Add a read-only Forge token in Settings; closing the sandbox throws everything away.'
Start-Process $sandbox -ArgumentList "`"$wsb`""
