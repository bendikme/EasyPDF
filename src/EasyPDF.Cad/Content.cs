using System.Globalization;
using System.Text;

namespace EasyPDF.Cad;

/// <summary>
/// One PDF content stream - a page's, or a block's form - and the box of what it draws. Lines
/// of the same colour, width and dash are gathered into one path object, a few hundred segments
/// at a time: PDFium spends far more on each object than on each segment, and paths kept that
/// small still let a tile skip what lies outside it.
/// </summary>
internal sealed class Content
{
    /// <summary>Segments a stroked path collects before it is ended and a new one begun.</summary>
    private const int MaxSegmentsPerPath = 400;

    private byte[] _buffer = new byte[1024];
    private int _length;
    private Bounds _bounds = Bounds.Empty;

    private enum PathKind { None, Stroke, Fill, Clip }

    private PathKind _path;
    private int _segments;
    private double _lastX = double.NaN, _lastY = double.NaN;

    private Rgb? _stroke;
    private double _width = -1;
    private double[]? _dash;

    /// <summary>Applied to every point given from here on: where an object's own coordinates lie in this stream's.</summary>
    public Affine Local { get; set; } = Affine.Identity;

    public Bounds Bounds => _bounds;

    // References into the original stream, in paint order. A disconnected stroke can
    // be skipped independently, but subpaths left in the same stroke must paint once.
    internal readonly List<DrawingDetail.Part> Parts = [];
    internal readonly List<(string Name, Affine Place)> Children = [];
    private Bounds _ink = Bounds.Empty;
    private int _start, _style, _geometry;
    private bool _insideClip;

    private void StartInk()
    {
        if (_insideClip) return;
        _start = _length;
        _ink = Bounds.Empty;
    }

    private void EndInk(int child = -1)
    {
        if (_insideClip || !_ink.IsFinite || _start == _length) return;
        var stroke = _path == PathKind.Stroke;
        Parts.Add(new(_ink, _start, _length, stroke ? _style : -1, stroke ? _geometry : -1, child));
        StartInk();
    }

    private Bounds _piece = Bounds.Empty;

    /// <summary>The box of what was drawn since <see cref="StartPiece"/>: one entity's, for the extents of a drawing.</summary>
    public Bounds Piece => _piece;

    public void StartPiece()
    {
        _piece = Bounds.Empty;
        _reach = Bounds.Empty;
    }

    private Bounds _reach = Bounds.Empty;

    /// <summary>
    /// The box of all that was drawn since <see cref="StartPiece"/>, a form's strays included:
    /// where the piece can be seen at all, for leaving it out of a view it is not in.
    /// </summary>
    public Bounds Reach => _reach;

    /// <summary>
    /// The weight of the forms drawn so far: the bytes PDFium reads, beside this stream's own,
    /// every time this stream is drawn - a form is read anew at each place it is used.
    /// </summary>
    public long Nested { get; private set; }

    /// <summary>Counts the rectangle as drawn on, though nothing is: a viewport that shows nothing still takes its place on the sheet.</summary>
    public void Cover(double x0, double y0, double x1, double y1)
    {
        Grow(x0, y0);
        Grow(x1, y1);
    }

    /// <summary>Inside a clip: what is drawn reaches no further than the clip, whose own points counted.</summary>
    private bool _clipped;

    private void Grow(double x, double y)
    {
        if (_clipped) return;
        _ink.Add(x, y);
        _bounds.Add(x, y);
        _piece.Add(x, y);
        _reach.Add(x, y);
    }

    private void Grow(Bounds box, Affine m)
    {
        if (_clipped) return;
        _ink.Add(box, m);
        _bounds.Add(box, m);
        _piece.Add(box, m);
        _reach.Add(box, m);
    }

    public bool IsEmpty => _length == 0;

    /// <summary>The widest line stroked: how far past its points' box the drawing can reach.</summary>
    public double MaxLineWidth { get; private set; }

    public ReadOnlySpan<byte> Bytes => _buffer.AsSpan(0, _length);

    public int Length => _length;

    // ===================================================================== state

