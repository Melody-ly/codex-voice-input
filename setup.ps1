# Keep this script ASCII so Windows PowerShell 5.1 can read it without a BOM.
[CmdletBinding()]
param(
    [string]$Python,
    [string]$ModelCache,
    [switch]$NoShortcut,
    [switch]$AutoSend,
    [switch]$Test
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not [Environment]::Is64BitOperatingSystem -or $env:OS -ne 'Windows_NT') {
    throw 'This build requires Windows x64.'
}
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw 'Install .NET Framework 4.8 first.' }
$exe = Join-Path $PSScriptRoot 'CodexDictation.exe'
$venv = Join-Path $PSScriptRoot '.venv'
$interpreter = Join-Path $venv 'Scripts\python.exe'
if (Get-Process -Name CodexDictation -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
    throw 'Exit the dictation overlay before updating it.'
}
function Assert-CommandSucceeded([string]$Stage) {
    if ($LASTEXITCODE -ne 0) { throw "$Stage failed (exit code $LASTEXITCODE)." }
}
$check = 'import sys; sys.exit(0 if sys.version_info[:2] == (3,12) and sys.maxsize > 2**32 else 1)'
if (-not (Test-Path -LiteralPath $interpreter)) {
    $pyArgs = @()
    if (-not $Python) {
        if (Get-Command py.exe -ErrorAction SilentlyContinue) {
            $Python = 'py.exe'
            $pyArgs = @('-3.12')
        } else { $Python = 'python.exe' }
    }
    & $Python @pyArgs -I -c $check
    Assert-CommandSucceeded 'Python check (use -Python with the full path to CPython 3.12 x64)'
    & $Python @pyArgs -I -m venv $venv
    Assert-CommandSucceeded 'Virtual environment creation'
}
& $interpreter -I -c $check
Assert-CommandSucceeded 'Python 3.12 x64 check'
& $interpreter -I -m pip --disable-pip-version-check install --only-binary=:all: --require-hashes -r (Join-Path $PSScriptRoot 'requirements.txt')
Assert-CommandSucceeded 'Python packages'
$modelArgs = @()
if ($ModelCache) { $modelArgs = @('--cache', (Resolve-Path -LiteralPath $ModelCache).Path) }
& $interpreter -I -B (Join-Path $PSScriptRoot 'setup_models.py') @modelArgs
Assert-CommandSucceeded 'Model installation'
$refs = @(
    "/reference:$framework\WPF\UIAutomationClient.dll",
    "/reference:$framework\WPF\UIAutomationTypes.dll",
    "/reference:$framework\WPF\WindowsBase.dll",
    '/reference:System.Web.Extensions.dll',
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll'
)
$sources = @((Join-Path $PSScriptRoot 'CodexDictation.cs'), (Join-Path $PSScriptRoot 'Composer.cs'))
& $csc /nologo /codepage:65001 /platform:x64 /target:winexe /optimize+ "/out:$exe" @refs @sources
Assert-CommandSucceeded 'Overlay compilation'
& $exe --check-engine | Out-Host
Assert-CommandSucceeded 'Speech engine check'
if ($Test) {
    $tester = Join-Path $PSScriptRoot 'tests\TestDraft.exe'
    & $csc /nologo /codepage:65001 /platform:x64 /target:exe /main:TestDraft "/out:$tester" @refs @sources (Join-Path $PSScriptRoot 'tests\TestDraft.cs')
    Assert-CommandSucceeded 'Test compilation'
    & $tester
    Assert-CommandSucceeded 'Draft tests'
    & $exe --check-drag | Out-Host
    Assert-CommandSucceeded 'Drag and position tests'
    & $interpreter -I -B -X utf8 (Join-Path $PSScriptRoot 'tests\test_voice_local.py')
    Assert-CommandSucceeded 'Synthetic speech tests'
}
if (-not $NoShortcut) {
    $path = Join-Path ([Environment]::GetFolderPath('Programs')) 'Codex Voice Input.lnk'
    $startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'Codex Voice Input.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($path)
    if ((Test-Path -LiteralPath $path) -and $link.TargetPath -ne $exe) {
        throw 'Start menu link belongs to another installation. Use -NoShortcut to leave it in place.'
    }
    $updateStartup = (Test-Path -LiteralPath $startup) -and (Test-Path -LiteralPath $path) -and
                     ((Get-FileHash -LiteralPath $startup).Hash -eq (Get-FileHash -LiteralPath $path).Hash)
    $link.TargetPath = $exe
    $link.WorkingDirectory = $PSScriptRoot
    $link.Arguments = ''
    $link.Description = 'Local dictation for Codex. Ctrl+Alt+M to toggle. Draft mode.'
    if ($AutoSend) {
        $link.Arguments = '--auto-send'
        $link.Description = 'Local dictation for Codex. Sends the entire draft after 2 seconds of silence.'
    }
    $link.Save()
    if ($updateStartup) { Copy-Item -LiteralPath $path -Destination $startup -Force }
    Write-Host 'Open Codex Voice Input from the Start menu.'
}
Write-Host "Built $exe"
