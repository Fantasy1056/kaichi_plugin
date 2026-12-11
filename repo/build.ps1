# Builds the SNAP standalone host from source.
#
#   powershell -ExecutionPolicy Bypass -File build.ps1
#
# Requirements: Windows x64 + .NET Framework 4.8 (ships with Windows 10/11).
# No .NET SDK, C++ toolchain, NuGet or network access is needed - the legacy
# C# 5 compiler that ships with the Framework is enough.
#
# ASIO support is compiled in automatically when src\Asio.cs is present.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Definition
$src = Join-Path $root 'src'
$bin = Join-Path $root 'bin'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc" }
New-Item -ItemType Directory -Force -Path $bin | Out-Null

$defineArgs = @()
$asioSources = @()
$asioFile = Join-Path $src 'Asio.cs'
$asioBackend = Join-Path $src 'AsioBackend.cs'
if ((Test-Path $asioFile) -and (Test-Path $asioBackend)) {
    $defineArgs = @('/define:HAVE_ASIO')
    $asioSources = @($asioFile, $asioBackend)
    Write-Host 'ASIO support: enabled'
} else {
    Write-Host 'ASIO support: disabled (src\Asio.cs missing)'
}

$hostSources = @(
    (Join-Path $src 'Vst3Interop.cs'),
    (Join-Path $src 'HostObjects.cs'),
    (Join-Path $src 'Vst3Host.cs'),
    (Join-Path $src 'Wasapi.cs'),
    (Join-Path $src 'AudioEngineApi.cs'),
    (Join-Path $src 'Localization.cs'),
    (Join-Path $src 'AppSettings.cs'),
    (Join-Path $src 'MainForm.cs'),
    (Join-Path $src 'AudioSettingsForm.cs'),
    (Join-Path $src 'Program.cs')
) + $asioSources

$guiOut = Join-Path $bin 'SNAP Standalone.exe'
Write-Host "building $guiOut"
& $csc /nologo /platform:x64 /optimize+ /unsafe+ /target:winexe /out:"$guiOut" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll $defineArgs $hostSources
if ($LASTEXITCODE -ne 0) { throw 'GUI build failed' }

$diagOut = Join-Path $bin 'SNAP Host Diagnostics.exe'
Write-Host "building $diagOut"
& $csc /nologo /platform:x64 /optimize+ /unsafe+ /target:exe /out:"$diagOut" `
    /r:System.dll (Join-Path $src 'Vst3Interop.cs') (Join-Path $src 'HostObjects.cs') `
    (Join-Path $src 'Vst3Host.cs') (Join-Path $src 'HostTest.cs')
if ($LASTEXITCODE -ne 0) { throw 'diagnostics build failed' }

Write-Host ''
Write-Host 'OK - outputs:'
Get-ChildItem $bin -Filter '*.exe' | ForEach-Object { Write-Host ("  {0}  ({1:N0} bytes)" -f $_.Name, $_.Length) }
