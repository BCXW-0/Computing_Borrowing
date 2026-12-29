[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [Parameter(Mandatory)][string]$ChannelDir,
    [Parameter(Mandatory)][ValidateSet('Send','List','CPU','CUDA','Render','Logs','Finish')][string]$Action,
    [switch]$LocalOnly,
    [switch]$IncludeCached
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
function Test-JieSuanSession {
    $state=@(& $lar status 2>&1)
    if($LASTEXITCODE -ne 0 -or $state.Count -ne 1 -or $state[0] -cnotmatch '^OK ONLINE mTLS 1\.3 until (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)$'){
        throw 'Channel unavailable. Stop without retry.'
    }
    $end=[DateTime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',[Globalization.CultureInfo]::InvariantCulture)
    if($end -le [DateTime]::Now){throw 'Channel expired.'}
}
function Write-JieSuanTransfer([string]$op,[string]$leaf,[string]$file,[int]$cap){
    try{Test-JieSuanSession}
    catch{throw [Security.SecurityException]::new('Channel unavailable or expired. Stop without retry.', $_.Exception)}
    $watch=[Diagnostics.Stopwatch]::StartNew()
    if($op -eq 'put'){$response=@(& $lar put $leaf "$remote\$leaf" 2>&1)}
    else{$response=@(& $lar get "$remote\$leaf" $leaf 2>&1)}
    $watch.Stop()
    if($LASTEXITCODE -ne 0 -or $response.Count -ne 1){throw "Unconfirmed $op. Do not resend without inspection."}
    $item=Get-Item -LiteralPath $file
    if($item.Length -gt $cap -or $item.Length -le 0 -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Invalid artifact.'}
    $hash=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if($response[0] -cne "OK $($item.Length) bytes SHA256 $hash"){throw 'Unconfirmed hash or length.'}
    $record=[ordered]@{time=[datetimeoffset]::Now.ToString('o');op=$op;file=$leaf;bytes=$item.Length;ms=[math]::Round($watch.Elapsed.TotalMilliseconds,1);sha256=$hash}
    $json=$record|ConvertTo-Json -Compress
    Add-Content -LiteralPath (Join-Path $root 'transfers.jsonl') -Value $json -Encoding ascii
    $json
}
function Get-JieSuanDownloads {
    $records=Join-Path $root 'transfers.jsonl'
    if(Test-Path -LiteralPath $records){
        Get-Content -LiteralPath $records | ForEach-Object {$_ | ConvertFrom-Json} |
            Where-Object {$_.op -ceq 'get' -and $_.file -cmatch $replyPattern}
    }
}
function Confirm-JieSuanPacket($path,$receipt,$length){
    $item=Get-Item -LiteralPath $path
    if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
       $item.Length -ne $length -or $receipt.bytes -ne $length -or
       (Get-FileHash -LiteralPath $path).Hash -cne $receipt.sha256){throw 'Return packet evidence mismatch.'}
}
# Failure to establish the trial, session or directory invalidates the whole scan.
try{
    $root=(Get-Item -LiteralPath $Folder).FullName
    if($root -notmatch '\\work\\FileLab-[a-f0-9]{10}$'){throw 'Use the new FileLab build directory.'}
    $lar=Join-Path $ChannelDir 'Lar.exe'
    $remote='TEMP(Data transmission)'
    $requests=@(Get-ChildItem -LiteralPath $root -File -Filter 'JieSuan24-*.jsq')
    if($requests.Count -ne 1){throw 'Start Owner.exe --owner and wait for its request.'}
    $stem=$requests[0].BaseName
    if($LocalOnly -and $Action -in 'Send','Finish'){throw 'Local review only.'}
    if($stem -cnotmatch '^JieSuan24-[0-9A-F]{20}$' -or
        $stem -cne ('JieSuan24-'+(Get-FileHash -LiteralPath $requests[0].FullName).Hash.Substring(0,20))){throw 'Request identity mismatch.'}
    if($Action -eq 'Finish'){
        [IO.File]::Open((Join-Path $root 'finish.local'),'CreateNew','Write','None').Dispose()
        return
    }
    $entries=@()
    if(!$LocalOnly){
        Test-JieSuanSession
        $items=@(& $lar list $remote 2>&1)
        if($LASTEXITCODE -ne 0){throw 'Cannot verify remote directory.'}
        $entries=@($items|Where-Object {$_ -cmatch ('^F\s+\d+\s+'+[regex]::Escape($stem)+'\.[a-z0-9.]+$')})
    }
    $replyPattern='^'+[regex]::Escape($stem)+'\.(r[a-f0-9]{12}\.jlg|(cpu|cuda)\.jsb|render\.jri)$'
    if($LocalOnly -or $IncludeCached -or $Action -notin 'Send','List'){
        # Include saved packets and completed GETs even when the remote copy has gone.
        $cached=@{}
        $downloads=@(Get-JieSuanDownloads)
        foreach($entry in $downloads){$cached[$entry.file]=$entry.bytes}
        # A successful GET can leave only an Inbox file if the process exited before journaling.
        # Discover all matching files, including orphans. Validate each in its own action
        # before accepting it or requesting a GET, so another device can still be reviewed.
        $inbox=Join-Path $ChannelDir 'Inbox'
        if(Test-Path -LiteralPath $inbox){
            $inboxInfo=Get-Item -LiteralPath $inbox -Force
            if(!$inboxInfo.PSIsContainer -or $inboxInfo.Attributes -band [IO.FileAttributes]::ReparsePoint){
                throw 'Invalid Inbox.'
            }
            foreach($packet in Get-ChildItem -LiteralPath $inbox -File -Force -Filter "$stem.*"){
                if($packet.Name -cnotmatch $replyPattern){continue}
                $cached[$packet.Name]=$packet.Length
            }
        }
        foreach($packet in Get-ChildItem -LiteralPath $root -File -Filter "$stem.*"){
            if($packet.Name -cmatch $replyPattern){$cached[$packet.Name]=$packet.Length}
        }
        foreach($leaf in $cached.Keys){
            if(!@($entries | Where-Object {($_ -split '\s+')[2] -ceq $leaf}).Count){
                $entries+="F $($cached[$leaf]) $leaf"
            }
        }
    }
    if($Action -eq 'List'){$entries;return}
}catch{
    throw [Security.SecurityException]::new($_.Exception.Message, $_.Exception)
}
if($Action -eq 'Send'){
    if($entries.Count){throw 'A matching transfer exists. Check before retrying.'}
    foreach($ext in 'jsq','exe'){
        $leaf="$stem.$ext"
        $source=if($ext -eq 'jsq'){$requests[0].FullName}else{Join-Path $root 'Provider.exe'}
        $file=Join-Path (Join-Path $ChannelDir 'Outbox') $leaf
        [IO.File]::Copy($source,$file,$false)
        $lock=[IO.File]::Open($file,'Open','Read','Read')
        try{
            if((Get-FileHash -InputStream $lock).Hash -cne (Get-FileHash -LiteralPath $source).Hash){throw 'Changed file.'}
            Write-JieSuanTransfer 'put' $leaf $file 524288
        }finally{$lock.Dispose()}
    }
    return
}
$cap=@{CPU=40000;CUDA=40000;Render=581632;Logs=16384}[$Action]
$pattern=@{CPU='cpu\.jsb';CUDA='cuda\.jsb';Render='render\.jri';Logs='r[0-9a-f]{12}\.jlg'}[$Action]
$rows=@($entries|Where-Object {$_ -cmatch ('^F\s+\d+\s+'+[regex]::Escape($stem)+'\.'+$pattern+'$')})
if(!$rows.Count -or $rows.Count -gt 20 -or ($Action -ne 'Logs' -and $rows.Count -ne 1)){throw 'Return packet unavailable or ambiguous.'}
function Receive-JieSuanPacket([string]$row){
    $columns=$row -split '\s+'
    if([long]$columns[1] -gt $cap -or [long]$columns[1] -le 412){throw 'Unexpected length.'}
    $leaf=$columns[2]
    $dst=Join-Path $root $leaf
    $file=Join-Path (Join-Path $ChannelDir 'Inbox') $leaf
    $download=@($downloads | Where-Object {$_.file -ceq $leaf})
    $inInbox=Test-Path -LiteralPath $file
    if($inInbox){
        if($download.Count -ne 1){throw 'Missing or ambiguous Inbox download receipt. Inspect before retrying.'}
        Confirm-JieSuanPacket $file $download[0] $columns[1]
    }
    if(!$download.Count -and !(Test-Path -LiteralPath $dst) -and !$inInbox -and !$LocalOnly){
        Write-JieSuanTransfer 'get' $leaf $file $cap
        $download=@(Get-JieSuanDownloads | Where-Object {$_.file -ceq $leaf})
    }
    if($download.Count -ne 1){throw 'Missing or ambiguous download receipt. Inspect before retrying.'}
    if(!(Test-Path -LiteralPath $dst)){
        Confirm-JieSuanPacket $file $download[0] $columns[1]
        if(!(Test-Path -LiteralPath "$dst.partial")){[IO.File]::Copy($file,"$dst.partial",$false)}
        Confirm-JieSuanPacket "$dst.partial" $download[0] $columns[1]
        [IO.File]::Move("$dst.partial",$dst)
    }
    Confirm-JieSuanPacket $dst $download[0] $columns[1]
    if($Action -in 'Logs','Render'){
        $plain=if($Action -eq 'Render'){'render.u16'}else{$leaf.Substring($stem.Length+1)+'.txt'}
        $hash=(Get-FileHash -LiteralPath $dst).Hash
        $proof='^RECEIVED '+[regex]::Escape($plain)+' bytes='+$columns[1]+' SHA256='+$hash+'$'
        for($i=0;$i -lt 60;$i++){
            $lines=@(Get-Content -LiteralPath (Join-Path $root 'owner.log'))
            $ok=@($lines|Where-Object {$_ -cmatch $proof})
            if($ok.Count -or @($lines -cmatch '^END ').Count){break}
            Start-Sleep -Milliseconds 200
        }
        if($ok.Count -ne 1){throw 'Private return not confirmed by the receiver.'}
        $output=Get-Item -LiteralPath (Join-Path $root $plain)
        $size=if($Action -eq 'Render'){573440}else{[long]$columns[1]-412}
        if($output.Length -ne $size -or $output.Attributes -band [IO.FileAttributes]::ReparsePoint){
            throw 'Incomplete decrypted output.'
        }
        $purpose=$leaf.Substring($stem.Length+1)
        $bound=@($lines | Where-Object {$_.StartsWith("BOUND $purpose ",[StringComparison]::Ordinal)})
        $received=@($lines | Where-Object {$_.StartsWith("RECEIVED $plain ",[StringComparison]::Ordinal)})
        $requestHash=(Get-FileHash -LiteralPath $requests[0].FullName).Hash
        $plainHash=(Get-FileHash -LiteralPath $output.FullName).Hash
        if($received.Count -ne 1 -or $bound.Count -ne 1 -or
           $bound[0] -cne "BOUND $purpose request=$requestHash packet=$hash plain=$plainHash"){
            throw 'Missing or conflicting plaintext evidence.'
        }
        Write-Output "Received and decrypted $plain"
    }
}
$failures=@()
$duplicates=@($rows | Group-Object {($_ -split '\s+')[2]} | Where-Object {$_.Count -gt 1} | ForEach-Object {$_.Name})
foreach($row in $rows){
    $leaf=($row -split '\s+')[2]
    try{
        if($leaf -cin $duplicates){throw 'Ambiguous return packet.'}
        Receive-JieSuanPacket $row
    }catch [Security.SecurityException]{throw}
    catch{$failures+="$leaf - $($_.Exception.Message)"}
}
if($failures.Count){throw ($failures -join [Environment]::NewLine)}
