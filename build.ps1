#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$src = Join-Path $PSScriptRoot 'src'
$dist = Join-Path $PSScriptRoot 'dist'
$exe = Join-Path $dist 'Codex永动控制台.exe'
$icon = Join-Path $src 'app.ico'
$manifest = Join-Path $src 'app.manifest'
$xaml = Join-Path $src 'Shell.xaml'
$wpf = @('PresentationCore.dll', 'PresentationFramework.dll', 'WindowsBase.dll', 'UIAutomationClient.dll', 'UIAutomationTypes.dll') |
    ForEach-Object { Join-Path $framework "WPF\$_" }

foreach ($path in @($compiler, $icon, $manifest, $xaml) + $wpf) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing build input: $path" }
}
$sources = @(Get-ChildItem -LiteralPath $src -File -Filter '*.cs' | Sort-Object Name |
    ForEach-Object { $_.FullName })
if (!$sources.Count) { throw 'No C# source files in src.' }
$refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Xml.dll',
    'System.Xaml.dll', 'System.Web.Extensions.dll') + $wpf
$options = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:5', '/optimize+',
    '/codepage:65001', '/utf8output', "/out:$exe", "/win32icon:$icon",
    "/win32manifest:$manifest", "/resource:$xaml,Shell.xaml")
foreach ($ref in $refs) { $options += "/reference:$ref" }
[void][IO.Directory]::CreateDirectory($dist)
& $compiler @options @sources
if ($LASTEXITCODE -ne 0) { throw "C# build failed ($LASTEXITCODE)." }
Write-Host "Built $exe"
