$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "64-bit .NET Framework C# compiler not found at $csc"
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$outExe = Join-Path $dist "XiaomiDimming.exe"

& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /warnaserror `
    /out:"$outExe" `
    /reference:System.Windows.Forms.dll `
    /reference:System.Drawing.dll `
    "$root\src\AssemblyInfo.cs" `
    "$root\src\MonitorBackend.cs" `
    "$root\src\ThemeAndControls.cs" `
    "$root\src\Program.cs"

if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

$size = (Get-Item $outExe).Length
$hash = (Get-FileHash -Algorithm SHA256 $outExe).Hash
Write-Host "Built:   $outExe ($size bytes)"
Write-Host "SHA-256: $hash"
