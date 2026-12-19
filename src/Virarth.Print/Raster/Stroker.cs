using Virarth.Print.PostScript;

namespace Virarth.Print.Raster;

/// <summary>A stroke as a fill: flattened and dashed in user space, pieces filled nonzero; under a pixel = one pixel wide.</summary>
static class Stroker
{
    public static PathData Outline(PathData userPath, Matrix toPx, StrokeStyle st)
    {
        var scale = Math.Sqrt(Math.Abs(toPx.Det));
        var hw = st.Width / 2;
        if (scale > 0 && st.Width * scale < 1) hw = 0.5 / scale;
        var tol = scale > 0 ? 0.2 / scale : 0.2;
        var lines = Polylines(userPath, tol);
        if (st.Dash.Length > 0 && st.Dash.Any(d => d > 0)) lines = Dash(lines, st.Dash.Select(Math.Abs).ToArray(), st.DashOffset);
        var outp = new PathData();
        var arcSteps = (int)Math.Clamp(Math.Ceiling(Math.Sqrt(hw * scale) * 4), 8, 64);
        foreach (var (pts, closed) in lines)
        {
            if (pts.Count == 1 || pts.All(p => Near(p, pts[0])))
            {
                // A single point: a dot for round caps, a square for square caps.
                if (st.Cap == 1) Polygon(outp, Circle(pts[0], hw, arcSteps), toPx);
                else if (st.Cap == 2) Polygon(outp, [(pts[0].x - hw, pts[0].y - hw), (pts[0].x + hw, pts[0].y - hw), (pts[0].x + hw, pts[0].y + hw), (pts[0].x - hw, pts[0].y + hw)], toPx);
                continue;
            }
            var p = Dedupe(pts);
            var n = p.Count;
            var segs = closed ? n : n - 1;
            for (var i = 0; i < segs; i++)
            {
                var a = p[i]; var b = p[(i + 1) % n];
                var (nx, ny) = Normal(a, b, hw);
                var (ax, ay) = a; var (bx, by) = b;
                if (!closed && st.Cap == 2)
                {
                    var (dx, dy) = Dir(a, b, hw);
                    if (i == 0) { ax -= dx; ay -= dy; }
                    if (i == segs - 1) { bx += dx; by += dy; }
                }
                Polygon(outp, [(ax + nx, ay + ny), (bx + nx, by + ny), (bx - nx, by - ny), (ax - nx, ay - ny)], toPx);
            }
            // Joins at the inner points (and where a closed path meets itself).
            for (var i = closed ? 0 : 1; i < (closed ? n : n - 1); i++)
                Join(outp, p[(i - 1 + n) % n], p[i], p[(i + 1) % n], hw, st, arcSteps, toPx);
            if (!closed && st.Cap == 1)
            {
                Polygon(outp, Circle(p[0], hw, arcSteps), toPx);
                Polygon(outp, Circle(p[n - 1], hw, arcSteps), toPx);
            }
        }
        return outp;
    }

    static bool Near((double x, double y) a, (double x, double y) b) => Math.Abs(a.x - b.x) < 1e-9 && Math.Abs(a.y - b.y) < 1e-9;

    static List<(double x, double y)> Dedupe(List<(double x, double y)> pts)
    {
        var r = new List<(double x, double y)> { pts[0] };
        foreach (var p in pts.Skip(1)) if (!Near(p, r[^1])) r.Add(p);
        return r;
    }

    static (double, double) Dir((double x, double y) a, (double x, double y) b, double len)
    {
        double dx = b.x - a.x, dy = b.y - a.y, l = Math.Sqrt(dx * dx + dy * dy);
        return l == 0 ? (0, 0) : (dx / l * len, dy / l * len);
    }

    static (double, double) Normal((double x, double y) a, (double x, double y) b, double len)
    {
        var (dx, dy) = Dir(a, b, len);
        return (-dy, dx);
    }

    static void Join(PathData outp, (double x, double y) a, (double x, double y) p, (double x, double y) b, double hw, StrokeStyle st, int steps, Matrix toPx)
    {
        if (st.Join == 1) { Polygon(outp, Circle(p, hw, steps), toPx); return; }
        var (n0x, n0y) = Normal(a, p, hw);
        var (n1x, n1y) = Normal(p, b, hw);
        // Both sides: the inner one lies under the segments anyway.
        foreach (var sgn in (int[])[1, -1])
        {
            var o0 = (p.x + sgn * n0x, p.y + sgn * n0y);
            var o1 = (p.x + sgn * n1x, p.y + sgn * n1y);
            Polygon(outp, [p, o0, o1], toPx);
            if (st.Join != 0) continue;
            // Miter: where the two outer edges meet, unless that is longer than the limit allows.
            double bx = sgn * (n0x + n1x), by = sgn * (n0y + n1y), bl = Math.Sqrt(bx * bx + by * by);
            if (bl < 1e-12) continue;
            bx /= bl; by /= bl;
            var cos = (bx * sgn * n0x + by * sgn * n0y) / hw;
            if (cos <= 1e-9 || 1 / cos > st.Miter) continue;
            var len = hw / cos;
            Polygon(outp, [p, o0, (p.x + bx * len, p.y + by * len), o1], toPx);
        }
    }