    /// <summary>Gets ready to stroke lines; joins the path being collected when nothing changed.</summary>
    public void BeginStroke(Rgb color, double width, double[]? dash)
    {
        width = width > 0 && double.IsFinite(width) ? width : 0;
        if (width > MaxLineWidth) MaxLineWidth = width;
        var same = _path == PathKind.Stroke && _stroke == color && _width == width && SameDash(dash);
        var number = _strokePath + 1;
        if (_retold is not null)
        {
            // Told again: the lines go into the path they went into the first time.
            if (_retoldAt < _retoldEnd) number = _retold[_retoldAt++];
            else RetoldAmiss = true;
            same = same && number == _strokePath;
        }
        else
        {
            same = same && _segments < MaxSegmentsPerPath;
        }
        if (same)
        {
            StrokePaths?.Add(_strokePath);
            return;
        }

        EndPath();
        StartInk();
        _style = _length;
        // Each new path can be the first one in a detail view.
        _strokePath = number;
        StrokePaths?.Add(number);
        _stroke = color;
        _width = width;
        _dash = dash;
        Color(color);
        Write(" RG\n");
        Number(width);
        Write(" w\n[");
        if (dash is not null)
        {
            foreach (var d in dash)
            {
                Number(d);
                Write(" ");
            }
        }
        Write("] 0 d\n");
        _geometry = _length;
        if (!_insideClip) _start = _geometry;
        _path = PathKind.Stroke;
        _segments = 0;
        _lastX = _lastY = double.NaN;
    }

    /// <summary>The number of the stroked path last begun: they count up from one.</summary>
    private int _strokePath;

    /// <summary>
    /// When set, the number of the path each <see cref="BeginStroke"/> put its lines into is
    /// added here, call by call: what <see cref="Retell"/> needs to draw part of this again.
    /// </summary>
    public List<int>? StrokePaths { get; init; }

    private List<int>? _retold;
    private int _retoldAt, _retoldEnd;

    /// <summary>
    /// Has the calls of <see cref="BeginStroke"/> that follow put their lines into the paths
    /// numbered <paramref name="paths"/>[<paramref name="start"/>..] - as the same calls did when
    /// they were first made, among others now left out. Lines stroked in one path cover where
    /// they cross once, in two paths twice: only with every line in the path it was in does part
    /// of a drawing, drawn again, come out the same to the pixel.
    /// </summary>
    public void Retell(List<int> paths, int start, int count)
    {
        if (_retold is not null && _retoldAt != _retoldEnd) RetoldAmiss = true;
        _retold = paths;
        _retoldAt = start;
        _retoldEnd = start + count;
    }

    /// <summary>Whether a retelling made more calls, or fewer, than were made the first time: it cannot be trusted.</summary>
    public bool RetoldAmiss { get; private set; }

    /// <summary>Whether the last retelling made as many calls as the first telling.</summary>
    public bool RetoldWhole => _retold is null || _retoldAt == _retoldEnd;

    private bool SameDash(double[]? dash) =>
        ReferenceEquals(dash, _dash) || (dash is not null && _dash is not null && dash.AsSpan().SequenceEqual(_dash));

    /// <summary>Gets ready to fill an area: every subpath until <see cref="EndPath"/> is part of it.</summary>
    public void BeginFill(Rgb color)
    {
        EndPath();
        StartInk();
        SetFill(color);
        _path = PathKind.Fill;
        _segments = 0;
        _lastX = _lastY = double.NaN;
    }

    private void SetFill(Rgb color)
    {
        Color(color);
        Write(" rg\n");
    }

    /// <summary>Ends the path being collected: strokes it, or fills it (even-odd, as AutoCAD fills hatches).</summary>
    public void EndPath()
    {
        switch (_path)
        {
            case PathKind.Stroke:
                EndInk();
                if (_segments > 0) Write("S\n");
                break;
            case PathKind.Fill:
                if (_segments > 0) Write("f*\n");
                EndInk();
                break;
            case PathKind.Clip:
                Write(_segments > 0 ? "W* n\n" : "0 0 0 0 re W n\n");
                _clipped = true;
                break;
        }
        _path = PathKind.None;
        _segments = 0;
    }

    /// <summary>
    /// Starts drawing only inside an area: the subpaths until <see cref="EndPath"/> (even-odd),
    /// until <see cref="EndClip"/>.
    /// </summary>
    public void BeginClip()
    {
        EndPath();
        StartInk();
        _insideClip = true;
        Write("q\n");
        _path = PathKind.Clip;
        _segments = 0;
        _lastX = _lastY = double.NaN;
    }

    /// <summary>Draws everywhere again; the graphics state is what it was before <see cref="BeginClip"/>, so it is written afresh.</summary>
    public void EndClip()
    {
        EndPath();
        Write("Q\n");
        _clipped = false;
        _insideClip = false;
        EndInk();
        _stroke = null;
        _width = -1;
        _dash = null;
    }

