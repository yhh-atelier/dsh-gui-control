# build.ps1 - compile gui-helper.exe and gui-overlay.exe with the built-in .NET Framework 4.x compiler.
$ErrorActionPreference = 'Stop'

$here = Split-Path -Parent $MyInvocation.MyCommand.Path

$candidates = @(
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe',
    'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
)

$csc = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $csc) {
    throw 'Could not find .NET Framework 4.x csc.exe (expected under C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe).'
}

$refs = @('/r:System.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll')

$helperSrc = Join-Path $here 'gui-helper.cs'
$helperOut = Join-Path $here 'gui-helper.exe'
$overlaySrc = Join-Path $here 'overlay.cs'
$overlayOut = Join-Path $here 'gui-overlay.exe'

Write-Host "Using compiler: $csc"

& $csc /nologo /target:exe /optimize+ "/out:$helperOut" @refs $helperSrc
if ($LASTEXITCODE -ne 0) { throw "Failed to compile gui-helper.cs (exit code $LASTEXITCODE)" }

& $csc /nologo /target:exe /optimize+ "/out:$overlayOut" @refs $overlaySrc
if ($LASTEXITCODE -ne 0) { throw "Failed to compile overlay.cs (exit code $LASTEXITCODE)" }

Write-Host "Built: $helperOut"
Write-Host "Built: $overlayOut"
