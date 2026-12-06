using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Virarth;

/// <summary>
/// The shared folder: a small SMB server (LANMAN 2.1 dialect, share-level security, no password) that the
/// guest's own network client mounts as \\VIRARTH\&lt;VM name&gt;, like VMware's shared folders. Guest writes go
/// straight to the host folder, and host changes show up in the guest.
///
/// The guest reaches it through QEMU's ordinary user-network NAT: a connection to the host alias 10.0.2.2
/// becomes a connection to 127.0.0.1 on the host, port 139 (the NetBIOS session port Win9x always uses).
/// Win9x looks \\10.0.2.2 up as a NetBIOS name by broadcast, which the NAT doesn't pass on, so the agent
/// names the host VIRARTH in the guest's LMHOSTS file instead (SHARE command).
/// Only one process can own that port, so the 'virarthctl start' processes of all running VMs share one
/// server: whichever gets the port serves every VM's share, and when it exits another takes over. Each
/// VM's share is published as a file under VIRARTH_HOME\run\shares (name, folder, code page).
/// (The first version used a guestfwd chardev, which mixes every guest connection into one stream; the NAT
/// gives each its own host connection.)
/// Win9x speaks the OEM code page (no Unicode), reported by the agent bridge.
/// </summary>
public sealed class SmbServer
{
    public const string HostAddress = "10.0.2.2";
    /// <summary>The NetBIOS name the agent gives the host in the guest's LMHOSTS file.</summary>
    public const string ServerName = "VIRARTH";
    /// <summary>The name agents 9 and before (Kobox) have in LMHOSTS. Win9x reads LMHOSTS's #PRE names at boot,
    /// and its nbtstat -R can crash, so a name added while it runs may not resolve: they keep the old one.
    /// The server answers to any name.</summary>
    public const string OldServerName = "KOBOX";
    const int NetBiosPort = 139;

    readonly string _file;
    readonly string _root;
    volatile bool _stopped;
    TcpListener? _listener;

    /// <summary>This VM's share name (its VM name in capitals, as far as a LAN Manager share name allows).</summary>
    public string ShareName { get; }
    public string UncPath => $@"\\{ServerName}\{ShareName}";
    public string OldUncPath => $@"\\{OldServerName}\{ShareName}";

