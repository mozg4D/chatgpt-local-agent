$ErrorActionPreference = 'Stop'
$Origin = 'chrome-extension://omcchndkaphjbidejhlgpmkofhbcfanj'
$Base = 'http://127.0.0.1:17372'
$DeliverySession = 'native-smoke-' + [guid]::NewGuid().ToString('N')

function New-Session {
  (Invoke-RestMethod -Method Post -Uri "$Base/api/v3/session" -Headers @{ Origin=$Origin } -ContentType 'application/json').token
}
function Invoke-Cla([string]$Method, [string]$Path, $Body=$null) {
  $headers = @{ 'X-CLA-Session'=$script:Token; Origin=$Origin }
  if ($null -eq $Body) { return Invoke-RestMethod -Method $Method -Uri "$Base$Path" -Headers $headers }
  return Invoke-RestMethod -Method $Method -Uri "$Base$Path" -Headers $headers -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 20 -Compress)
}

try { $health = Invoke-RestMethod "$Base/health" -TimeoutSec 2 } catch { throw "Supervisor is not running at $Base. Start Cla.Supervisor.exe first." }
if ($health.protocol -ne 3) { throw 'Unexpected supervisor protocol' }
$script:Token = New-Session
Invoke-Cla POST '/api/v3/arm' @{ armed=$true } | Out-Null

$id = ('native-smoke-' + [guid]::NewGuid().ToString('N')).ToLowerInvariant()
$jobPath = Join-Path $env:TEMP "cla-job--$id.aijob"
$target = Join-Path $env:TEMP "cla-v3-$id.txt"
$job = [ordered]@{
  protocol_version = 3
  job_id = $id
  timeout_ms = 30000
  actions = @(
    @{ id='write'; type='fs.write_text'; params=@{ path=$target; text='CLA_V3_NATIVE_SMOKE_OK'; overwrite=$true; create_parent=$true } },
    @{ id='read'; type='fs.read_text'; params=@{ path=$target; max_bytes=4096 } }
  )
  metadata = @{ title='native smoke'; destructive=$false }
}
[IO.File]::WriteAllText($jobPath, ($job | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))

$submit = Invoke-Cla POST '/api/v3/jobs/download-complete' @{ job_id=$id; download_id=0; path=$jobPath; chat_identity='native-smoke' }
if ($submit.disposition -ne 'accepted') { throw "Expected accepted, got $($submit | ConvertTo-Json -Compress)" }

$deadline = (Get-Date).AddSeconds(20)
do {
  Start-Sleep -Milliseconds 100
  $pending = @(Invoke-Cla GET '/api/v3/results/deliverable')
  $entry = $pending | Where-Object { $_.job_id -eq $id } | Select-Object -First 1
} until ($entry -or (Get-Date) -gt $deadline)
if (-not $entry) { throw 'Timed out waiting for native smoke result' }

Invoke-Cla POST "/api/v3/results/$id/claim" @{ session_id=$DeliverySession; lease_ms=30000 } | Out-Null
$result = Invoke-Cla GET "/api/v3/results/$id"
if ($result.status -ne 'COMPLETED') { throw "Smoke result status=$($result.status): $($result.error | ConvertTo-Json -Compress)" }
if ((Get-Content $target -Raw).Trim() -ne 'CLA_V3_NATIVE_SMOKE_OK') { throw 'Smoke target content mismatch' }
Invoke-Cla POST "/api/v3/results/$id/ack" @{ session_id=$DeliverySession; visible_proof=$false } | Out-Null

Remove-Item $jobPath,$target -Force -ErrorAction SilentlyContinue
Write-Host 'NATIVE SMOKE PASS' -ForegroundColor Green
Write-Host "job_id=$id"
