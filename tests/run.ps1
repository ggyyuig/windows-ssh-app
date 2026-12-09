$ErrorActionPreference='Stop'
$here=(Get-Location).Path
$dotnet=Join-Path $here '.sdk\dotnet.exe'
if(-not(Test-Path -LiteralPath $dotnet)){$dotnet='dotnet'}
$check=Join-Path $here 'tests\obj\fixture'
New-Item -ItemType Directory -Path $check -Force|Out-Null
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_CLI_HOME=Join-Path $here '.sdk\home'
$env:NUGET_PACKAGES=Join-Path $here '.sdk\packages'
& $dotnet build tests\BackendTests.csproj --nologo -v minimal
if($LASTEXITCODE -ne 0){exit $LASTEXITCODE}
$python=(Get-Command python.exe).Source
$stdout=Join-Path $check 'port.txt';$stderr=Join-Path $check 'errors.txt';$key=Join-Path $check 'key'
$proc=Start-Process -FilePath $python -ArgumentList @('-u','tests\ssh_fixture.py',('"' + $key + '"')) -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
try {
  $port=$null
  for($i=0;$i -lt 80;$i++){
    if($proc.HasExited){Get-Content -LiteralPath $stderr;throw 'Fixture quit'}
    $port=Get-Content -LiteralPath $stdout -ErrorAction SilentlyContinue|Select-Object -First 1
    if($port -match '^\d+$'){break}
    Start-Sleep -Milliseconds 100
  }
  if($port -notmatch '^\d+$'){throw 'Fixture startup timed out'}
  & $dotnet tests\bin\Debug\net8.0\BackendTests.dll $port $key
  if($LASTEXITCODE -ne 0){Get-Content -LiteralPath $stderr;exit $LASTEXITCODE}
} finally {
  if(-not $proc.HasExited){Stop-Process -Id $proc.Id}
  if(Test-Path -LiteralPath $key){Remove-Item -LiteralPath $key}
}