# Pull only this trial's encrypted replies. No commands are sent to the lender.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [Parameter(Mandatory)][string]$ChannelDir,
    [ValidateRange(0,900)][int]$WaitSeconds=0,
    [switch]$LocalOnly
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=(Get-Item -LiteralPath $Folder).FullName
$link=Join-Path $PSScriptRoot 'Link.ps1'
$passed=@{Folder=$root;ChannelDir=$ChannelDir}
$until=[datetime]::UtcNow.AddSeconds($WaitSeconds)
$journal=Join-Path $root 'owner.log'
do{
    $offline=$LocalOnly -or @(Get-Content -LiteralPath $journal | Where-Object {$_ -cmatch '^END '}).Count -gt 0
    $rows=@(& $link @passed -Action List -IncludeCached -LocalOnly:$offline)
    $packets=@($rows | Where-Object {
        $leaf=($_ -split '\s+')[2]
        $leaf -cmatch '^JieSuan24-[A-F0-9]{20}\.(r[a-f0-9]{12}\.jlg|(cpu|cuda)\.jsb|render\.jri)$'
    })
    if($offline -and !$packets.Count){throw 'No local return packet available for review.'}
    if(@($packets|Where-Object {$_ -cmatch '\.jlg$'}).Count){
        & $link @passed -Action Logs -LocalOnly:$offline
    }
    foreach($device in 'CPU','CUDA'){
        if(@($packets | Where-Object {$_ -match ('\.'+$device+'\.jsb$')}).Count){
            & $link @passed -Action $device -LocalOnly:$offline
            & (Join-Path $PSScriptRoot 'Review.ps1') @passed -Device $device -LocalOnly
        }
    }
    if(@($packets|Where-Object {$_ -cmatch '\.render\.jri$'}).Count){
        & $link @passed -Action Render -LocalOnly:$offline
        $failure='Independent field check failed. Check NumPy, the matching log and pixels.'
        try{
            $field=@(& python -B (Join-Path $PSScriptRoot 'verify_field.py') $root 2>&1)
        }catch [System.Management.Automation.RemoteException]{throw $failure}
        if($LASTEXITCODE -ne 0 -or $field.Count -ne 1 -or ($field[0]|ConvertFrom-Json).mismatches -ne 0){
            throw $failure
        }
        $field
    }
    if($offline -or [datetime]::UtcNow.AddSeconds(5) -gt $until){break}
    Start-Sleep -Seconds 5
}while([datetime]::UtcNow -lt $until)
