$ErrorActionPreference='Stop'
$root=$PSScriptRoot
$dotnet=Join-Path $root '.sdk\dotnet.exe'
if(-not(Test-Path -LiteralPath $dotnet)){$dotnet='dotnet'}
Push-Location -LiteralPath $root
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    & $dotnet publish SSHDesk.csproj -c Release -r win-x64 --self-contained true -o (Join-Path $root 'out\win-x64')
    if($LASTEXITCODE -ne 0){throw 'Windows 构建失败。'}
} finally {Pop-Location}