#requires -Version 5.1
[CmdletBinding()]
param([switch]$Preview)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitOperatingSystem) {
    throw 'This build requires 64-bit Windows.'
}
$python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$node = (Get-Command node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$nodeVersion = & $node --version
if ($LASTEXITCODE -ne 0 -or $nodeVersion -notmatch '^v(\d+)\.' -or [int]$Matches[1] -lt 18) {
    throw 'This release requires Node.js 18 or later on PATH.'
}
$installer = Join-Path $PSScriptRoot 'install_hooks.py'
$options = @('-I', '-B', $installer)
if ($Preview) { $options += '--preview' }
& $python @options
if ($LASTEXITCODE -ne 0) { throw "Installation failed ($LASTEXITCODE)." }
