$ErrorActionPreference='Stop'
Push-Location -LiteralPath $PSScriptRoot
$old=$env:PIP_CONFIG_FILE,$env:NETRC
try {
    $env:PIP_CONFIG_FILE='nul'
    $env:NETRC=Join-Path $pwd.Path 'no-netrc'
    if(-not (Test-Path -LiteralPath '.venv/Scripts/python.exe')){
        py -3.12 -I -B -m venv --without-pip .venv
        if($LASTEXITCODE){throw 'venv failed'}
    }
    py -3.12 -I -B -m pip --isolated --disable-pip-version-check --python .venv install --only-binary=:all: --no-compile --index-url https://pypi.org/simple -r requirements.txt
    if($LASTEXITCODE){throw 'dependency installation failed'}
    py -3.12 -I -B -m pip --isolated --disable-pip-version-check --python .venv check
    if($LASTEXITCODE){throw 'dependency check failed'}
}finally{
    $env:PIP_CONFIG_FILE,$env:NETRC=$old
    Pop-Location
}