    static List<(double x, double y)> Circle((double x, double y) c, double r, int n)
    {
        var pts = new List<(double x, double y)>(n);
        for (var i = 0; i < n; i++)
        {
            var t = 2 * Math.PI * i / n;
            pts.Add((c.x + r * Math.Cos(t), c.y + r * Math.Sin(t)));
        }
        return pts;
    }

    /// <summary>Adds a polygon taken to pixels, always turned the same way (so nonzero makes the union).</summary>
    static void Polygon(PathData outp, IReadOnlyList<(double x, double y)> pts, Matrix toPx)
    {
        var q = pts.Select(p => toPx.Apply(p.x, p.y)).ToList();
        double area = 0;
        for (var i = 0; i < q.Count; i++) { var (x0, y0) = q[i]; var (x1, y1) = q[(i + 1) % q.Count]; area += x0 * y1 - x1 * y0; }
        if (Math.Abs(area) < 1e-12) return;
        if (area < 0) q.Reverse();
        outp.Move(q[0].x, q[0].y);
        foreach (var (x, y) in q.Skip(1)) outp.Line(x, y);
        outp.Close();
    }

    static List<(List<(double x, double y)> pts, bool closed)> Polylines(PathData path, double tol)
    {
        var res = new List<(List<(double x, double y)>, bool)>();
        List<(double x, double y)>? cur = null;
        double cx = 0, cy = 0;
        foreach (var s in path.Segs)
        {
            switch (s.Op)
            {
                case SegOp.Move:
                    if (cur is not null) res.Add((cur, false));
                    cur = [(s.X1, s.Y1)]; cx = s.X1; cy = s.Y1;
                    break;
                case SegOp.Line:
                    cur ??= [(cx, cy)];
                    cur.Add((s.X1, s.Y1)); cx = s.X1; cy = s.Y1;
                    break;
                case SegOp.Curve:
                {
                    cur ??= [(cx, cy)];
                    var dd = Math.Max(Math.Abs(cx - 2 * s.X1 + s.X2) + Math.Abs(cy - 2 * s.Y1 + s.Y2),
                                      Math.Abs(s.X1 - 2 * s.X2 + s.X3) + Math.Abs(s.Y1 - 2 * s.Y2 + s.Y3));
                    var n = (int)Math.Clamp(Math.Ceiling(Math.Sqrt(dd * 0.75 / tol)), 1, 200);
                    for (var i = 1; i <= n; i++)
                    {
                        var t = (double)i / n; var u = 1 - t;
                        cur.Add((u * u * u * cx + 3 * u * u * t * s.X1 + 3 * u * t * t * s.X2 + t * t * t * s.X3,
                                 u * u * u * cy + 3 * u * u * t * s.Y1 + 3 * u * t * t * s.Y2 + t * t * t * s.Y3));
                    }
                    cx = s.X3; cy = s.Y3;
                    break;
                }
                case SegOp.Close:
                    if (cur is not null)
                    {
                        if (cur.Count > 1 && Near(cur[^1], cur[0])) cur.RemoveAt(cur.Count - 1);
                        res.Add((cur, cur.Count > 1));
                        cx = cur[0].x; cy = cur[0].y;
                        cur = null;
                    }
                    break;
            }
        }
        if (cur is not null) res.Add((cur, false));
        return res;
    }

    static List<(List<(double x, double y)> pts, bool closed)> Dash(List<(List<(double x, double y)> pts, bool closed)> lines, double[] dash, double offset)
    {
        var total = dash.Sum();
        var res = new List<(List<(double x, double y)>, bool)>();
        foreach (var (pts0, closed) in lines)
        {
            var pts = closed ? [.. pts0, pts0[0]] : pts0;
            var pos = total > 0 ? ((offset % total) + total) % total : 0;
            var di = 0;
            while (pos >= dash[di]) { pos -= dash[di]; di = (di + 1) % dash.Length; }
            var left = dash[di] - pos;
            var on = di % 2 == 0;
            List<(double x, double y)>? cur = on ? [pts[0]] : null;
            for (var i = 0; i + 1 < pts.Count; i++)
            {
                var a = pts[i]; var b = pts[i + 1];
                double dx = b.x - a.x, dy = b.y - a.y, len = Math.Sqrt(dx * dx + dy * dy), at = 0;
                while (len - at > left)
                {
                    at += left;
                    var p = (a.x + dx * at / len, a.y + dy * at / len);
                    if (on) { cur!.Add(p); res.Add((cur, false)); cur = null; }
                    else cur = [p];
                    on = !on;
                    di = (di + 1) % dash.Length;
                    left = dash[di];
                    if (left <= 0 && dash.All(d => d <= 0)) break;
                }
                left -= len - at;
                if (on) cur!.Add(b);
            }
            if (on && cur is { Count: > 1 }) res.Add((cur, false));
        }
        return res;
    }
}
