#requires -Version 5.1
# Build time only. Setup runs offline and never consults the user's PATH.
function Get-PilotRuntimeZip([string]$Name, [string]$Uri, [string]$ExpectedSha256) {
    $cache = Join-Path $PSScriptRoot '..\dist\cache'
    [void][IO.Directory]::CreateDirectory($cache)
    $path = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        $tmp = Join-Path $cache ([Guid]::NewGuid().ToString('N') + '.part')
        try {
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            $ProgressPreference = 'SilentlyContinue'
            Invoke-WebRequest -Uri $Uri -UseBasicParsing -OutFile $tmp -TimeoutSec 300 -MaximumRedirection 3
            if ((Get-FileHash -LiteralPath $tmp -Algorithm SHA256).Hash -ne $ExpectedSha256) {
                throw "Runtime checksum mismatch: $Name"
            }
            [IO.File]::Move($tmp,$path)
        }
        finally { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp } }
    }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $ExpectedSha256) {
        throw "Runtime checksum mismatch in dist/cache: $Name"
    }
    return [IO.Path]::GetFullPath($path)
}

# Vendor digests: python.org/downloads/release/python-31411/ and
# nodejs.org/dist/v24.24.0/SHASUMS256.txt. Update the package tests with the pins.
function Get-PilotRuntimeResources {
    $py = 'python-3.14.11-embed-amd64.zip'
    $js = 'node-v24.24.0-win-x64.zip'
    return [ordered]@{
        'python.zip' = Get-PilotRuntimeZip $py "https://www.python.org/ftp/python/3.14.11/$py" '52b9775fe08eb7344068fb2ea161482cd78fdccbbe921603271cd60aaaec5964'
        'node.zip' = Get-PilotRuntimeZip $js "https://nodejs.org/dist/v24.24.0/$js" '97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc'
    }
}
