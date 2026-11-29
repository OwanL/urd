param(
  [Parameter(Mandatory = $true)][string]$Source,
  [Parameter(Mandatory = $true)][string]$Output
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Source = (Resolve-Path -LiteralPath $Source).Path
$manifestPath = Join-Path $Source 'package.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.publisher -ne 'urd' -or $manifest.name -ne 'urd' -or $manifest.version -ne '0.1.0') {
  throw 'Unexpected VS Code extension identity.'
}

# This is intentionally an exact allowlist. New runtime files require a packaging review.
$runtimeFiles = @('extension.js', 'launcher.js', 'sidebar-html.js', 'tray-handoff.js', 'icon.png', 'icon.svg')
$declaredFiles = @($manifest.files)
if ($declaredFiles.Count -ne $runtimeFiles.Count -or
    @(Compare-Object $declaredFiles $runtimeFiles -CaseSensitive).Count -ne 0) {
  throw 'Extension files must match the packaging allowlist.'
}
foreach ($name in (@('package.json') + $runtimeFiles)) {
  $path = Join-Path $Source $name
  $item = Get-Item -LiteralPath $path -Force
  if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Expected a regular extension file: $path"
  }
}

$vsixManifest = @"
<?xml version="1.0" encoding="utf-8"?>
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata>
    <Identity Language="en-US" Id="urd" Version="$($manifest.version)" Publisher="urd" />
    <DisplayName>Urd</DisplayName>
    <Description xml:space="preserve">Urd</Description>
  </Metadata>
  <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code" /></Installation>
  <Dependencies />
  <Assets><Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true" /></Assets>
</PackageManifest>
"@
$contentTypes = @'
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="vsixmanifest" ContentType="text/xml" />
  <Default Extension="json" ContentType="application/json" />
  <Default Extension="js" ContentType="application/javascript" />
  <Default Extension="png" ContentType="image/png" />
  <Default Extension="svg" ContentType="image/svg+xml" />
</Types>
'@

$outputPath = [IO.Path]::GetFullPath($Output)
$parent = Split-Path -Parent $outputPath
[IO.Directory]::CreateDirectory($parent) | Out-Null
$temp = Join-Path $parent ('.urd-vsix-' + [guid]::NewGuid().ToString('N') + '.tmp')
try {
  $archive = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
  try {
    foreach ($entry in @(@('extension.vsixmanifest', $vsixManifest), @('[Content_Types].xml', $contentTypes))) {
      $zipEntry = $archive.CreateEntry($entry[0])
      $writer = New-Object IO.StreamWriter($zipEntry.Open(), (New-Object Text.UTF8Encoding($false)))
      try { $writer.Write($entry[1]) } finally { $writer.Dispose() }
    }
    foreach ($name in (@('package.json') + $runtimeFiles)) {
      [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $Source $name), "extension/$name") | Out-Null
    }
  } finally { $archive.Dispose() }
  Move-Item -LiteralPath $temp -Destination $outputPath -Force
  Write-Host "VSIX: $outputPath"
} finally {
  if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
}
