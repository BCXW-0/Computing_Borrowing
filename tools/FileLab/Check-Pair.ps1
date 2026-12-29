param([switch]$LocalCuda,[switch]$ImageReplay)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
Push-Location -LiteralPath $root
try{
    $output=@(& (Join-Path $PSScriptRoot 'Build.ps1'))
    $folder=$output[-1]
    $output
    $compiler=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $sources=(Get-ChildItem -LiteralPath 'src',$PSScriptRoot -Filter '*.cs' -File).FullName
    $flags=@('/nologo','/platform:x64','/codepage:65001','/optimize+','/define:LAB;FILELAB;LOCAL_FILE_CHECK','/main:LocalPair',
        '/reference:System.Security.dll','/reference:System.Drawing.dll','/reference:System.Windows.Forms.dll',
        '/reference:System.Web.Extensions.dll','/resource:tools\FileLab\Field.ptx,field.ptx')
    if(Test-Path -LiteralPath 'tools\FileLab\Field.sm89.cubin' -PathType Leaf){
        $flags+='/resource:tools\FileLab\Field.sm89.cubin,field.cubin'
    }
    & $compiler @flags /target:exe "/out:$folder\LocalPair.exe" @sources 'tests\FileLabPair.cs' 'tests\FileLabRegression.cs'
    if($LASTEXITCODE -ne 0){throw 'Local pair build failed.'}
    if($LocalCuda){& "$folder\LocalPair.exe" --local-cuda}else{& "$folder\LocalPair.exe"}
    if($LASTEXITCODE -ne 0){throw 'Local pair check failed.'}
    & python .\tools\TwinLab\verify_results.py "$folder\results-cpu" 4
    if($LASTEXITCODE -ne 0){throw 'Independent output check failed.'}
    & .\tests\FileLabReceive.ps1 -Folder $folder
    & .\tests\FileLabIsolation.ps1 -Folder $folder
    $fixture=Join-Path $folder 'regression'
    [void][IO.Directory]::CreateDirectory($fixture)
    Copy-Item -LiteralPath "$folder\LocalPair.exe" -Destination $fixture
    & "$fixture\LocalPair.exe" --regression
    if($LASTEXITCODE -ne 0){throw 'FileLab regression failed.'}
    if($ImageReplay){& .\tests\FileLabInbox.ps1 -Folder $folder}
    if($LocalCuda){
        & python .\tools\TwinLab\verify_results.py "$folder\results-cuda" 4
        if($LASTEXITCODE -ne 0){throw 'Local CUDA verification failed.'}
        & python -B .\tools\FileLab\verify_field.py $folder
        if($LASTEXITCODE -ne 0){throw 'Local field verification failed.'}
    }
}finally{Pop-Location}
