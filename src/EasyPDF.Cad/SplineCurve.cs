using ACadSharp.Entities;
using CSMath;

namespace EasyPDF.Cad;

/// <summary>
/// A NURBS curve drawn as PDF draws curves. A clamped, non-rational spline of degree 3 or less
/// is cut at its knots into the Bézier curves it is made of (The NURBS Book, A5.6) - exact, and
/// a few numbers a piece; a rational one is cut the same way and each piece drawn through points
/// on it; anything else (unclamped, higher degree) through points found by de Boor's algorithm.
/// Knots that differ only by rounding (1e-11 apart, as exporters write them) count as one.
/// </summary>
internal sealed class SplineCurve
{
    /// <summary>A control point in homogeneous coordinates: (x·w, y·w, w).</summary>
    private readonly record struct H(double X, double Y, double W)
    {
        public static H Lerp(H a, H b, double t) => new(a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t), a.W + ((b.W - a.W) * t));
    }

    private readonly int _degree;
    private readonly H[] _points;
    private readonly double[] _knots;
    private readonly bool _rational;

    private SplineCurve(int degree, H[] points, double[] knots, bool rational)
    {
        _degree = degree;
        _points = points;
        _knots = knots;
        _rational = rational;
    }

    public static SplineCurve? From(Spline spline) =>
        From(spline.Degree, spline.ControlPoints.Select(p => (p.X, p.Y)).ToList(), spline.Knots, spline.Weights);

    public static SplineCurve? From(Hatch.BoundaryPath.Spline spline) =>
        From(spline.Degree, spline.ControlPoints.Select(p => (p.X, p.Y)).ToList(), spline.Knots, spline.Weights.ToList());

    private static SplineCurve? From(int degree, List<(double X, double Y)> control, IReadOnlyList<double> knots, IReadOnlyList<double> weights)
    {
        var n = control.Count - 1;
        if (degree < 1 || n < degree || knots.Count != n + degree + 2) return null;
        if (knots.Any(k => !double.IsFinite(k)) || control.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return null;

        var useWeights = weights.Count == control.Count && weights.All(w => w > 0 && double.IsFinite(w));
        var rational = useWeights && weights.Any(w => Math.Abs(w - 1) > 1e-9);
        var points = new H[control.Count];
        for (var i = 0; i < points.Length; i++)
        {
            var w = rational ? weights[i] : 1;
            points[i] = new H(control[i].X * w, control[i].Y * w, w);
        }

        // Knots never go down; those closer than rounding are one knot.
        var u = knots.ToArray();
        var tolerance = Math.Max(Math.Abs(u[^1] - u[0]), 1e-12) * 1e-9;
        for (var i = 1; i < u.Length; i++)
        {
            if (u[i] < u[i - 1] || u[i] - u[i - 1] <= tolerance) u[i] = u[i - 1];
        }
        if (!(u[n + 1] > u[degree])) return null;
        return new SplineCurve(degree, points, u, rational);
    }

    /// <summary>Strokes the curve from its start, or (<paramref name="connect"/>) on from the current point.</summary>
    public void Draw(Content c, bool connect = false)
    {
        var p = _degree;
        var m = _knots.Length - 1;
        var clamped = true;
        for (var i = 1; i <= p; i++) clamped &= _knots[i] == _knots[0] && _knots[m - i] == _knots[m];

        if (clamped && Bezier() is { } segments)
        {
            var start = Point(segments[0][0]);
            if (connect) c.LineTo(start.X, start.Y);
            else c.MoveTo(start.X, start.Y);
            foreach (var q in segments)
            {
                if (_rational)
                {
                    // A rational piece is no cubic: drawn through points on it.
                    const int steps = 8;
                    for (var k = 1; k <= steps; k++)
                    {
                        var pt = Point(DeCasteljau(q, (double)k / steps));
                        c.LineTo(pt.X, pt.Y);
                    }
                    continue;
                }
                var a = Point(q[0]);
                switch (p)
                {
                    case 1:
                        c.LineTo(q[1].X, q[1].Y);
                        break;
                    case 2:
                        // A quadratic as the cubic it is.
                        c.CurveTo(a.X + (2.0 / 3 * (q[1].X - a.X)), a.Y + (2.0 / 3 * (q[1].Y - a.Y)),
                            q[2].X + (2.0 / 3 * (q[1].X - q[2].X)), q[2].Y + (2.0 / 3 * (q[1].Y - q[2].Y)), q[2].X, q[2].Y);
                        break;
                    case 3:
                        c.CurveTo(q[1].X, q[1].Y, q[2].X, q[2].Y, q[3].X, q[3].Y);
                        break;
                    default:
                        {
                            const int steps = 12;
                            for (var k = 1; k <= steps; k++)
                            {
                                var pt = Point(DeCasteljau(q, (double)k / steps));
                                c.LineTo(pt.X, pt.Y);
                            }
                            break;
                        }
                }
            }
            return;
        }

        var first = true;
        foreach (var (x, y) in Sample(Math.Clamp(_points.Length * 6, 16, 400)))
        {
            if (first && !connect) c.MoveTo(x, y);
            else c.LineTo(x, y);
            first = false;
        }
    }

    /// <summary>Points along the curve, for an outline (a hatch boundary).</summary>
    public IEnumerable<(double X, double Y)> Sample(int count)
    {
        var p = _degree;
        var n = _points.Length - 1;
        double t0 = _knots[p], t1 = _knots[n + 1];
        for (var i = 0; i <= count; i++)
        {
            var t = t0 + ((t1 - t0) * i / count);
            yield return Point(DeBoor(t));
        }
    }

    private static (double X, double Y) Point(H h) => h.W == 0 ? (h.X, h.Y) : (h.X / h.W, h.Y / h.W);

    private static H DeCasteljau(H[] q, double t)
    {
        var work = (H[])q.Clone();
        for (var r = 1; r < work.Length; r++)
        {
            for (var j = 0; j < work.Length - r; j++) work[j] = H.Lerp(work[j], work[j + 1], t);
        }
        return work[0];
    }

    private H DeBoor(double t)
    {
        var p = _degree;
        var n = _points.Length - 1;
        var u = _knots;
        // The span: u[k] <= t < u[k+1], within p..n.
        var k = p;
        while (k < n && t >= u[k + 1]) k++;
        var d = new H[p + 1];
        for (var j = 0; j <= p; j++) d[j] = _points[j + k - p];
        for (var r = 1; r <= p; r++)
        {
            for (var j = p; j >= r; j--)
            {
                var den = u[j + 1 + k - r] - u[j + k - p];
                var alpha = den == 0 ? 0 : (t - u[j + k - p]) / den;
                d[j] = H.Lerp(d[j - 1], d[j], alpha);
            }
        }
        return d[p];
    }

    /// <summary>The Bézier pieces, in homogeneous coordinates; null when a knot repeats more often than the degree.</summary>
    private List<H[]>? Bezier()
    {
        var p = _degree;
        var u = _knots;
        var m = u.Length - 1;
        var points = _points;
        var segments = new List<H[]>();
        var current = new H[p + 1];
        var next = new H[p + 1];
        var alphas = new double[p + 1];
        for (var i = 0; i <= p; i++) current[i] = points[i];

        int a = p, b = p + 1;
        while (b < m)
        {
            var i0 = b;
            while (b < m && u[b + 1] == u[b]) b++;
            var mult = b - i0 + 1;
            if (mult > p && b < m) return null;
            if (mult < p)
            {
                var numer = u[b] - u[a];
                for (var j = p; j > mult; j--)
                {
                    var den = u[a + j] - u[a];
                    alphas[j - mult - 1] = den == 0 ? 0 : numer / den;
                }
                var r = p - mult;
                for (var j = 1; j <= r; j++)
                {
                    var save = r - j;
                    var s = mult + j;
                    for (var k = p; k >= s; k--) current[k] = H.Lerp(current[k - 1], current[k], alphas[k - s]);
                    if (b < m) next[save] = current[p];
                }
            }
            segments.Add(current);
            if (b < m)
            {
                var fresh = new H[p + 1];
                Array.Copy(next, fresh, p + 1);
                for (var i = Math.Max(0, p - mult); i <= p; i++) fresh[i] = points[b - p + i];
                current = fresh;
                next = new H[p + 1];
                a = b;
                b++;
            }
        }
        if (segments.Count == 0) segments.Add(current);
        return segments;
    }
}
