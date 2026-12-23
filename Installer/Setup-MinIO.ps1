$ErrorActionPreference='Stop'
$dir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CollivonDb'
[void][IO.Directory]::CreateDirectory($dir)
$file = Join-Path $dir 'minio.conf'
if(Test-Path -LiteralPath $file) {
    docker start collivon-minio
    if($LASTEXITCODE){throw 'Check existing Collivon MinIO container'}
} else {
    if(docker volume ls --format '{{.Name}}' | Select-String '^collivon-objects$'){throw 'Restore minio.conf for the existing volume'}
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $secret = [Convert]::ToBase64String($bytes)
    $previous=$env:MINIO_ROOT_PASSWORD
    try {
        $env:MINIO_ROOT_PASSWORD=$secret
        docker run -d --name collivon-minio --restart unless-stopped -p 127.0.0.1:59000:9000 -v collivon-objects:/data -e MINIO_ROOT_USER=collivon -e MINIO_ROOT_PASSWORD quay.io/minio/minio:RELEASE.2025-04-22T22-12-26Z server /data
        if($LASTEXITCODE){throw 'MinIO start failed'}
        [IO.File]::WriteAllText($file,$secret)
    } finally { $env:MINIO_ROOT_PASSWORD=$previous }
}
