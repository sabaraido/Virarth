# Builds bin\release\<name>.zip and <name>-Setup.exe. Needs the .NET 9 SDK, Virarth QEMU, agent\out and Inno Setup 6.
param(
    [string]$QemuDir = 'C:\dev\qemu3dfx-build\dist\qemu',
    [string]$Version = '2.0.0',
    [switch]$NoSetup
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'bin\release'
$stage = Join-Path $out 'stage'
$name = 'Virarth-Beta2.0-CriticalSoaring'

if (-not (Test-Path (Join-Path $QemuDir 'qemu-system-i386.exe'))) { throw "Virarth's QEMU not found in $QemuDir (-QemuDir)." }
if (-not (Test-Path (Join-Path $root 'agent\out\VIRAGT.EXE'))) { throw 'agent\out\VIRAGT.EXE is missing: run agent\build.ps1 first.' }

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

foreach ($p in 'Virarth.Cli', 'Virarth.Gui') {
    Write-Host "== publish $p"
    dotnet publish (Join-Path $root "src\$p\$p.csproj") -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -p:VirarthQemuDir=$QemuDir -p:Version=$Version -p:DebugType=none -o $stage -nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $p failed." }
}
Get-ChildItem $stage -Filter *.pdb | Remove-Item
Copy-Item (Join-Path $root 'README.md') $stage
Copy-Item (Join-Path $root 'README.ja.md') $stage
Copy-Item (Join-Path $root 'KNOWN_ISSUES.md') $stage

foreach ($f in 'Virarth.exe', 'virarthctl.exe', 'qemu\qemu-system-i386.exe', 'tools\VIRAGT.EXE', 'LICENSE', 'THIRD_PARTY.md', 'KNOWN_ISSUES.md') {
    if (-not (Test-Path (Join-Path $stage $f))) { throw "Missing from the published folder: $f" }
}

Write-Host '== zip'
$zip = Join-Path $out "$name.zip"
if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
# Entry names with "/" (CreateFromDirectory writes "\", which other unzippers mangle).
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem $stage -Recurse -File) {
        $entry = 'Virarth/' + $file.FullName.Substring($stage.Length + 1).Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $archive.Dispose() }
if (-not $NoSetup) {
    Write-Host '== setup'
    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found: winget install JRSoftware.InnoSetup, or use -NoSetup.' }
    & $iscc /Q "/DStage=$stage" "/DAppVer=$Version" "/DOutDir=$out" (Join-Path $PSScriptRoot 'Virarth.iss')
    if ($LASTEXITCODE -ne 0) { throw 'ISCC failed.' }
}

Get-ChildItem $out -File | ForEach-Object { '{0}  {1:N1} MB' -f $_.Name, ($_.Length / 1MB) }
