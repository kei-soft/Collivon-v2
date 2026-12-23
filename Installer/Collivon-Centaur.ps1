param([switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
if (!$CheckOnly -and (Get-Process -Name Collivon -ErrorAction SilentlyContinue)) {
    throw '먼저 Collivon 창을 모두 닫고 다시 실행하세요.'
}
$start = New-Object System.Diagnostics.ProcessStartInfo
$start.FileName = Join-Path $env:SystemRoot 'System32\wsl.exe'
$start.Arguments = '-d Ubuntu --exec sh -c "k3s kubectl -n centaur port-forward --address 127.0.0.1 svc/centaur-centaur-api-rs :8080 & pid=$!; read stop; kill $pid 2>/dev/null; wait $pid"'
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$forward = [Diagnostics.Process]::Start($start)
try {
    Write-Host 'WSL Ubuntu의 K3s Centaur에 연결 중입니다.'
    $line = $forward.StandardOutput.ReadLineAsync()
    if (!$line.Wait(25000) -or $line.Result -notmatch '^Forwarding from 127\.0\.0\.1:(\d+) -> 8080') {
        throw 'Centaur 포트 연결 실패. WSL Ubuntu의 K3s와 Centaur 서비스 상태를 확인하세요.'
    }
    $null = $forward.StandardOutput.ReadToEndAsync()
    $env:COLLIVON_CENTAUR_URL = 'http://127.0.0.1:' + $Matches[1]
    $env:COLLIVON_CENTAUR_LOCAL = '1'
    $env:COLLIVON_CENTAUR_API_KEY = $null
    $env:COLLIVON_CENTAUR_CODEX_AUTH_FILE = $null
    if ((Invoke-RestMethod "$env:COLLIVON_CENTAUR_URL/readyz" -TimeoutSec 6).ready -ne $true) { throw 'Centaur 준비 실패' }
    Write-Host 'Centaur API 준비 완료'
    if (!$CheckOnly) {
        Write-Host '이 창을 유지하세요. 이 서버의 모든 방에서 실행 제어권자가 Centaur를 사용할 수 있습니다.'
        Write-Host '개인 Codex 로그인을 사용하면 각 Codex 실행마다 인증 정보가 로컬 K3s 샌드박스로 전달되고 저장될 수 있습니다.'
        Write-Host '신뢰하는 팀과 코드에만 허용하세요. 모델 사용량은 해당 계정에 청구될 수 있습니다.'
        if ((Read-Host '개인 로그인 사용은 YES 입력, 서버 기본 인증은 Enter') -ceq 'YES') {
            $env:COLLIVON_CENTAUR_CODEX_AUTH_FILE = (Resolve-Path -LiteralPath "$HOME\.codex\auth.json").Path
        }
        Start-Process -FilePath (Join-Path $PSScriptRoot 'Collivon.exe') -Wait
    }
}
finally {
    $forward.StandardInput.Close()
    if (!$forward.WaitForExit(4000)) { $forward.Kill() }
    $forward.Dispose()
}
