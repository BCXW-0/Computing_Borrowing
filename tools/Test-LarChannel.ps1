# Temporary transport adapter. Its only payload is a fresh 1 MiB synthetic file.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ChannelDir,
    [switch]$StatusOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$base=(Get-Item -LiteralPath $ChannelDir).FullName
$lar=Join-Path $base 'Lar.exe'
$send=Join-Path $base 'Outbox'
$receive=Join-Path $base 'Inbox'
foreach($path in @($base,$lar,$send,$receive)){
    $item=Get-Item -LiteralPath $path
    if($item.FullName -notmatch '^[A-Za-z]:\\' -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)){
        throw 'Use the trusted local channel directory without links.'
    }
}
function Get-JieSuanLinkDeadline {
    $lines=@(& $lar status 2>&1)
    if($LASTEXITCODE -ne 0 -or $lines.Count -ne 1 -or
        $lines[0] -cnotmatch '^OK ONLINE mTLS 1\.3 until (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)$'){
        throw 'Offline, busy or unexpected channel protocol. No retry.'
    }
    $deadline=[datetime]::ParseExact($Matches[1],'yyyy-MM-dd HH:mm:ss',[cultureinfo]::InvariantCulture)
    if($deadline -le [datetime]::Now){throw 'Channel expired.'}
    return $deadline
}
$end=Get-JieSuanLinkDeadline
if($StatusOnly){return [pscustomobject]@{Online=$true;LocalDeadline=$end}}
$leaf='JieSuan24-'+[guid]::NewGuid().ToString('N')+'.bin'
$remote='TEMP(Data transmission)\'+$leaf
$outgoing=Join-Path $send $leaf
$incoming=Join-Path $receive $leaf
$payload=[byte[]]::new(1048576)
$rng=[Security.Cryptography.RandomNumberGenerator]::Create()
try{$rng.GetBytes($payload)}finally{$rng.Dispose()}
$file=[IO.File]::Open($outgoing,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try{$file.Write($payload,0,$payload.Length);$file.Flush($true)}finally{$file.Dispose()}
$sha=[Security.Cryptography.SHA256]::Create()
try{$digest=[BitConverter]::ToString($sha.ComputeHash($payload)).Replace('-','')}finally{$sha.Dispose()}
$expected="OK $($payload.Length) bytes SHA256 $digest"
$report=[ordered]@{Started=[datetimeoffset]::Now.ToString('o');Remote=$remote;Bytes=$payload.Length;SourceSHA256=$digest}
Write-Host "Synthetic sample $leaf"
foreach($op in 'put','get'){
    if((Get-JieSuanLinkDeadline) -ne $end){throw 'Pairing changed. Check the last transfer before retrying.'}
    if($op -eq 'put'){
        $source=[IO.File]::Open($outgoing,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try{
            if((Get-FileHash -InputStream $source -Algorithm SHA256).Hash -cne $digest){throw 'Changed outgoing sample.'}
            $timer=[Diagnostics.Stopwatch]::StartNew()
            $reply=@(& $lar put $leaf $remote 2>&1)
            $timer.Stop()
        }finally{$source.Dispose()}
    }else{
        $timer=[Diagnostics.Stopwatch]::StartNew()
        $reply=@(& $lar get $remote $leaf 2>&1)
        $timer.Stop()
    }
    if($LASTEXITCODE -ne 0 -or $reply.Count -ne 1 -or $reply[0] -cne $expected){
        throw "Unconfirmed $op. Inspect the sample before retrying."
    }
    $report[$op]=[ordered]@{SHA256=$reply[0].Substring($reply[0].Length-64);Milliseconds=[math]::Round($timer.Elapsed.TotalMilliseconds,1)}
}
$report.ReadbackSHA256=(Get-FileHash -LiteralPath $incoming -Algorithm SHA256).Hash
if($report.ReadbackSHA256 -cne $digest -or (Get-Item -LiteralPath $incoming).Length -ne $payload.Length){
    throw 'Local readback failed.'
}
$folder=Join-Path (Split-Path -Parent $PSScriptRoot) 'build'
[void][IO.Directory]::CreateDirectory($folder)
$json=$report | ConvertTo-Json -Depth 3
$receipt=Join-Path $folder ($leaf+'.json')
$stream=[IO.File]::Open($receipt,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try{
    $writer=[IO.StreamWriter]::new($stream,[Text.Encoding]::UTF8)
    try{$writer.WriteLine($json)}finally{$writer.Dispose()}
}finally{$stream.Dispose()}
$json
