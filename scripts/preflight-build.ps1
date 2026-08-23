$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
$ExpectedId = 'omcchndkaphjbidejhlgpmkofhbcfanj'

function Require([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Read([string]$Rel) { [IO.File]::ReadAllText((Join-Path $Root $Rel)) }

$manifest = (Read 'extension/manifest.json') | ConvertFrom-Json
Require ($manifest.manifest_version -eq 3) 'extension manifest_version must be 3'
Require (-not [string]::IsNullOrWhiteSpace($manifest.key)) 'extension manifest.key missing'
$der = [Convert]::FromBase64String([string]$manifest.key)
$sha = [Security.Cryptography.SHA256]::Create()
try { $digest = $sha.ComputeHash($der) } finally { $sha.Dispose() }
$chars = New-Object Text.StringBuilder
for ($i = 0; $i -lt 16; $i++) {
  [void]$chars.Append([char](97 + (($digest[$i] -shr 4) -band 15)))
  [void]$chars.Append([char](97 + ($digest[$i] -band 15)))
}
$actualId = $chars.ToString()
Require ($actualId -eq $ExpectedId) "manifest.key resolves to $actualId, expected $ExpectedId"
Require ((Read 'src/Cla.Shared/Constants.cs').Contains($ExpectedId)) 'Constants.cs extension ID mismatch'
Require ((Read 'BUILD_AND_RUN.md').Contains($ExpectedId)) 'BUILD_AND_RUN.md extension ID mismatch'
Require ((Read 'scripts/native-smoke.ps1').Contains($ExpectedId)) 'native-smoke extension ID mismatch'
Require ((Read 'scripts/native-stop-smoke.ps1').Contains($ExpectedId)) 'native-stop-smoke extension ID mismatch'
Require ((Read 'scripts/build.ps1').Contains($ExpectedId)) 'build.ps1 extension ID mismatch'

foreach ($rel in @('schemas/job-v3.schema.json','schemas/result-v3.schema.json','schemas/ledger-v1.schema.json','global.json')) {
  $null = (Read $rel) | ConvertFrom-Json
}
$jobSchema = (Read 'schemas/job-v3.schema.json') | ConvertFrom-Json
Require ($jobSchema.additionalProperties -eq $false) 'job schema must be closed'
Require ($jobSchema.properties.protocol_version.const -eq 3) 'job schema protocol must be 3'

$scanRoots = @('src','extension')
foreach ($scanRoot in $scanRoots) {
  foreach ($f in Get-ChildItem -LiteralPath (Join-Path $Root $scanRoot) -File -Recurse) {
    if ($f.Extension -notin @('.cs','.js','.mjs','.ps1','.md','.json')) { continue }
    $s = [IO.File]::ReadAllText($f.FullName)
    Require (-not $s.Contains('AGENT_INLINE')) "legacy AGENT_INLINE found in $($f.FullName)"
    Require (-not $s.Contains('<<<AGENT_JOB')) "legacy AGENT_JOB marker found in $($f.FullName)"
  }
}

Write-Host 'SOURCE PREFLIGHT PASS' -ForegroundColor Green
