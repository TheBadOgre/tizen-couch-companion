<#
.SYNOPSIS
    Runs the tests: the helper's (compiled with src\Helper into build\HelperTests.exe) and the
    PowerShell core's. Exit code 0 = all passed.
.PARAMETER Live
    Also run the helper's read-only checks against the installed config and the TV (it must be on):
    power state, input, apps, one TLS connection. Nothing is switched.
#>
[CmdletBinding()]
param([switch]$Live)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csc = @("$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe", "$env:windir\Microsoft.NET\Framework\v4.0.30319\csc.exe") |
       Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $csc) { throw 'C# compiler not found (.NET Framework 4.x is missing)' }
New-Item -ItemType Directory -Force (Join-Path $root 'build') | Out-Null
$exe = Join-Path $root 'build\HelperTests.exe'
$failed = 0

Write-Host '== helper' -ForegroundColor Cyan
& $csc /nologo /target:exe /warn:4 /main:Program.Tests "/out:$exe" (Join-Path $root 'src\Helper\*.cs') (Join-Path $PSScriptRoot 'HelperTests.cs')
if ($LASTEXITCODE -ne 0) { throw 'helper tests did not build' }
& $exe $(if ($Live) { '--live' })
if ($LASTEXITCODE -ne 0) { $failed++ }

Write-Host '== PowerShell core' -ForegroundColor Cyan
& (Join-Path $PSHOME 'powershell.exe') -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'CoreTests.ps1')
if ($LASTEXITCODE -ne 0) { $failed++ }

if ($failed) { Write-Host "`n$failed test set(s) FAILED" -ForegroundColor Red; exit 1 }
Write-Host "`nall test sets passed" -ForegroundColor Green
exit 0
