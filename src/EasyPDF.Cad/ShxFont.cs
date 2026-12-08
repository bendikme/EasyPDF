using System.Text;

namespace EasyPDF.Cad;

/// <summary>
/// An AutoCAD shape font (.shx): single-stroke glyphs written as a little program of vectors,
/// pen moves and arcs (AutoCAD's "shape descriptions"). Both kinds of font text uses are read:
/// "unifont", whose glyphs are numbered by Unicode, and the older "shapes" fonts, numbered by
/// the drawing's code page. Big fonts (double-byte Asian characters) are not read.
/// </summary>
internal sealed class ShxFont
{
    /// <summary>A glyph: its strokes (each a polyline, in font units) and where the next one starts.</summary>
    public sealed record Glyph((double X, double Y)[][] Strokes, double Advance);

    private readonly Dictionary<int, byte[]> _shapes;
    private readonly Dictionary<int, Glyph?> _glyphs = [];
    private readonly bool _unicode;
    private readonly bool _dos;

    /// <summary>The height of a capital, in font units: text height is measured against it.</summary>
    public double Above { get; }

    /// <summary>How far below the baseline the font reaches, in font units.</summary>
    public double Below { get; }

    public string Name { get; }

    private ShxFont(string name, double above, double below, bool unicode, Dictionary<int, byte[]> shapes)
    {
        Name = name;
        Above = above;
        Below = below;
        _unicode = unicode;
        _shapes = shapes;
        _dos = !unicode && IsDos(shapes);
    }

