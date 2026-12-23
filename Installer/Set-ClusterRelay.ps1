[CmdletBinding(SupportsShouldProcess)]
param([switch]$Restore)
$ErrorActionPreference='Stop'
$from='http://172.27.48.1:3001'
$to='http://10.42.0.1:53001'
if ($Restore) { $from,$to=$to,$from }
$targets=@('daemonset/centaur-centaur-node-sync','deployment/centaur-centaur-api-rs')
$flag=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CollivonDb/cluster-relay.enabled'
if (!(Test-Path (Join-Path (Split-Path $flag) 'minio.conf'))) { throw 'Run Setup-MinIO.ps1 first' }
function Invoke-ClusterCommand {
    & wsl.exe -d Ubuntu --exec k3s kubectl -n centaur @args
    if($LASTEXITCODE){throw 'K3s command failed'}
}
foreach($target in $targets){
    $obj=Invoke-ClusterCommand get $target -o json | ConvertFrom-Json
    $current=($obj.spec.template.spec.containers[0].env | Where-Object name -eq 'ATRIUM_BASE_URL').value
    if($current -ne $from){throw "Unexpected Surface endpoint on $target"}
}
if(!$PSCmdlet.ShouldProcess('centaur API and Node Sync',"Change Surface URL to $to and restart")){return}
$changed=@()
try {
    foreach($target in $targets){
        Invoke-ClusterCommand set env $target "ATRIUM_BASE_URL=$to"
        $changed+=$target
        Invoke-ClusterCommand rollout status $target --timeout=120s
    }
    if($Restore){if(Test-Path -LiteralPath $flag){Remove-Item -LiteralPath $flag}}
    else{[IO.File]::WriteAllText($flag,$to)}
} catch {
    foreach($target in $changed){Invoke-ClusterCommand set env $target "ATRIUM_BASE_URL=$from"}
    throw
}
