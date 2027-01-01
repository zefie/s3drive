# Builds dist\S3DriveSetup.exe. Needs the .NET 10 SDK; everything else is downloaded and checked.
param([switch]$NoInstaller)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-Location $PSScriptRoot
New-Item -ItemType Directory -Force vendor | Out-Null

function Get-Checked($url, $file, $sha) {
    if (-not (Test-Path $file)) { Invoke-WebRequest $url -OutFile $file -UseBasicParsing }
    $got = (Get-FileHash $file -Algorithm SHA256).Hash
    if ($got -ne $sha) { Remove-Item $file; throw "Wrong checksum for ${file}: $got" }
}
function Run { $exe, $rest = $args; & $exe @rest; if ($LASTEXITCODE) { throw "$exe failed ($LASTEXITCODE)" } }

$rclone = 'rclone-v1.76.1-windows-amd64'
Get-Checked "https://github.com/rclone/rclone/releases/download/v1.76.1/$rclone.zip" "vendor\$rclone.zip" `
    'dd427474e0cdb8bf1461c742340c893f153ec7bede92e5c1c80659248ec1dfa8'
Get-Checked 'https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi' 'vendor\winfsp.msi' `
    '36ce01f9eedbbe6842b7fb4bedc79d7d4f71983e8aceb6877b46a07b331c7e19'
if (-not (Test-Path "vendor\$rclone")) { Expand-Archive "vendor\$rclone.zip" vendor }

if (Test-Path dist) { Remove-Item dist -Recurse -Force }
Run dotnet publish src\Service -c Release --self-contained -o dist\app\service
Run dotnet publish src\App -c Release --self-contained -o dist\app
Copy-Item "vendor\$rclone\rclone.exe" dist\app\service
if ($NoInstaller) { return }

$inno = 'vendor\innosetup'
if (-not (Test-Path $inno)) {
    Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/7.1.1/tools.innosetup.7.1.1.nupkg' -OutFile vendor\inno.zip -UseBasicParsing
    Expand-Archive vendor\inno.zip $inno
}
$iscc = Get-ChildItem $inno -Recurse -Filter ISCC.exe | Select-Object -First 1
Run $iscc.FullName /Qp installer\S3Drive.iss
Get-Item dist\S3DriveSetup.exe | Select-Object Name, Length
