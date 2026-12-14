$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "64-bit .NET Framework C# compiler not found at $csc"
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$outExe     = Join-Path $dist "XiaomiDimming.exe"
$cliExe     = Join-Path $dist "XiaomiDimmingCli.exe"
$testExe    = Join-Path $dist "SelfTests.exe"
$cliFakeExe = Join-Path $dist "XiaomiDimmingCli_SelfTest.exe"
$manifest   = Join-Path $root "src\app.manifest"

Write-Host "Building XiaomiDimming.exe (x64 winexe, /warn:4 /warnaserror)..."
& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /warnaserror `
    /win32manifest:"$manifest" `
    /out:"$outExe" `
    /reference:System.Windows.Forms.dll `
    /reference:System.Drawing.dll `
    "$root\src\AssemblyInfo.cs" `
    "$root\src\AppSettings.cs" `
    "$root\src\Protocol.cs" `
    "$root\src\DiagnosticsLog.cs" `
    "$root\src\MonitorBackend.cs" `
    "$root\src\CliRunner.cs" `
    "$root\src\ThemeAndControls.cs" `
    "$root\src\Program.cs"

if ($LASTEXITCODE -ne 0) { throw "Tray app build failed with exit code $LASTEXITCODE" }

Write-Host "Building XiaomiDimmingCli.exe (x64 console exe, /warn:4 /warnaserror)..."
& $csc /nologo /target:exe /platform:x64 /optimize+ /warn:4 /warnaserror `
    /win32manifest:"$manifest" `
    /out:"$cliExe" `
    "$root\src\AssemblyInfo.cs" `
    "$root\src\AppSettings.cs" `
    "$root\src\Protocol.cs" `
    "$root\src\DiagnosticsLog.cs" `
    "$root\src\MonitorBackend.cs" `
    "$root\src\CliRunner.cs" `
    "$root\src\CliMain.cs"

if ($LASTEXITCODE -ne 0) { throw "CLI build failed with exit code $LASTEXITCODE" }

Write-Host "Building SelfTests.exe (x64, /define:SELFTEST /warn:4 /warnaserror)..."
& $csc /nologo /target:exe /platform:x64 /optimize+ /warn:4 /warnaserror /define:SELFTEST `
    /out:"$testExe" `
    "$root\src\AppSettings.cs" `
    "$root\src\Protocol.cs" `
    "$root\src\DiagnosticsLog.cs" `
    "$root\src\MonitorBackend.cs" `
    "$root\src\CliRunner.cs" `
    "$root\tests\FakeMonitor.cs" `
    "$root\tests\SelfTests.cs"

if ($LASTEXITCODE -ne 0) { throw "SelfTests build failed with exit code $LASTEXITCODE" }

Write-Host "Building temporary SELFTEST CLI to verify --fake probe end-to-end..."
& $csc /nologo /target:exe /platform:x64 /optimize+ /warn:4 /warnaserror /define:SELFTEST `
    /out:"$cliFakeExe" `
    "$root\src\AssemblyInfo.cs" `
    "$root\src\AppSettings.cs" `
    "$root\src\Protocol.cs" `
    "$root\src\DiagnosticsLog.cs" `
    "$root\src\MonitorBackend.cs" `
    "$root\src\CliRunner.cs" `
    "$root\src\CliMain.cs" `
    "$root\tests\FakeMonitor.cs"

if ($LASTEXITCODE -ne 0) { throw "SELFTEST CLI build failed with exit code $LASTEXITCODE" }

Write-Host ""
& $testExe
if ($LASTEXITCODE -ne 0) { throw "SelfTests FAILED with exit code $LASTEXITCODE" }

Write-Host ""
Write-Host "Verifying SELFTEST CLI 'probe --fake --json'..."
$fakeProbeOut = & $cliFakeExe probe --fake --json
if ($LASTEXITCODE -ne 0) { throw "SELFTEST CLI probe --fake --json FAILED ($LASTEXITCODE)" }
if ($fakeProbeOut -notmatch '"passed":true') { throw "SELFTEST CLI probe --fake --json missing passed:true" }
Write-Host "  [PASS] SELFTEST CLI probe --fake --json returned exit 0"
Remove-Item -Force -ErrorAction SilentlyContinue $cliFakeExe

Write-Host ""
foreach ($f in @($outExe, $cliExe)) {
    $size = (Get-Item $f).Length
    $hash = (Get-FileHash -Algorithm SHA256 $f).Hash
    Write-Host ("Built:   {0} ({1} bytes)" -f $f, $size)
    Write-Host ("SHA-256: {0}" -f $hash)
}
Write-Host "Note: Legacy csc.exe builds are non-deterministic; use dotnet SDK release builds for reproducible SHA-256."
