# Builds the Virarth Tools guest files into agent\out\:
#   VIRAGT.EXE  with Zig (clang + lld, mingw import libs). Requires zig on PATH (winget install zig.zig).
#   VIRHLT.VXD  with Open Watcom v2 (wasm + wlink). Looked up in $env:WATCOM, then ~\watcom;
#                 skipped with a warning if missing (the agent works without it, it just doesn't halt).
#   INSTALL.EXE  the installer on the MS-DOS / Windows 3.1 Tools floppy, also with Open Watcom (16-bit DOS).
#   VIRAGT16.EXE the Windows 3.1 agent (16-bit Windows), also with Open Watcom.
#   VIRSF.EXE    the MS-DOS / Windows 3.1 shared folder (DOS TSR, agent\virsf), also with Open Watcom.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$out = Join-Path $here 'out'
New-Item -ItemType Directory -Force $out | Out-Null
$exe = Join-Path $out 'VIRAGT.EXE'

$obj = Join-Path $out 'virarthagent.o'
# Compile with the mingw headers, then link without any C runtime.
& zig cc -c -target x86-windows-gnu -mcpu=pentium -Os -fno-builtin -fno-stack-protector -mno-stack-arg-probe `
    -o $obj (Join-Path $here 'virarthagent.c')
if ($LASTEXITCODE -ne 0) { throw 'compile failed' }
$linkArgs = @(
    'cc', '-target', 'x86-windows-gnu', '-nostdlib',
    '-Wl,--subsystem,windows', '-Wl,--entry,entry@0',
    '-o', $exe, $obj, '-lkernel32', '-luser32', '-lgdi32', '-ladvapi32', '-lmpr'
)
& zig @linkArgs
if ($LASTEXITCODE -ne 0) { throw 'link failed' }
Remove-Item $obj

# The linker stamps OS/subsystem version 6.0; Windows 9x refuses anything newer than 4.x.
$b = [IO.File]::ReadAllBytes($exe)
$opt = [BitConverter]::ToInt32($b, 0x3C) + 24
foreach ($off in 40, 48) {        # MajorOperatingSystemVersion, MajorSubsystemVersion
    [BitConverter]::GetBytes([uint16]4).CopyTo($b, $opt + $off)
    [BitConverter]::GetBytes([uint16]0).CopyTo($b, $opt + $off + 2)
}
[IO.File]::WriteAllBytes($exe, $b)
Remove-Item (Join-Path $out '*.pdb') -ErrorAction SilentlyContinue

# VIRHLT.VXD: a dynamic VxD (LE format), which only Open Watcom's linker still produces.
$watcom = @($env:WATCOM, (Join-Path $HOME 'watcom')) |
    Where-Object { $_ -and (Test-Path (Join-Path $_ 'binnt64\wlink.exe')) } | Select-Object -First 1
if ($watcom) {
    $env:WATCOM = $watcom
    Push-Location $out
    try {
        Copy-Item (Join-Path $here 'virhlt.asm') .
        & (Join-Path $watcom 'binnt64\wasm.exe') -q virhlt.asm
        if ($LASTEXITCODE -ne 0) { throw 'wasm failed' }
        @(
            'format windows vxd dynamic', 'name VIRHLT.VXD', 'file virhlt.obj',
            'option nodefaultlibs', 'option quiet',
            'export VIRHLT_DDB.1',            # VMM finds the device descriptor block by ordinal 1
            'segment _LTEXT preload nondiscardable'
        ) | Set-Content -Encoding ascii virhlt.lnk
        & (Join-Path $watcom 'binnt64\wlink.exe') '@virhlt.lnk'
        if ($LASTEXITCODE -ne 0) { throw 'wlink failed' }
    }
    finally {
        Remove-Item virhlt.asm, virhlt.obj, virhlt.lnk -ErrorAction SilentlyContinue
        Pop-Location
    }

    # INSTALL.EXE: a 16-bit DOS program (large model, so the text files it edits fit in memory).
    Push-Location $out
    try {
        # wcl runs the compiler (wcc) and linker from PATH; quoted options, or PowerShell splits -fe=INSTALL.EXE.
        $env:INCLUDE = Join-Path $watcom 'h'
        $env:PATH = (Join-Path $watcom 'binnt64') + ';' + $env:PATH
        # -k: a 16 KB stack (the default 2 KB overflowed: the line tables for SYSTEM.INI live on it)
        & wcl.exe '-q' '-bt=dos' '-ml' '-os' '-w4' '-k16384' '-fe=INSTALL.EXE' (Join-Path $here 'dosinst.c')
        if ($LASTEXITCODE -ne 0) { throw 'wcl failed (dosinst.c)' }
        # VIRAGT16.EXE: the Windows 3.1 agent, a 16-bit Windows program (large model; -zW: Windows prologues).
        $env:INCLUDE = (Join-Path $watcom 'h') + ';' + (Join-Path $watcom 'h\win')
        & wcl.exe '-q' '-bt=windows' '-l=windows' '-ml' '-zW' '-os' '-w4' '-k16384' '-fe=VIRAGT16.EXE' (Join-Path $here 'viragt16.c')
        if ($LASTEXITCODE -ne 0) { throw 'wcl failed (viragt16.c)' }

        # VIRSF.EXE: the DOS shared folder (a network redirector TSR based on EtherDFS, agent\virsf). Its messages
        # are generated as code (genmsg, run here as a Windows console program) into out\msg.
        $virsf = Join-Path $here 'virsf'
        New-Item -ItemType Directory -Force msg | Out-Null
        $env:INCLUDE = (Join-Path $watcom 'h') + ';' + (Join-Path $watcom 'h\nt')
        & wcl386.exe '-q' '-bt=nt' '-fe=genmsg.exe' "-i=$virsf" (Join-Path $virsf 'genmsg.c')
        if ($LASTEXITCODE -ne 0) { throw 'wcl386 failed (genmsg.c)' }
        & .\genmsg.exe
        if ($LASTEXITCODE -ne 0) { throw 'genmsg failed' }
        & wasm.exe '-q' '-0' (Join-Path $virsf 'chint086.asm') '-fo=chint.obj' '-ms'
        if ($LASTEXITCODE -ne 0) { throw 'wasm failed (chint086.asm)' }
        # -3: 386 code (Virarth's guests are 486 and up; REP OUTSW/INSW need a 186); -s: no stack checks (the
        # resident code must not call the C library); -k1024: the transient stack, which DATASEGSZ must cover
        $env:INCLUDE = Join-Path $watcom 'h'
        & wcl.exe '-q' '-bt=dos' '-ms' '-3' '-s' '-d0' '-os' '-w4' '-k1024' '-fm=virsf.map' '-fe=VIRSF.EXE' "-i=$out" (Join-Path $virsf 'virsf.c') chint.obj
        if ($LASTEXITCODE -ne 0) { throw 'wcl failed (virsf.c)' }
    }
    finally {
        Remove-Item dosinst.obj, viragt16.obj, virsf.obj, chint.obj, genmsg.exe, genmsg.obj -ErrorAction SilentlyContinue
        Pop-Location
    }
} else {
    Write-Warning 'Open Watcom not found (set WATCOM): skipping VIRHLT.VXD and INSTALL.EXE (MS-DOS Tools)'
}
Get-ChildItem $out -Include VIRAGT.EXE, VIRHLT.VXD -Recurse | Select-Object Name, Length
