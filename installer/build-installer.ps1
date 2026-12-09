param([string]$Iscc = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$Iscc) {
    $candidates = @(
      (Join-Path $root 'release\installer-tools\InnoSetup6\ISCC.exe'),
      "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
      "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $Iscc = $candidates | Where-Object {Test-Path -LiteralPath $_} | Select-Object -First 1
}
if (!$Iscc -or !(Test-Path -LiteralPath $Iscc)) { throw 'Pass the path of Inno Setup ISCC.exe with -Iscc.' }
& (Join-Path $root 'build.ps1')
$payload = (Resolve-Path (Join-Path $root 'out\win-x64')).Path
if (!(Test-Path (Join-Path $payload 'SSHDesk.exe')) -or !(Test-Path (Join-Path $payload 'Assets\SSHDesk.ico'))) {throw 'Built app or icon is missing.'}
& $Iscc "/DAppPayload=$payload" (Join-Path $PSScriptRoot 'SSHDesk.iss')
if ($LASTEXITCODE) {throw "ISCC failed with exit code $LASTEXITCODE."}
