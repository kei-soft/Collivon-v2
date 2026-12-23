$ErrorActionPreference='Stop'
$root=Join-Path $env:LOCALAPPDATA 'CollivonDb\web-kit-1'
if(!(Test-Path -LiteralPath "$root\ready")){
    if(Test-Path -LiteralPath $root){throw "Incomplete web kit, check $root"}
    New-Item -ItemType Directory -Path $root | Out-Null
    Copy-Item -LiteralPath (Get-Command node.exe -CommandType Application).Source -Destination "$root\node.exe"
    '{"private":true}' | Set-Content -Encoding ascii -LiteralPath "$root\package.json"
    npm.cmd install --prefix $root --ignore-scripts --no-bin-links --no-fund --no-audit --save-exact vite@7 @vitejs/plugin-vue@6 @vitejs/plugin-react@5 react@19 react-dom@19 vue@3
    if($LASTEXITCODE){throw 'npm failed'}
    & "$root\node.exe" "$root\node_modules\vite\bin\vite.js" --version
    if($LASTEXITCODE){throw 'Vite setup failed'}
    New-Item -Path "$root\ready" -ItemType File | Out-Null
}
tar.exe -cf "$root\packages.tar" -C $root node_modules
if($LASTEXITCODE){throw 'Web kit archive failed'}
