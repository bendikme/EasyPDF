using System.Globalization;
using System.Text;

namespace EasyPDF.Cad;

/// <summary>
/// Text as a drawing holds it, made ready for the page: AutoCAD's control codes undone, MText's
/// formatting read, and characters encoded for the one font every page uses - Arial, in Windows
/// "ANSI" (WinAnsiEncoding), which holds every Western European letter - with its widths, so
/// text can be aligned and wrapped as AutoCAD does it.
/// </summary>
internal static class CadText
{
    /// <summary>Text height in AutoCAD is the height of a capital; Arial's capitals are 0.716 em.</summary>
    public const double EmPerHeight = 1 / 0.716;

    /// <summary>MText puts its lines 5/3 of the text height apart, times the line spacing factor.</summary>
    public const double LineSpacing = 5.0 / 3.0;

    // ===================================================================== single-line text

    /// <summary>TEXT and attribute values: %%c, %%d, %%p, %%nnn and \U+XXXX undone; %%u and %%o (under/overline toggles) dropped.</summary>
    public static string Decode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.IndexOf('%') < 0 && value.IndexOf('\\') < 0) return value;

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '%' && i + 2 < value.Length && value[i + 1] == '%')
            {
                var code = char.ToLowerInvariant(value[i + 2]);
                switch (code)
                {
                    case 'c': sb.Append('∅'); i += 2; continue;
                    case 'd': sb.Append('°'); i += 2; continue;
                    case 'p': sb.Append('±'); i += 2; continue;
                    case 'u':
                    case 'o':
                    case 'k':
                        i += 2;
                        continue;
                    case '%': sb.Append('%'); i += 2; continue;
                }
                if (char.IsAsciiDigit(value[i + 2]))
                {
                    var end = i + 2;
                    while (end < value.Length && end < i + 5 && char.IsAsciiDigit(value[end])) end++;
                    if (int.TryParse(value.AsSpan(i + 2, end - i - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and < 256)
                    {
                        sb.Append((char)n);
                        i = end - 1;
                        continue;
                    }
                }
            }
            else if (ch == '\\' && TryUnicode(value, i, out var unicode, out var length))
            {
                sb.Append(unicode);
                i += length - 1;
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>\U+XXXX at <paramref name="i"/>.</summary>
    private static bool TryUnicode(string s, int i, out string text, out int length)
    {
        text = string.Empty;
        length = 0;
        if (i + 7 <= s.Length && (s[i + 1] is 'U' or 'u') && s[i + 2] == '+' &&
            int.TryParse(s.AsSpan(i + 3, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
        {
            text = char.ConvertFromUtf32(code is >= 0xD800 and <= 0xDFFF ? '?' : code);
            length = 7;
            return true;
        }
        return false;
    }

    // ===================================================================== MText

    /// <summary>A piece of MText in one height, colour and font (null: the style's; a TrueType font with its extension).</summary>
    public readonly record struct Run(string Text, double Height, double WidthFactor, Rgb? Color, string? Font = null);

    /// <summary>A paragraph: runs that follow on, wrapped to the box's width when laid out.</summary>
    public sealed class Paragraph
    {
        public List<Run> Runs { get; } = [];
    }

    /// <summary>
    /// MText's value read into paragraphs. Height (\H), width (\W), colour (\C, \c) and font (\F
    /// for SHX, \f for TrueType) changes and {…} groups are followed; stacked fractions (\S) are
    /// written a/b; tracking, oblique, under- and overlining and paragraph settings are left out.
    /// </summary>
    public static List<Paragraph> ParseMText(string? value, double height, double widthFactor, Rgb? color)
    {
        var paragraphs = new List<Paragraph> { new() };
        if (string.IsNullOrEmpty(value)) return paragraphs;

        var stack = new Stack<(double Height, double Width, Rgb? Color, string? Font)>();
        var (h, w, c) = (height, widthFactor, color);
        string? f = null;
        var text = new StringBuilder();

        void Flush()
        {
            if (text.Length == 0) return;
            paragraphs[^1].Runs.Add(new Run(text.ToString(), h, w, c, f));
            text.Clear();
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            switch (ch)
            {
                case '{':
                    Flush();
                    stack.Push((h, w, c, f));
                    continue;
                case '}':
                    Flush();
                    if (stack.Count > 0) (h, w, c, f) = stack.Pop();
                    continue;
                case '\r':
                    continue;
                case '\n':
                    Flush();
                    paragraphs.Add(new Paragraph());
                    continue;
                case '%' when i + 2 < value.Length && value[i + 1] == '%':
                    {
                        var symbol = char.ToLowerInvariant(value[i + 2]) switch
                        {
                            'c' => '∅',
                            'd' => '°',
                            'p' => '±',
                            '%' => '%',
                            _ => '\0',
                        };
                        if (symbol == '\0') break;
                        text.Append(symbol);
                        i += 2;
                        continue;
                    }
                case '\\' when i + 1 < value.Length:
                    {
                        var code = value[i + 1];
                        switch (code)
                        {
                            case 'P':
                            case 'N':
                                Flush();
                                paragraphs.Add(new Paragraph());
                                i++;
                                continue;
                            case '~':
                                text.Append(' ');
                                i++;
                                continue;
                            case '\\':
                            case '{':
                            case '}':
                                text.Append(code);
                                i++;
                                continue;
                            case 'U':
                            case 'u':
                                if (TryUnicode(value, i, out var unicode, out var length))
                                {
                                    text.Append(unicode);
                                    i += length - 1;
                                    continue;
                                }
                                break;
                            case 'L':
                            case 'l':
                            case 'O':
                            case 'o':
                            case 'K':
                            case 'k':
                                i++;
                                continue;
                            case 'H':
                                {
                                    var arg = Argument(value, ref i);
                                    var relative = arg.EndsWith('x') || arg.EndsWith('X');
                                    if (double.TryParse(relative ? arg[..^1] : arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0)
                                    {
                                        Flush();
                                        h = relative ? h * v : v;
                                    }
                                    continue;
                                }
                            case 'W':
                                {
                                    var arg = Argument(value, ref i);
                                    if (arg.EndsWith('x') || arg.EndsWith('X')) arg = arg[..^1];
                                    if (double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0)
                                    {
                                        Flush();
                                        w = v;
                                    }
                                    continue;
                                }
                            case 'C':
                                {
                                    var arg = Argument(value, ref i);
                                    if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                                    {
                                        Flush();
                                        c = index is 0 or 256 ? color : DrawingColors.FromIndex(index);
                                    }
                                    continue;
                                }
                            case 'c':
                                {
                                    var arg = Argument(value, ref i);
                                    if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rgb))
                                    {
                                        Flush();
                                        // AutoCAD writes it BGR.
                                        c = DrawingColors.ForPaper(new Rgb((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16)));
                                    }
                                    continue;
                                }
                            case 'S':
                                {
                                    var arg = Argument(value, ref i);
                                    var split = arg.IndexOfAny(['^', '/', '#']);
                                    if (split < 0) text.Append(arg);
                                    else
                                    {
                                        var top = arg[..split].Trim();
                                        var bottom = arg[(split + 1)..].Trim();
                                        // "^" with nothing below is a superscript, written as it is.
                                        text.Append(bottom.Length == 0 ? top : $"{top}/{bottom}");
                                    }
                                    continue;
                                }
                            case 'f':
                            case 'F':
                                {
                                    // \Fromans.shx; or \Fromans|c0; (SHX), \fArial|b0|i0|c0|p34; (TrueType).
                                    var arg = Argument(value, ref i);
                                    var name = arg.Split('|')[0].Trim();
                                    if (name.Length > 0)
                                    {
                                        Flush();
                                        f = code == 'f' && Path.GetExtension(name).Length == 0 ? name + ".ttf" : name;
                                    }
                                    continue;
                                }
                            case 'A':
                            case 'Q':
                            case 'T':
                            case 'p':
                            case 'X':
                                Argument(value, ref i);
                                continue;
                        }
                        break;
                    }
            }
            text.Append(ch);
        }
        Flush();
        return paragraphs;
    }

    /// <summary>The argument of a \X…; code: from after the code letter to the semicolon (taken).</summary>
    private static string Argument(string value, ref int i)
    {
        var start = i + 2;
        var end = value.IndexOf(';', start);
        if (end < 0) end = value.Length;
        i = end;
        return value[start..end];
    }

    // ===================================================================== encoding and widths

    /// <summary>Text in the page font's encoding; characters it does not have become '?'.</summary>
    public static byte[] Encode(string text)
    {
        var bytes = new byte[text.Length];
        var n = 0;
        foreach (var ch in text)
        {
            if (char.IsLowSurrogate(ch)) continue;
            bytes[n++] = ToWinAnsi(ch);
        }
        return n == bytes.Length ? bytes : bytes[..n];
    }

    public static byte ToWinAnsi(char ch)
    {
        if (ch is >= ' ' and <= '~') return (byte)ch;
        if (ch is >= ' ' and <= 'ÿ') return (byte)ch;
        return ch switch
        {
            '\t' => (byte)' ',
            '€' => 0x80, '‚' => 0x82, 'ƒ' => 0x83, '„' => 0x84, '…' => 0x85, '†' => 0x86, '‡' => 0x87,
            'ˆ' => 0x88, '‰' => 0x89, 'Š' => 0x8A, '‹' => 0x8B, 'Œ' => 0x8C, 'Ž' => 0x8E,
            '‘' => 0x91, '’' => 0x92, '“' => 0x93, '”' => 0x94, '•' => 0x95, '–' => 0x96, '—' => 0x97,
            '˜' => 0x98, '™' => 0x99, 'š' => 0x9A, '›' => 0x9B, 'œ' => 0x9C, 'ž' => 0x9E, 'Ÿ' => 0x9F,
            // Lookalikes for what the encoding lacks but drawings use.
            '−' => (byte)'-', '‐' or '‑' => (byte)'-', '⌀' or '∅' => 0xD8,
            'μ' => 0xB5, '≤' => (byte)'<', '≥' => (byte)'>',
            _ => (byte)'?',
        };
    }

    /// <summary>The advance of encoded text, in em.</summary>
    public static double Advance(ReadOnlySpan<byte> encoded)
    {
        var total = 0;
        foreach (var b in encoded) total += Width(b);
        return total / 1000.0;
    }

    public static int Width(byte code) => code < 32 ? 0 : Widths[code - 32];

    /// <summary>Arial's (and Helvetica's: they share every width) advances for codes 32-255 of WinAnsiEncoding, in 1/1000 em.</summary>
    public static readonly int[] Widths =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, // 32-47
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556, // 48-63
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, // 64-79
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, // 80-95
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556, // 96-111
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584, 350, // 112-127
        556, 350, 222, 556, 333, 1000, 556, 556, 333, 1000, 667, 333, 1000, 350, 611, 350, // 128-143
        350, 222, 222, 333, 333, 350, 556, 1000, 333, 1000, 500, 333, 944, 350, 500, 667, // 144-159
        278, 333, 556, 556, 556, 556, 260, 556, 333, 737, 370, 556, 584, 333, 737, 333, // 160-175
        400, 584, 333, 333, 333, 556, 537, 278, 333, 333, 365, 556, 834, 834, 834, 611, // 176-191
        667, 667, 667, 667, 667, 667, 1000, 722, 667, 667, 667, 667, 278, 278, 278, 278, // 192-207
        722, 722, 778, 778, 778, 778, 778, 584, 778, 722, 722, 722, 722, 667, 667, 611, // 208-223
        556, 556, 556, 556, 556, 556, 889, 500, 556, 556, 556, 556, 278, 278, 278, 278, // 224-239
        556, 556, 556, 556, 556, 556, 556, 584, 611, 556, 556, 556, 556, 500, 556, 500, // 240-255
    ];
}
