# Repeat only the return path of a verified result. Never start a job or write on the provider.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [Parameter(Mandatory)][string]$ChannelDir,
    [ValidateSet('CPU','CUDA','Render')][string]$Device='CPU',
    [ValidateRange(1,5)][int]$Count=3
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=(Get-Item -LiteralPath $Folder).FullName
$lar=Join-Path $ChannelDir 'Lar.exe'
$requests=@(Get-ChildItem -LiteralPath $root -File -Filter 'JieSuan24-*.jsq')
if($requests.Count -ne 1){throw 'Expected exactly one request.'}
$stem='JieSuan24-'+(Get-FileHash -LiteralPath $requests[0].FullName).Hash.Substring(0,20)
if($requests[0].BaseName -cne $stem){throw 'Request identity mismatch.'}
$render=$Device -eq 'Render'
if($render){
    $null=& (Join-Path $PSScriptRoot 'Link.ps1') -Folder $root -ChannelDir $ChannelDir -Action Render -LocalOnly
}
$extension=if($render){'jri'}else{'jsb'}
$leaf="$stem.$($Device.ToLowerInvariant()).$extension"
$received=@(Get-Content -LiteralPath (Join-Path $root 'transfers.jsonl') | ForEach-Object {$_|ConvertFrom-Json} |
    Where-Object {$_.op -ceq 'get' -and $_.file -ceq $leaf})
if($received.Count -ne 1){throw 'Expected one completed transfer.'}
$entry=$received[0]
$cap=if($render){581632}else{40000}
$original=Get-Item -LiteralPath (Join-Path $root $leaf)
if($entry.bytes -le 412 -or $entry.bytes -gt $cap -or $entry.sha256 -cnotmatch '^[A-F0-9]{64}$' -or
    $original.Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $original.FullName).Hash -cne $entry.sha256){throw 'Invalid record.'}
$backend=if($Device -eq 'CUDA'){3}else{0}
$expected=if($render){'^RECEIVED render\.u16 bytes='+$entry.bytes+' SHA256='+$entry.sha256+'$'}
    else{'^VERIFIED device='+$backend+' batches=4 values=8192 staged=0 worker=0 .+ replyBytes='+$entry.bytes+' SHA256='+$entry.sha256+'$'}
$proof=@(Get-Content -LiteralPath (Join-Path $root 'owner.log') | Where-Object {$_ -cmatch $expected})
if($proof.Count -ne 1){throw 'Owner verification missing.'}
$run=[guid]::NewGuid().ToString('N').Substring(0,12)
$samples=foreach($i in 1..$Count){
    $newName="JS24-read-$run-$i.$extension"
    $target=Join-Path (Join-Path $ChannelDir 'Inbox') $newName
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $state=@(& $lar status 2>&1)
    $timer.Stop()
    if($LASTEXITCODE -ne 0 -or $state.Count -ne 1 -or $state[0] -cnotmatch '^OK ONLINE mTLS 1\.3 until (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)$' -or
       [DateTime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',[cultureinfo]::InvariantCulture) -le [DateTime]::Now){throw 'Channel unavailable.'}
    $ping=$timer.Elapsed.TotalMilliseconds
    $timer.Restart()
    $response=@(& $lar get ("TEMP(Data transmission)\"+$entry.file) $newName 2>&1)
    $timer.Stop()
    if($LASTEXITCODE -ne 0 -or $response.Count -ne 1 -or $response[0] -cne "OK $($entry.bytes) bytes SHA256 $($entry.sha256)" -or
       (Get-FileHash -LiteralPath $target).Hash -cne $entry.sha256 -or (Get-Item -LiteralPath $target).Length -ne $entry.bytes){
       throw 'Unexpected transfer. Measurements stopped.'
    }
    [pscustomobject]@{received=[datetimeoffset]::Now.ToString('o');localFile=$newName;statusMs=[math]::Round($ping,1)
        getMs=[math]::Round($timer.Elapsed.TotalMilliseconds,1);bytes=$entry.bytes;sha256=$entry.sha256}
    if($i -lt $Count){Start-Sleep -Milliseconds 800}
}
$samples|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $root ("return-$run.json")) -Encoding utf8
$samples|Select-Object received,bytes,statusMs,getMs
