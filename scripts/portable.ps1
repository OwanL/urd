$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Invoke-Checked([string]$Command, [string[]]$Arguments) {
  # Windows PowerShell represents redirected native stderr as error records. Keep
  # both streams in the transcript and decide success by the tool's exit code.
  $ErrorActionPreference = 'Continue'
  & $Command @Arguments 2>&1 | ForEach-Object { $_.ToString() } | Out-Host
  if ($LASTEXITCODE -ne 0) { throw "$Command failed with exit code $LASTEXITCODE." }
}

function Require-File([string]$Path) {
  if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Required file missing: $Path" }
}

function Get-GitOutput([string[]]$Arguments) {
  try {
    $output = & git -C $root @Arguments 2>$null
    if ($LASTEXITCODE -eq 0) { return [string]($output -join "`n").Trim() }
  } catch { }
  return $null
}

function Build-Capture([string]$Capture, [string]$Work, $Tools) {
  Copy-Item -LiteralPath $Capture -Destination $Work -Recurse -Force
  $source = Join-Path $Work 'source'
  $ui = Join-Path $source 'ui'
  Push-Location $source
  try {
    Push-Location $ui
    try {
      Write-Host 'Installing locked UI dependencies and building the UI...'
      Invoke-Checked $tools.Node @($tools.Npm, 'ci', '--ignore-scripts', '--no-audit', '--no-fund')
      Invoke-Checked $tools.Node @($tools.Npm, 'run', 'build')
    } finally { Pop-Location }
    Require-File (Join-Path $ui 'dist/index.html')
    # Seed the clean source repository before publishing the runtime beside it.
    Invoke-Checked $tools.Dotnet @('run', '--project', 'tools/release-repository/ReleaseRepository.csproj',
      '-c', 'Release', '--no-launch-profile', '--disable-build-servers', '--', $Capture)
    $server = Join-Path $source 'hosting/server/Urd.Server.csproj'
    $launcher = Join-Path $source 'hosting/launcher/Urd.Launcher.csproj'
    $restore = @('--locked-mode', '--runtime', 'win-x64', '-p:SelfContained=true', '-p:UrdPackageRuntime=win-x64', '--disable-parallel', '-m:1', '-nodeReuse:false')
    Write-Host 'Restoring the server and launcher...'
    Invoke-Checked $tools.Dotnet (@('restore', $server) + $restore)
    Invoke-Checked $tools.Dotnet (@('restore', $launcher, '-p:PublishSingleFile=true') + $restore)
    $app = Join-Path $Capture 'app'
    $launchOutput = Join-Path $Work 'launcher-output'
    $publish = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--no-restore', '-p:UrdPackageRuntime=win-x64', '--disable-build-servers', '-m:1', '-p:UseSharedCompilation=false')
    Write-Host 'Publishing the server and launcher...'
    Invoke-Checked $tools.Dotnet (@('publish', $server, '-o', $app) + $publish)
    Invoke-Checked $tools.Dotnet (@('publish', $launcher, '-p:PublishSingleFile=true', '-o', $launchOutput) + $publish)
    Require-File (Join-Path $app 'Urd.Server.exe')
    Require-File (Join-Path $app 'Urd.Server.dll')
    Require-File (Join-Path $app 'Urd.Server.runtimeconfig.json')
    Require-File (Join-Path $app 'wwwroot/index.html')
    Require-File (Join-Path $app 'fd/win-x64/fd.exe')
    Require-File (Join-Path $app '.playwright/node/win32_x64/node.exe')
    Require-File (Join-Path $app '.playwright/package/cli.js')
    Require-File (Join-Path $app '.playwright/package/browsers.json')
    Require-File (Join-Path $app 'hostfxr.dll')
    Require-File (Join-Path $app 'e_sqlite3.dll')
    Require-File (Join-Path $app 'libSkiaSharp.dll')
    Require-File (Join-Path $app 'agent-bin/urd')
    Write-Host 'Packaging the VS Code extension from the capture...'
    Invoke-Checked $tools.Dotnet @('run', '--project', 'tools/portable-archive/PortableArchive.csproj',
      '-c', 'Release', '--no-launch-profile', '--disable-build-servers', '--', 'vsix',
      (Join-Path $Capture 'source/vscode'), (Join-Path $app 'vscode/urd.vsix'))
    Require-File (Join-Path $app 'vscode/urd.vsix')
    Require-File (Join-Path $launchOutput 'Start.exe')
    Copy-Item -LiteralPath (Join-Path $launchOutput 'Start.exe') -Destination (Join-Path $Capture 'Start.exe')
  } finally { Pop-Location }
}

