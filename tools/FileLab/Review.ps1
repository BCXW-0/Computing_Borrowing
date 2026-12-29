[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [Parameter(Mandatory)][string]$ChannelDir,
    [Parameter(Mandatory)][ValidateSet('CPU','CUDA')][string]$Device,
    [switch]$LocalOnly,
    [switch]$SkipProviderTiming
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Get-Item -LiteralPath $Folder).FullName
$source=@(Get-ChildItem -LiteralPath $root -File -Filter 'JieSuan24-*.jsq')
if($source.Count -ne 1){throw 'A unique source packet is required.'}
$name=$source[0].BaseName
if($name -cne ('JieSuan24-'+(Get-FileHash -LiteralPath $source[0].FullName).Hash.Substring(0,20))){
    throw 'Request identity mismatch.'
}
$suffix=$Device.ToLowerInvariant()
$backend=if($Device -eq 'CPU'){0}else{3}
$results=Join-Path $root ('results-'+$suffix)
$localReply=Join-Path $root "$name.$suffix.jsb"
if(-not (Test-Path -LiteralPath $localReply)){
    & (Join-Path $PSScriptRoot 'Link.ps1') -Folder $Folder -ChannelDir $ChannelDir -Action $Device -LocalOnly:$LocalOnly
}
$sha=(Get-FileHash -LiteralPath $localReply).Hash
$pattern="^VERIFIED device=$backend batches=4 values=8192 staged=0 worker=0 peakMiB=(\d+) providerMs=(\d+) verifySaveMs=(\d+) replyBytes=(\d+) SHA256=$sha$"
$verified=$false
for($i=0;$i -lt 80;$i++){
    $log=@(Get-Content -LiteralPath (Join-Path $root 'owner.log'))
    $lines=@($log | Where-Object {$_ -cmatch $pattern})
    if($lines.Count -eq 1 -and $lines[0] -cmatch $pattern){
        $peak=[int]$Matches[1];$provider=[int]$Matches[2];$save=[int]$Matches[3];$bytes=[int]$Matches[4]
        $verified=$true;break
    }
    if($lines.Count -or @($log -cmatch '^END ').Count){break}
    Start-Sleep -Milliseconds 250
}
if(-not $verified){throw 'No matching owner verification. Inspect the bounded session before trying again.'}
$records=@(Get-Content -LiteralPath (Join-Path $root 'transfers.jsonl') | ForEach-Object {$_|ConvertFrom-Json})
$up=@($records|Where-Object {$_.file -ceq "$name.jsq" -and $_.op -eq 'put'})
$down=@($records|Where-Object {$_.file -ceq "$name.$suffix.jsb" -and $_.op -eq 'get'})
if($up.Count -ne 1 -or $down.Count -ne 1 -or $down[0].sha256 -cne $sha -or $down[0].bytes -ne $bytes -or
    (Get-Item -LiteralPath $localReply).Length -ne $bytes -or $up[0].bytes -ne $source[0].Length -or
    $up[0].sha256 -cne (Get-FileHash -LiteralPath $source[0].FullName).Hash){throw 'Transport evidence mismatch.'}
$sequence=@(Get-ChildItem -LiteralPath $results -File -Filter '*.jsr' | Sort-Object Name)
if($sequence.Count -ne 4){throw 'Incomplete result sequence.'}
for($i=0;$i -lt 4;$i++){
    if($sequence[$i].Name -cne ('{0}-{1:D3}.jsr' -f $name,($i+1))){throw 'Result session mismatch.'}
}
try{
    $external=@(& python -B (Join-Path $PSScriptRoot '..\TwinLab\verify_results.py') $results 4 2>&1)
}catch [System.Management.Automation.RemoteException]{
    throw 'Independent arithmetic check failed.'
}
if($LASTEXITCODE -ne 0 -or $external.Count -ne 1 -or $external[0] -cnotmatch '^PASS batches=4 values=8192 max_abs_error='){throw 'Independent arithmetic check failed.'}
$external
$verifyUs=$null
$cost=@($log | Where-Object {$_ -cmatch "^COST SHA256=$sha verifyUs=(\d+) localMacSaved=0$"})
if($cost.Count -eq 1 -and $cost[0] -cmatch 'verifyUs=(\d+)'){$verifyUs=[long]$Matches[1]}
$queueUs=$null;$workerUs=$null;$cleanupUs=$null
$messages=@()
if(!$SkipProviderTiming){$messages=@(Get-ChildItem -LiteralPath $root -File -Filter 'r*.jlg.txt')}
if($messages.Count){
    $null=& (Join-Path $PSScriptRoot 'Link.ps1') -Folder $root -ChannelDir $ChannelDir -Action Logs -LocalOnly
    foreach($file in $messages){
        $leaf=$file.Name.Substring(0,$file.Name.Length-4)
        if(!(Test-Path -LiteralPath (Join-Path $root "$name.$leaf"))){continue}
        $text=Get-Content -LiteralPath $file.FullName -Encoding UTF8 -Raw
        if($text.Contains("SHA256=$sha") -and $text -cmatch '(?m)^COST queueUs=(\d+) workerUs=(\d+) cleanupUs=(\d+)\r?$'){
            if($null -ne $workerUs){throw 'Ambiguous provider timing.'}
            $queueUs=[long]$Matches[1];$workerUs=[long]$Matches[2];$cleanupUs=[long]$Matches[3]
        }
    }
}
[pscustomobject]@{
    queueUs=$queueUs;workerUs=$workerUs;cleanupUs=$cleanupUs;verifyUs=$verifyUs;localMacSaved=0
    device=$Device; requestBytes=$up[0].bytes; resultBytes=$bytes; sendMs=$up[0].ms; remoteMs=$provider
    receiveMs=$down[0].ms; verifyAndSaveMs=$save; providerPeakMiB=$peak; providerReport='worker=0 staged=0'
    activeMs=[math]::Round(($up[0].ms+$provider+$down[0].ms+$save),1)
    scope='Excludes deployment, user interaction, idle time, listing and status calls.'
} | ConvertTo-Json
