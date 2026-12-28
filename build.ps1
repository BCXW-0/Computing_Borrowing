param([switch]$Test,[switch]$NoGpu,[switch]$BuildTestsOnly)
$ErrorActionPreference='Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if(-not(Test-Path -LiteralPath $compiler)){throw 'Install Windows .NET Framework 4.8 with the x64 C# compiler.'}
    [void](New-Item -ItemType Directory -Path build -Force)
    $sources=(Get-ChildItem -Path 'src' -File -Filter '*.cs').FullName
    & $compiler /nologo /codepage:65001 /optimize+ /nowarn:0649 /target:exe /out:build\MakeIcon.exe src\Design.cs tools\MakeIcon.cs
    if($LASTEXITCODE -ne 0){throw 'Icon helper build failed.'}
    & .\build\MakeIcon.exe build\JieSuan.ico
    if($LASTEXITCODE -ne 0){throw 'Icon generation failed.'}
    $argsCommon=@('/nologo','/win32icon:build\JieSuan.ico','/platform:x64','/codepage:65001','/optimize+','/reference:System.Security.dll','/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll','/resource:src\layer.ptx,layer.ptx')
    & $compiler @argsCommon /target:winexe /out:build\JieSuan.exe @sources
    if($LASTEXITCODE -ne 0){throw 'Application build failed.'}
    & $compiler /nologo /platform:x64 /codepage:65001 /optimize+ /target:exe /define:RELAY /out:build\JieSuan.Relay.exe src\Version.cs src\RelayTls.cs tools\Relay\Server.cs
    if($LASTEXITCODE -ne 0){throw 'Standalone relay build failed.'}
    if($Test -or $BuildTestsOnly){
        $checks=(Get-ChildItem -Path 'tests' -File -Filter '*.cs').FullName
        & $compiler @argsCommon /target:exe /define:LAB /main:Tests /out:build\Tests.exe @sources @checks tools\Relay\Server.cs
        if($LASTEXITCODE -ne 0){throw 'Test build failed.'}
        if($BuildTestsOnly){return}
        $t=Join-Path (Resolve-Path -LiteralPath build) ('junction-test-'+[Guid]::NewGuid().ToString('N'))
        $target=New-Item -ItemType Directory -Path (Join-Path $t 'target') -Force
        Set-Content -LiteralPath (Join-Path $target.FullName 'keep.txt') -Value 'test sentinel'
        $link=New-Item -ItemType Junction -Path (Join-Path $t 'alias') -Target $target.FullName
        $env:JS_LAB_ALIAS=$link.FullName
        if($NoGpu){& .\build\Tests.exe --cpu}else{& .\build\Tests.exe}
        if($LASTEXITCODE -ne 0){throw 'Acceptance tests failed.'}
        if((Get-Content -LiteralPath (Join-Path $target.FullName 'keep.txt')) -ne 'test sentinel'){throw 'Sentinel changed.'}
    }
}finally{
    Remove-Item Env:\JS_LAB_ALIAS -ErrorAction SilentlyContinue
    Pop-Location
}
