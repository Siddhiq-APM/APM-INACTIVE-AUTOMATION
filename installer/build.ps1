param([string]$PythonArchive = (Join-Path $env:TEMP 'apm-ia-python-3.14.3-embed-amd64.zip'))
# Fallback: reuse a copy cached under the old (APM-DIMS) name so no download happens.
$legacy = Join-Path $env:TEMP 'apm-dims-python-3.14.3-embed-amd64.zip'
if (-not (Test-Path -LiteralPath $PythonArchive) -and (Test-Path -LiteralPath $legacy)) { $PythonArchive = $legacy }
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tempBuild = Join-Path $env:TEMP ('apm-ia-build-' + [guid]::NewGuid().ToString('N'))
$desktop = Join-Path $tempBuild 'desktop'
$server = Join-Path $tempBuild 'server'
$payload = Join-Path $tempBuild 'payload'
$output = Join-Path $root 'dist'
$compiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Inno Setup 6 compiler was not found.' }
if (-not (Test-Path -LiteralPath $PythonArchive)) {
    Invoke-WebRequest -Uri 'https://www.python.org/ftp/python/3.14.3/python-3.14.3-embed-amd64.zip' -OutFile $PythonArchive
}
New-Item -ItemType Directory -Path $tempBuild,$output -Force | Out-Null
Push-Location $root
try {
    & dotnet publish ApmIa.csproj -c Release -r win-x64 --self-contained true -p:EnableDefaultContentItems=false -p:RuntimeFrameworkVersion=10.0.1 -o $server
    if ($LASTEXITCODE -ne 0) { throw 'Backend publish failed.' }
    & dotnet publish ApmIa.Desktop.csproj -c Release -r win-x64 --self-contained true -p:RuntimeFrameworkVersion=10.0.1 -o $desktop
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
    & python -B (Join-Path $PSScriptRoot 'package.py') --source $root --payload $payload --desktop $desktop --server $server --python-archive $PythonArchive
    if ($LASTEXITCODE -ne 0) { throw 'Payload preparation failed.' }
    & (Join-Path $payload 'runtime\python\python.exe') -B -c 'import playwright.async_api,openpyxl,pyee,greenlet,login_lock,ia_config'
    if ($LASTEXITCODE -ne 0) { throw 'Bundled Python verification failed.' }
    & $compiler "/DPayloadDir=$payload" "/DOutputDir=$output" (Join-Path $PSScriptRoot 'APM-IA.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    Write-Output "PAYLOAD=$payload"
    Write-Output "INSTALLER=$(Join-Path $output 'APM-Inactive-Automation-Setup.exe')"
} finally { Pop-Location }
