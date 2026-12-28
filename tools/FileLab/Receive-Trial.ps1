# Pull only this trial's encrypted replies. No commands are sent to the lender.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [Parameter(Mandatory)][string]$ChannelDir,
    [ValidateRange(0,900)][int]$WaitSeconds=0
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=(Get-Item -LiteralPath $Folder).FullName
$link=Join-Path $PSScriptRoot 'Link.ps1'
$passed=@{Folder=$root;ChannelDir=$ChannelDir}
$until=[datetime]::UtcNow.AddSeconds($WaitSeconds)
$journal=Join-Path $root 'owner.log'
do{
    if(@(Get-Content -LiteralPath $journal | Where-Object {$_ -cmatch '^END '}).Count){
        throw 'The owner has already exited.'
    }
    $rows=@(& $link @passed -Action List)
    $pending=@($rows | Where-Object {
        $leaf=($_ -split '\s+')[2]
        $leaf -cmatch '^JieSuan24-[A-F0-9]{20}\.(r[a-f0-9]{12}\.jlg|(cpu|cuda)\.jsb|render\.jri)$' -and
            !(Test-Path -LiteralPath (Join-Path $root $leaf))
    })
    if(@($pending|Where-Object {$_ -cmatch '\.jlg$'}).Count){
        & $link @passed -Action Logs
    }
    foreach($device in 'CPU','CUDA'){
        if(@($pending | Where-Object {$_ -match ('\.'+$device+'\.jsb$')}).Count){
            & (Join-Path $PSScriptRoot 'Review.ps1') @passed -Device $device
        }
    }
    if(@($pending|Where-Object {$_ -cmatch '\.render\.jri$'}).Count){
        & $link @passed -Action Render
    }
    if([datetime]::UtcNow.AddSeconds(5) -gt $until){break}
    Start-Sleep -Seconds 5
}while([datetime]::UtcNow -lt $until)
