$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
$previous = @($env:TEMP, $env:TMP, $env:PIP_CONFIG_FILE, $env:NETRC)
try {
    $env:TEMP = $env:TMP = (New-Item -Type Directory -Force -Path '.tmp').FullName
    $env:PIP_CONFIG_FILE = 'nul'
    $env:NETRC = Join-Path $env:TEMP 'no-netrc'
    if (-not (Test-Path -LiteralPath '.venv/Scripts/python.exe')) {
        py -3.12 -I -B -m venv --without-pip .venv
        if ($LASTEXITCODE) { throw 'venv failed' }
    }
    py -3.12 -B -I -m pip --isolated --disable-pip-version-check --no-cache-dir --python .venv install --no-compile --only-binary=:all: --index-url https://pypi.org/simple -r requirements.txt
    if ($LASTEXITCODE) { throw 'Dependency installation failed' }
} finally {
    $env:TEMP, $env:TMP, $env:PIP_CONFIG_FILE, $env:NETRC = $previous
    Pop-Location
}
