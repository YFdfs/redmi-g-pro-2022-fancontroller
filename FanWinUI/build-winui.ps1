# Build the WinUI front-end with the VS BuildTools MSBuild (F:\VS).
# ASCII only on purpose: PS 5.1 mis-parses BOM-less UTF-8.
param(
  [string]$Configuration = 'Release',
  [string]$MSBuild = 'F:\VS\MSBuild\Current\Bin\MSBuild.exe'
)

$ErrorActionPreference = 'Stop'
$proj = 'E:\dsh\FanWinUI\FanWinUI.csproj'
$log  = 'E:\dsh\tmp\winui-build.log'

if (-not (Test-Path $MSBuild)) { Write-Host "MSBuild not found: $MSBuild"; exit 2 }

Write-Host "== build $Configuration =="
& $MSBuild $proj /p:Configuration=$Configuration /p:Platform=x64 /restore /v:m /nologo 2>&1 | Tee-Object -FilePath $log
$code = $LASTEXITCODE
Write-Host "exit=$code log=$log"
exit $code
