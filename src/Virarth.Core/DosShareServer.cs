using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace Virarth;

/// <summary>
/// Host side of VIRSF.EXE, the shared folder for MS-DOS and Windows 3.1 (agent\virsf): a DOS network redirector
/// based on EtherDFS that talks to this class through QEMU's virarth-rpc device instead of Ethernet.
/// Requests and answers are EtherDFS's (EDF5, see agent\virsf\protocol.txt) without the Ethernet header:
///   request  [version][seq][drive][AL][arguments...]
///   answer   [version][seq][AX low][AX high][data...]
/// framed on the chardev as a 32-bit little-endian length and the bytes.
///
/// DOS only knows 8.3 names in its code page: host names that are already valid 8.3 names keep them (upper
/// case); others get a short name "LONGFI~1.TXT", stable while the folder's contents don't change.
///
/// It runs for every MS-DOS / Windows 3.1 VM, shared folder or not: VIRSF also sets DOS' clock at load and,
/// from DOS' idle interrupt (INT 28h, at the prompt), asks once a second whether to shut down (POLL); when told
/// to, it writes DOS' buffers and SMARTDRV's cache, then says BYE and the VM is powered off (PowerOff).
/// </summary>
/// <param name="root">The shared folder, or null for none (VIRSF then maps no drive).</param>
public sealed class DosShareServer(string? root, int port, Process qemu)
{
    const byte AlRmdir = 0x01, AlMkdir = 0x03, AlChdir = 0x05, AlClose = 0x06, AlRead = 0x08, AlWrite = 0x09,
        AlLock = 0x0A, AlUnlock = 0x0B, AlDiskSpace = 0x0C, AlSetAttr = 0x0E, AlGetAttr = 0x0F, AlRename = 0x11,
        AlDelete = 0x13, AlOpen = 0x16, AlCreate = 0x17, AlFindFirst = 0x1B, AlFindNext = 0x1C, AlSeekEnd = 0x21,
        AlSpOpen = 0x2E,
        AlHello = 0xF0,     // Virarth's own: the guest's code page in, the host's local time out
        AlPoll = 0xF1,      // AX 1 when the host wants the VM shut down
        AlBye = 0xF2;       // DOS' buffers are written: power off

    const ushort ErrFileNotFound = 2, ErrPathNotFound = 3, ErrAccessDenied = 5, ErrNoMoreFiles = 0x12;
    const byte AttrRo = 1, AttrHidden = 2, AttrSystem = 4, AttrVolume = 8, AttrDir = 16, AttrArchive = 32;

    readonly string _root = root is null ? "" : Path.GetFullPath(root);
    readonly bool _shared = root is not null;

    /// <summary>Powers the VM off (QMP quit), once VIRSF said BYE.</summary>
    public Action? PowerOff { get; init; }
    volatile bool _shutdownRequested;
    long _lastPoll = long.MinValue / 2;      // Environment.TickCount64 of VIRSF's last POLL

    /// <summary>VIRSF asked within the last 3 seconds, so it would see a shutdown request: DOS is at its prompt
    /// (or in a program that reads the keyboard through DOS), and Windows isn't running.</summary>
    public bool DosListening => Environment.TickCount64 - Interlocked.Read(ref _lastPoll) < 3000;

    /// <summary>Asks VIRSF to shut the VM down at its next POLL (within a second).</summary>
    public void RequestShutdown() => _shutdownRequested = true;
    Encoding _enc = Encoding.GetEncoding(437);
    int _codePage = 437;

    // 16-bit identifiers for files and folders (EtherDFS's "start sector" / "cluster"), both ways.
    readonly string?[] _idPath = new string?[65536];
    readonly Dictionary<string, ushort> _pathId = new(StringComparer.OrdinalIgnoreCase);
    ushort _nextId = 1;
    // A folder's listing as FindFirst made it, for the FindNext calls that follow.
    readonly Dictionary<ushort, List<Entry>> _listings = [];
    // Open files, by identifier: kept open between reads and writes, closed when DOS closes them.
    readonly Dictionary<ushort, FileStream> _open = [];

    sealed record Entry(byte[] Fcb, string HostName, FileSystemInfo? Info, byte Attr);

