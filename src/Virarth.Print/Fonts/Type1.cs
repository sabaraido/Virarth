using Virarth.Print.PostScript;

namespace Virarth.Print.Fonts;

/// <summary>Type 1 charstrings (decrypted with 4330 and lenIV) to outlines in glyph space, with hints ignored.</summary>
public static class Type1
{
    public static byte[] Decrypt(ReadOnlySpan<byte> data, int lenIV)
    {
        ushort r = 4330;
        var o = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            var c = data[i];
            o[i] = (byte)(c ^ (r >> 8));
            r = (ushort)((c + r) * 52845 + 22719);
        }
        return lenIV < 0 ? data.ToArray() : o.AsSpan(Math.Min(lenIV, o.Length)).ToArray();
    }

    /// <summary>subr gives a subroutine's decrypted bytes, seac an accent glyph's charstring.</summary>
    public static (PathData path, double wx) Run(byte[] cs, Func<int, byte[]?> subr, Func<int, byte[]?> seac)
    {
        var st = new State { Subr = subr, Seac = seac };
        st.Exec(cs, 0);
        return (st.P, st.Wx);
    }

    sealed class State
    {
        public PathData P = new();
        public double X, Y, Sbx, Wx;
        public readonly List<double> S = new();
        public readonly Stack<double> Ps = new();
        public Func<int, byte[]?> Subr = _ => null, Seac = _ => null;
        bool _flex;
        readonly List<(double x, double y)> _flexPts = new();
        bool _done;
        bool _open;

        void MoveTo(double x, double y)
        {
            if (_flex) { _flexPts.Add((x, y)); X = x; Y = y; return; }
            if (_open) P.Close();
            X = x; Y = y;
            P.Move(x, y);
            _open = true;
        }
        void LineTo(double x, double y) { X = x; Y = y; P.Line(x, y); }

        public void Exec(byte[] cs, int depth)
        {
            if (depth > 10) return;
            var i = 0;
            while (i < cs.Length && !_done)
            {
                int v = cs[i++];
                if (v >= 32)
                {
                    if (v <= 246) S.Add(v - 139);
                    else if (v <= 250) { S.Add((v - 247) * 256 + cs[i++] + 108); }
                    else if (v <= 254) { S.Add(-(v - 251) * 256 - cs[i++] - 108); }
                    else { S.Add(cs[i] << 24 | cs[i + 1] << 16 | cs[i + 2] << 8 | cs[i + 3]); i += 4; }
                    continue;
                }
                double A(int k) => k < S.Count ? S[k] : 0;
                switch (v)
                {
                    case 13: Sbx = A(0); Wx = A(1); X = Sbx; Y = 0; S.Clear(); break;          // hsbw
                    case 9: if (_open) { P.Close(); _open = false; } S.Clear(); break;            // closepath
                    case 5: LineTo(X + A(0), Y + A(1)); S.Clear(); break;                          // rlineto
                    case 6: LineTo(X + A(0), Y); S.Clear(); break;                                 // hlineto
                    case 7: LineTo(X, Y + A(0)); S.Clear(); break;                                 // vlineto
                    case 8:                                                                         // rrcurveto
                    {
                        double x1 = X + A(0), y1 = Y + A(1), x2 = x1 + A(2), y2 = y1 + A(3), x3 = x2 + A(4), y3 = y2 + A(5);
                        P.Curve(x1, y1, x2, y2, x3, y3); X = x3; Y = y3; S.Clear(); break;
                    }
                    case 30:                                                                        // vhcurveto
                    {
                        double x1 = X, y1 = Y + A(0), x2 = x1 + A(1), y2 = y1 + A(2), x3 = x2 + A(3), y3 = y2;
                        P.Curve(x1, y1, x2, y2, x3, y3); X = x3; Y = y3; S.Clear(); break;
                    }
                    case 31:                                                                        // hvcurveto
                    {
                        double x1 = X + A(0), y1 = Y, x2 = x1 + A(1), y2 = y1 + A(2), x3 = x2, y3 = y2 + A(3);
                        P.Curve(x1, y1, x2, y2, x3, y3); X = x3; Y = y3; S.Clear(); break;
                    }
                    case 21: MoveTo(X + A(0), Y + A(1)); S.Clear(); break;                         // rmoveto
                    case 22: MoveTo(X + A(0), Y); S.Clear(); break;                                // hmoveto
                    case 4: MoveTo(X, Y + A(0)); S.Clear(); break;                                 // vmoveto
                    case 1: case 3: S.Clear(); break;                                               // hstem, vstem
                    case 10:                                                                        // callsubr
                    {
                        var n = (int)A(S.Count - 1);
                        S.RemoveAt(S.Count - 1);
                        if (Subr(n) is { } sub) Exec(sub, depth + 1);
                        break;
                    }
                    case 11: return;                                                                // return
                    case 14: if (_open) { P.Close(); _open = false; } _done = true; return;       // endchar
                    case 12:
                    {
                        var e = cs[i++];
                        switch (e)
                        {
                            case 0: case 1: case 2: S.Clear(); break;                               // dotsection, vstem3, hstem3
                            case 6:                                                                 // seac
                            {
                                double asb = A(0), adx = A(1), ady = A(2); int bchar = (int)A(3), achar = (int)A(4);
                                S.Clear();
                                var sbx = Sbx; var wx = Wx;
                                if (Seac(bchar) is { } b) { var sub = new State { Subr = Subr, Seac = Seac }; sub.Exec(b, depth + 1); P.Segs.AddRange(sub.P.Segs); }
                                if (Seac(achar) is { } a)
                                {
                                    var sub = new State { Subr = Subr, Seac = Seac }; sub.Exec(a, depth + 1);
                                    var dx = sbx - asb + adx;
                                    P.Segs.AddRange(sub.P.Transform(Matrix.Translate(dx, ady)).Segs);
                                }
                                Sbx = sbx; Wx = wx;
                                _done = true;
                                return;
                            }
                            case 7: Sbx = A(0); Wx = A(2); X = Sbx; Y = A(1); S.Clear(); break;   // sbw
                            case 12:                                                                // div
                            {
                                var b = S[^1]; var a = S[^2]; S.RemoveRange(S.Count - 2, 2);
                                S.Add(b == 0 ? 0 : a / b); break;
                            }
                            case 16:                                                                // callothersubr
                            {
                                var oth = (int)S[^1]; var n = (int)S[^2];
                                S.RemoveRange(S.Count - 2, 2);
                                var args = S.GetRange(Math.Max(0, S.Count - n), Math.Min(n, S.Count));
                                S.RemoveRange(Math.Max(0, S.Count - n), Math.Min(n, S.Count));
                                switch (oth)
                                {
                                    case 1: _flex = true; _flexPts.Clear(); break;
                                    case 2: break;
                                    case 0:
                                        _flex = false;
                                        if (_flexPts.Count >= 7)
                                        {
                                            var f = _flexPts;
                                            P.Curve(f[1].x, f[1].y, f[2].x, f[2].y, f[3].x, f[3].y);
                                            P.Curve(f[4].x, f[4].y, f[5].x, f[5].y, f[6].x, f[6].y);
                                            X = f[6].x; Y = f[6].y;
                                        }
                                        Ps.Push(args.Count > 2 ? args[2] : Y); Ps.Push(args.Count > 1 ? args[1] : X);
                                        break;
                                    case 3: Ps.Push(3); break;
                                    default: for (var k = args.Count - 1; k >= 0; k--) Ps.Push(args[k]); break;
                                }
                                break;
                            }
                            case 17: S.Add(Ps.Count > 0 ? Ps.Pop() : 0); break;                     // pop
                            case 33: X = A(0); Y = A(1); S.Clear(); break;                          // setcurrentpoint
                            default: S.Clear(); break;
                        }
                        break;
                    }
                    default: S.Clear(); break;
                }
            }
        }
    }
}
