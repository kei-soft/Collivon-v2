param(
    [string[]]$NuGet=@('Newtonsoft.Json@13.0.3'),
    [string[]]$Npm=@('dayjs@1.11.13'),
    [string[]]$Pip=@('packaging@25.0')
)
$ErrorActionPreference='Stop'
foreach($spec in ($NuGet+$Npm+$Pip)) {
    if($spec -cnotmatch '\A(?:@[a-z0-9_-]+/)?[A-Za-z0-9][A-Za-z0-9_.-]*@[0-9]+(?:\.[0-9]+){1,3}(?:-[A-Za-z0-9.-]+)?\z'){throw "Use name@version"}
}
function Build-CollivonCache([string]$name,[string]$recipe) {
    $recipe | docker build --pull=false -t "collivon-cache-${name}:1" -
    if($LASTEXITCODE){throw "Package cache build failed for $name"}
}
if($NuGet.Count) {
    $items=foreach($spec in $NuGet){
        $id,$version=$spec.Split('@')
        if(!$id){throw 'NuGet package ID required'}
        "<PackageReference Include='$id' Version='$version' />"
    }
    Build-CollivonCache dotnet @"
FROM collivon-wpf-check:10
RUN echo "<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>$items</ItemGroup></Project>" >/tmp/cache.csproj && dotnet restore /tmp/cache.csproj --packages /packages -p:NuGetAudit=false
ENV NUGET_PACKAGES=/packages
"@
}
if($Npm.Count) {
    Build-CollivonCache node @"
FROM node:22-alpine
RUN npm install --prefix /opt/cache --ignore-scripts --no-fund --no-audit --save-exact $Npm
"@
}
if($Pip.Count) {
    $pinned=$Pip -replace '@','=='
    Build-CollivonCache python @"
FROM python:3.13-alpine
RUN pip download --only-binary=:all: --disable-pip-version-check --dest /wheels $pinned
"@
}
