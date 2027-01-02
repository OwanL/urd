# Launch a supervised build from this source root. Use --standalone outside a service manager.
$ErrorActionPreference = 'Stop'
# Only resolve bootstrap inputs here. Pass all other options through to BuildHostOptions.
function Get-HostPath([string]$Name, [string]$Default) {
  $index = [Array]::IndexOf($forward, $Name)
  if ($index -lt 0) { return $Default }
  $value = $forward[$index + 1]
  if (!$value -or $value -notmatch '^(?:[A-Za-z]:[\\/]|[\\/]{2})') { throw "Expected an absolute path for $Name" }
  return $value
}
$forward = @($args)
$local = [Environment]::GetFolderPath('LocalApplicationData')
$data = Get-HostPath '--data-root' (Join-Path $local 'Urd\profile')
$builds = Get-HostPath '--builds-root' (Join-Path $PSScriptRoot 'builds')
$state = Get-HostPath '--state-file' (Join-Path $data 'host-state.json')
$defaultProfile = $forward -cnotcontains '--data-root'
if ($defaultProfile) { $forward += '--data-root', $data }
if ($forward -cnotcontains '--builds-root') { $forward += '--builds-root', $builds }
if ($forward -cnotcontains '--source-root') { $forward += '--source-root', $PSScriptRoot }
if ($forward -cnotcontains '--port') { $forward += '--port', '8765' }

# Reuse Playwright's Node without following links or junctions into another tree.
function Find-BundledNode([string]$filter) {
  $folders = 'app', 'app\wwwroot', 'app\.playwright', 'app\.playwright\node', 'app\.playwright\node\win32_x64'
  $files = 'app\Urd.Server.exe', 'app\wwwroot\index.html', 'app\.playwright\node\win32_x64\node.exe'
  foreach ($build in Get-ChildItem -LiteralPath $builds -Directory -Filter $filter) {
    if ($build.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
    if ($build.Name -ne $build.Name.Trim() -or $build.Name -match '^\.|\.$|\.\.|[\x00-\x1f\x7f-\x9f]') { continue }
    $valid = $true
    foreach ($part in ($folders + $files)) {
      $entry = Get-Item -LiteralPath (Join-Path $build.FullName $part) -Force -ErrorAction SilentlyContinue
      if (!$entry -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $entry.PSIsContainer -ne ($part -in $folders)) {
        $valid = $false
        break
      }
    }
    if ($valid) { return $entry.FullName }
  }
}
if (![IO.Directory]::Exists($builds)) { throw "No builds in $builds. Run urd build first." }
$node = Find-BundledNode 'Urd-*'
# A saved build ID need not use the first-run prefix. Leave state validation and selection to host-bootstrap.
if (!$node -and [IO.File]::Exists($state)) { $node = Find-BundledNode '*' }
if (!$node) { $node = 'node.exe' }
$encoding = [Console]::OutputEncoding
try {
  [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
  $selected = & $node (Join-Path $PSScriptRoot 'scripts\host-bootstrap.cjs') $builds $state $data $local
  if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally {
  [Console]::OutputEncoding = $encoding
}

$intent = $env:URD_PORTABLE_START
try {
  $env:URD_PORTABLE_START = $null
  if (($forward -ccontains '--standalone') -and $defaultProfile -and $env:URD_SKIP_CLI_SETUP -ne '1' -and
      !(Test-Path Env:URD_BUILD_OUTPUT_ROOT) -and !(Get-ChildItem Env:URD_HOST_*)) {
    $env:URD_PORTABLE_START = 'host'
  }
  & (Join-Path $selected 'app\Urd.Server.exe') --host @forward
  exit $LASTEXITCODE
} finally {
  $env:URD_PORTABLE_START = $intent
}
