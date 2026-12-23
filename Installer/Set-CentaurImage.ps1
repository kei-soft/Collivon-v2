[CmdletBinding(SupportsShouldProcess)]
param([switch]$Restore)
$ErrorActionPreference='Stop'
$target='deployment/centaur-centaur-api-rs'
$old='centaur-agent:latest'
$new='collivon-centaur:0.179.0'
if($Restore){$old,$new=$new,$old}
function Invoke-CentaurKube {
    & wsl.exe -d Ubuntu --exec k3s kubectl -n centaur @args
    if($LASTEXITCODE){throw 'K3s command failed'}
}
$current=Invoke-CentaurKube get $target -o 'jsonpath={.spec.template.spec.containers[0].env[?(@.name=="SESSION_SANDBOX_IMAGE")].value}'
if($current -eq $new){return}
if($current -ne $old){throw "Unexpected existing agent image: $current"}
$images=wsl.exe -d Ubuntu -u root --exec k3s ctr images ls -q
if($images -notcontains "docker.io/library/$new"){throw "Import $new into K3s first"}
if(!$PSCmdlet.ShouldProcess($target,"Change agent image to $new and restart API")){return}
Invoke-CentaurKube set env $target "SESSION_SANDBOX_IMAGE=$new"
try { Invoke-CentaurKube rollout status $target --timeout=120s }
catch {
    Invoke-CentaurKube set env $target "SESSION_SANDBOX_IMAGE=$old"
    Invoke-CentaurKube rollout status $target --timeout=120s
    throw
}
