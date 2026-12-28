[CmdletBinding()]
param([Parameter(Mandatory)][string]$ChannelDir)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$state=& (Join-Path $root 'tools\Test-LarChannel.ps1') -ChannelDir $ChannelDir -StatusOnly
if(-not $state.Online -or $state.LocalDeadline -lt (Get-Date).AddMinutes(3)){throw 'Channel expired or near expiry.'}
$output=@(& (Join-Path $PSScriptRoot 'Build.ps1'))
$folder=$output[-1]
$output
$out=Join-Path $folder 'owner.log'
$err=Join-Path $folder 'error.log'
$owner=Start-Process -FilePath (Join-Path $folder 'Owner.exe') -ArgumentList '--owner' -WindowStyle Hidden -WorkingDirectory $folder -RedirectStandardOutput $out -RedirectStandardError $err -PassThru
$ready=$false
for($i=0;$i -lt 100;$i++){
    if($owner.HasExited){throw 'Owner setup failed.'}
    if((Get-Content -LiteralPath $out -Raw) -match '^READY JieSuan24-[0-9A-F]{20} '){$ready=$true;break}
    Start-Sleep -Milliseconds 200
}
if(-not $ready){throw 'No request ready. Do not resend.'}
Get-Content -LiteralPath $out
& (Join-Path $PSScriptRoot 'Link.ps1') -Folder $folder -ChannelDir $ChannelDir -Action Send