$builds = Join-Path $root 'builds'
if (Test-Path Env:URD_BUILD_OUTPUT_ROOT) {
  if ($env:URD_BUILD_OUTPUT_ROOT -notmatch '^(?:[A-Za-z]:[\\/]|[\\/]{2})') {
    throw 'URD_BUILD_OUTPUT_ROOT must be an absolute path.'
  }
  $builds = [IO.Path]::GetFullPath($env:URD_BUILD_OUTPUT_ROOT)
}
# The completed build is renamed into builds/<id>, so prepare it on that volume.
$temp = Join-Path $builds ('.build-' + [guid]::NewGuid().ToString('N'))
$logs = [IO.Directory]::CreateDirectory((Join-Path $builds 'logs'))
$log = Join-Path $logs.FullName ('Build-{0:yyyyMMdd-HHmmss-fff}-{1}.log' -f (Get-Date), $PID)
Start-Transcript -LiteralPath $log -NoClobber | Out-Null
try {
  Write-Host "Log: $log"
  New-Item -ItemType Directory -Path $temp | Out-Null
  $capture = Join-Path $temp 'capture'
  . (Join-Path $PSScriptRoot 'windows-build-tools.ps1')
  Write-Host "Build: resolving pinned build tools..."
  $tools = Get-UrdBuildTools (Join-Path $root 'source')
  Write-Host 'Capturing editable source...'
  Invoke-Checked $tools.Node @((Join-Path $PSScriptRoot 'capture-source.mjs'), $capture)
  Build-Capture $capture (Join-Path $temp 'work') $tools
  $now = [DateTime]::UtcNow
  $id = 'Urd-win-x64-' + $now.ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
  $schemaSource = Get-Content -Raw -LiteralPath (Join-Path $capture 'source/backend/harness/storage/DatabaseSchema.cs')
  if ($schemaSource -notmatch '\bpublic\s+const\s+int\s+CurrentVersion\s*=\s*(\d+)\s*;') {
    throw 'Cannot find DatabaseSchema.CurrentVersion.'
  }
  $gitCommit = $null
  $gitBranch = $null
  $gitDirty = $null
  if (Test-Path -LiteralPath (Join-Path $root '.git')) {
    $gitCommit = Get-GitOutput @('rev-parse', 'HEAD')
    $gitBranch = Get-GitOutput @('symbolic-ref', '--quiet', '--short', 'HEAD')
    $gitStatus = Get-GitOutput @('status', '--porcelain')
    if ($null -ne $gitStatus) { $gitDirty = $gitStatus.Length -gt 0 }
  }
  $manifest = @{ version = 1; buildId = $id; rid = 'win-x64'; builtAtUtc = $now.ToString('o'); schemaVersion = [int]$Matches[1];
    gitCommit = $gitCommit; gitBranch = $gitBranch; gitDirty = $gitDirty }
  [IO.File]::WriteAllText((Join-Path $capture 'build-manifest.json'), ($manifest | ConvertTo-Json))
  $destination = Join-Path $builds $id
  [IO.Directory]::Move($capture, $destination)
  Write-Host "Staged private copy: $destination"
} catch {
  Write-Error $_ -ErrorAction Continue
  exit 1
} finally {
  if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
  Stop-Transcript | Out-Null
}
