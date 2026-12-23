[CmdletBinding()]
param(
    [string]$Data = $(if (Test-Path -LiteralPath (Join-Path $HOME 'AtriumTeamData/accounts.db')) { Join-Path $HOME 'AtriumTeamData' } else { Join-Path $HOME 'CollivonTeamData' }),
    [ipaddress]$ListenAddress = '127.0.0.1',
    [ValidateRange(1,65535)][int]$Port = 5078,
    [string]$CertificatePath,
    [string]$Releases,
    [switch]$Sandbox,
    [switch]$CheckOnly
)
$ErrorActionPreference = 'Stop'
$server = Join-Path $PSScriptRoot 'Collivon.Team.dll'
if (!(Test-Path -LiteralPath $server -PathType Leaf)) { throw 'Run this script in the published Team folder.' }
if (!(dotnet --list-runtimes | Select-String '^Microsoft.AspNetCore.App 10\.')) { throw 'ASP.NET Core Runtime 10 is required.' }
$remote = ![ipaddress]::IsLoopback($ListenAddress)
if ($remote -and !$CertificatePath) { throw 'Remote access requires a trusted server PFX.' }
if ($remote -and !(Test-Path -LiteralPath (Join-Path $Data 'postgres.id'))) { throw 'Register the first administrator on loopback first.' }
if ($Releases -and !$CertificatePath) { throw 'Update hosting requires HTTPS.' }
$scheme = if ($CertificatePath) { 'https' } else { 'http' }
$address = [UriBuilder]::new($scheme,$ListenAddress.ToString(),$Port).Uri.GetLeftPart([UriPartial]::Authority)
$process = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application | Select-Object -First 1).Source)
$process.WorkingDirectory = $PSScriptRoot
$process.UseShellExecute = $false
$process.Arguments = "Collivon.Team.dll --urls $address"
$settings = $process.EnvironmentVariables
$settings['COLLIVON_TEAM_HOME'] = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Data)
if ($CertificatePath) {
    $settings['ASPNETCORE_Kestrel__Certificates__Default__Path'] = (Resolve-Path -LiteralPath $CertificatePath).Path
    if (!$CheckOnly -and !$settings['ASPNETCORE_Kestrel__Certificates__Default__Password']) {
        $secret = Read-Host 'PFX password' -AsSecureString
        $settings['ASPNETCORE_Kestrel__Certificates__Default__Password'] = [Net.NetworkCredential]::new('', $secret).Password
    }
}
if ($Releases) {
    $folder = (Resolve-Path -LiteralPath $Releases).Path
    $manifest = Get-Content -Raw -LiteralPath (Join-Path $folder 'release.json') | ConvertFrom-Json
    if (!$manifest.Signature -or (Get-FileHash -LiteralPath (Join-Path $folder 'Collivon-Setup-x64.msi')).Hash -ne $manifest.Hash) {
        throw 'Missing release signature or incorrect MSI hash.'
    }
    $settings['COLLIVON_RELEASE_DIR'] = $folder
}
if ($Sandbox) {
    docker image inspect alpine:3.22 --format '{{.Id}}' | Out-Null
    if ($LASTEXITCODE) { throw 'Start Docker and pull alpine:3.22 first.' }
    $settings['COLLIVON_SANDBOX_IMAGE'] = 'alpine:3.22'
}
Write-Output "Team endpoint $address"
if ($CheckOnly) { return }
$child = [Diagnostics.Process]::Start($process)
try { $child.WaitForExit(); if ($child.ExitCode) { throw "Team exited with code $($child.ExitCode)" } }
finally { if (!$child.HasExited) { $child.Kill(); $child.WaitForExit() }; $child.Dispose() }
