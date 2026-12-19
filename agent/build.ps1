# Builds the Tools guest files into agent\out\: zig on PATH; Open Watcom v2 ($env:WATCOM or ~\watcom) optional.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$out = Join-Path $here 'out'
New-Item -ItemType Directory -Force $out | Out-Null
$exe = Join-Path $out 'VIRAGT.EXE'

$obj = Join-Path $out 'virarthagent.o'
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

# VIRVGA.SYS + VIRVGAD.DLL (NT display driver): kernel images, no C runtime, DDK headers from zig's mingw-w64.
$vv = Join-Path $here 'virvga'
$ddk = Join-Path (Split-Path (Get-Command zig).Source) 'lib\libc\include\any-windows-any\ddk'
$kcc = @('cc', '-target', 'x86-windows-gnu', '-mcpu=pentium2', '-Os', '-fno-builtin', '-fno-stack-protector',
         '-mno-stack-arg-probe', '-Wall', '-Wno-unused-parameter', '-I', (Join-Path $vv 'include'), '-isystem', $ddk)
foreach ($c in 'virvga', 'virvgad') {
    & zig @kcc -c -o (Join-Path $out "$c.o") (Join-Path $vv "$c.c")
    if ($LASTEXITCODE -ne 0) { throw "compile failed ($c.c)" }
}
& zig cc -target x86-windows-gnu -nostdlib '-Wl,--subsystem,native' '-Wl,--entry,DriverEntry@8' `
    -o (Join-Path $out 'VIRVGA.SYS') (Join-Path $out 'virvga.o') -lvideoprt
if ($LASTEXITCODE -ne 0) { throw 'link failed (VIRVGA.SYS)' }
# RCDATA 1, which NT 4.0 needs.
& zig rc /:no-preprocess /fo (Join-Path $out 'virvgad.res') (Join-Path $vv 'virvgad.rc')
if ($LASTEXITCODE -ne 0) { throw 'resource compile failed (virvgad.rc)' }
& zig cc -target x86-windows-gnu -nostdlib -shared '-Wl,--subsystem,native' '-Wl,--entry,DrvEnableDriver@12' `
    -o (Join-Path $out 'VIRVGAD.DLL') (Join-Path $out 'virvgad.o') (Join-Path $out 'virvgad.res') -lwin32k
if ($LASTEXITCODE -ne 0) { throw 'link failed (VIRVGAD.DLL)' }
Remove-Item (Join-Path $out '*.o'), (Join-Path $out '*.res'), (Join-Path $out 'VIRVGA*.lib'), (Join-Path $out '*.pdb') -ErrorAction SilentlyContinue
# OS/subsystem version 4.0 and the PE checksum kernel images should carry.
Add-Type -Namespace Virarth -Name ImageHlp -MemberDefinition @'
[DllImport("imagehlp.dll")] public static extern IntPtr CheckSumMappedFile(IntPtr b, uint len, out uint hdr, out uint sum);
'@
foreach ($f in 'VIRVGA.SYS', 'VIRVGAD.DLL') {
    $path = Join-Path $out $f
    $b = [IO.File]::ReadAllBytes($path)
    $opt = [BitConverter]::ToInt32($b, 0x3C) + 24
    foreach ($off in 40, 48) {
        [BitConverter]::GetBytes([uint16]4).CopyTo($b, $opt + $off)
        [BitConverter]::GetBytes([uint16]0).CopyTo($b, $opt + $off + 2)
    }
    [BitConverter]::GetBytes([uint32]0).CopyTo($b, $opt + 64)
    $h = [Runtime.InteropServices.GCHandle]::Alloc($b, 'Pinned')
    try { $hdr = 0; $sum = 0; [void][Virarth.ImageHlp]::CheckSumMappedFile($h.AddrOfPinnedObject(), $b.Length, [ref]$hdr, [ref]$sum) }
    finally { $h.Free() }
    [BitConverter]::GetBytes([uint32]$sum).CopyTo($b, $opt + 64)
    [IO.File]::WriteAllBytes($path, $b)
}
Copy-Item (Join-Path $vv 'VIRVGA.INF') $out
# VVINST.EXE (newdev.dll: Windows 2000 and later).
& zig cc -c -target x86-windows-gnu -mcpu=pentium2 -Os -fno-builtin -fno-stack-protector -mno-stack-arg-probe `
    -o (Join-Path $out 'vvinst.o') (Join-Path $vv 'vvinst.c')
if ($LASTEXITCODE -ne 0) { throw 'compile failed (vvinst.c)' }
& zig cc -target x86-windows-gnu -nostdlib '-Wl,--subsystem,windows' '-Wl,--entry,entry@0' `
    -o (Join-Path $out 'VVINST.EXE') (Join-Path $out 'vvinst.o') -lnewdev -lsetupapi -luser32 -lkernel32
