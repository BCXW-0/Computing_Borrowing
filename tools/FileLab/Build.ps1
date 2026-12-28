$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
Push-Location -LiteralPath $root
try{
    $folder=Join-Path $root ('work\FileLab-'+[guid]::NewGuid().ToString('N').Substring(0,10))
    [void][IO.Directory]::CreateDirectory($folder)
    $compiler=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $sources=(Get-ChildItem -LiteralPath 'src',$PSScriptRoot -Filter '*.cs' -File | Where-Object Name -ne 'ComfyProbe.cs').FullName
    $flags=@('/nologo','/platform:x64','/codepage:65001','/optimize+','/define:LAB;FILELAB','/main:FileLab',
        '/reference:System.Security.dll','/reference:System.Drawing.dll','/reference:System.Windows.Forms.dll',
        '/reference:System.Web.Extensions.dll','/resource:tools\FileLab\Field.ptx,field.ptx')
    if(Test-Path -LiteralPath 'tools\FileLab\Field.sm89.cubin' -PathType Leaf){
        $flags+='/resource:tools\FileLab\Field.sm89.cubin,field.cubin'
    }
    & $compiler @flags /target:winexe "/out:$folder\Provider.exe" @sources
    if($LASTEXITCODE -ne 0){throw 'Provider build failed'}
    & $compiler @flags /target:exe "/out:$folder\Owner.exe" @sources
    if($LASTEXITCODE -ne 0){throw 'Owner build failed'}
    & "$folder\Owner.exe" --check
    if($LASTEXITCODE -ne 0){throw 'Offline round failed'}
    Write-Output $folder
}finally{Pop-Location}
