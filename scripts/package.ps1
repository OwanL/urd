$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'windows-build-tools.ps1')
$tools = Get-UrdBuildTools (Join-Path (Split-Path -Parent $PSScriptRoot) 'source')
$env:URD_NPM_CLI = $tools.Npm
& $tools.Node (Join-Path $PSScriptRoot 'package.mjs') @args
exit $LASTEXITCODE