    /// <summary>The font in <paramref name="data"/>; null when it is not a shape font this reads.</summary>
    public static ShxFont? Read(byte[] data)
    {
        try
        {
            var end = Array.IndexOf(data, (byte)0x1A, 0, Math.Min(data.Length, 48));
            if (end < 0) return null;
            var header = Encoding.ASCII.GetString(data, 0, end).Trim();
            if (header.StartsWith("AutoCAD-86 unifont", StringComparison.Ordinal)) return ReadUnifont(data, end + 1);
            if (header.StartsWith("AutoCAD-86 shapes", StringComparison.Ordinal)) return ReadShapes(data, end + 1);
            return null;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
        {
            return null;
        }
    }

    private static ushort U16(byte[] d, int at) => (ushort)(d[at] | (d[at + 1] << 8));

    private static ShxFont? ReadUnifont(byte[] d, int at)
    {
        var count = (int)(U16(d, at) | (U16(d, at + 2) << 16));
        var infoLength = U16(d, at + 4);
        var info = d.AsSpan(at + 6, infoLength);
        var nameEnd = info.IndexOf((byte)0);
        if (nameEnd < 0 || nameEnd + 3 > info.Length) return null;
        var name = Encoding.Latin1.GetString(info[..nameEnd]);
        var above = info[nameEnd + 1];
        var below = info[nameEnd + 2];

        var shapes = new Dictionary<int, byte[]>();
        var p = at + 6 + infoLength;
        for (var i = 0; i < count && p + 4 <= d.Length; i++)
        {
            var code = U16(d, p);
            var length = U16(d, p + 2);
            p += 4;
            if (p + length > d.Length) break;
            shapes[code] = Spec(d.AsSpan(p, length));
            p += length;
        }
        return above > 0 ? new ShxFont(name, above, below, unicode: true, shapes) : null;
    }

    private static ShxFont? ReadShapes(byte[] d, int at)
    {
        var count = U16(d, at + 4);
        var index = new List<(int Code, int Length)>(count);
        var p = at + 6;
        for (var i = 0; i < count; i++, p += 4) index.Add((U16(d, p), U16(d, p + 2)));

        var shapes = new Dictionary<int, byte[]>();
        string name = string.Empty;
        double above = 0, below = 0;
        foreach (var (code, length) in index)
        {
            if (p + length > d.Length) break;
            var bytes = d.AsSpan(p, length);
            p += length;
            if (code == 0)
            {
                // The font's own description: its name, then above, below and modes.
                var nameEnd = bytes.IndexOf((byte)0);
                if (nameEnd < 0 || nameEnd + 3 > bytes.Length) continue;
                name = Encoding.Latin1.GetString(bytes[..nameEnd]);
                above = bytes[nameEnd + 1];
                below = bytes[nameEnd + 2];
                continue;
            }
            shapes[code] = Spec(bytes);
        }
        return above > 0 ? new ShxFont(name, above, below, unicode: false, shapes) : null;
    }

    /// <summary>A shape's description without the name it starts with.</summary>
    private static byte[] Spec(ReadOnlySpan<byte> bytes)
    {
        var nameEnd = bytes.IndexOf((byte)0);
        return nameEnd < 0 ? bytes.ToArray() : bytes[(nameEnd + 1)..].ToArray();
    }

    /// <summary>The glyph for <paramref name="ch"/>, or for a stand-in AutoCAD's fonts use; null when the font has none.</summary>
    public Glyph? GlyphFor(int ch)
    {
        foreach (var code in Codes(ch))
        {
            if (Get(code) is { } glyph) return glyph;
        }
        return null;
    }

    /// <summary>Where a character may be found: itself first, then the places AutoCAD's fonts keep symbols.</summary>
    private IEnumerable<int> Codes(int ch)
    {
        if (_unicode)
        {
            yield return ch;
            switch (ch)
            {
                case 0x2205: yield return 0x2300; yield return 0xD8; break; // diameter
                case 0x2300: yield return 0x2205; yield return 0xD8; break;
                case 0x2212: yield return '-'; break;
                case 0xA0: yield return ' '; break;
            }
            yield break;
        }

        switch (ch)
        {
            case 0x2212: yield return '-'; yield break;
            case 0xA0: yield return ' '; yield break;
        }
        if (ch < 0x80)
        {
            yield return ch;
            yield break;
        }

        if (_dos)
        {
            // A font from AutoCAD's DOS days, numbered by code page 437: its own degree, plus-minus and diameter (φ).
            switch (ch)
            {
                case '°': yield return 0xF8; yield return 127; yield break;
                case '±': yield return 0xF1; yield return 128; yield break;
                case 0x2205 or 0x2300: yield return 0xED; yield break;
            }
            var dos = Dos437.IndexOf((char)Math.Min(ch, 0xFFFF));
            if (dos >= 0) yield return 0x80 + dos;
            yield break;
        }

        // Otherwise numbered by the Windows code page, with AutoCAD's symbols at 127-129.
        switch (ch)
        {
            case '°': yield return 0xB0; yield return 127; yield break;
            case '±': yield return 0xB1; yield return 128; yield break;
            case 0x2205 or 0x2300: yield return 129; yield return 0xD8; yield break;
        }
        var b = CadText.ToWinAnsi((char)Math.Min(ch, 0xFFFF));
        if (b != '?') yield return b;
    }

    /// <summary>Code page 437's characters 128-255.</summary>
    private const string Dos437 =
        "ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»░▒▓│┤╡╢╖╕╣║╗╝╜╛┐└┴┬├─┼╞╟╚╔╩╦╠═╬╧╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀αßΓπΣσµτΦΘΩδ∞φε∩≡±≥≤⌠⌡÷≈°∙·√ⁿ²■ ";

    /// <summary>
    /// Whether a shapes font is numbered by code page 437 rather than the Windows one: it has the
    /// German letters where 437 keeps them (ä 132, Ä 142, ö 148, Ö 153, Ü 154), which Windows does not.
    /// </summary>
    private static bool IsDos(Dictionary<int, byte[]> shapes) => new[] { 132, 142, 148, 153, 154 }.Count(shapes.ContainsKey) >= 3;

    private Glyph? Get(int code)
    {
        // A font is shared by every drawing being opened, on their own threads.
        lock (_glyphs)
        {
            if (_glyphs.TryGetValue(code, out var glyph)) return glyph;
            glyph = _shapes.TryGetValue(code, out var spec) ? Interpret(spec) : null;
            _glyphs[code] = glyph;
            return glyph;
        }
    }

    // ===================================================================== shape descriptions

    /// <summary>16 directions round a square, as a length-and-direction byte gives them.</summary>
    private static readonly (double X, double Y)[] Directions =
    [
        (1, 0), (1, 0.5), (1, 1), (0.5, 1), (0, 1), (-0.5, 1), (-1, 1), (-1, 0.5),
        (-1, 0), (-1, -0.5), (-1, -1), (-0.5, -1), (0, -1), (0.5, -1), (1, -1), (1, -0.5),
    ];

    private sealed class Pen
    {
        public double X, Y, Scale = 1;
        public bool Down = true;
        public readonly List<List<(double X, double Y)>> Strokes = [];
        public List<(double X, double Y)>? Current;
        public readonly Stack<(double X, double Y)> Saved = new();

        public void MoveTo(double x, double y)
        {
            if (Down)
            {
                if (Current is null)
                {
                    Current = [(X, Y)];
                    Strokes.Add(Current);
                }
                Current.Add((x, y));
            }
            else
            {
                Current = null;
            }
            X = x;
            Y = y;
        }

        public void Lift()
        {
            Down = false;
            Current = null;
        }

        public void Lower()
        {
            Down = true;
            Current = null;
        }

        public void Jump(double x, double y)
        {
            X = x;
            Y = y;
            Current = null;
        }
    }

    private Glyph Interpret(byte[] spec)
    {
        var pen = new Pen();
        Run(spec, pen, 0);
        var strokes = pen.Strokes.Where(s => s.Count > 1).Select(s => s.ToArray()).ToArray();
        return new Glyph(strokes, pen.X);
    }

    private void Run(byte[] spec, Pen pen, int depth)
    {
        var i = 0;
        var skip = false;
        while (i < spec.Length)
        {
            var start = i;
            var b = spec[i++];
            if (b == 0) return;

            if (skip)
            {
                // Code 14 skips what follows when text is horizontal: one command, arguments and all.
                skip = false;
                i = start + Length(spec, start);
                continue;
            }

            if (b > 0x0F)
            {
                var length = (b >> 4) * pen.Scale;
                var (dx, dy) = Directions[b & 0x0F];
                pen.MoveTo(pen.X + (dx * length), pen.Y + (dy * length));
                continue;
            }

            switch (b)
            {
                case 1:
                    pen.Lower();
                    break;
                case 2:
                    pen.Lift();
                    break;
                case 3:
                    if (spec[i] != 0) pen.Scale /= spec[i];
                    i++;
                    break;
                case 4:
                    pen.Scale *= spec[i++];
                    break;
                case 5:
                    pen.Saved.Push((pen.X, pen.Y));
                    break;
                case 6:
                    if (pen.Saved.Count > 0)
                    {
                        var (x, y) = pen.Saved.Pop();
                        pen.Jump(x, y);
                    }
                    break;
                case 7:
                    {
                        int code;
                        if (_unicode)
                        {
                            code = (spec[i] << 8) | spec[i + 1];
                            i += 2;
                        }
                        else
                        {
                            code = spec[i++];
                        }
                        if (depth < 8 && _shapes.TryGetValue(code, out var sub))
                        {
                            // A subshape draws from where the pen is, at its own scale, and leaves the pen where it ends.
                            var scale = pen.Scale;
                            pen.Scale = 1;
                            var down = pen.Down;
                            pen.Lower();
                            Run(sub, pen, depth + 1);
                            pen.Scale = scale;
                            if (!down) pen.Lift();
                        }
                        break;
                    }
                case 8:
                    {
                        var dx = (sbyte)spec[i++] * pen.Scale;
                        var dy = (sbyte)spec[i++] * pen.Scale;
                        pen.MoveTo(pen.X + dx, pen.Y + dy);
                        break;
                    }
                case 9:
                    while (i + 1 < spec.Length)
                    {
                        var dx = (sbyte)spec[i++];
                        var dy = (sbyte)spec[i++];
                        if (dx == 0 && dy == 0) break;
                        pen.MoveTo(pen.X + (dx * pen.Scale), pen.Y + (dy * pen.Scale));
                    }
                    break;
                case 10:
                    {
                        var radius = spec[i++] * pen.Scale;
                        var flag = (sbyte)spec[i++];
                        OctantArc(pen, radius, flag, 0, 0);
                        break;
                    }
                case 11:
                    {
                        var startOffset = spec[i++];
                        var endOffset = spec[i++];
                        var radius = ((spec[i] << 8) | spec[i + 1]) * pen.Scale;
                        i += 2;
                        var flag = (sbyte)spec[i++];
                        OctantArc(pen, radius, flag, startOffset, endOffset);
                        break;
                    }
                case 12:
                    {
                        var dx = (sbyte)spec[i++] * pen.Scale;
                        var dy = (sbyte)spec[i++] * pen.Scale;
                        var bulge = (sbyte)spec[i++];
                        BulgeArc(pen, dx, dy, bulge);
                        break;
                    }
                case 13:
                    while (i + 1 < spec.Length)
                    {
                        var dx = (sbyte)spec[i++];
                        var dy = (sbyte)spec[i++];
                        if (dx == 0 && dy == 0) break;
                        var bulge = (sbyte)spec[i++];
                        BulgeArc(pen, dx * pen.Scale, dy * pen.Scale, bulge);
                    }
                    break;
                case 14:
                    skip = true;
                    break;
            }
        }
    }

    /// <summary>How many bytes the command at <paramref name="at"/> takes, arguments included.</summary>
    private int Length(byte[] spec, int at)
    {
        var b = spec[at];
        if (b > 0x0F) return 1;
        switch (b)
        {
            case 3 or 4: return 2;
            case 7: return _unicode ? 3 : 2;
            case 8: return 3;
            case 10: return 3;
            case 11: return 6;
            case 12: return 4;
            case 9:
                {
                    var i = at + 1;
                    while (i + 1 < spec.Length && (spec[i] != 0 || spec[i + 1] != 0)) i += 2;
                    return i + 2 - at;
                }
            case 13:
                {
                    var i = at + 1;
                    while (i + 1 < spec.Length && (spec[i] != 0 || spec[i + 1] != 0)) i += 3;
                    return i + 2 - at;
                }
            default: return 1;
        }
    }

    /// <summary>
    /// An arc of whole octants (code 10), or of parts of them (code 11, the offsets in 256ths of an
    /// octant), round a centre the pen is on the circle from.
    /// </summary>
    private static void OctantArc(Pen pen, double radius, sbyte flag, int startOffset, int endOffset)
    {
        var clockwise = flag < 0;
        var bits = flag & 0x7F;
        var startOctant = (bits >> 4) & 7;
        var octants = bits & 7;
        if (octants == 0) octants = 8;
        var sign = clockwise ? -1 : 1;

        var start = (startOctant * 45.0) + (sign * startOffset * 45.0 / 256);
        double end;
        if (startOffset == 0 && endOffset == 0)
        {
            end = (startOctant * 45.0) + (sign * octants * 45.0);
        }
        else
        {
            // The arc ends in its last octant, endOffset into it (none: at its far side).
            var lastOctant = startOctant + (sign * (octants - 1));
            end = endOffset == 0 ? (lastOctant + sign) * 45.0 : (lastOctant * 45.0) + (sign * endOffset * 45.0 / 256);
            if (!clockwise && lastOctant * 45.0 + 45 < start) end += 360;
        }

        var a0 = start * Math.PI / 180;
        var a1 = end * Math.PI / 180;
        var cx = pen.X - (radius * Math.Cos(a0));
        var cy = pen.Y - (radius * Math.Sin(a0));
        var steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(a1 - a0) / (Math.PI / 16)));
        for (var k = 1; k <= steps; k++)
        {
            var a = a0 + ((a1 - a0) * k / steps);
            pen.MoveTo(cx + (radius * Math.Cos(a)), cy + (radius * Math.Sin(a)));
        }
    }

    /// <summary>An arc to (dx, dy) whose height is <paramref name="bulge"/>/127 of half the chord (code 12): 127 is a half circle.</summary>
    private static void BulgeArc(Pen pen, double dx, double dy, int bulge)
    {
        var x1 = pen.X + dx;
        var y1 = pen.Y + dy;
        if (bulge == 0)
        {
            pen.MoveTo(x1, y1);
            return;
        }
        // As a polyline bulge (the tangent of a quarter of the angle): the sagitta over half the chord.
        var b = bulge / 127.0;
        var angle = 4 * Math.Atan(b);
        var chord = Math.Sqrt((dx * dx) + (dy * dy));
        if (chord < 1e-12)
        {
            pen.MoveTo(x1, y1);
            return;
        }
        var radius = chord / (2 * Math.Sin(Math.Abs(angle) / 2));
        // The centre: from the chord's middle, along its normal, towards the side the arc does not bulge to.
        var mx = pen.X + (dx / 2);
        var my = pen.Y + (dy / 2);
        var toCentre = radius * Math.Cos(angle / 2);
        var nx = -dy / chord;
        var ny = dx / chord;
        var cx = mx + (nx * toCentre * Math.Sign(b));
        var cy = my + (ny * toCentre * Math.Sign(b));
        var a0 = Math.Atan2(pen.Y - cy, pen.X - cx);
        var steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(angle) / (Math.PI / 16)));
        for (var k = 1; k < steps; k++)
        {
            var a = a0 + (angle * k / steps);
            pen.MoveTo(cx + (radius * Math.Cos(a)), cy + (radius * Math.Sin(a)));
        }
        pen.MoveTo(x1, y1);
    }
}
