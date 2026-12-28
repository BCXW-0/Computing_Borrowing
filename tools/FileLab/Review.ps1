[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [Parameter(Mandatory)][string]$ChannelDir,
    [Parameter(Mandatory)][ValidateSet('CPU','CUDA')][string]$Device
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=(Get-Item -LiteralPath $Folder).FullName
$source=@(Get-ChildItem -LiteralPath $root -File -Filter 'JieSuan24-*.jsq')
if($source.Count -ne 1){throw 'A unique source packet is required.'}
$name=$source[0].BaseName
$suffix=$Device.ToLowerInvariant()
$backend=if($Device -eq 'CPU'){0}else{3}
$results=Join-Path $root ('results-'+$suffix)
$localReply=Join-Path $root "$name.$suffix.jsb"
if(-not (Test-Path -LiteralPath $localReply)){
    & (Join-Path $PSScriptRoot 'Link.ps1') -Folder $Folder -ChannelDir $ChannelDir -Action $Device
}
$sha=(Get-FileHash -LiteralPath $localReply).Hash
$pattern="^VERIFIED device=$backend batches=4 values=8192 staged=0 worker=0 peakMiB=(\d+) providerMs=(\d+) verifySaveMs=(\d+) replyBytes=(\d+) SHA256=$sha$"
$verified=$false
for($i=0;$i -lt 80;$i++){
    $lines=@(Get-Content -LiteralPath (Join-Path $root 'owner.log') | Where-Object {$_ -match $pattern})
    if($lines.Count -eq 1 -and $lines[0] -cmatch $pattern){
        $peak=[int]$Matches[1];$provider=[int]$Matches[2];$save=[int]$Matches[3];$bytes=[int]$Matches[4]
        $verified=$true;break
    }
    Start-Sleep -Milliseconds 250
}
if(-not $verified){throw 'No matching owner verification. Inspect the bounded session before trying again.'}
$records=@(Get-Content -LiteralPath (Join-Path $root 'transfers.jsonl') | ForEach-Object {$_|ConvertFrom-Json})
$up=@($records|Where-Object {$_.file -ceq "$name.jsq" -and $_.op -eq 'put'})
$down=@($records|Where-Object {$_.file -ceq "$name.$suffix.jsb" -and $_.op -eq 'get'})
if($up.Count -ne 1 -or $down.Count -ne 1 -or $down[0].sha256 -cne $sha -or $down[0].bytes -ne $bytes -or
    $up[0].sha256 -cne (Get-FileHash -LiteralPath $source[0].FullName).Hash){throw 'Transport evidence mismatch.'}
$external=@(& python (Join-Path $PSScriptRoot '..\TwinLab\verify_results.py') $results 4)
if($LASTEXITCODE -ne 0 -or $external.Count -ne 1 -or $external[0] -cnotmatch '^PASS batches=4 values=8192 max_abs_error='){throw 'Independent arithmetic check failed.'}
$external
[pscustomobject]@{
    device=$Device; requestBytes=$up[0].bytes; resultBytes=$bytes; sendMs=$up[0].ms; remoteMs=$provider
    receiveMs=$down[0].ms; verifyAndSaveMs=$save; providerPeakMiB=$peak; providerReport='worker=0 staged=0'
    activeMs=[math]::Round(($up[0].ms+$provider+$down[0].ms+$save),1)
    scope='Excludes deployment, user interaction, idle time, listing and status calls.'
} | ConvertTo-Json
