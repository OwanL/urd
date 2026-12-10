param(
  [Parameter(Mandatory = $true)]
  [ValidateSet('Build', 'Package', 'Help')]
  [string]$Action
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if ($Action -eq 'Help') {
  Write-Host 'Build: capture source and stage a Windows x64 build without changing app or data.'
  Write-Host 'Package: build from a fresh capture and create a ZIP under builds.'
  Write-Host 'Uses pinned build tools, fetching missing tools into the per-user cache.'
  exit 0
}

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

function Build-Capture([string]$Capture, [string]$Work, [string]$Output, $Tools) {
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
    # Seed only the clean capture. Build output, profiles and the builder's Git database never enter it.
    Invoke-Checked $tools.Dotnet @('run', '--project', 'tools/release-repository/ReleaseRepository.csproj',
      '-c', 'Release', '--no-launch-profile', '--disable-build-servers', '--', $Capture)
    $server = Join-Path $source 'hosting/server/Urd.Server.csproj'
    $launcher = Join-Path $source 'hosting/launcher/Urd.Launcher.csproj'
    $restore = @('--locked-mode', '--runtime', 'win-x64', '-p:SelfContained=true', '-p:UrdPackageRuntime=win-x64', '--disable-parallel', '-m:1', '-nodeReuse:false')
    Write-Host 'Restoring the server and launcher...'
    Invoke-Checked $tools.Dotnet (@('restore', $server) + $restore)
    Invoke-Checked $tools.Dotnet (@('restore', $launcher, '-p:PublishSingleFile=true') + $restore)
    $app = Join-Path $Output 'app'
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
    Write-Host 'Packaging the VS Code extension from the capture...'
    Invoke-Checked $tools.Dotnet @('run', '--project', 'tools/portable-archive/PortableArchive.csproj',
      '-c', 'Release', '--no-launch-profile', '--disable-build-servers', '--', 'vsix',
      (Join-Path $Capture 'source/vscode'), (Join-Path $app 'vscode/urd.vsix'))
    Require-File (Join-Path $app 'vscode/urd.vsix')
    Require-File (Join-Path $launchOutput 'Start.exe')
    Copy-Item -LiteralPath (Join-Path $launchOutput 'Start.exe') -Destination (Join-Path $Output 'Start.exe')
  } finally { Pop-Location }
}

$managed = $Action -eq 'Build' -and $env:URD_BUILD_OUTPUT_ROOT
$builds = Join-Path $root 'builds'
$tempRoot = [IO.Path]::GetTempPath()
if ($managed) {
  if ($env:URD_BUILD_OUTPUT_ROOT -notmatch '^(?:[A-Za-z]:[\\/]|[\\/]{2})') {
    throw 'URD_BUILD_OUTPUT_ROOT must be an absolute path.'
  }
  $builds = [IO.Path]::GetFullPath($env:URD_BUILD_OUTPUT_ROOT)
  $tempRoot = $builds
}
$temp = Join-Path $tempRoot ('.build-' + [guid]::NewGuid().ToString('N'))
$logs = [IO.Directory]::CreateDirectory((Join-Path $builds 'logs'))
$log = Join-Path $logs.FullName ('{0}-{1:yyyyMMdd-HHmmss-fff}-{2}.log' -f $Action, (Get-Date), $PID)
Start-Transcript -LiteralPath $log -NoClobber | Out-Null
try {
  Write-Host "Log: $log"
  New-Item -ItemType Directory -Path $temp | Out-Null
  $capture = Join-Path $temp 'capture'
  $output = Join-Path $temp 'output'
  . (Join-Path $PSScriptRoot 'windows-build-tools.ps1')
  Write-Host "${Action}: resolving pinned build tools..."
  $tools = Get-UrdBuildTools (Join-Path $root 'source')
  Write-Host 'Capturing editable source...'
  Invoke-Checked $tools.Node @((Join-Path $PSScriptRoot 'capture-source.mjs'), $capture)
  New-Item -ItemType Directory -Path $output | Out-Null
  Build-Capture $capture (Join-Path $temp 'work') $output $tools
  if ($Action -eq 'Build' -and -not $managed) {
    Copy-Item -LiteralPath $capture -Destination (Join-Path $output 'snapshot') -Recurse -Force
    . (Join-Path $PSScriptRoot 'windows-stage.ps1')
    Replace-StagedBuild $root $output
    Write-Host "Staged build and matching snapshot: $(Join-Path $root 'staged')"
  } else {
    Copy-Item -LiteralPath (Join-Path $capture 'source') -Destination (Join-Path $output 'source') -Recurse -Force
    foreach ($item in Get-ChildItem -LiteralPath $capture -Force | Where-Object { $_.Name -ne 'source' }) {
      Copy-Item -LiteralPath $item.FullName -Destination $output -Recurse -Force
    }
    $now = [DateTime]::UtcNow
    $id = 'Urd-win-x64-' + $now.ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
    if ($managed) {
      $schemaSource = Get-Content -Raw -LiteralPath (Join-Path $capture 'source/backend/harness/storage/DatabaseSchema.cs')
      if ($schemaSource -notmatch '\bpublic\s+const\s+int\s+CurrentVersion\s*=\s*(\d+)\s*;') {
        throw 'Cannot find DatabaseSchema.CurrentVersion.'
      }
      $manifest = @{ version = 1; buildId = $id; rid = 'win-x64'; builtAtUtc = $now.ToString('o'); schemaVersion = [int]$Matches[1] }
      [IO.File]::WriteAllText((Join-Path $output 'build-manifest.json'), ($manifest | ConvertTo-Json))
      $destination = Join-Path $builds $id
      [IO.Directory]::Move($output, $destination)
      Write-Host "Staged private copy: $destination"
    } else {
      $zip = Join-Path $builds "$id.zip"
      # Compress-Archive may skip hidden inputs; preserve the entire staged tree.
      Add-Type -AssemblyName System.IO.Compression.FileSystem
      Write-Host 'Compressing the Windows ZIP...'
      [IO.Compression.ZipFile]::CreateFromDirectory($output, $zip)
      Write-Host "Package: $zip"
    }
  }
} catch {
  Write-Error $_ -ErrorAction Continue
  exit 1
} finally {
  if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
  Stop-Transcript | Out-Null
}
