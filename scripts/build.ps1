param(
  [ValidateSet('win-x64','win-arm64')][string]$Runtime = 'win-x64',
  [switch]$FrameworkDependent
)
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
$Out = Join-Path $Root 'out'
$Package = Join-Path $Out 'ChatGPT Local Agent v3'
$PackageVersion = ((Get-Content -LiteralPath (Join-Path $Root 'extension/manifest.json') -Raw | ConvertFrom-Json).version)
$ExtensionId = 'omcchndkaphjbidejhlgpmkofhbcfanj'

Write-Host '== ChatGPT Local Agent v3 clean-room build =='
& (Join-Path $Root 'scripts/preflight-build.ps1')
$dotnet = Get-Command dotnet -ErrorAction Stop
$version = (& $dotnet.Source --version).Trim()
if ($version -ne '10.0.302') { throw "Pinned .NET SDK 10.0.302 required. Found $version" }

if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
New-Item $Package -ItemType Directory -Force | Out-Null

& dotnet build (Join-Path $Root 'tests/Cla.Tests/Cla.Tests.csproj') -c Release
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& dotnet run --project (Join-Path $Root 'tests/Cla.Tests/Cla.Tests.csproj') -c Release --no-build
if ($LASTEXITCODE) { exit $LASTEXITCODE }

if (Get-Command node -ErrorAction SilentlyContinue) {
  foreach($test in @('transport-core-tests.mjs','extension-tests.mjs','background-sim-tests.mjs','server-static.mjs')) {
    & node (Join-Path $Root "tests/$test")
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
  }
} else {
  Write-Warning 'Node not installed: extension/server JS tests skipped. Node is NOT required by the installed agent.'
}

$common = @('-c','Release','-r',$Runtime,'-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true','-p:DebugType=None','-p:DebugSymbols=false')
if ($FrameworkDependent) { $common += '--self-contained'; $common += 'false' }
else { $common += '--self-contained'; $common += 'true' }

$workerTmp = Join-Path $Out 'worker'
$superTmp = Join-Path $Out 'supervisor'
& dotnet publish (Join-Path $Root 'src/Cla.Worker/Cla.Worker.csproj') @common -o $workerTmp
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& dotnet publish (Join-Path $Root 'src/Cla.Supervisor/Cla.Supervisor.csproj') @common -o $superTmp
if ($LASTEXITCODE) { exit $LASTEXITCODE }

Copy-Item (Join-Path $workerTmp 'Cla.Worker.exe') $Package
Copy-Item (Join-Path $superTmp 'Cla.Supervisor.exe') $Package
Copy-Item (Join-Path $Root 'extension') (Join-Path $Package 'extension') -Recurse
Copy-Item (Join-Path $Root 'schemas') (Join-Path $Package 'schemas') -Recurse

$runtimeScripts = @(
  'verify-package.ps1',
  'start-installed.ps1',
  'native-smoke.ps1',
  'native-stop-smoke.ps1',
  'native-stop-process-tree-smoke.ps1',
  'native-control-race-smoke.ps1'
)
foreach($script in $runtimeScripts) {
  Copy-Item (Join-Path $Root "scripts/$script") $Package
}

Set-Content (Join-Path $Package 'VERSION.txt') "version=$PackageVersion`nprotocol=3`nextension_id=$ExtensionId" -Encoding UTF8

$hashes = Get-ChildItem $Package -File -Recurse | Sort-Object FullName | ForEach-Object {
  $h = Get-FileHash $_.FullName -Algorithm SHA256
  "{0}  {1}" -f $h.Hash.ToLowerInvariant(), ($_.FullName.Substring($Package.Length + 1).Replace('\\','/'))
}
$hashes | Set-Content (Join-Path $Package 'SHA256SUMS.txt') -Encoding ASCII

Remove-Item $workerTmp,$superTmp -Recurse -Force
Write-Host "BUILD OK: $Package"
