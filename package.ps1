#requires -Version 5.1
[CmdletBinding()]
param([switch]$SkipBuild)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitOperatingSystem) { throw 'Requires x64 Windows.' }
if (!$SkipBuild) { & (Join-Path $PSScriptRoot 'build.ps1') }
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$out = Join-Path $PSScriptRoot 'dist\CodexPilot-Setup.exe'
$icon = Join-Path $PSScriptRoot 'src\app.ico'
$manifest = Join-Path $PSScriptRoot 'src\app.manifest'
$source = Join-Path $PSScriptRoot 'installer\Setup.cs'
# Only these reviewed resources enter the installer. Never bundle all of dist/.
$resources = [ordered]@{
    'app.exe' = 'dist\Codex永动控制台.exe'
    'setup.xaml' = 'installer\Setup.xaml'
    'pilot_deploy.py' = 'installer\pilot_deploy.py'
    'install_hooks.py' = 'install_hooks.py'
    'ralph-daemon.mjs' = 'hooks\ralph-daemon.mjs'
    'ralph-queue-relay.mjs' = 'hooks\ralph-queue-relay.mjs'
    'ralph-stop-hook.mjs' = 'hooks\ralph-stop-hook.mjs'
    'ralph-helper.py' = 'hooks\ralph-helper.py'
}
$flags = @('/nologo','/target:winexe','/platform:x64','/langversion:5','/optimize+',
    '/codepage:65001','/utf8output',"/out:$out","/win32icon:$icon","/win32manifest:$manifest")
foreach ($ref in @('System.dll','System.Core.dll','System.Xaml.dll','System.Xml.dll','System.IO.Compression.dll')) {
    $flags += "/reference:$ref"
}
foreach ($ref in @('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll')) {
    $flags += "/reference:$framework\WPF\$ref"
}
foreach ($entry in $resources.GetEnumerator()) {
    $path = Join-Path $PSScriptRoot $entry.Value
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing installer input: $path" }
    $flags += "/resource:$path,$($entry.Key)"
}
. (Join-Path $PSScriptRoot 'installer\Runtime.ps1')
foreach ($entry in (Get-PilotRuntimeResources).GetEnumerator()) {
    $flags += "/resource:$($entry.Value),$($entry.Key)"
}
& $compiler @flags $source
if ($LASTEXITCODE -ne 0) { throw "Setup build failed ($LASTEXITCODE)." }
if ((Get-Item -LiteralPath $out).Length -gt 64MB) { throw 'Setup exceeds the update limit in Beta 3-8.' }
Get-Item -LiteralPath $out | Select-Object FullName,Length