if ($LASTEXITCODE -ne 0) { throw 'link failed (VVINST.EXE)' }
Remove-Item (Join-Path $out 'vvinst.o')
Remove-Item (Join-Path $out 'VVINST.pdb') -ErrorAction SilentlyContinue
$b = [IO.File]::ReadAllBytes((Join-Path $out 'VVINST.EXE'))
$opt = [BitConverter]::ToInt32($b, 0x3C) + 24
foreach ($off in 40, 48) {
    [BitConverter]::GetBytes([uint16]5).CopyTo($b, $opt + $off)
    [BitConverter]::GetBytes([uint16]0).CopyTo($b, $opt + $off + 2)
}
[IO.File]::WriteAllBytes((Join-Path $out 'VVINST.EXE'), $b)

# VIRHLT.VXD: dynamic VxD (LE), only Open Watcom's linker produces it.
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

    Push-Location $out
    try {
        # quoted options, or PowerShell splits -fe=INSTALL.EXE
        $env:INCLUDE = Join-Path $watcom 'h'
        $env:PATH = (Join-Path $watcom 'binnt64') + ';' + $env:PATH
        # -k16384: the default 2 KB stack overflowed
        & wcl.exe '-q' '-bt=dos' '-ml' '-os' '-w4' '-k16384' '-fe=INSTALL.EXE' (Join-Path $here 'dosinst.c')
        if ($LASTEXITCODE -ne 0) { throw 'wcl failed (dosinst.c)' }
        $env:INCLUDE = (Join-Path $watcom 'h') + ';' + (Join-Path $watcom 'h\win')
        & wcl.exe '-q' '-bt=windows' '-l=windows' '-ml' '-zW' '-os' '-w4' '-k16384' '-fe=VIRAGT16.EXE' (Join-Path $here 'viragt16.c')
        if ($LASTEXITCODE -ne 0) { throw 'wcl failed (viragt16.c)' }

        # VIRSF.EXE (DOS shared folder TSR): messages generated into out\msg by genmsg
        $virsf = Join-Path $here 'virsf'
        New-Item -ItemType Directory -Force msg | Out-Null
        $env:INCLUDE = (Join-Path $watcom 'h') + ';' + (Join-Path $watcom 'h\nt')
        & wcl386.exe '-q' '-bt=nt' '-fe=genmsg.exe' "-i=$virsf" (Join-Path $virsf 'genmsg.c')
        if ($LASTEXITCODE -ne 0) { throw 'wcl386 failed (genmsg.c)' }
        & .\genmsg.exe
        if ($LASTEXITCODE -ne 0) { throw 'genmsg failed' }
        & wasm.exe '-q' '-0' (Join-Path $virsf 'chint086.asm') '-fo=chint.obj' '-ms'
        if ($LASTEXITCODE -ne 0) { throw 'wasm failed (chint086.asm)' }
        # -s: the resident code must not call the C library; -k1024: DATASEGSZ must cover the transient stack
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