    public SmbServer(string vmName, string folder)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _root = Path.GetFullPath(folder).TrimEnd('\\');
        ShareName = ShareNameFor(vmName);
        var dir = Directory.CreateDirectory(SharesDir).FullName;
        _file = Path.Combine(dir, ShareName + ".share");
        Publish(932);
    }

    static string SharesDir => Path.Combine(VmStore.Home, "run", "shares");

    // Share names are at most 12 characters for LAN Manager clients and must be plain ASCII.
    static string ShareNameFor(string vmName)
    {
        var name = new string(vmName.ToUpperInvariant().Where(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_').ToArray());
        if (name.Length > 12) name = name[..12];
        return name.Length > 0 ? name : "VIRARTH";
    }

    void Publish(int oemCodePage) => File.WriteAllLines(_file, [_root, oemCodePage.ToString()]);

    /// <summary>Takes the guest's ANSI code page (what the agent reports); SMB names use the OEM one.</summary>
    public void SetGuestCodePage(int ansi)
    {
        var oem = ansi switch { 1252 => 850, 1250 => 852, 1251 => 866, 1253 => 737, 1254 => 857, 1257 => 775, _ => ansi };
        try { Publish(oem); } catch (IOException) { }
    }

    sealed record Share(string Name, string Root, Encoding Encoding);

    static Share? FindShare(string name)
    {
        try
        {
            var file = Path.Combine(SharesDir, name.ToUpperInvariant() + ".share");
            if (!File.Exists(file)) return null;
            var lines = File.ReadAllLines(file);
            var enc = int.TryParse(lines.ElementAtOrDefault(1), out var cp) ? cp : 932;
            return new Share(name.ToUpperInvariant(), lines[0], Encoding.GetEncoding(enc));
        }
        catch (Exception e) when (e is IOException or ArgumentException or IndexOutOfRangeException) { return null; }
    }

    /// <summary>Serves (or waits to serve) shares until Stop: tries to own port 139 every few seconds.</summary>
    public void Start() => new Thread(ListenLoop) { IsBackground = true, Name = "smb" }.Start();

    /// <summary>Withdraws this VM's share; the port is given up when this process exits.</summary>
    public void Stop()
    {
        _stopped = true;
        try { File.Delete(_file); } catch (IOException) { }
    }

    void ListenLoop()
    {
        while (!_stopped)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, NetBiosPort);
                listener.Start();
                _listener = listener;
                while (!_stopped)
                {
                    var client = listener.AcceptTcpClient();
                    new Thread(() => Serve(client)) { IsBackground = true, Name = "smb-session" }.Start();
                }
            }
            catch (SocketException) { }         // another virarthctl owns the port (or it was closed): try later
            if (!_stopped) Thread.Sleep(3000);
        }
    }

    // A slow guest must never stall the reader, so replies go out through a queue on their own thread;
    // the queue is capped in case the guest stops reading altogether.
    const int MaxQueuedReplies = 64;

    // VIRARTH_SMB_TRACE=1 logs every frame from the guest (to the 'virarthctl start' output).
    static readonly bool Trace = Environment.GetEnvironmentVariable("VIRARTH_SMB_TRACE") == "1";

    static void Serve(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var replies = new System.Collections.Concurrent.BlockingCollection<byte[]>();
        var writer = new Thread(() =>
        {
            try { foreach (var frame in replies.GetConsumingEnumerable()) stream.Write(frame); }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }) { IsBackground = true, Name = "smb-write" };
        writer.Start();

        var session = new Session();
        var header = new byte[4];
        try
        {
            while (true)
            {
                ReadExactly(stream, header);
                var length = ((header[1] & 1) << 16) | (header[2] << 8) | header[3];
                var body = new byte[length];
                ReadExactly(stream, body);
                if (Trace) Console.WriteLine($"smb: frame 0x{header[0]:X2}, {length} bytes" + (header[0] == 0 && length > 4 ? $", command 0x{body[4]:X2}" : ""));
                switch (header[0])
                {
                    case 0x81:                       // session request (any called name is accepted)
                        replies.Add([0x82, 0, 0, 0]);
                        break;
                    case 0x00:
                        byte[]? reply;
                        try { reply = session.Process(body); }
                        catch (Exception e)
                        {
                            Console.WriteLine($"smb: request dropped: {e.Message}");
                            break;
                        }
                        if (reply is null) break;
                        if (replies.Count >= MaxQueuedReplies)
                        {
                            Console.WriteLine("smb: the guest is not reading replies; dropping one");
                            break;
                        }
                        var frame = new byte[4 + reply.Length];
                        frame[1] = (byte)(reply.Length >> 16);
                        frame[2] = (byte)(reply.Length >> 8);
                        frame[3] = (byte)reply.Length;
                        reply.CopyTo(frame, 4);
                        replies.Add(frame);
                        break;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or EndOfStreamException) { }
        finally
        {
            replies.CompleteAdding();
            session.Dispose();
        }
    }

    static void ReadExactly(Stream s, byte[] buf)
    {
        for (var n = 0; n < buf.Length;)
        {
            var r = s.Read(buf, n, buf.Length - n);
            if (r == 0) throw new EndOfStreamException();
            n += r;
        }
    }

    /// <summary>A share path from the guest ("\dir\file") as a host path inside root, or null.</summary>
    static string? MapPath(string root, string path)
    {
        var rel = path.Replace('/', '\\').Trim('\\');
        if (rel.Length == 0) return root;
        foreach (var part in rel.Split('\\'))
            if (part is "" or "." or ".." || part.IndexOfAny([':', '<', '>', '|', '"']) >= 0) return null;
        var full = Path.GetFullPath(Path.Combine(root, rel));
        return full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ? full : null;
    }


    /// <summary>DOS error (class ERRDOS = 1, ERRSRV = 2) that ends the current command.</summary>
    sealed class SmbError(byte cls, ushort code) : Exception
    {
        public byte Class => cls;
        public ushort Code => code;
    }

    static SmbError BadFile => new(1, 2);
    static SmbError BadPath => new(1, 3);
    static SmbError NoAccess => new(1, 5);
    static SmbError BadFid => new(1, 6);
    static SmbError NoFiles => new(1, 18);
    static SmbError FileExists => new(1, 80);

    static SmbError FromException(Exception e) => e switch
    {
        SmbError s => s,
        FileNotFoundException => BadFile,
        DirectoryNotFoundException => BadPath,
        UnauthorizedAccessException => NoAccess,
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => new SmbError(1, 32),   // sharing violation
        IOException io when (io.HResult & 0xFFFF) is 80 or 183 => FileExists,
        _ => NoAccess,
    };

    sealed class Search(List<(string Name, FileSystemInfo Info)> entries)
    {
        public List<(string Name, FileSystemInfo Info)> Entries => entries;
        public int Next;
    }

    /// <summary>One guest connection: its open files and searches.</summary>
    sealed class Session : IDisposable
    {
        readonly Dictionary<ushort, FileStream> _files = [];
        readonly Dictionary<ushort, Search> _searches = [];
        ushort _nextFid = 1, _nextSid = 1;

        byte[] _req = [];
        List<byte> _out = [];

        Share? _share;                      // set by TREE_CONNECT
        Encoding Enc => _share?.Encoding ?? Encoding.ASCII;
        string Root => _share?.Root ?? throw new SmbError(2, 5);   // no share connected: bad tid
        string? HostPath(string path) => MapPath(Root, path);

        public void Dispose()
        {
            foreach (var f in _files.Values) f.Dispose();
            _files.Clear();
            _searches.Clear();
        }

        // ---- framing ----

        ushort W(int block, int i) => BinaryPrimitives.ReadUInt16LittleEndian(_req.AsSpan(block + 1 + 2 * i));
        uint D(int block, int i) => W(block, i) | ((uint)W(block, i + 1) << 16);
        int WordCount(int block) => _req[block];
        int BytesStart(int block) => block + 1 + 2 * _req[block] + 2;
        int ByteCount(int block) => BinaryPrimitives.ReadUInt16LittleEndian(_req.AsSpan(block + 1 + 2 * _req[block]));

        string Str(ref int pos)
        {
            var end = Array.IndexOf(_req, (byte)0, pos);
            if (end < 0) end = _req.Length;
            var s = Enc.GetString(_req, pos, end - pos);
            pos = end + 1;
            return s;
        }

        static readonly HashSet<byte> AndX = [0x73, 0x75, 0x74, 0x2D, 0x2E, 0x2F, 0x24];

        public byte[]? Process(byte[] req)
        {
            if (req.Length < 33 || req[0] != 0xFF || req[1] != 'S' || req[2] != 'M' || req[3] != 'B') return null;
            _req = req;
            _out = [.. req.AsSpan(0, 32)];
            _out[9] |= 0x80;                       // reply
            for (var i = 5; i <= 8; i++) _out[i] = 0;
            var cmd = req[4];
            var block = 32;
            var prevAndX = -1;                     // where the previous reply's AndX offset goes
            while (true)
            {
                var start = _out.Count;
                if (prevAndX >= 0)
                {
                    _out[prevAndX] = cmd;
                    _out[prevAndX + 2] = (byte)start;
                    _out[prevAndX + 3] = (byte)(start >> 8);
                }
                var words = new List<ushort>();
                var bytes = new List<byte>();
                var andX = AndX.Contains(cmd);
                try
                {
                    Handle(cmd, block, start, andX, words, bytes);
                }
                catch (Exception e)
                {
                    var err = FromException(e);
                    if (e is not SmbError && err.Code == 5) Console.WriteLine($"smb: 0x{cmd:X2} failed: {e.Message}");
                    _out[5] = err.Class;
                    _out[7] = (byte)err.Code;
                    _out[8] = (byte)(err.Code >> 8);
                    _out.AddRange([0, 0, 0]);       // no words, no bytes
                    break;
                }
                var wc = words.Count + (andX ? 2 : 0);
                _out.Add((byte)wc);
                if (andX)
                {
                    prevAndX = _out.Count;
                    _out.AddRange([0xFF, 0, 0, 0]);
                }
                foreach (var w in words) { _out.Add((byte)w); _out.Add((byte)(w >> 8)); }
                _out.Add((byte)bytes.Count);
                _out.Add((byte)(bytes.Count >> 8));
                _out.AddRange(bytes);

                if (!andX) break;
                var next = _req[block + 1];
                if (next == 0xFF) break;
                block = W(block, 1);
                cmd = next;
                if (block <= 32 || block >= _req.Length) break;
            }
            return [.. _out];
        }

        // ---- commands ----

        void Handle(byte cmd, int b, int start, bool andX, List<ushort> w, List<byte> o)
        {
            switch (cmd)
            {
                case 0x72: Negotiate(b, w, o); break;
                case 0x73: o.AddRange(Ascii("Windows\0Virarth\0WORKGROUP\0")); w.Add(0); SetUid(1); break;
                case 0x75: TreeConnect(b, w, o); break;
                case 0x71: case 0x74: break;                                  // tree disconnect, logoff
                case 0x2B:                                                    // echo
                {
                    w.Add(1);
                    var n = ByteCount(b);
                    o.AddRange(_req.AsSpan(BytesStart(b), n).ToArray());
                    break;
                }
                case 0x2D: OpenAndX(b, w); break;
                case 0x02: OpenCore(b, w); break;
                case 0x03: case 0x0F: CreateCore(b, w, cmd == 0x0F); break;
                case 0x04: Close(b); break;
                case 0x05: if (W(b, 0) != 0xFFFF) File(W(b, 0)).Flush(); else foreach (var f in _files.Values) f.Flush(); break;
                case 0x06: Delete(b); break;
                case 0x07: Rename(b); break;
                case 0x08: QueryInformation(b, w); break;
                case 0x09: SetInformation(b); break;
                case 0x0A: ReadCore(b, w, o); break;
                case 0x0B: WriteCore(b, w); break;
                case 0x00: CreateDirectory(Path(b, 1)); break;
                case 0x01: DeleteDirectory(Path(b, 1)); break;
                case 0x10: if (!Directory.Exists(Path(b, 1))) throw BadPath; break;
                case 0x12: Seek(b, w); break;
                case 0x22: SetInformation2(b); break;
                case 0x23: QueryInformation2(b, w); break;
                case 0x24: break;                                             // locking: always granted
                case 0x2E: ReadAndX(b, start, w, o); break;
                case 0x2F: WriteAndX(b, w); break;
                case 0x34: _searches.Remove(W(b, 0)); break;                  // find close
                case 0x80: DiskInfo(w); break;
                case 0x32: Trans2(b, start, w, o); break;
                default:
                    Console.WriteLine($"smb: unsupported command 0x{cmd:X2}");
                    throw new SmbError(2, 0xFFFF);
            }
        }

        void SetUid(ushort uid) { _out[28] = (byte)uid; _out[29] = (byte)(uid >> 8); }

        static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

        // Asks for challenge/response passwords and sends a challenge, but checks no response. NT 4.0 SP3 and later
        // (Windows 2000 too) refuse to send a plain-text password, so with "plain text" they failed with error 1326.
        void Negotiate(int b, List<ushort> w, List<byte> o)
        {
            var pos = BytesStart(b);
            var end = pos + ByteCount(b);
            var dialects = new List<string>();
            while (pos < end && _req[pos] == 2) { pos++; dialects.Add(Encoding.ASCII.GetString(_req, pos, Array.IndexOf(_req, (byte)0, pos) - pos)); pos = Array.IndexOf(_req, (byte)0, pos) + 1; }
            var index = -1;
            foreach (var want in new[] { "LANMAN2.1", "DOS LANMAN2.1", "LM1.2X002", "DOS LM1.2X002" })
                if ((index = dialects.IndexOf(want)) >= 0) break;
            if (index < 0)
            {
                Console.WriteLine($"smb: no dialect in common ({string.Join(", ", dialects)})");
                w.Add(0xFFFF);
                return;
            }
            var now = DateTime.Now;
            var (date, time) = DosDateTime(now);
            w.AddRange([
                (ushort)index,
                2,                    // share-level security, challenge/response passwords (none are checked)
                61440,                // max buffer
                10,                   // max pending requests
                1,                    // virtual circuits
                0,                    // no raw read/write
                0, 0,                 // session key
                time, date,
                (ushort)(short)-(int)TimeZoneInfo.Local.GetUtcOffset(now).TotalMinutes,
                8,                    // encryption key (challenge) length
                0,
            ]);
            o.AddRange(RandomNumberGenerator.GetBytes(8));
        }

        void TreeConnect(int b, List<ushort> w, List<byte> o)
        {
            var pos = BytesStart(b) + W(b, 3);              // skip the password
            var path = Str(ref pos);
            var share = path[(path.LastIndexOf('\\') + 1)..];
            var ipc = share.Equals("IPC$", StringComparison.OrdinalIgnoreCase);
            if (!ipc)
            {
                _share = FindShare(share);
                if (_share is null)
                {
                    Console.WriteLine($"smb: no such share: {path}");
                    throw new SmbError(2, 6);
                }
            }
            var tid = (ushort)(ipc ? 2 : 1);
            _out[24] = (byte)tid; _out[25] = (byte)(tid >> 8);
            w.Add(1);                                      // search bits supported
            o.AddRange(Ascii(ipc ? "IPC\0\0" : "A:\0NTFS\0"));
        }

        string? Path(int b, int skipFormat)
        {
            var pos = BytesStart(b) + skipFormat;
            return HostPath(Str(ref pos));
        }

        FileStream File(ushort fid) => _files.TryGetValue(fid, out var f) ? f : throw BadFid;

        ushort AddFile(FileStream fs)
        {
            while (_files.ContainsKey(_nextFid) || _nextFid == 0) _nextFid++;
            _files[_nextFid] = fs;
            return _nextFid++;
        }

        static FileStream OpenStream(string path, FileMode mode, int access)
        {
            var fa = (access & 7) switch { 1 => FileAccess.Write, 2 => FileAccess.ReadWrite, _ => FileAccess.Read };
            if (mode != FileMode.Open && fa == FileAccess.Read) fa = FileAccess.ReadWrite;
            try
            {
                return new FileStream(path, mode, fa, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (UnauthorizedAccessException) when (fa != FileAccess.Read && mode == FileMode.Open)
            {
                throw NoAccess;                            // read-only file opened for writing
            }
        }

        void OpenAndX(int b, List<ushort> w)
        {
            var access = W(b, 3);
            var openFunc = W(b, 8);
            var path = HostPath(StrAt(BytesStart(b))) ?? throw BadPath;
            if (Directory.Exists(path)) throw NoAccess;
            var exists = System.IO.File.Exists(path);
            ushort action;
            FileMode mode;
            if (exists)
            {
                switch (openFunc & 3)
                {
                    case 1: mode = FileMode.Open; action = 1; break;
                    case 2: mode = FileMode.Truncate; action = 3; break;
                    default: throw FileExists;
                }
            }
            else
            {
                if ((openFunc & 0x10) == 0) throw BadFile;
                if (!Directory.Exists(System.IO.Path.GetDirectoryName(path))) throw BadPath;
                mode = FileMode.CreateNew; action = 2;
            }
            var fs = OpenStream(path, mode, access);
            var fid = AddFile(fs);
            var info = new FileInfo(path);
            var size = (uint)Math.Min(info.Length, uint.MaxValue);
            var mtime = UTime(info.LastWriteTime);
            w.AddRange([fid, Attr(info), (ushort)mtime, (ushort)(mtime >> 16), (ushort)size, (ushort)(size >> 16),
                        (ushort)(access & 7), 0, 0, action, 0, 0, 0]);
        }

        string StrAt(int pos) => Str(ref pos);

        void OpenCore(int b, List<ushort> w)
        {
            var path = Path(b, 1) ?? throw BadPath;
            if (!System.IO.File.Exists(path)) throw Directory.Exists(path) ? NoAccess : BadFile;
            var access = W(b, 0);
            var fid = AddFile(OpenStream(path, FileMode.Open, access));
            var info = new FileInfo(path);
            var size = (uint)Math.Min(info.Length, uint.MaxValue);
            var mtime = UTime(info.LastWriteTime);
            w.AddRange([fid, Attr(info), (ushort)mtime, (ushort)(mtime >> 16), (ushort)size, (ushort)(size >> 16), (ushort)(access & 7)]);
        }

        void CreateCore(int b, List<ushort> w, bool createNew)
        {
            var path = Path(b, 1) ?? throw BadPath;
            if (createNew && System.IO.File.Exists(path)) throw FileExists;
            w.Add(AddFile(OpenStream(path, FileMode.Create, 2)));
        }

        void Close(int b)
        {
            var fid = W(b, 0);
            var fs = File(fid);
            var path = fs.Name;
            fs.Dispose();
            _files.Remove(fid);
            var t = D(b, 1);
            if (t is not 0 and not 0xFFFFFFFF)
                try { System.IO.File.SetLastWriteTime(path, FromUTime(t)); } catch (IOException) { }
        }

        void Delete(int b)
        {
            var pos = BytesStart(b) + 1;
            var name = Str(ref pos);
            foreach (var path in Matches(name, files: true, dirs: false))
            {
                var info = new FileInfo(path);
                if (info.IsReadOnly) throw NoAccess;
                info.Delete();
            }
        }

        static void CreateDirectory(string? path)
        {
            if (path is null) throw BadPath;
            if (Directory.Exists(path) || System.IO.File.Exists(path)) throw FileExists;
            Directory.CreateDirectory(path);
        }

        static void DeleteDirectory(string? path)
        {
            if (path is null || !Directory.Exists(path)) throw BadPath;
            if (Directory.EnumerateFileSystemEntries(path).Any()) throw new SmbError(1, 145);   // not empty
            Directory.Delete(path);
        }

        void Rename(int b)
        {
            var pos = BytesStart(b) + 1;
            var from = HostPath(Str(ref pos)) ?? throw BadPath;
            pos++;
            var to = HostPath(Str(ref pos)) ?? throw BadPath;
            var differOnlyInCase = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
            if (!differOnlyInCase && (System.IO.File.Exists(to) || Directory.Exists(to))) throw FileExists;
            if (Directory.Exists(from)) Directory.Move(from, to);
            else if (System.IO.File.Exists(from)) System.IO.File.Move(from, to);
            else throw BadFile;
        }

        FileSystemInfo Info(string? path)
        {
            if (path is null) throw BadPath;
            if (Directory.Exists(path)) return new DirectoryInfo(path);
            if (System.IO.File.Exists(path)) return new FileInfo(path);
            throw BadFile;
        }

        void QueryInformation(int b, List<ushort> w)
        {
            var info = Info(Path(b, 1));
            var size = Size(info);
            var mtime = UTime(info.LastWriteTime);
            w.AddRange([Attr(info), (ushort)mtime, (ushort)(mtime >> 16), (ushort)size, (ushort)(size >> 16), 0, 0, 0, 0, 0]);
        }

        void SetInformation(int b)
        {
            var info = Info(Path(b, 1));
            SetAttr(info, W(b, 0));
            var t = D(b, 1);
            if (t != 0) info.LastWriteTime = FromUTime(t);
        }

        void ReadCore(int b, List<ushort> w, List<byte> o)
        {
            var fs = File(W(b, 0));
            var data = ReadAt(fs, D(b, 2), W(b, 1));
            w.AddRange([(ushort)data.Length, 0, 0, 0, 0]);
            o.Add(1);
            o.Add((byte)data.Length);
            o.Add((byte)(data.Length >> 8));
            o.AddRange(data);
        }

        static byte[] ReadAt(FileStream fs, long offset, int count)
        {
            var buf = new byte[Math.Max(0, Math.Min(count, fs.Length - offset))];
            fs.Position = offset;
            var n = 0;
            while (n < buf.Length && fs.Read(buf, n, buf.Length - n) is var r and > 0) n += r;
            return n == buf.Length ? buf : buf[..n];
        }

        void WriteCore(int b, List<ushort> w)
        {
            var fs = File(W(b, 0));
            var count = W(b, 1);
            var offset = D(b, 2);
            if (count == 0) fs.SetLength(offset);
            else
            {
                fs.Position = offset;
                fs.Write(_req, BytesStart(b) + 3, count);
            }
            w.Add(count);
        }

        void Seek(int b, List<ushort> w)
        {
            var fs = File(W(b, 0));
            var offset = (int)D(b, 2);
            var pos = W(b, 1) switch { 1 => fs.Position + offset, 2 => fs.Length + offset, _ => offset };
            fs.Position = Math.Max(0, pos);
            w.AddRange([(ushort)fs.Position, (ushort)(fs.Position >> 16)]);
        }

        void SetInformation2(int b)
        {
            var fs = File(W(b, 0));
            if (W(b, 5) != 0) System.IO.File.SetLastWriteTime(fs.Name, FromDos(W(b, 5), W(b, 6)));
        }

        void QueryInformation2(int b, List<ushort> w)
        {
            var info = new FileInfo(File(W(b, 0)).Name);
            var (cd, ct) = DosDateTime(info.CreationTime);
            var (ad, at) = DosDateTime(info.LastAccessTime);
            var (wd, wt) = DosDateTime(info.LastWriteTime);
            var size = Size(info);
            w.AddRange([cd, ct, ad, at, wd, wt, (ushort)size, (ushort)(size >> 16), (ushort)size, (ushort)(size >> 16), Attr(info)]);
        }

        void ReadAndX(int b, int start, List<ushort> w, List<byte> o)
        {
            var fs = File(W(b, 2));
            var data = ReadAt(fs, D(b, 3), Math.Min((int)W(b, 5), 61440));
            var dataOffset = start + 1 + 2 * 12 + 2;
            w.AddRange([0, 0, 0, (ushort)data.Length, (ushort)dataOffset, 0, 0, 0, 0, 0]);
            o.AddRange(data);
        }

        void WriteAndX(int b, List<ushort> w)
        {
            var fs = File(W(b, 2));
            var offset = D(b, 3);
            var count = W(b, 10);
            var dataOffset = W(b, 11);
            if (dataOffset + count > _req.Length) throw new SmbError(1, 87);
            fs.Position = offset;
            fs.Write(_req, dataOffset, count);
            if ((W(b, 7) & 1) != 0) fs.Flush(true);    // write-through
            w.AddRange([count, 0xFFFF, 0, 0]);
        }

        void DiskInfo(List<ushort> w)
        {
            var (total, free) = Space();
            const long unit = 64 * 512;
            w.AddRange([(ushort)Math.Min(total / unit, 0xFFFF), 64, 512, (ushort)Math.Min(free / unit, 0xFFFF), 0]);
        }

        (long Total, long Free) Space()
        {
            try
            {
                var d = new DriveInfo(System.IO.Path.GetPathRoot(Root)!);
                return (d.TotalSize, d.AvailableFreeSpace);
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return (1L << 30, 1L << 29); }
        }

        // ---- TRANSACTION2 ----

        void Trans2(int b, int start, List<ushort> w, List<byte> o)
        {
            var totalParams = W(b, 0);
            var totalData = W(b, 1);
            var maxData = W(b, 3);
            var paramCount = W(b, 9);
            var paramOffset = W(b, 10);
            var dataCount = W(b, 11);
            var dataOffset = W(b, 12);
            var sub = W(b, 14);
            if (totalParams > paramCount || totalData > dataCount)
            {
                Console.WriteLine($"smb: TRANS2 0x{sub:X2} split over several messages, not supported");
                throw new SmbError(2, 0xFFFF);
            }
            var p = _req.AsSpan(paramOffset, paramCount).ToArray();
            var d = _req.AsSpan(dataOffset, dataCount).ToArray();
            var rp = new List<byte>();
            var rd = new List<byte>();
            switch (sub)
            {
                case 0x01: FindFirst(p, maxData, rp, rd); break;
                case 0x02: FindNext(p, maxData, rp, rd); break;
                case 0x03: FsInfo(U16(p, 0), rd); break;
                case 0x05:
                {
                    var pos = 6;
                    var path = HostPath(StrIn(p, ref pos));
                    PathInfo(Info(path), U16(p, 0), rp, rd);
                    break;
                }
                case 0x07: PathInfo(Info(File(U16(p, 0)).Name), U16(p, 2), rp, rd); break;
                case 0x06:
                {
                    var pos = 6;
                    var path = HostPath(StrIn(p, ref pos)) ?? throw BadPath;
                    SetPathInfo(path, null, U16(p, 0), d);
                    rp.AddRange([0, 0]);
                    break;
                }
                case 0x08:
                {
                    var fs = File(U16(p, 0));
                    SetPathInfo(fs.Name, fs, U16(p, 2), d);
                    rp.AddRange([0, 0]);
                    break;
                }
                case 0x0D:
                {
                    var pos = 4;
                    Directory.CreateDirectory(HostPath(StrIn(p, ref pos)) ?? throw BadPath);
                    rp.AddRange([0, 0]);
                    break;
                }
                default:
                    Console.WriteLine($"smb: unsupported TRANS2 0x{sub:X2}");
                    throw new SmbError(2, 0xFFFF);
            }

            var bytesStart = start + 1 + 2 * 10 + 2;
            var pOff = Align4(bytesStart);
            var dOff = Align4(pOff + rp.Count);
            w.AddRange([(ushort)rp.Count, (ushort)rd.Count, 0, (ushort)rp.Count, (ushort)pOff, 0,
                        (ushort)rd.Count, (ushort)dOff, 0, 0]);
            o.AddRange(new byte[pOff - bytesStart]);
            o.AddRange(rp);
            o.AddRange(new byte[dOff - pOff - rp.Count]);
            o.AddRange(rd);
        }

        static int Align4(int x) => (x + 3) & ~3;
        static ushort U16(byte[] b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
        static uint U32(byte[] b, int i) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));

        string StrIn(byte[] b, ref int pos)
        {
            var end = Array.IndexOf(b, (byte)0, pos);
            if (end < 0) end = b.Length;
            var s = Enc.GetString(b, pos, end - pos);
            pos = end + 1;
            return s;
        }

        static void Put16(List<byte> o, int v) { o.Add((byte)v); o.Add((byte)(v >> 8)); }
        static void Put32(List<byte> o, long v) { Put16(o, (int)(v & 0xFFFF)); Put16(o, (int)((v >> 16) & 0xFFFF)); }
        static void Put64(List<byte> o, long v) { Put32(o, v & 0xFFFFFFFF); Put32(o, (long)((ulong)v >> 32)); }

        void FindFirst(byte[] p, int maxData, List<byte> rp, List<byte> rd)
        {
            var attrs = U16(p, 0);
            var count = U16(p, 2);
            var flags = U16(p, 4);
            var level = U16(p, 6);
            var pos = 12;
            var pattern = StrIn(p, ref pos);
            var slash = pattern.LastIndexOf('\\');
            var dir = HostPath(slash >= 0 ? pattern[..slash] : "") ?? throw BadPath;
            var mask = pattern[(slash + 1)..];
            if (!Directory.Exists(dir)) throw BadPath;

            var entries = new List<(string, FileSystemInfo)>();
            var dirInfo = new DirectoryInfo(dir);
            var isRoot = dir.Length == Root.Length;
            if (!isRoot && (attrs & 0x10) != 0)
            {
                if (WildMatch(mask, ".")) entries.Add((".", dirInfo));
                if (WildMatch(mask, "..")) entries.Add(("..", dirInfo.Parent ?? dirInfo));
            }
            foreach (var info in dirInfo.EnumerateFileSystemInfos())
            {
                if (!WildMatch(mask, info.Name)) continue;
                var a = Attr(info);
                if ((a & 0x10) != 0 && (attrs & 0x10) == 0) continue;
                if ((a & 0x02) != 0 && (attrs & 0x02) == 0) continue;
                if ((a & 0x04) != 0 && (attrs & 0x04) == 0) continue;
                entries.Add((info.Name, info));
            }
            if (entries.Count == 0) throw BadFile;
            var search = new Search(entries);
            var sid = _nextSid++;
            if (_nextSid == 0) _nextSid = 1;
            _searches[sid] = search;
            var (n, end, last) = FillEntries(search, level, flags, count, maxData, rd);
            if ((flags & 1) != 0 || (end && (flags & 2) != 0)) _searches.Remove(sid);
            Put16(rp, sid); Put16(rp, n); Put16(rp, end ? 1 : 0); Put16(rp, 0); Put16(rp, last);
        }

        void FindNext(byte[] p, int maxData, List<byte> rp, List<byte> rd)
        {
            var sid = U16(p, 0);
            var count = U16(p, 2);
            var level = U16(p, 4);
            var flags = U16(p, 10);
            if (!_searches.TryGetValue(sid, out var search)) throw BadFid;
            if (search.Next >= search.Entries.Count) throw NoFiles;
            var (n, end, last) = FillEntries(search, level, flags, count, maxData, rd);
            if ((flags & 1) != 0 || (end && (flags & 2) != 0)) _searches.Remove(sid);
            Put16(rp, n); Put16(rp, end ? 1 : 0); Put16(rp, 0); Put16(rp, last);
        }

        (int Count, bool End, int LastOffset) FillEntries(Search s, int level, int flags, int max, int maxData, List<byte> rd)
        {
            var n = 0;
            var last = 0;
            var prevStart = -1;
            while (s.Next < s.Entries.Count && n < Math.Max(1, max))
            {
                var (name, info) = s.Entries[s.Next];
                var entry = Entry(level, flags, s.Next + 1, name, info);
                if (entry is null)
                {
                    Console.WriteLine($"smb: unsupported find level 0x{level:X}");
                    throw new SmbError(1, 124);
                }
                if (level >= 0x101) while (rd.Count % 4 != 0) rd.Add(0);
                if (rd.Count + entry.Length > maxData && n > 0) break;
                if (level >= 0x101 && prevStart >= 0)
                    BinaryPrimitives.WriteInt32LittleEndian(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rd)[prevStart..], rd.Count - prevStart);
                prevStart = last = rd.Count;
                rd.AddRange(entry);
                s.Next++;
                n++;
            }
            return (n, s.Next >= s.Entries.Count, last);
        }

        byte[]? Entry(int level, int flags, int index, string name, FileSystemInfo info)
        {
            var e = new List<byte>();
            var nameBytes = Enc.GetBytes(name);
            var size = Size(info);
            switch (level)
            {
                case 1:
                case 2:
                {
                    if ((flags & 4) != 0) Put32(e, index);
                    PutDos(e, info.CreationTime); PutDos(e, info.LastAccessTime); PutDos(e, info.LastWriteTime);
                    Put32(e, size); Put32(e, size); Put16(e, Attr(info));
                    if (level == 2) Put32(e, 0);
                    e.Add((byte)Math.Min(nameBytes.Length, 255));
                    e.AddRange(nameBytes.Take(255));
                    e.Add(0);
                    return [.. e];
                }
                case 0x101: case 0x102: case 0x104:
                {
                    Put32(e, 0); Put32(e, index);
                    PutNt(e, info);
                    Put64(e, size); Put64(e, size); Put32(e, Attr(info));
                    Put32(e, nameBytes.Length);
                    if (level >= 0x102) Put32(e, 0);
                    if (level == 0x104) { e.Add(0); e.Add(0); e.AddRange(new byte[24]); }
                    e.AddRange(nameBytes);
                    return [.. e];
                }
                case 0x103:
                    Put32(e, 0); Put32(e, index); Put32(e, nameBytes.Length); e.AddRange(nameBytes);
                    return [.. e];
            }
            return null;
        }

        void PathInfo(FileSystemInfo info, int level, List<byte> rp, List<byte> rd)
        {
            var size = Size(info);
            rp.AddRange([0, 0]);
            switch (level)
            {
                case 1: case 2:
                    PutDos(rd, info.CreationTime); PutDos(rd, info.LastAccessTime); PutDos(rd, info.LastWriteTime);
                    Put32(rd, size); Put32(rd, size); Put16(rd, Attr(info));
                    if (level == 2) Put32(rd, 0);
                    break;
                case 3: case 4: Put32(rd, 4); break;                   // no extended attributes
                case 6: break;                                          // name is valid
                case 0x101: PutNt(rd, info); Put32(rd, Attr(info)); Put32(rd, 0); break;
                case 0x102:
                    Put64(rd, size); Put64(rd, size); Put32(rd, 1); rd.Add(0); rd.Add((byte)(info is DirectoryInfo ? 1 : 0)); Put16(rd, 0);
                    break;
                case 0x103: Put32(rd, 0); break;
                case 0x104:
                {
                    var nb = Enc.GetBytes(info.Name);
                    Put32(rd, nb.Length); rd.AddRange(nb);
                    break;
                }
                default:
                    Console.WriteLine($"smb: unsupported query info level 0x{level:X}");
                    throw new SmbError(1, 124);
            }
        }

        void SetPathInfo(string path, FileStream? fs, int level, byte[] d)
        {
            var info = Info(path);
            switch (level)
            {
                case 1 when d.Length >= 12:
                    if (U16(d, 8) != 0) info.LastWriteTime = FromDos(U16(d, 8), U16(d, 10));
                    break;
                case 0x101 when d.Length >= 36:
                {
                    var write = BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(16));
                    if (write is > 0 and not -1) info.LastWriteTimeUtc = DateTime.FromFileTimeUtc(write);
                    var attrs = U32(d, 32);
                    if (attrs != 0) SetAttr(info, (ushort)attrs);
                    break;
                }
                case 0x104 when d.Length >= 8:
                {
                    var length = BinaryPrimitives.ReadInt64LittleEndian(d);
                    if (fs is not null) fs.SetLength(length);
                    else { using var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); f.SetLength(length); }
                    break;
                }
                default: break;                                         // allocation size etc.: nothing to do
            }
        }

        void FsInfo(int level, List<byte> rd)
        {
            var (total, free) = Space();
            const long unit = 64 * 512;
            switch (level)
            {
                case 1:
                    Put32(rd, 0); Put32(rd, 64); Put32(rd, Math.Min(total / unit, uint.MaxValue));
                    Put32(rd, Math.Min(free / unit, uint.MaxValue)); Put16(rd, 512);
                    break;
                case 2:
                {
                    var label = Ascii(_share?.Name ?? "VIRARTH");
                    Put32(rd, 0x4B4F424F); rd.Add((byte)label.Length); rd.AddRange(label); rd.Add(0);
                    break;
                }
                case 0x102:
                {
                    var label = Ascii(_share?.Name ?? "VIRARTH");
                    Put64(rd, 0); Put32(rd, 0x4B4F424F); Put32(rd, label.Length); Put16(rd, 0); rd.AddRange(label);
                    break;
                }
                case 0x103: Put64(rd, total / unit); Put64(rd, free / unit); Put32(rd, 64); Put32(rd, 512); break;
                case 0x104: Put32(rd, 7); Put32(rd, 0); break;
                case 0x105: Put32(rd, 3); Put32(rd, 255); Put32(rd, 4); rd.AddRange(Ascii("NTFS")); break;
                default:
                    Console.WriteLine($"smb: unsupported fs info level 0x{level:X}");
                    throw new SmbError(1, 124);
            }
        }

        // ---- names, attributes, times ----

        IEnumerable<string> Matches(string name, bool files, bool dirs)
        {
            var slash = name.LastIndexOf('\\');
            var dir = HostPath(slash >= 0 ? name[..slash] : "") ?? throw BadPath;
            var mask = name[(slash + 1)..];
            if (mask.IndexOfAny(['*', '?']) < 0)
            {
                var path = HostPath(name) ?? throw BadPath;
                if (files && System.IO.File.Exists(path) || dirs && Directory.Exists(path)) return [path];
                throw BadFile;
            }
            if (!Directory.Exists(dir)) throw BadPath;
            var list = new DirectoryInfo(dir).EnumerateFileSystemInfos()
                .Where(i => (i is DirectoryInfo ? dirs : files) && WildMatch(mask, i.Name))
                .Select(i => i.FullName).ToList();
            return list.Count > 0 ? list : throw BadFile;
        }

        // DOS wildcards: '*' any run, '?' one character, "*.*" everything.
        static bool WildMatch(string mask, string name)
        {
            if (mask is "*" or "*.*" or "") return true;
            var re = "^" + Regex.Escape(mask).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            if (mask.EndsWith(".*")) re = "^" + Regex.Escape(mask[..^2]).Replace(@"\*", ".*").Replace(@"\?", ".") + @"(\..*)?$";
            return Regex.IsMatch(name, re, RegexOptions.IgnoreCase);
        }

        static ushort Attr(FileSystemInfo info)
        {
            var a = info.Attributes;
            ushort r = 0;
            if (a.HasFlag(FileAttributes.ReadOnly)) r |= 0x01;
            if (a.HasFlag(FileAttributes.Hidden)) r |= 0x02;
            if (a.HasFlag(FileAttributes.System)) r |= 0x04;
            if (a.HasFlag(FileAttributes.Directory)) r |= 0x10;
            if (a.HasFlag(FileAttributes.Archive)) r |= 0x20;
            return r;
        }

        static void SetAttr(FileSystemInfo info, ushort smb)
        {
            var a = info.Attributes & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
            if ((smb & 0x01) != 0) a |= FileAttributes.ReadOnly;
            if ((smb & 0x02) != 0) a |= FileAttributes.Hidden;
            if ((smb & 0x04) != 0) a |= FileAttributes.System;
            if ((smb & 0x20) != 0) a |= FileAttributes.Archive;
            if (a == 0) a = FileAttributes.Normal;
            info.Attributes = a;
        }

        static uint Size(FileSystemInfo info) => info is FileInfo f ? (uint)Math.Min(f.Length, uint.MaxValue) : 0;

        static (ushort Date, ushort Time) DosDateTime(DateTime t)
        {
            if (t.Year < 1980) t = new DateTime(1980, 1, 1);
            if (t.Year > 2107) t = new DateTime(2107, 12, 31);
            return ((ushort)(((t.Year - 1980) << 9) | (t.Month << 5) | t.Day),
                    (ushort)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2)));
        }

        static void PutDos(List<byte> o, DateTime t)
        {
            var (date, time) = DosDateTime(t);
            Put16(o, date);
            Put16(o, time);
        }

        static DateTime FromDos(ushort date, ushort time)
        {
            try
            {
                return new DateTime(1980 + (date >> 9), Math.Max(1, (date >> 5) & 15), Math.Max(1, date & 31),
                                    time >> 11, (time >> 5) & 63, (time & 31) * 2);
            }
            catch (ArgumentOutOfRangeException) { return DateTime.Now; }
        }

        static void PutNt(List<byte> o, FileSystemInfo info)
        {
            Put64(o, info.CreationTimeUtc.ToFileTimeUtc());
            Put64(o, info.LastAccessTimeUtc.ToFileTimeUtc());
            Put64(o, info.LastWriteTimeUtc.ToFileTimeUtc());
            Put64(o, info.LastWriteTimeUtc.ToFileTimeUtc());
        }

        // Seconds since 1970 in local time, as LANMAN servers send them.
        static uint UTime(DateTime local) =>
            (uint)Math.Clamp((local - new DateTime(1970, 1, 1)).TotalSeconds, 0, uint.MaxValue);

        static DateTime FromUTime(uint t) => new DateTime(1970, 1, 1).AddSeconds(t);
    }
}
