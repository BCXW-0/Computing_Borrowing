$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
Push-Location -LiteralPath $root
try {
    $out = Join-Path $root 'work\TwinLab'
    [void](New-Item -ItemType Directory -Force -Path $out)
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $sources = (Get-ChildItem -LiteralPath 'src',$PSScriptRoot -Filter '*.cs' -File).FullName
    & $compiler /nologo /platform:x64 /codepage:65001 /optimize+ /define:LAB /target:winexe /main:TwinLab /reference:System.Security.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /resource:src\layer.ptx,layer.ptx "/out:$out\JieSuan.exe" @sources
    if($LASTEXITCODE -ne 0){throw 'TwinLab build failed'}
    Get-FileHash -LiteralPath "$out\JieSuan.exe"
}finally{Pop-Location}