    // ===================================================================== geometry

    public void MoveTo(double x, double y)
    {
        var (px, py) = Local.Apply(x, y);
        if (px == _lastX && py == _lastY && _segments > 0)
        {
            // Nothing to write, the path is already there - but the point is still this piece's:
            // a line that starts where the one before it ended would otherwise be only its end.
            Grow(px, py);
            return;
        }

        if (_path == PathKind.Stroke && _segments > 0) EndInk();
        Point(px, py);
        Write(" m\n");
        _lastX = px;
        _lastY = py;
    }

    public void LineTo(double x, double y)
    {
        var (px, py) = Local.Apply(x, y);
        Point(px, py);
        Write(" l\n");
        _segments++;
        _lastX = px;
        _lastY = py;
    }

    public void CurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        var (ax, ay) = Local.Apply(x1, y1);
        var (bx, by) = Local.Apply(x2, y2);
        var (cx, cy) = Local.Apply(x3, y3);
        Point(ax, ay);
        Write(" ");
        Point(bx, by);
        Write(" ");
        Point(cx, cy);
        Write(" c\n");
        _segments++;
        _lastX = cx;
        _lastY = cy;
    }

    public void ClosePath()
    {
        Write("h\n");
        _lastX = _lastY = double.NaN;
    }

    /// <summary>
    /// An elliptical arc from parameter <paramref name="t0"/> to <paramref name="t1"/> (radians,
    /// counter-clockwise when t1 &gt; t0) of the ellipse centre + cos t · major + sin t · minor, in
    /// cubic Béziers of at most a quarter turn each: as exact as a curve can be drawn. Starts a
    /// new subpath unless <paramref name="connect"/>, which goes on from the current point
    /// (the arc's start, as a polyline's bulge has it).
    /// </summary>
    public void Arc(double cx, double cy, double majorX, double majorY, double minorX, double minorY, double t0, double t1, bool connect = false)
    {
        var sweep = t1 - t0;
        if (!double.IsFinite(sweep)) return;
        var pieces = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 2) - 1e-9));
        var step = sweep / pieces;
        var k = 4.0 / 3.0 * Math.Tan(step / 4);

        var (s, c) = Math.SinCos(t0);
        double Px(double cs, double sn) => cx + (cs * majorX) + (sn * minorX);
        double Py(double cs, double sn) => cy + (cs * majorY) + (sn * minorY);

        if (!connect) MoveTo(Px(c, s), Py(c, s));

        for (var i = 0; i < pieces; i++)
        {
            var (s1, c1) = Math.SinCos(t0 + (step * (i + 1)));
            // Control points: the end points pushed along their tangents (-sin, cos).
            var c1x = c - (k * s);
            var c1y = s + (k * c);
            var c2x = c1 + (k * s1);
            var c2y = s1 - (k * c1);
            CurveTo(Px(c1x, c1y), Py(c1x, c1y), Px(c2x, c2y), Py(c2x, c2y), Px(c1, s1), Py(c1, s1));
            s = s1;
            c = c1;
        }
    }

    // ===================================================================== text and forms

    /// <summary>
    /// A line of text in font <paramref name="font"/> at 1 unit, placed by <paramref name="matrix"/>
    /// (which carries the size); <paramref name="advance"/> is its width in em, for its box.
    /// </summary>
    public void Text(string font, ReadOnlySpan<byte> encoded, Affine matrix, Rgb color, double advance, double horizontalScale = 1)
    {
        if (encoded.IsEmpty) return;
        var m = matrix.Then(Local);
        if (m.IsDegenerate) return;
        EndPath();
        StartInk();
        SetFill(color);
        Write("BT /");
        Write(font);
        Write(" 1 Tf ");
        Number(horizontalScale * 100);
        Write(" Tz ");
        Matrix(m);
        Write(" Tm (");
        foreach (var b in encoded)
        {
            switch (b)
            {
                case (byte)'(':
                case (byte)')':
                case (byte)'\\':
                    Byte((byte)'\\');
                    Byte(b);
                    break;
                case (byte)'\r':
                    Write("\\r");
                    break;
                case (byte)'\n':
                    Write("\\n");
                    break;
                default:
                    Byte(b);
                    break;
            }
        }
        Write(") Tj ET\n");

        var width = advance * horizontalScale;
        Grow(new Bounds { MinX = 0, MinY = -0.25, MaxX = Math.Max(width, 0.01), MaxY = 1, IsEmpty = false }, m);
        _ink.Add(new Bounds { MinX = -1, MinY = -1, MaxX = width + 1, MaxY = 2 }, m);
        EndInk();
    }

    /// <summary>
    /// Text that is not painted (render mode 3), only there to be searched, selected and copied:
    /// each character stretched (Tz) by its <paramref name="scale"/>, so it lies over a glyph drawn
    /// some other way and the characters still touch - a gap between them would be read as a space.
    /// </summary>
    public void InvisibleText(string font, ReadOnlySpan<byte> encoded, ReadOnlySpan<double> scale, Affine matrix, double advance)
    {
        if (encoded.IsEmpty) return;
        var m = matrix.Then(Local);
        if (m.IsDegenerate) return;
        EndPath();
        Write("BT /");
        Write(font);
        Write(" 1 Tf 3 Tr ");
        Matrix(m);
        Write(" Tm");
        var current = 100.0;
        var open = false;
        for (var i = 0; i < encoded.Length; i++)
        {
            var tz = Math.Round(Math.Clamp(i < scale.Length ? scale[i] : 1, 0.01, 100) * 100, 2);
            if (tz != current || !open)
            {
                if (open) Write(") Tj");
                if (tz != current)
                {
                    Write(" ");
                    Number(tz, 2);
                    Write(" Tz");
                    current = tz;
                }
                Write(" (");
                open = true;
            }
            var b = encoded[i];
            switch (b)
            {
                case (byte)'(':
                case (byte)')':
                case (byte)'\\':
                    Byte((byte)'\\');
                    Byte(b);
                    break;
                case (byte)'\r':
                    Write("\\r");
                    break;
                case (byte)'\n':
                    Write("\\n");
                    break;
                default:
                    Byte(b);
                    break;
            }
        }
        Write(") Tj 0 Tr");
        if (current != 100) Write(" 100 Tz");
        Write(" ET\n");
        Grow(new Bounds { MinX = 0, MinY = -0.25, MaxX = Math.Max(advance, 0.01), MaxY = 1, IsEmpty = false }, m);
    }

    /// <summary>
    /// Draws form <paramref name="name"/> (whose own box is <paramref name="box"/>) placed by
    /// <paramref name="matrix"/>; <paramref name="core"/> is what it counts as for the piece,
    /// and <paramref name="weight"/> the bytes reading it takes (see <see cref="Nested"/>).
    /// </summary>
    public void Form(string name, Bounds box, Affine matrix, Bounds core, long weight)
    {
        var m = matrix.Then(Local);
        if (m.IsDegenerate || box.IsEmpty) return;
        EndPath();
        StartInk();
        Write("q ");
        Matrix(m);
        Write(" cm /");
        Write(name);
        Write(" Do Q\n");
        _ink.Add(box, m);
        Children.Add((name, m));
        EndInk(Children.Count - 1);
        _bounds.Add(box, m);
        _piece.Add(core.IsEmpty ? box : core, m);
        _reach.Add(box, m);
        Nested += weight;
    }

    /// <summary>Draws form <paramref name="name"/> only inside the rectangle, as a viewport shows model space.</summary>
    public void ClippedForm(string name, Bounds box, Affine matrix, double x0, double y0, double x1, double y1, long weight)
    {
        var m = matrix.Then(Local);
        if (m.IsDegenerate || box.IsEmpty) return;
        EndPath();
        StartInk();
        Write("q ");
        Point(Math.Min(x0, x1), Math.Min(y0, y1));
        Write(" ");
        Number(Math.Abs(x1 - x0));
        Write(" ");
        Number(Math.Abs(y1 - y0));
        Write(" re W n ");
        Matrix(m);
        Write(" cm /");
        Write(name);
        Write(" Do Q\n");
        Grow(x0, y0);
        Grow(x1, y1);
        Children.Add((name, m));
        EndInk(Children.Count - 1);
        Nested += weight;
    }

    /// <summary>Operators written as they are, for what draws nothing (no box to grow).</summary>
    public void Raw(string operators)
    {
        EndPath();
        Write(operators);
    }

    /// <summary>Ends what is pending and forgets the graphics state, as a q … Q around raw operators needs.</summary>
    public void ResetState()
    {
        EndPath();
        _stroke = null;
        _width = -1;
        _dash = null;
    }

    // ===================================================================== writing

    private void Point(double x, double y)
    {
        Grow(x, y);
        Number(x);
        Byte((byte)' ');
        Number(y);
    }

    private void Matrix(Affine m)
    {
        Number(m.A, 6);
        Byte((byte)' ');
        Number(m.B, 6);
        Byte((byte)' ');
        Number(m.C, 6);
        Byte((byte)' ');
        Number(m.D, 6);
        Byte((byte)' ');
        Number(m.E);
        Byte((byte)' ');
        Number(m.F);
    }

    private void Color(Rgb c)
    {
        Channel(c.R);
        Byte((byte)' ');
        Channel(c.G);
        Byte((byte)' ');
        Channel(c.B);
    }

    private void Channel(byte value)
    {
        switch (value)
        {
            case 0:
                Byte((byte)'0');
                return;
            case 255:
                Byte((byte)'1');
                return;
        }
        Number(value / 255.0, 3);
    }

    private static readonly string[] Formats = ["F0", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9"];

    /// <summary>
    /// A number as PDF writes one: no exponent, trailing zeros dropped. Four decimals keep 0.1 mm
    /// in a block drawn in metres, and nine digits in all keep the same at a kilometre from the origin.
    /// </summary>
    private void Number(double value, int decimals = 4)
    {
        if (!double.IsFinite(value)) value = 0;
        var magnitude = Math.Abs(value);
        if (magnitude >= 1e5) decimals = Math.Max(0, Math.Min(decimals, 9 - (int)Math.Floor(Math.Log10(magnitude)) - 1));
        if (magnitude > 1e15) value = Math.Sign(value) * 1e15;

        Ensure(32);
        var span = _buffer.AsSpan(_length);

        // The quick way, for nearly every number: its digits are those of the number times
        // 10^decimals, rounded. Where that product lies too near a half for its own rounding
        // error (under 1e-7 below 1e9) to leave the choice certain, the exact way decides.
        var scaled = Math.Abs(value) * Pow10[decimals];
        if (scaled < 1e9 || decimals == 0)
        {
            var whole = Math.Floor(scaled);
            var rest = scaled - whole;
            if (Math.Abs(rest - 0.5) > 1e-6)
            {
                _length += Digits(span, (long)whole + (rest > 0.5 ? 1 : 0), decimals, value < 0);
                return;
            }
        }

        if (!value.TryFormat(span, out var written, Formats[decimals], CultureInfo.InvariantCulture))
        {
            Byte((byte)'0');
            return;
        }
        if (decimals > 0)
        {
            while (written > 0 && span[written - 1] == (byte)'0') written--;
            if (written > 0 && span[written - 1] == (byte)'.') written--;
        }
        if (written == 2 && span[0] == (byte)'-' && span[1] == (byte)'0') { span[0] = (byte)'0'; written = 1; }
        if (written == 0) { span[0] = (byte)'0'; written = 1; }
        _length += written;
    }

    private static readonly double[] Pow10 = [1, 10, 100, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9];

    /// <summary>Writes <paramref name="n"/> / 10^<paramref name="decimals"/> as <see cref="Number"/> writes it; returns the length.</summary>
    private static int Digits(Span<byte> span, long n, int decimals, bool negative)
    {
        if (n == 0)
        {
            span[0] = (byte)'0';
            return 1;
        }

        // The digits, last one first; a number below one gets its zeros up to the point.
        Span<byte> digits = stackalloc byte[24];
        var count = 0;
        while (n > 0)
        {
            digits[count++] = (byte)('0' + (int)(n % 10));
            n /= 10;
        }
        while (count <= decimals) digits[count++] = (byte)'0';
        var dropped = 0;
        while (dropped < decimals && digits[dropped] == (byte)'0') dropped++;

        var at = 0;
        if (negative) span[at++] = (byte)'-';
        for (var i = count - 1; i >= decimals; i--) span[at++] = digits[i];
        if (dropped < decimals)
        {
            span[at++] = (byte)'.';
            for (var i = decimals - 1; i >= dropped; i--) span[at++] = digits[i];
        }
        return at;
    }

    private void Write(string ascii)
    {
        Ensure(ascii.Length);
        _length += Encoding.ASCII.GetBytes(ascii, _buffer.AsSpan(_length));
    }

    private void Byte(byte b)
    {
        Ensure(1);
        _buffer[_length++] = b;
    }

    private void Ensure(int more)
    {
        if (_length + more <= _buffer.Length) return;
        var size = Math.Max(_buffer.Length * 2, _length + more);
        if (size > Array.MaxLength) throw new InvalidOperationException("The drawing is too large to show.");
        Array.Resize(ref _buffer, size);
    }
}
