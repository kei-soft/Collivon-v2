param([string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'publish'))
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $PSScriptRoot 'obj/CollivonPractice'
$publish = @('-c','Release','-r','win-x64','--self-contained','true',
    '-p:PublishSingleFile=true','-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=None','-p:DebugSymbols=false')

dotnet publish "$root/Collivon.Team/Collivon.Team.csproj" @publish -p:IncludeNativeLibrariesForSelfExtract=true -o "$stage/Server"
if ($LASTEXITCODE) { throw 'Team server publish failed.' }

# The SDK extracts the bundled server alongside the WPF assemblies before startup.
dotnet publish "$root/Collivon/Collivon.csproj" @publish -p:IncludeAllContentForSelfExtract=true "-p:PracticeServer=$stage/Server/Collivon.Team.exe" -o "$stage/Client"
if ($LASTEXITCODE) { throw 'Practice app publish failed.' }

$files = @(Get-ChildItem -LiteralPath "$stage/Client" -File -Recurse)
if ($files.Count -ne 1 -or $files[0].Name -ne 'Collivon.exe') {
    throw 'Expected a single bundled practice executable.'
}
$dest = New-Item -ItemType Directory -Path $OutputDirectory -Force
Copy-Item -LiteralPath "$stage/Client/Collivon.exe" -Destination "$($dest.FullName)/Collivon-Team-Practice.exe" -Force
Copy-Item -LiteralPath "$stage/Client/Collivon.exe" -Destination "$($dest.FullName)/Collivon.exe" -Force
Copy-Item -LiteralPath "$PSScriptRoot/Collivon-Centaur.cmd","$PSScriptRoot/Collivon-Centaur.ps1","$PSScriptRoot/Setup-MinIO.ps1","$PSScriptRoot/Set-ClusterRelay.ps1","$PSScriptRoot/Set-CentaurImage.ps1","$PSScriptRoot/Centaur.Dockerfile","$PSScriptRoot/Languages.Dockerfile","$PSScriptRoot/Prepare-WebPreview.ps1","$PSScriptRoot/Prepare-Packages.ps1","$PSScriptRoot/Setup-Postgres.ps1","$PSScriptRoot/Prepare-Verification.ps1" -Destination $dest.FullName -Force
