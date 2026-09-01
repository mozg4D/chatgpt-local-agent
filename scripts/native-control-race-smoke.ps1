param([int]$Iterations = 20)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$Origin = 'chrome-extension://omcchndkaphjbidejhlgpmkofhbcfanj'
$Base = 'http://127.0.0.1:17372'

function New-Session {
  (Invoke-RestMethod -Method Post -Uri "$Base/api/v3/session" -Headers @{ Origin=$Origin } -ContentType 'application/json').token
}
function New-JsonRequest([string]$Path,[string]$Token,[string]$Json='') {
  $r=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post,"$Base$Path")
  $r.Headers.TryAddWithoutValidation('Origin',$Origin)|Out-Null
  $r.Headers.TryAddWithoutValidation('X-CLA-Session',$Token)|Out-Null
  if($Json){$r.Content=[Net.Http.StringContent]::new($Json,[Text.Encoding]::UTF8,'application/json')}
  return $r
}

try { Invoke-RestMethod "$Base/health" -TimeoutSec 2 | Out-Null } catch { throw 'Supervisor is not running.' }
$token=New-Session
$client=[Net.Http.HttpClient]::new()
try {
  for($i=1;$i -le $Iterations;$i++){
    $armReq=New-JsonRequest '/api/v3/arm' $token '{"armed":true}'
    $armTask=$client.SendAsync($armReq)
    Start-Sleep -Milliseconds (Get-Random -Minimum 0 -Maximum 30)
    $stopReq=New-JsonRequest '/api/v3/stop' $token
    $stopResp=$client.SendAsync($stopReq).GetAwaiter().GetResult()
    try{$null=$armTask.GetAwaiter().GetResult()}catch{}
    $armReq.Dispose();$stopReq.Dispose();$stopResp.Dispose()
    Start-Sleep -Milliseconds 100
    $h=Invoke-RestMethod "$Base/health" -TimeoutSec 2
    if($h.armed -or $h.worker){throw "Iteration ${i}: STOP lost race (armed=$($h.armed), worker=$($h.worker))"}
  }
  Write-Host "NATIVE ARM/STOP RACE PASS ($Iterations iterations)" -ForegroundColor Green
} finally {
  $client.Dispose()
  try {
    $token=New-Session
    Invoke-RestMethod -Method Post -Uri "$Base/api/v3/stop" -Headers @{Origin=$Origin;'X-CLA-Session'=$token} | Out-Null
  } catch {}
}
