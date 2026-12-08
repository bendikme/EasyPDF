namespace EasyPDF.Cad;

/// <summary>
/// A 2D affine transform in PDF's order [a b c d e f]: x' = a·x + c·y + e, y' = b·x + d·y + f.
/// </summary>
internal readonly record struct Affine(double A, double B, double C, double D, double E, double F)
{
    public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);

    public bool IsIdentity => this == Identity;

    public (double X, double Y) Apply(double x, double y) => ((A * x) + (C * y) + E, (B * x) + (D * y) + F);

    /// <summary>This transform, then <paramref name="next"/>.</summary>
    public Affine Then(Affine next) => new(
        (A * next.A) + (B * next.C),
        (A * next.B) + (B * next.D),
        (C * next.A) + (D * next.C),
        (C * next.B) + (D * next.D),
        (E * next.A) + (F * next.C) + next.E,
        (E * next.B) + (F * next.D) + next.F);

    /// <summary>The transform that undoes this one. Not for a degenerate one.</summary>
    public Affine Inverse()
    {
        var det = (A * D) - (B * C);
        return new(D / det, -B / det, -C / det, A / det, ((C * F) - (D * E)) / det, ((B * E) - (A * F)) / det);
    }

    public static Affine Translate(double x, double y) => new(1, 0, 0, 1, x, y);

    public static Affine Scale(double x, double y) => new(x, 0, 0, y, 0, 0);

    public static Affine Rotate(double radians)
    {
        var (sin, cos) = Math.SinCos(radians);
        return new(cos, sin, -sin, cos, 0, 0);
    }

    /// <summary>How much lengths grow under the transform, on average over directions.</summary>
    public double LengthScale => Math.Sqrt(Math.Abs((A * D) - (B * C)));

    public bool IsFinite =>
        double.IsFinite(A) && double.IsFinite(B) && double.IsFinite(C) && double.IsFinite(D) && double.IsFinite(E) && double.IsFinite(F);

    /// <summary>A transform that flattens everything to a point draws nothing anyone could see.</summary>
    public bool IsDegenerate => !IsFinite || Math.Abs((A * D) - (B * C)) < 1e-18;

    /// <summary>
    /// Where a planar object's own coordinate system (its OCS, set by its extrusion direction)
    /// puts its X and Y in the drawing, seen from above: AutoCAD's arbitrary axis algorithm. An
    /// elevation along the normal moves it only when the normal leans.
    /// </summary>
    public static Affine FromNormal(double nx, double ny, double nz, double elevation = 0)
    {
        var length = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
        if (length < 1e-12 || !double.IsFinite(length)) return Identity;
        nx /= length;
        ny /= length;
        nz /= length;
        if (Math.Abs(nx) < 1e-12 && Math.Abs(ny) < 1e-12 && nz > 0) return Identity;

        // Ax = (Wy or Wz) × N, Ay = N × Ax.
        double ax, ay, az;
        if (Math.Abs(nx) < 1.0 / 64 && Math.Abs(ny) < 1.0 / 64)
        {
            // Wy × N
            ax = nz;
            ay = 0;
            az = -nx;
        }
        else
        {
            // Wz × N
            ax = -ny;
            ay = nx;
            az = 0;
        }
        var al = Math.Sqrt((ax * ax) + (ay * ay) + (az * az));
        ax /= al;
        ay /= al;
        az /= al;
        var bx = (ny * az) - (nz * ay);
        var by = (nz * ax) - (nx * az);
        return new Affine(ax, ay, bx, by, nx * elevation, ny * elevation);
    }
}

/// <summary>A box that grows to take in points; empty until the first.</summary>
internal struct Bounds
{
    public double MinX, MinY, MaxX, MaxY;
    public bool IsEmpty;

    public static Bounds Empty => new() { MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue, IsEmpty = true };

    public void Add(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        if (x < MinX) MinX = x;
        if (x > MaxX) MaxX = x;
        if (y < MinY) MinY = y;
        if (y > MaxY) MaxY = y;
        IsEmpty = false;
    }

    public void Add(Bounds other, Affine transform)
    {
        if (other.IsEmpty) return;
        Add(transform.Apply(other.MinX, other.MinY));
        Add(transform.Apply(other.MaxX, other.MinY));
        Add(transform.Apply(other.MinX, other.MaxY));
        Add(transform.Apply(other.MaxX, other.MaxY));
    }

    private void Add((double X, double Y) p) => Add(p.X, p.Y);

    public readonly bool IsFinite => !IsEmpty && double.IsFinite(MinX) && double.IsFinite(MinY) && double.IsFinite(MaxX) && double.IsFinite(MaxY);

    public readonly double Width => IsEmpty ? 0 : MaxX - MinX;

    public readonly double Height => IsEmpty ? 0 : MaxY - MinY;
}

/// <summary>An sRGB colour, 0-255 a channel.</summary>
internal readonly record struct Rgb(byte R, byte G, byte B)
{
    public static readonly Rgb Black = new(0, 0, 0);
    public static readonly Rgb White = new(255, 255, 255);
}
