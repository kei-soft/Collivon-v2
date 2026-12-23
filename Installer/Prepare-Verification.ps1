$ErrorActionPreference = 'Stop'
foreach ($image in 'mcr.microsoft.com/dotnet/sdk:10.0','python:3.13-alpine','node:22-alpine') {
    $found = docker image ls -q $image
    if (!$found) { docker pull $image }
    if ($LASTEXITCODE) { throw "Missing $image" }
}
$runtimes = docker run --rm --network none mcr.microsoft.com/dotnet/sdk:10.0 dotnet --list-runtimes
$runtime = $runtimes | Where-Object { $_ -match '^Microsoft.NETCore.App 10\.0\.\d+ ' } | Select-Object -First 1
if (!$runtime) { throw 'Missing .NET 10 runtime' }
$version = $runtime.Split(' ')[1]
$pack = Join-Path $env:ProgramFiles "dotnet/packs/Microsoft.WindowsDesktop.App.Ref/$version"
if (!(Test-Path -LiteralPath "$pack/ref/net10.0/PresentationFramework.dll")) { throw "Install the matching Windows Desktop targeting pack $version" }
@"
FROM mcr.microsoft.com/dotnet/sdk:10.0
COPY . /usr/share/dotnet/packs/Microsoft.WindowsDesktop.App.Ref/$version/
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_PROCESSOR_COUNT=2 DOTNET_CLI_HOME=/tmp DOTNET_GENERATE_ASPNET_CERTIFICATE=false
"@ | docker build --network none -t collivon-wpf-check:10 -f - $pack
if ($LASTEXITCODE) { throw 'WPF verification image build failed' }

Get-Content -Raw "$PSScriptRoot/Languages.Dockerfile" | docker build --pull=false -t collivon-languages:1 -
if ($LASTEXITCODE) { throw 'Additional language verification image build failed' }
