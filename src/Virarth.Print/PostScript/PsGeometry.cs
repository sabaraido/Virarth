namespace Virarth.Print.PostScript;

/// <summary>A PostScript matrix [a b c d e f]: x' = a x + c y + e, y' = b x + d y + f.</summary>
public readonly record struct Matrix(double A, double B, double C, double D, double E, double F)
{
    public static readonly Matrix Identity = new(1, 0, 0, 1, 0, 0);

    /// <summary>This, then <paramref name="m"/> (PostScript's <c>concatmatrix</c> order).</summary>
    public Matrix Then(Matrix m) => new(
        A * m.A + B * m.C, A * m.B + B * m.D,
        C * m.A + D * m.C, C * m.B + D * m.D,
        E * m.A + F * m.C + m.E, E * m.B + F * m.D + m.F);

    public (double x, double y) Apply(double x, double y) => (A * x + C * y + E, B * x + D * y + F);
    public (double x, double y) ApplyD(double x, double y) => (A * x + C * y, B * x + D * y);
    public double Det => A * D - B * C;

    public Matrix? Inverse()
    {
        var det = Det;
        if (Math.Abs(det) < 1e-300) return null;
        return new Matrix(D / det, -B / det, -C / det, A / det, (C * F - D * E) / det, (B * E - A * F) / det);
    }

    public static Matrix Translate(double x, double y) => new(1, 0, 0, 1, x, y);
    public static Matrix Scale(double x, double y) => new(x, 0, 0, y, 0, 0);
    public static Matrix Rotate(double deg)
    {
        var r = deg * Math.PI / 180;
        double c = Math.Cos(r), s = Math.Sin(r);
        if (Math.Abs(c) < 1e-12) c = 0;
        if (Math.Abs(s) < 1e-12) s = 0;
        return new(c, s, -s, c, 0, 0);
    }

    public static Matrix From(PsArray a)
    {
        if (a.Len != 6) throw new PsError("rangecheck");
        return new(PsInterp.Num(a[0]), PsInterp.Num(a[1]), PsInterp.Num(a[2]), PsInterp.Num(a[3]), PsInterp.Num(a[4]), PsInterp.Num(a[5]));
    }

    public void Store(PsArray a)
    {
        if (a.Len != 6) throw new PsError("rangecheck");
        a[0] = new PsReal(A); a[1] = new PsReal(B); a[2] = new PsReal(C); a[3] = new PsReal(D); a[4] = new PsReal(E); a[5] = new PsReal(F);
    }

    public PsArray ToArray() => new([new PsReal(A), new PsReal(B), new PsReal(C), new PsReal(D), new PsReal(E), new PsReal(F)]);
}

public enum SegOp : byte { Move, Line, Curve, Close }

public struct Seg
{
    public SegOp Op;
    public double X1, Y1, X2, Y2, X3, Y3;
}

/// <summary>A path, in device space (points, PDF's page space).</summary>
public sealed class PathData
{
    public readonly List<Seg> Segs;
    public PathData() => Segs = new();
    public PathData(PathData o) => Segs = new(o.Segs);
    public bool Empty => Segs.Count == 0;

    public void Move(double x, double y)
    {
        // A moveto right after another replaces it.
        if (Segs.Count > 0 && Segs[^1].Op == SegOp.Move) Segs[^1] = new Seg { Op = SegOp.Move, X1 = x, Y1 = y };
        else Segs.Add(new Seg { Op = SegOp.Move, X1 = x, Y1 = y });
    }
    public void Line(double x, double y) => Segs.Add(new Seg { Op = SegOp.Line, X1 = x, Y1 = y });
    public void Curve(double x1, double y1, double x2, double y2, double x3, double y3) =>
        Segs.Add(new Seg { Op = SegOp.Curve, X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, X3 = x3, Y3 = y3 });
    public void Close() { if (Segs.Count > 0 && Segs[^1].Op != SegOp.Close) Segs.Add(new Seg { Op = SegOp.Close }); }

    public PathData Transform(Matrix m)
    {
        var p = new PathData();
        foreach (var s in Segs)
        {
            var t = s;
            (t.X1, t.Y1) = m.Apply(s.X1, s.Y1);
            if (s.Op == SegOp.Curve) { (t.X2, t.Y2) = m.Apply(s.X2, s.Y2); (t.X3, t.Y3) = m.Apply(s.X3, s.Y3); }
            p.Segs.Add(t);
        }
        return p;
    }

    public (double x0, double y0, double x1, double y1)? Bounds()
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        var any = false;
        void Add(double x, double y) { any = true; x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        foreach (var s in Segs)
        {
            if (s.Op == SegOp.Close) continue;
            Add(s.X1, s.Y1);
            if (s.Op == SegOp.Curve) { Add(s.X2, s.Y2); Add(s.X3, s.Y3); }
        }
        return any ? (x0, y0, x1, y1) : null;
    }

    /// <summary>Curves made into lines (for <c>flattenpath</c> and <c>pathforall</c> users that expect it).</summary>
    public PathData Flatten()
    {
        var p = new PathData();
        double cx = 0, cy = 0;
        foreach (var s in Segs)
        {
            switch (s.Op)
            {
                case SegOp.Move: p.Move(s.X1, s.Y1); cx = s.X1; cy = s.Y1; break;
                case SegOp.Line: p.Line(s.X1, s.Y1); cx = s.X1; cy = s.Y1; break;
                case SegOp.Close: p.Close(); break;
                case SegOp.Curve:
                    for (var i = 1; i <= 16; i++)
                    {
                        var t = i / 16.0; var u = 1 - t;
                        p.Line(u * u * u * cx + 3 * u * u * t * s.X1 + 3 * u * t * t * s.X2 + t * t * t * s.X3,
                               u * u * u * cy + 3 * u * u * t * s.Y1 + 3 * u * t * t * s.Y2 + t * t * t * s.Y3);
                    }
                    cx = s.X3; cy = s.Y3;
                    break;
            }
        }
        return p;
    }
}

/// <summary>The clip: each node intersects its path with its parent's. Null is the whole page.</summary>
public sealed class ClipNode(ClipNode? parent, PathData path, bool evenOdd)
{
    public readonly ClipNode? Parent = parent;
    public readonly PathData Path = path;
    public readonly bool EvenOdd = evenOdd;
}

public readonly record struct PsColor(int N, double C0, double C1 = 0, double C2 = 0, double C3 = 0)
{
    public static readonly PsColor Black = new(1, 0);
    public double this[int i] => i switch { 0 => C0, 1 => C1, 2 => C2, _ => C3 };
}

public sealed class GState
{
    public Matrix Ctm = Matrix.Identity;
    public PathData Path = new();
    public (double x, double y)? Cur;          // device space
    public (double x, double y) SubStart;
    public ClipNode? Clip;
    public PsObj[] ColorSpace = [PsName.Of("DeviceGray")];
    public PsObj[] ColorComps = [PsInt.Of(0)];
    public PsColor Color = PsColor.Black;
    public PsObj? Pattern;
    public double LineWidth = 1, MiterLimit = 10, Flat = 1;
    public int LineCap, LineJoin;
    public double[] Dash = [];
    public double DashOffset;
    public PsDict? Font;
    public bool StrokeAdjust;
    public PsObj Transfer = new PsArray([], true);
    public bool SaveMark;      // made by 'save'

    public GState Clone()
    {
        var g = (GState)MemberwiseClone();
        g.Path = new PathData(Path);
        g.SaveMark = false;
        return g;
    }
}
