#requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'build.ps1')
# Exercise the same C# sources and embedded layout using isolated temporary profiles.
$testOptions = @('/nologo', '/target:exe', '/platform:x64', '/langversion:5', '/optimize+',
    '/codepage:65001', '/utf8output', "/resource:$xaml,Shell.xaml", "/win32manifest:$manifest")
foreach ($ref in $refs) { $testOptions += "/reference:$ref" }
$testOptions += "/reference:$framework\WPF\UIAutomationProvider.dll"
foreach ($suite in 'UITests', 'DropdownTests', 'CommandTests', 'EngineTests', 'PilotTests', 'UpdateTests', 'NativeWindowTests') {
    $testFile = Join-Path $PSScriptRoot "tests\$suite.cs"
    $binary = Join-Path $dist "$suite.exe"
    & $compiler @testOptions "/main:$suite" "/out:$binary" @sources $testFile
    if ($LASTEXITCODE -ne 0) { throw "Test build failed: $suite" }
    & $binary
    if ($LASTEXITCODE -ne 0) { throw "Test failed: $suite" }
}
foreach ($suite in 'test_usage', 'test_installer', 'test_hooks') {
    & python.exe -I -B (Join-Path $PSScriptRoot "tests\$suite.py")
    if ($LASTEXITCODE -ne 0) { throw "Test failed: $suite" }
}

