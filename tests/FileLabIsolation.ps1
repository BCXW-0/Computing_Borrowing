# Offline packet isolation with the actual Link, Review and Receive-Trial entry points.
param([Parameter(Mandatory)][string]$Folder)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$receive=Join-Path $PSScriptRoot '..\tools\FileLab\Receive-Trial.ps1'
$request=Get-ChildItem -LiteralPath $Folder -File -Filter 'JieSuan24-*.jsq'
$stem=$request.BaseName
$source=Join-Path $Folder "$stem.cpu.jsb"
$logs=@(Get-ChildItem -LiteralPath $Folder -File -Filter "$stem.r*.jlg")
$evidence=Get-Content -LiteralPath (Join-Path $Folder 'owner.log')
if($logs.Count -lt 2){throw 'Missing log fixtures.'}
function Add-TestReceipt([string]$Path,[string]$Operation){
    $item=Get-Item -LiteralPath $Path
    $entry=@{op=$Operation;file=$item.Name;bytes=$item.Length;ms=1;sha256=(Get-FileHash -LiteralPath $Path).Hash}
    Add-Content -LiteralPath $ledger -Value ($entry|ConvertTo-Json -Compress) -Encoding ascii
}
foreach($scenario in 'bad-log','busy-cpu','limit-20','limit-21','bad-request','bad-inbox'){
    $base=Join-Path $Folder ('isolate-'+[guid]::NewGuid().ToString('N'))
    $case=Join-Path $base ('work\FileLab-'+[guid]::NewGuid().ToString('N').Substring(0,10))
    $inbox=Join-Path $base 'Inbox'
    [void][IO.Directory]::CreateDirectory($case)
    [void][IO.Directory]::CreateDirectory($inbox)
    $ledger=Join-Path $case 'transfers.jsonl'
    $journal=Join-Path $case 'owner.log'
    $evidence | Set-Content -LiteralPath $journal -Encoding ascii
    Copy-Item -LiteralPath $request.FullName -Destination $case
    Add-TestReceipt $request.FullName 'put'
    Copy-Item -LiteralPath (Join-Path $Folder 'results-cpu') -Destination $case -Recurse
    $cpu=Join-Path $inbox "$stem.cpu.jsb"
    $cuda=Join-Path $inbox "$stem.cuda.jsb"
    Copy-Item -LiteralPath $source -Destination $cpu
    Add-TestReceipt $cpu 'get'
    # The synthetic CUDA envelope passes transport only. It must reach independent
    # review and be rejected for missing owner evidence, never count as a GPU run.
    [IO.File]::WriteAllBytes($cuda,[byte[]]::new(500))
    Add-TestReceipt $cuda 'get'
    $count=if($scenario -like 'limit-*'){[int]$scenario.Substring(6)}else{2}
    for($i=0;$i -lt $count;$i++){
        $sample=$logs[$i%$logs.Count]
        $suffix=$sample.Name.Substring($stem.Length+1)
        $alias='r{0:x12}.jlg' -f $i
        $sealed=Join-Path $inbox "$stem.$alias"
        Copy-Item -LiteralPath $sample.FullName -Destination $sealed
        Copy-Item -LiteralPath (Join-Path $Folder "$suffix.txt") -Destination (Join-Path $case "$alias.txt")
        # These are synthetic script-level receipts, not fresh decryptions.
        $evidence | Where-Object {$_.Contains($suffix)} | ForEach-Object {$_.Replace($suffix,$alias)} |
            Add-Content -LiteralPath $journal -Encoding ascii
        Add-TestReceipt $sealed 'get'
        if($scenario -eq 'bad-log' -and $i -eq 0){Add-Content -LiteralPath (Join-Path $case "$alias.txt") -Value 'changed'}
    }
    $hash=(Get-FileHash -LiteralPath $ledger).Hash
    $lock=$null
    if($scenario -eq 'busy-cpu'){$lock=[IO.File]::Open($cpu,'Open','Read','None')}
    if($scenario -eq 'bad-request'){Add-Content -LiteralPath (Join-Path $case $request.Name) -Value 'changed'}
    if($scenario -eq 'bad-inbox'){
        [IO.Directory]::Move($inbox,(Join-Path $base 'held'))
        [IO.File]::WriteAllText($inbox,'invalid')
    }
    $seen=@()
    $failure=$null
    try{& $receive -Folder $case -ChannelDir $base -LocalOnly | ForEach-Object {$seen+=$_}}
    catch{$failure=$_.Exception}
    finally{if($lock){$lock.Dispose()}}
    if(!$failure -or (Get-FileHash -LiteralPath $ledger).Hash -cne $hash){throw "Unsafe partial acceptance in $scenario"}
    if($scenario -in 'bad-request','bad-inbox'){
        if($failure -isnot [Security.SecurityException] -or $seen.Count -or
           @(Get-ChildItem -LiteralPath $case -Filter '*.jsb').Count){throw "Global failure not enforced in $scenario"}
        continue
    }
    if($failure.Message -notmatch 'CUDA - No matching owner verification' -or
       !(Test-Path -LiteralPath (Join-Path $case "$stem.cuda.jsb"))){throw "CUDA skipped in $scenario - $failure"}
    $cpuPass=@($seen -match '^PASS batches=4 values=8192 max_abs_error=0').Count
    if($scenario -eq 'busy-cpu'){
        if($cpuPass -or $failure.Message -notmatch 'CPU - '){throw 'Busy CPU not reported.'}
    }elseif($cpuPass -ne 1){throw "CPU skipped in $scenario - $failure"}
    $valid=@($seen -match '^Received and decrypted ').Count
    if($scenario -eq 'bad-log'){
        if($valid -ne 1 -or $failure.Message -notmatch 'Logs - ' -or
           !@($seen -match '"workerUs":\s*null').Count){throw 'Log isolation or timing failure.'}
    }elseif($scenario -eq 'limit-21'){
        if($valid -or $failure.Message -notmatch 'unavailable or ambiguous' -or
           @(Get-ChildItem -LiteralPath $case -Filter '*.jlg').Count){throw 'Log cap bypassed.'}
    }elseif($valid -ne $count){throw "Skipped valid logs in $scenario - $failure"}
}
Write-Output 'PASS mixed packets, busy CPU, rejected log, 20/21 log cap, invalid request and invalid Inbox'
