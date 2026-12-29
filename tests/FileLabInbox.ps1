# A verified CPU-generated image must not hide an orphaned CUDA return. No LAR or GPU calls.
param([Parameter(Mandatory)][string]$Folder)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$base=Join-Path $Folder ('inbox-test-'+[guid]::NewGuid().ToString('N'))
$case=Join-Path $base ('work\FileLab-'+[guid]::NewGuid().ToString('N').Substring(0,10))
$inbox=Join-Path $base 'Inbox'
[void][IO.Directory]::CreateDirectory($case)
[void][IO.Directory]::CreateDirectory($inbox)
$receive=Join-Path $PSScriptRoot '..\tools\FileLab\Receive-Trial.ps1'
$ledger=Join-Path $case 'transfers.jsonl'
Copy-Item -LiteralPath (Join-Path $Folder 'LocalPair.exe') -Destination $case
& (Join-Path $case 'LocalPair.exe') --replay-image | Set-Content -LiteralPath (Join-Path $case 'owner.log') -Encoding ascii
if($LASTEXITCODE -ne 0){throw 'Image fixture failed.'}
$stem=(Get-ChildItem -LiteralPath $case -File -Filter '*.jsq').BaseName
foreach($packet in Get-ChildItem -LiteralPath $case -File -Filter "$stem.*"){
    $op=if($packet.Extension -eq '.jsq'){'put'}else{'get'}
    $record=@{op=$op;file=$packet.Name;bytes=$packet.Length;ms=1;sha256=(Get-FileHash -LiteralPath $packet.FullName).Hash}
    Add-Content -LiteralPath $ledger -Value ($record|ConvertTo-Json -Compress) -Encoding ascii
}
$before=(Get-FileHash -LiteralPath $ledger).Hash
$other=Join-Path $inbox 'JieSuan24-0123456789ABCDEF0123.cuda.jsb'
[IO.File]::WriteAllBytes($other,[byte[]]::new(500))
$review=@(& $receive -Folder $case -ChannelDir $base -LocalOnly)
if(@($review -match '"mismatches":\s*0').Count -ne 1){throw 'Valid image failed.'}
$journal=Join-Path $case 'owner.log'
$plain=(Get-ChildItem -LiteralPath $case -File -Filter 'r*.jlg.txt').FullName
$raw=[IO.File]::ReadAllBytes($plain)
$receipts=[IO.File]::ReadAllText($journal)
function Assert-JieSuanBinding {
    $failed=$false
    try{$null=& $receive -Folder $case -ChannelDir $base -LocalOnly}
    catch{
        if($_.Exception.Message -notmatch 'plaintext evidence'){throw}
        $failed=$true
    }
    if(!$failed){throw 'Unbound plaintext accepted.'}
    & python -B (Join-Path $PSScriptRoot 'check_bindings.py') $case
    if($LASTEXITCODE -ne 0){throw 'Offline verification failed to detect changed evidence.'}
}
try{
    $changed=[Text.Encoding]::UTF8.GetString($raw).Replace('74C','84C')
    [IO.File]::WriteAllBytes($plain,[Text.Encoding]::UTF8.GetBytes($changed))
    Assert-JieSuanBinding
    [IO.File]::WriteAllBytes($plain,$raw)
    $line=($receipts -split '\r?\n' | Where-Object {$_ -cmatch '^BOUND r[0-9a-f]{12}\.jlg '})
    foreach($replacement in @('',($line+[Environment]::NewLine+$line),($line.Replace('request=','request=00')))){
        [IO.File]::WriteAllText($journal,$receipts.Replace($line,$replacement))
        Assert-JieSuanBinding
    }
}finally{
    [IO.File]::WriteAllText($journal,$receipts)
    [IO.File]::WriteAllBytes($plain,$raw)
}
Write-Output 'PASS PowerShell, field and offline replay reject same-size edit, missing, duplicate and mismatched binding'
$orphan=Join-Path $inbox "$stem.cuda.jsb"
[IO.File]::WriteAllBytes($orphan,[byte[]]::new(500))
$rejected=$false
try{
    $null=& $receive -Folder $case -ChannelDir $base -LocalOnly
}catch{
    if($_.Exception.Message -notmatch 'Missing or ambiguous Inbox download receipt'){throw}
    $rejected=$true
}
if(!$rejected -or (Get-FileHash -LiteralPath $ledger).Hash -cne $before -or
    (Test-Path -LiteralPath (Join-Path $case "$stem.cuda.jsb")) -or
    !(Test-Path -LiteralPath $orphan) -or !(Test-Path -LiteralPath $other)){throw 'Unsafe Inbox recovery.'}
Write-Output 'PASS 640x448 CPU fixture, verified image, orphaned same-trial CUDA rejected, unrelated trial ignored'
