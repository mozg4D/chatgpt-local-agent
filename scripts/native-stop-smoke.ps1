$ErrorActionPreference = 'Stop'
$Origin = 'chrome-extension://omcchndkaphjbidejhlgpmkofhbcfanj'
$Base = 'http://127.0.0.1:17372'
$DeliverySession = 'stop-smoke-' + [guid]::NewGuid().ToString('N')
function New-Session { (Invoke-RestMethod -Method Post -Uri "$Base/api/v3/session" -Headers @{ Origin=$Origin } -ContentType 'application/json').token }
function Invoke-Cla([string]$Method, [string]$Path, $Body=$null) {
  $headers = @{ 'X-CLA-Session'=$script:Token; Origin=$Origin }
  if ($null -eq $Body) { return Invoke-RestMethod -Method $Method -Uri "$Base$Path" -Headers $headers }
  return Invoke-RestMethod -Method $Method -Uri "$Base$Path" -Headers $headers -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 20 -Compress)
}

try { Invoke-RestMethod "$Base/health" -TimeoutSec 2 | Out-Null } catch { throw 'Supervisor is not running.' }
$script:Token = New-Session
Invoke-Cla POST '/api/v3/arm' @{ armed=$true } | Out-Null
$id = ('stop-smoke-' + [guid]::NewGuid().ToString('N')).ToLowerInvariant()
$jobPath = Join-Path $env:TEMP "cla-job--$id.aijob"
$job = [ordered]@{
  protocol_version=3
  job_id=$id
  timeout_ms=60000
  actions=@(@{ id='wait'; type='core.sleep'; params=@{ milliseconds=30000 } })
  metadata=@{ title='STOP smoke'; destructive=$false }
}
[IO.File]::WriteAllText($jobPath, ($job | ConvertTo-Json -Depth 20), [Text.UTF8Encoding]::new($false))
$submit = Invoke-Cla POST '/api/v3/jobs/download-complete' @{ job_id=$id; download_id=0; path=$jobPath; chat_identity='native-stop-smoke' }
if ($submit.disposition -ne 'accepted') { throw "Expected accepted, got $($submit.disposition)" }

$deadline=(Get-Date).AddSeconds(10)
do {
  Start-Sleep -Milliseconds 100
  $s=Invoke-Cla GET '/api/v3/status'
  $running=$s.worker -and ($s.worker.jobId -eq $id)
} until ($running -or (Get-Date) -gt $deadline)
if (-not $running) { throw 'Job never reached RUNNING' }

# This endpoint disarms first and kills the worker Job Object; it does not ask the worker to stop politely.
Invoke-Cla POST '/api/v3/stop' | Out-Null
Start-Sleep -Milliseconds 500
$script:Token = New-Session
Invoke-Cla POST '/api/v3/arm' @{ armed=$true } | Out-Null
$deadline=(Get-Date).AddSeconds(10)
do {
  Start-Sleep -Milliseconds 100
  $pending=@(Invoke-Cla GET '/api/v3/results/deliverable')
  $entry=$pending | Where-Object { $_.job_id -eq $id } | Select-Object -First 1
} until ($entry -or (Get-Date) -gt $deadline)
if (-not $entry) { throw 'No recovery result after STOP/restart' }
Invoke-Cla POST "/api/v3/results/$id/claim" @{ session_id=$DeliverySession; lease_ms=30000 } | Out-Null
$result=Invoke-Cla GET "/api/v3/results/$id"
if ($result.status -ne 'INTERRUPTED') { throw "Expected INTERRUPTED, got $($result.status)" }
Invoke-Cla POST "/api/v3/results/$id/ack" @{ session_id=$DeliverySession; visible_proof=$false } | Out-Null

# Re-presenting the identical job must be duplicate and must not execute again.
$again=Invoke-Cla POST '/api/v3/jobs/download-complete' @{ job_id=$id; download_id=0; path=$jobPath; chat_identity='native-stop-smoke-replay' }
if ($again.disposition -ne 'duplicate') { throw "Expected duplicate after STOP recovery, got $($again.disposition)" }
Remove-Item $jobPath -Force -ErrorAction SilentlyContinue
Write-Host 'NATIVE STOP/RECOVERY SMOKE PASS' -ForegroundColor Green
Write-Host "job_id=$id"