    // DOS code pages (437, 932...) come from the code pages provider, which the field initializers already use.
    static DosShareServer() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public void Start() => new Thread(Run) { IsBackground = true, Name = "dosshare" }.Start();

    void Run()
    {
        while (!qemu.HasExited)
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                tcp.Connect("127.0.0.1", port);
                using var s = tcp.GetStream();
                var head = new byte[4];
                while (true)
                {
                    s.ReadExactly(head);
                    var req = new byte[BinaryPrimitives.ReadInt32LittleEndian(head)];
                    s.ReadExactly(req);
                    byte[] answer;
                    try { answer = Process(req); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        answer = Answer(req, ErrAccessDenied, []);
                    }
                    BinaryPrimitives.WriteInt32LittleEndian(head, answer.Length);
                    s.Write(head);
                    s.Write(answer);
                }
            }
            catch (Exception e) when (e is SocketException or IOException or EndOfStreamException) { }
            CloseAll();
            if (!qemu.HasExited) Thread.Sleep(500);
        }
    }

    static byte[] Answer(byte[] req, ushort ax, ReadOnlySpan<byte> data)
    {
        var a = new byte[4 + data.Length];
        a[0] = req.Length > 0 ? req[0] : (byte)0;
        a[1] = req.Length > 1 ? req[1] : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(2), ax);
        data.CopyTo(a.AsSpan(4));
        return a;
    }

    byte[] Process(byte[] req)
    {
        if (req.Length < 4) return Answer(req, ErrAccessDenied, []);
        var al = req[3];
        var args = req.AsSpan(4);
        switch (al)
        {
            case AlHello:
            {
                if (args.Length >= 2 && BinaryPrimitives.ReadUInt16LittleEndian(args) is var cp and > 0)
                    try { _enc = Encoding.GetEncoding(cp); _codePage = cp; } catch (ArgumentException) { }
                // "V2" after the code page: a VIRSF that reads the flags byte (older ones want exactly 7 bytes).
                var v2 = args.Length >= 4 && args[2] == 'V' && args[3] == '2';
                Console.WriteLine($"dosshare: VIRSF connected (code page {_codePage}), " +
                                  (_shared ? $"sharing {_root}" : "no shared folder") + (v2 ? "" : " (old VIRSF: no shutdown)"));
                var now = DateTime.Now;
                var t = new byte[v2 ? 8 : 7];
                BinaryPrimitives.WriteUInt16LittleEndian(t, (ushort)now.Year);
                t[2] = (byte)now.Month; t[3] = (byte)now.Day; t[4] = (byte)now.Hour; t[5] = (byte)now.Minute; t[6] = (byte)now.Second;
                if (v2) t[7] = (byte)(_shared ? 1 : 0);
                return Answer(req, 0, t);
            }
            case AlPoll:
                Interlocked.Exchange(ref _lastPoll, Environment.TickCount64);
                return Answer(req, (ushort)(_shutdownRequested ? 1 : 0), []);
            case AlBye:
            {
                Console.WriteLine("dosshare: DOS has written its buffers; powering off");
                var answer = Answer(req, 0, []);
                new Thread(() => { Thread.Sleep(300); PowerOff?.Invoke(); }) { IsBackground = true }.Start();
                return answer;
            }
            case not AlHello when !_shared:
                return Answer(req, ErrPathNotFound, []);   // an old VIRSF maps a drive even without a folder
            case AlDiskSpace:
            {
                // AX: sectors per cluster (DOS only takes 1 here), CX: bytes per sector (32K), BX/DX: total/free.
                var d = new DriveInfo(Path.GetPathRoot(_root)!);
                ulong total = (ulong)Math.Min(d.TotalSize, int.MaxValue) >> 15, free = (ulong)Math.Min(d.AvailableFreeSpace, int.MaxValue) >> 15;
                var b = new byte[6];
                BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)total);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), 32768);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), (ushort)free);
                return Answer(req, 1, b);
            }
            case AlRead when args.Length == 8:
            {
                var offset = BinaryPrimitives.ReadUInt32LittleEndian(args);
                var id = BinaryPrimitives.ReadUInt16LittleEndian(args[4..]);
                var len = BinaryPrimitives.ReadUInt16LittleEndian(args[6..]);
                if (OpenFile(id, write: false) is not { } f) return Answer(req, ErrAccessDenied, []);
                var buf = new byte[len];
                f.Position = offset;
                var n = 0;
                while (n < len && f.Read(buf, n, len - n) is var r and > 0) n += r;
                return Answer(req, 0, buf.AsSpan(0, n));
            }
            case AlWrite when args.Length >= 6:
            {
                var offset = BinaryPrimitives.ReadUInt32LittleEndian(args);
                var id = BinaryPrimitives.ReadUInt16LittleEndian(args[4..]);
                if (OpenFile(id, write: true) is not { } f) return Answer(req, ErrAccessDenied, []);
                var data = args[6..];
                if (data.Length == 0) f.SetLength(offset);      // a 0-byte write truncates (or extends) the file
                else
                {
                    f.Position = offset;
                    f.Write(data);
                }
                var b = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)data.Length);
                return Answer(req, 0, b);
            }
            case AlLock or AlUnlock:
                return Answer(req, 0, []);                     // nobody else shares these files
            case AlClose when args.Length >= 2:
            {
                var id = BinaryPrimitives.ReadUInt16LittleEndian(args);
                if (_open.Remove(id, out var f)) f.Dispose();
                return Answer(req, 0, []);
            }
            case AlSeekEnd when args.Length == 6:
            {
                var fromEnd = BinaryPrimitives.ReadInt32LittleEndian(args);
                var id = BinaryPrimitives.ReadUInt16LittleEndian(args[4..]);
                if (PathOf(id) is not { } p || !File.Exists(p)) return Answer(req, ErrFileNotFound, []);
                var size = _open.TryGetValue(id, out var f) ? f.Length : new FileInfo(p).Length;
                var pos = Math.Max(0, size + Math.Min(fromEnd, 0));
                var b = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)Math.Min(pos, uint.MaxValue));
                return Answer(req, 0, b);
            }
            case AlChdir:
                return Answer(req, ResolveDir(args) is not null ? (ushort)0 : ErrPathNotFound, []);
            case AlMkdir:
            {
                if (ResolveParent(args, out var name) is not { } parent) return Answer(req, ErrPathNotFound, []);
                if (Find(parent, Fcb(name)) is not null) return Answer(req, ErrAccessDenied, []);
                Directory.CreateDirectory(Path.Combine(parent, HostName(name)));
                return Answer(req, 0, []);
            }
            case AlRmdir:
            {
                if (ResolveDir(args) is not { } dir || dir == _root) return Answer(req, ErrPathNotFound, []);
                if (Directory.EnumerateFileSystemEntries(dir).Any()) return Answer(req, ErrAccessDenied, []);
                Directory.Delete(dir);
                return Answer(req, 0, []);
            }
            case AlGetAttr:
            {
                if (Resolve(args) is not { } e) return Answer(req, ErrFileNotFound, []);
                var b = new byte[9];
                BinaryPrimitives.WriteUInt32LittleEndian(b, DosTime(e.Info!.LastWriteTime));
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)Size(e));
                b[8] = e.Attr;
                return Answer(req, 0, b);
            }
            case AlSetAttr when args.Length > 1:
            {
                if (Resolve(args[1..]) is not { } e) return Answer(req, ErrFileNotFound, []);
                var a = args[0];
                var fa = e.Info!.Attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
                if ((a & AttrRo) != 0) fa |= FileAttributes.ReadOnly;
                if ((a & AttrHidden) != 0) fa |= FileAttributes.Hidden;
                if ((a & AttrSystem) != 0) fa |= FileAttributes.System;
                if ((a & AttrArchive) != 0) fa |= FileAttributes.Archive;
                if (fa == 0) fa = FileAttributes.Normal;
                e.Info.Attributes = fa;
                return Answer(req, 0, []);
            }
            case AlRename when args.Length > 2:
            {
                int n = args[0];
                if (args.Length < 1 + n) return Answer(req, ErrFileNotFound, []);
                if (Resolve(args.Slice(1, n)) is not { } src) return Answer(req, ErrFileNotFound, []);
                if (ResolveParent(args[(1 + n)..], out var newName) is not { } dstDir) return Answer(req, ErrPathNotFound, []);
                if (Find(dstDir, Fcb(newName)) is not null) return Answer(req, ErrAccessDenied, []);
                var from = src.Info!.FullName;
                var to = Path.Combine(dstDir, HostName(newName));
                CloseIfOpen(from);
                if (src.Info is DirectoryInfo) Directory.Move(from, to); else File.Move(from, to);
                return Answer(req, 0, []);
            }
            case AlDelete:
            {
                if (ResolveParent(args, out var mask) is not { } dir) return Answer(req, ErrPathNotFound, []);
                var fcbMask = Fcb(mask);
                var hits = Listing(dir, isRoot: true).Where(e => e.Info is FileInfo && Match(fcbMask, e.Fcb)).ToList();
                if (hits.Count == 0) return Answer(req, ErrFileNotFound, []);
                if (hits.Any(e => (e.Attr & AttrRo) != 0)) return Answer(req, ErrAccessDenied, []);
                foreach (var e in hits)
                {
                    CloseIfOpen(e.Info!.FullName);
                    File.Delete(e.Info.FullName);
                }
                return Answer(req, 0, []);
            }
            case AlOpen or AlCreate or AlSpOpen when args.Length > 6:
                return OpenCreate(req, al, args);
            case AlFindFirst when args.Length > 1:
            {
                var attr = args[0];
                if (ResolveParent(args[1..], out var mask) is not { } dir) return Answer(req, ErrNoMoreFiles, []);
                var id = IdOf(dir);
                _listings[id] = Listing(dir, dir == _root);
                return FindAnswer(req, id, Fcb(mask), attr, 0);
            }
            case AlFindNext when args.Length >= 16:
            {
                var id = BinaryPrimitives.ReadUInt16LittleEndian(args);
                var pos = BinaryPrimitives.ReadUInt16LittleEndian(args[2..]);
                if (!_listings.ContainsKey(id))
                {
                    if (PathOf(id) is not { } dir || !Directory.Exists(dir)) return Answer(req, ErrNoMoreFiles, []);
                    _listings[id] = Listing(dir, dir == _root);
                }
                return FindAnswer(req, id, args.Slice(5, 11).ToArray(), args[4], pos);
            }
        }
        return Answer(req, 1, []);   // "invalid function"
    }

    byte[] OpenCreate(byte[] req, byte al, ReadOnlySpan<byte> args)
    {
        var stackAttr = BinaryPrimitives.ReadUInt16LittleEndian(args);
        var action = BinaryPrimitives.ReadUInt16LittleEndian(args[2..]);
        var openMode = BinaryPrimitives.ReadUInt16LittleEndian(args[4..]);
        if (ResolveParent(args[6..], out var name) is not { } dir) return Answer(req, ErrPathNotFound, []);
        var existing = Find(dir, Fcb(name));
        if (existing?.Info is DirectoryInfo || (existing is not null && (existing.Attr & AttrVolume) != 0))
            return Answer(req, ErrFileNotFound, []);

        ushort result = 0;              // CX for SPOPNFIL: 1 opened, 2 created, 3 truncated
        byte mode;
        string path;
        if (al == AlCreate)
        {
            path = existing?.Info!.FullName ?? Path.Combine(dir, HostName(name));
            Create(path, (byte)stackAttr);
            mode = 2;
        }
        else if (al == AlSpOpen)
        {
            mode = (byte)(openMode & 0x7f);
            if (existing is null)
            {
                if ((action & 0xf0) != 0x10) return Answer(req, ErrFileNotFound, []);
                path = Path.Combine(dir, HostName(name));
                Create(path, (byte)stackAttr);
                result = 2;
            }
            else if ((action & 0x0f) == 1) { path = existing.Info!.FullName; result = 1; }
            else if ((action & 0x0f) == 2) { path = existing.Info!.FullName; Create(path, (byte)stackAttr); result = 3; }
            else return Answer(req, ErrAccessDenied, []);
        }
        else
        {
            if (existing is null) return Answer(req, ErrFileNotFound, []);
            path = existing.Info!.FullName;
            mode = (byte)stackAttr;
        }

        var info = new FileInfo(path);
        var id = IdOf(path);
        var b = new byte[25];
        b[0] = Attr(info);
        ShortNameOf(dir, path).CopyTo(b, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), DosTime(info.LastWriteTime));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), (uint)Math.Min(info.Length, uint.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20), id);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(22), result);
        b[24] = mode;
        return Answer(req, 0, b);
    }

    void Create(string path, byte dosAttr)
    {
        CloseIfOpen(path);
        if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);   // a read-only file can't be truncated
        using (new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
        var fa = FileAttributes.Archive;
        if ((dosAttr & AttrHidden) != 0) fa |= FileAttributes.Hidden;
        if ((dosAttr & AttrSystem) != 0) fa |= FileAttributes.System;
        File.SetAttributes(path, fa);     // read-only is set when the file is closed, as DOS does
    }

    byte[] FindAnswer(byte[] req, ushort dirId, byte[] mask, byte attr, ushort pos)
    {
        var list = _listings[dirId];
        for (var n = pos + 1; n <= list.Count; n++)
        {
            var e = list[n - 1];
            if (!Match(mask, e.Fcb)) continue;
            // VOL wanted: only a volume label; otherwise anything with at most the hidden/system/dir bits asked for
            if (attr == AttrVolume ? (e.Attr & AttrVolume) == 0 : (attr | (e.Attr & 0x16)) != attr) continue;
            var b = new byte[24];
            b[0] = e.Attr;
            e.Fcb.CopyTo(b, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), e.Info is null ? DosTime(DateTime.Now) : DosTime(e.Info.LastWriteTime));
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), (uint)Size(e));
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20), dirId);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(22), (ushort)n);
            return Answer(req, 0, b);
        }
        return Answer(req, ErrNoMoreFiles, []);
    }

    // ---- names and paths ----

    /// <summary>A folder's entries with their DOS names: "." and ".." first (except in the root), then the
    /// folder's contents sorted by name, valid 8.3 names first so they never lose theirs to a short name.</summary>
    List<Entry> Listing(string dir, bool isRoot)
    {
        var list = new List<Entry>();
        if (!isRoot)
        {
            var di = new DirectoryInfo(dir);
            list.Add(new Entry(Encoding.ASCII.GetBytes(".          "), ".", di, AttrDir));
            list.Add(new Entry(Encoding.ASCII.GetBytes("..         "), "..", di.Parent, AttrDir));
        }
        var items = new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var taken = new HashSet<string>();
        var shortFor = new Dictionary<FileSystemInfo, byte[]>();
        foreach (var i in items)
            if (Valid83(i.Name) is { } fcb && taken.Add(Key(fcb))) shortFor[i] = fcb;
        foreach (var i in items)
            if (!shortFor.ContainsKey(i)) shortFor[i] = Mangle(i.Name, taken);
        foreach (var i in items) list.Add(new Entry(shortFor[i], i.Name, i, Attr(i)));
        return list;
    }

    byte[] ShortNameOf(string dir, string path) =>
        Listing(dir, true).FirstOrDefault(e => e.Info?.FullName.Equals(path, StringComparison.OrdinalIgnoreCase) == true)?.Fcb
        ?? Fcb(_enc.GetBytes(Path.GetFileName(path)));

    static string Key(byte[] fcb) => Convert.ToHexString(fcb);

    Entry? Find(string dir, byte[] fcb) => Listing(dir, dir == _root).FirstOrDefault(e => e.HostName is not "." and not ".." && Key(e.Fcb) == Key(fcb));

    /// <summary>The host path of a DOS path ("\DIR\FILE.TXT", in the guest's code page), or null.</summary>
    Entry? Resolve(ReadOnlySpan<byte> dosPath)
    {
        var parts = Split(dosPath);
        if (parts.Count == 0) return new Entry(Fcb([]), "", new DirectoryInfo(_root), AttrDir);
        var dir = _root;
        Entry? e = null;
        foreach (var p in parts)
        {
            if (e is not null && e.Info is not DirectoryInfo) return null;
            e = Find(dir, Fcb(p));
            if (e is null) return null;
            dir = e.Info!.FullName;
        }
        return e;
    }

    string? ResolveDir(ReadOnlySpan<byte> dosPath) =>
        Resolve(dosPath) is { Info: DirectoryInfo d } ? d.FullName : null;

    /// <summary>The host folder holding the last part of a DOS path (which may not exist, or be a mask).</summary>
    string? ResolveParent(ReadOnlySpan<byte> dosPath, out byte[] last)
    {
        var parts = Split(dosPath);
        last = parts.Count > 0 ? parts[^1] : [];
        var dir = _root;
        for (var i = 0; i < parts.Count - 1; i++)
        {
            if (Find(dir, Fcb(parts[i])) is not { Info: DirectoryInfo d }) return null;
            dir = d.FullName;
        }
        return dir;
    }

    /// <summary>Splits at '\' (and a trailing NUL), stepping over double-byte characters: in Shift_JIS the second
    /// byte of one can be 0x5C. "." and ".." never come (DOS hands over full paths) and are refused.</summary>
    List<byte[]> Split(ReadOnlySpan<byte> path)
    {
        var parts = new List<byte[]>();
        var start = 0;
        for (var i = 0; i <= path.Length; i++)
        {
            if (i < path.Length && path[i] != '\\' && path[i] != 0)
            {
                if (IsLead(path[i])) i++;
                continue;
            }
            if (i > start)
            {
                var p = path[start..i].ToArray();
                if (p is [(byte)'.'] or [(byte)'.', (byte)'.']) throw new ArgumentException("relative path");
                parts.Add(p);
            }
            if (i < path.Length && path[i] == 0) break;
            start = i + 1;
        }
        return parts;
    }

    bool IsLead(byte b) => _codePage == 932 && (b is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xFC);

    /// <summary>"FILE.TXT" (guest bytes) as an 11-byte FCB name, upper case; '*' fills the rest with '?'.</summary>
    byte[] Fcb(byte[] name)
    {
        var f = Enumerable.Repeat((byte)' ', 11).ToArray();
        var dot = LastDot(name);
        Fill(f, 0, 8, name.AsSpan(0, dot < 0 ? name.Length : dot));
        if (dot >= 0) Fill(f, 8, 3, name.AsSpan(dot + 1));
        return f;
    }

    void Fill(byte[] f, int at, int max, ReadOnlySpan<byte> s)
    {
        for (int i = 0, n = 0; i < s.Length && n < max; i++)
        {
            if (s[i] == '*') { for (; n < max; n++) f[at + n] = (byte)'?'; break; }
            if (IsLead(s[i]) && i + 1 < s.Length)
            {
                if (n + 2 > max) break;
                f[at + n++] = s[i++];
                f[at + n++] = s[i];
                continue;
            }
            f[at + n++] = s[i] is >= (byte)'a' and <= (byte)'z' ? (byte)(s[i] - 32) : s[i];
        }
    }

    int LastDot(byte[] name)
    {
        var dot = -1;
        for (var i = 0; i < name.Length; i++)
        {
            if (IsLead(name[i])) { i++; continue; }
            if (name[i] == '.') dot = i;
        }
        return dot;
    }

    static bool Match(byte[] mask, byte[] fcb)
    {
        for (var i = 0; i < 11; i++)
            if (mask[i] != '?' && mask[i] != fcb[i]) return false;
        return true;
    }

    /// <summary>The host name for a name DOS gives (creating a file or folder): its bytes in the guest's code page.</summary>
    string HostName(byte[] dosName) => _enc.GetString(dosName);

    const string Invalid83 = "\"*+,/:;<=>?[\\]| ";

    /// <summary>The FCB name of a host name that is already a valid 8.3 name in the guest's code page, else null.</summary>
    byte[]? Valid83(string name)
    {
        if (name is "." or "..") return null;
        var bytes = _enc.GetBytes(name);
        if (_enc.GetString(bytes) != name) return null;                 // a character the code page doesn't have
        if (name.Any(c => c < 0x20 || Invalid83.Contains(c))) return null;
        var dot = LastDot(bytes);
        var baseLen = dot < 0 ? bytes.Length : dot;
        var extLen = dot < 0 ? 0 : bytes.Length - dot - 1;
        if (baseLen is < 1 or > 8 || extLen > 3 || (dot >= 0 && extLen == 0)) return null;
        if (dot >= 0 && Array.IndexOf(bytes, (byte)'.', 0, dot) >= 0) return null;   // two dots
        return Fcb(bytes);
    }

    /// <summary>A short name for a long or otherwise unusable host name: up to 6 characters, "~N", and the first
    /// 3 of the extension, characters DOS can't take replaced by '_'.</summary>
    byte[] Mangle(string name, HashSet<string> taken)
    {
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var ext = dot > 0 ? name[(dot + 1)..] : "";
        byte[] Clean(string s, int maxBytes)
        {
            var o = new List<byte>();
            foreach (var c in s)
            {
                if (c is ' ' or '.') continue;
                var b = Invalid83.Contains(c) || c < 0x20 ? [(byte)'_'] : _enc.GetBytes(c.ToString());
                if (_enc.GetString(b) != c.ToString()) b = [(byte)'_'];
                if (o.Count + b.Length > maxBytes) break;
                foreach (var x in b) o.Add(x is >= (byte)'a' and <= (byte)'z' ? (byte)(x - 32) : x);
            }
            return [.. o];
        }
        var e = Clean(ext, 3);
        for (var n = 1; ; n++)
        {
            var tail = Encoding.ASCII.GetBytes("~" + n);
            var s = Clean(stem, 8 - tail.Length);
            if (s.Length == 0) s = [(byte)'_'];
            var full = s.Concat(tail).Concat(e.Length > 0 ? [(byte)'.', .. e] : Array.Empty<byte>()).ToArray();
            var fcb = Fcb(full);
            if (taken.Add(Key(fcb))) return fcb;
        }
    }

    static byte Attr(FileSystemInfo i)
    {
        byte a = 0;
        var fa = i.Attributes;
        if ((fa & FileAttributes.ReadOnly) != 0) a |= AttrRo;
        if ((fa & FileAttributes.Hidden) != 0) a |= AttrHidden;
        if ((fa & FileAttributes.System) != 0) a |= AttrSystem;
        if ((fa & FileAttributes.Directory) != 0) a |= AttrDir;
        else if ((fa & FileAttributes.Archive) != 0) a |= AttrArchive;
        return a;
    }

    long Size(Entry e) => e.Info is FileInfo f ? Math.Min(f.Length, uint.MaxValue) : 0;

    /// <summary>FAT date and time: date in the high word, time in the low word, as EtherDFS sends them.</summary>
    static uint DosTime(DateTime t)
    {
        if (t.Year < 1980) t = new DateTime(1980, 1, 1);
        if (t.Year > 2107) t = new DateTime(2107, 12, 31, 23, 59, 58);
        var date = (uint)(((t.Year - 1980) << 9) | (t.Month << 5) | t.Day);
        var time = (uint)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));
        return (date << 16) | time;
    }

    // ---- identifiers and open files ----

    ushort IdOf(string path)
    {
        if (_pathId.TryGetValue(path, out var id)) return id;
        id = _nextId;
        _nextId = (ushort)(_nextId == 0xFFFE ? 1 : _nextId + 1);    // after 65534 items the oldest ids come back
        if (_idPath[id] is { } old)
        {
            _pathId.Remove(old);
            _listings.Remove(id);
            if (_open.Remove(id, out var f)) f.Dispose();
        }
        _idPath[id] = path;
        _pathId[path] = id;
        return id;
    }

    string? PathOf(ushort id) => _idPath[id];

    FileStream? OpenFile(ushort id, bool write)
    {
        if (_open.TryGetValue(id, out var f))
        {
            if (!write || f.CanWrite) return f;
            f.Dispose();
            _open.Remove(id);
        }
        if (PathOf(id) is not { } path || !File.Exists(path)) return null;
        try { f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete); }
        catch (UnauthorizedAccessException) when (!write)
        {
            f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (UnauthorizedAccessException) { return null; }
        if (_open.Count >= 32)
        {
            foreach (var (k, v) in _open.Take(8).ToList()) { v.Dispose(); _open.Remove(k); }
        }
        _open[id] = f;
        return f;
    }

    void CloseIfOpen(string path)
    {
        if (_pathId.TryGetValue(path, out var id) && _open.Remove(id, out var f)) f.Dispose();
    }

    void CloseAll()
    {
        foreach (var f in _open.Values) f.Dispose();
        _open.Clear();
        _listings.Clear();
    }
}
