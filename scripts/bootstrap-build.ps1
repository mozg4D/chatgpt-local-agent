param([ValidateSet('win-x64','win-arm64')][string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot

$RequiredSdk = '10.0.302'

function Has-RequiredSdk([string]$dotnetPath) {
  if (-not (Test-Path $dotnetPath)) { return $false }
  try {
    $lines = & $dotnetPath --list-sdks 2>$null
    foreach ($line in $lines) {
      if ($line -match ('^' + [regex]::Escape($RequiredSdk) + '\s+\[')) { return $true }
    }
  } catch { }
  return $false
}

function Find-DotNetRequired {
  $candidates = @()
  $local = Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe'
  if (Test-Path $local) { $candidates += $local }
  $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
  if ($cmd) { $candidates += $cmd.Source }
  foreach ($candidate in ($candidates | Select-Object -Unique)) {
    if (Has-RequiredSdk $candidate) { return $candidate }
  }
  return $null
}

$dotnet = Find-DotNetRequired
if (-not $dotnet) {
  $installDir = Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet'
  $installer = Join-Path $env:TEMP 'cla-dotnet-install.ps1'
  Write-Host "Pinned .NET SDK $RequiredSdk not found. Installing per-user (no UAC)..."
  Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer -UseBasicParsing
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -Version $RequiredSdk -InstallDir $installDir -NoPath
  if ($LASTEXITCODE) { throw "dotnet-install failed with exit code $LASTEXITCODE" }
  $env:DOTNET_ROOT = $installDir
  $env:PATH = "$installDir;$env:PATH"
  $dotnet = Find-DotNetRequired
  if (-not $dotnet) { throw "SDK $RequiredSdk installation completed but the pinned SDK was not found." }
}

$dotnetDir = Split-Path -Parent $dotnet
$env:DOTNET_ROOT = $dotnetDir
$env:PATH = "$dotnetDir;$env:PATH"
Write-Host "Using pinned SDK $RequiredSdk via $dotnet"
& (Join-Path $PSScriptRoot 'build.ps1') -Runtime $Runtime
exit $LASTEXITCODE
