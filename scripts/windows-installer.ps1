param(
  [Parameter(Mandatory = $true)][string]$Package,
  [Parameter(Mandatory = $true)][ValidateLength(5, 48)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:-[a-zA-Z0-9]+(?:[.-][a-zA-Z0-9]+)*)?$')][string]$Version,
  [string]$Compiler = 'ISCC.exe',
  [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'builds')
)
$ErrorActionPreference = 'Stop'

function New-InstallerRepository([string]$Payload, [string]$Work) {
  $gitDir = Join-Path $Payload '.git'
  $head = [IO.File]::ReadAllText((Join-Path $gitDir 'HEAD'))
  $branch = [IO.File]::ReadAllText((Join-Path $gitDir 'refs/heads/custom'))
  $tag = [IO.File]::ReadAllText((Join-Path $gitDir 'refs/tags/urd-base'))
  if ($head -cne "ref: refs/heads/custom`n" -or $branch -cnotmatch '^[0-9a-f]{40}\n$' -or $tag -cne $branch) {
    throw 'Invalid Git release refs.'
  }

  $excludes = Get-FileHash -LiteralPath (Join-Path $Payload 'scripts/release-git-exclude')
  $expectedExcludes = Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'release-git-exclude')
  if ($excludes.Hash -ne $expectedExcludes.Hash) { throw 'Unexpected local Git exclude policy.' }
  # Do not copy or consume any incoming Git objects, index, config, hooks or history.
  Remove-Item -LiteralPath $gitDir -Recurse -Force
  Move-Item -LiteralPath (Join-Path $Payload 'app') -Destination (Join-Path $Work 'app')
  Move-Item -LiteralPath (Join-Path $Payload 'Start.exe') -Destination (Join-Path $Work 'Start.exe')

  $source = Join-Path (Split-Path -Parent $PSScriptRoot) 'source'
  $project = Join-Path $source 'tools/release-repository/ReleaseRepository.csproj'
  $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
  Push-Location $source
  try {
    & $dotnet run --project $project -c Release --no-launch-profile --disable-build-servers -- $Payload
    if ($LASTEXITCODE -ne 0) { throw 'Cannot regenerate the release Git repository.' }
  } finally { Pop-Location }
  $generated = [IO.File]::ReadAllText((Join-Path $gitDir 'refs/heads/custom'))
  $generatedTag = [IO.File]::ReadAllText((Join-Path $gitDir 'refs/tags/urd-base'))
  if ($generated -cne $branch -or $generatedTag -cne $branch) { throw 'Git release commit does not match package files.' }
  Move-Item -LiteralPath (Join-Path $Work 'app') -Destination (Join-Path $Payload 'app')
  Move-Item -LiteralPath (Join-Path $Work 'Start.exe') -Destination (Join-Path $Payload 'Start.exe')
}

$zip = Get-Item -LiteralPath $Package
$iscc = (Get-Command $Compiler -CommandType Application).Source
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$name = "Urd-$Version-windows-x64-setup.exe"
$destination = Join-Path $output $name
if (Test-Path -LiteralPath $destination) { throw "Setup already exists: $destination" }

$work = Join-Path ([IO.Path]::GetTempPath()) ('urd-installer-' + [guid]::NewGuid().ToString('N'))
try {
  $payload = Join-Path $work 'payload'
  [IO.Directory]::CreateDirectory($work) | Out-Null
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  [IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName, $payload)
  # Accept only a source-carrying portable package, never a running copy or profile.
  $expected = @('app', 'source', 'scripts', 'docs', '.git', 'Start.exe', 'README.md', 'LICENSE', 'AGENTS.md',
    '.editorconfig', '.gitattributes', '.gitignore', 'Build.cmd', 'Run Staged Build.cmd', 'Package.cmd',
    'Build.sh', 'Start.sh', 'Package.sh')
  $actual = (Get-ChildItem -LiteralPath $payload -Force).Name
  if (Compare-Object $expected $actual) { throw 'Unexpected portable package contents.' }
  foreach ($required in @('app/Urd.Server.exe', 'app/wwwroot/index.html', 'source/ui/package-lock.json', 'Start.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) { throw "Package lacks $required" }
  }
  New-InstallerRepository $payload $work
  $hash = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash
  $stamp = Join-Path $work 'stamp'
  [IO.File]::WriteAllText($stamp, $hash, [Text.Encoding]::ASCII)
  & $iscc '/Qp' "/DReleaseVersion=$Version" "/DPayload=$payload" "/DOutDir=$work" "/DStamp=$stamp" "/DPackageHash=$hash" (Join-Path $PSScriptRoot 'windows-installer.iss')
  if ($LASTEXITCODE -ne 0) { throw "Inno Setup compiler exited with $LASTEXITCODE." }
  [IO.File]::Move((Join-Path $work $name), $destination)
  Write-Host "Installer: $destination"
} finally {
  if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
