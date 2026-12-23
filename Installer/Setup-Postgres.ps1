$ErrorActionPreference = 'Stop'
$dir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CollivonDb'
$file = Join-Path $dir 'postgres.conf'
if (Test-Path -LiteralPath $file) {
    docker start collivon-postgres
    if ($LASTEXITCODE) { throw 'Check the existing Collivon database container.' }
    return
}
if (docker volume ls --format '{{.Name}}' | Select-String '^collivon-pg17$') { throw 'Existing volume found. Restore postgres.conf before proceeding.' }
[void][IO.Directory]::CreateDirectory($dir)
function New-DatabasePassword {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    [Convert]::ToBase64String($bytes)
}
$password = New-DatabasePassword
$env:POSTGRES_PASSWORD = New-DatabasePassword
try {
    docker run -d --name collivon-postgres --restart unless-stopped -p 127.0.0.1:55432:5432 -v collivon-pg17:/var/lib/postgresql/data -e POSTGRES_PASSWORD postgres:17-alpine
    if ($LASTEXITCODE) { throw 'PostgreSQL startup failed.' }
} finally { Remove-Item Env:POSTGRES_PASSWORD }
for ($i=0; $i -lt 45; $i++) {
    docker exec collivon-postgres pg_isready -h 127.0.0.1 -U postgres -q
    if (!$LASTEXITCODE) { break }
    Start-Sleep -Seconds 1
}
"CREATE ROLE collivon LOGIN PASSWORD '$password'; CREATE DATABASE collivon OWNER collivon;" | docker exec -i collivon-postgres psql -U postgres -v ON_ERROR_STOP=1
if ($LASTEXITCODE) { throw 'Database creation failed.' }
[IO.File]::WriteAllText($file,"Host=127.0.0.1;Port=55432;Username=collivon;Database=collivon;Password=$password;Timeout=5")
