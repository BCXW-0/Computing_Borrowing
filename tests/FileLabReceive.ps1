# Offline replay using copies of the local two-process trial. No Lar.exe or external endpoint.
param([Parameter(Mandatory)][string]$Folder)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$receive=Join-Path $PSScriptRoot '..\tools\FileLab\Receive-Trial.ps1'
$base=Join-Path $Folder 'replay'
$case=Join-Path $base ('work\FileLab-'+[guid]::NewGuid().ToString('N').Substring(0,10))
$inbox=Join-Path $base 'Inbox'
[void][IO.Directory]::CreateDirectory($case)
[void][IO.Directory]::CreateDirectory($inbox)
$journal=Join-Path $case 'owner.log'
$ledger=Join-Path $case 'transfers.jsonl'
$log=@(Get-Content -LiteralPath (Join-Path $Folder 'owner.log'))
$request=Get-ChildItem -LiteralPath $Folder -Filter 'JieSuan24-*.jsq' -File
$stem=$request.BaseName
$packet=Get-Item -LiteralPath (Join-Path $Folder "$stem.cpu.jsb")
$logs=@(Get-ChildItem -LiteralPath $Folder -Filter "$stem.r*.jlg" -File)
if(!$logs.Count){throw 'Missing local log fixtures.'}
Copy-Item -LiteralPath (Join-Path $Folder 'results-cpu') -Destination $case -Recurse
foreach($file in (@($request,$packet)+$logs)){
    $op=if($file.Extension -eq '.jsq'){'put'}else{'get'}
    $target=if($file.Extension -eq '.jsb'){$inbox}else{$case}
    Copy-Item -LiteralPath $file.FullName -Destination $target
    if($file.Extension -eq '.jlg'){
        Copy-Item -LiteralPath (Join-Path $Folder ($file.Name.Substring($stem.Length+1)+'.txt')) -Destination $case
    }
    $entry=@{op=$op;file=$file.Name;bytes=$file.Length;ms=1;sha256=(Get-FileHash -LiteralPath $file.FullName).Hash}
    Add-Content -LiteralPath $ledger -Value ($entry|ConvertTo-Json -Compress) -Encoding ascii
}
$before=(Get-FileHash -LiteralPath $ledger).Hash
function Assert-JieSuanReplayFailure([string]$Expected){
    try{
        $null=& $receive -Folder $case -ChannelDir $base 2>$null
    }catch{
        if($_.Exception.Message -match $Expected){return}
        throw
    }
    throw "Accepted invalid replay ($Expected)."
}
$log -cnotmatch '^RECEIVED ' | Set-Content -LiteralPath $journal -Encoding ascii
Assert-JieSuanReplayFailure 'not confirmed'
$log -cnotmatch '^VERIFIED ' | Set-Content -LiteralPath $journal -Encoding ascii
Assert-JieSuanReplayFailure 'No matching owner verification'
if(!(Test-Path -LiteralPath (Join-Path $case $packet.Name))){throw 'Inbox packet was not recovered.'}
$log | Set-Content -LiteralPath $journal -Encoding ascii
$result=Join-Path $case "results-cpu\$stem-001.jsr"
$original=[IO.File]::ReadAllBytes($result)
[IO.File]::WriteAllBytes($result,[byte[]]::new($original.Length))
Assert-JieSuanReplayFailure 'Independent arithmetic check failed'
[IO.File]::WriteAllBytes($result,$original)
foreach($localOnly in $true,$false){
    $review=@(& $receive -Folder $case -ChannelDir $base -LocalOnly:$localOnly)
    if(@($review -cmatch '^PASS batches=4 values=8192 max_abs_error=0').Count -ne 1 -or
       @($review -cmatch '^Received and decrypted ').Count -ne $logs.Count){throw 'Incomplete replay.'}
}
if((Get-FileHash -LiteralPath $ledger).Hash -cne $before){throw 'Unexpected transfer on replay.'}
$changed=Join-Path $case $packet.Name
[IO.File]::WriteAllBytes($changed,[byte[]]::new($packet.Length))
Assert-JieSuanReplayFailure 'Return packet evidence mismatch'
Write-Output 'PASS local Inbox recovery, missing RECEIVED/VERIFIED, independent recomputation, repeat review, changed packet'
