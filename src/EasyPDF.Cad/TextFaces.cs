using System.Collections.Concurrent;

namespace EasyPDF.Cad;

/// <summary>
/// A font text is drawn in, measured in text heights: at height 1 and width factor 1, a capital
/// is 1 high. <see cref="Place"/> maps those units (baseline at y = 0) onto the drawing.
/// </summary>
internal abstract class TextFace
{
    /// <summary>The width of <paramref name="text"/> at height 1.</summary>
    public abstract double Width(string text);

    /// <summary>How far below the baseline the font reaches, at height 1.</summary>
    public abstract double Descent { get; }

    /// <summary>Draws <paramref name="text"/> placed by <paramref name="place"/>.</summary>
    public abstract void Draw(Content c, string text, Affine place, Rgb color);
}

/// <summary>Arial (or Arial Narrow, at 82 % of its width), as real text in the page's one font.</summary>
internal sealed class ArialFace(double widthScale) : TextFace
{
    public static readonly ArialFace Regular = new(1);
    public static readonly ArialFace Narrow = new(0.82);

    public override double Width(string text) => CadText.Advance(CadText.Encode(text)) * CadText.EmPerHeight * widthScale;

    public override double Descent => 0.212 * CadText.EmPerHeight;

    public override void Draw(Content c, string text, Affine place, Rgb color)
    {
        var encoded = CadText.Encode(text);
        var m = Affine.Scale(CadText.EmPerHeight * widthScale, CadText.EmPerHeight).Then(place);
        c.Text(DrawingRenderer.FontName, encoded, m, color, CadText.Advance(encoded));
    }
}

/// <summary>
/// An SHX font: each glyph stroked as AutoCAD draws it, with the same text laid invisibly over
/// it - each character over its glyph - so it can still be searched, selected and copied.
/// </summary>
internal sealed class ShxFace(ShxFont font) : TextFace
{
    /// <summary>Characters the font lacks are drawn from this one, as AutoCAD does with its FONTALT.</summary>
    public ShxFace? Fallback { get; init; }

    public ShxFont Font => font;

    private double Unit => 1 / font.Above;

    public override double Descent => font.Below / font.Above;

    public override double Width(string text)
    {
        var width = 0.0;
        foreach (var rune in text.EnumerateRunes()) width += Advance(rune.Value);
        return width;
    }

    /// <summary>A character's advance at height 1; one the fonts lack takes a space's room, or half a height.</summary>
    private double Advance(int ch)
    {
        if (font.GlyphFor(ch) is { } glyph) return glyph.Advance * Unit;
        if (Fallback?.Has(ch) == true) return Fallback.Advance(ch);
        return font.GlyphFor(' ') is { } space ? space.Advance * Unit : 0.5;
    }

    private bool Has(int ch) => font.GlyphFor(ch) is not null;

    public override void Draw(Content c, string text, Affine place, Rgb color)
    {
        if (place.IsDegenerate) return;
        var advances = new List<double>(text.Length);
        var cursor = 0.0;
        var stroking = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var (glyph, unit) = font.GlyphFor(rune.Value) is { } own ? (own, Unit)
                : Fallback?.Font.GlyphFor(rune.Value) is { } alternate ? (alternate, Fallback.Unit)
                : (null, Unit);
            if (glyph is not null)
            {
                foreach (var stroke in glyph.Strokes)
                {
                    if (!stroking)
                    {
                        c.BeginStroke(color, 0, null);
                        stroking = true;
                    }
                    var (x0, y0) = place.Apply(cursor + (stroke[0].X * unit), stroke[0].Y * unit);
                    c.MoveTo(x0, y0);
                    for (var k = 1; k < stroke.Length; k++)
                    {
                        var (x, y) = place.Apply(cursor + (stroke[k].X * unit), stroke[k].Y * unit);
                        c.LineTo(x, y);
                    }
                }
            }
            var advance = glyph is not null ? glyph.Advance * unit : Advance(rune.Value);
            for (var k = 0; k < rune.Utf16SequenceLength; k++) advances.Add(k == 0 ? advance : 0);
            cursor += advance;
        }

        // The text itself, invisible: Arial's characters, each stretched to its glyph's advance.
        var encoded = CadText.Encode(text);
        if (encoded.Length == 0 || encoded.Length != CountEncoded(text, advances, out var perByte)) return;
        var scale = new double[encoded.Length];
        for (var k = 0; k < encoded.Length; k++)
        {
            // The glyph's advance over Arial's, both in the text's em.
            var arial = CadText.Width(encoded[k]) / 1000.0;
            scale[k] = arial > 0 ? perByte[k] / CadText.EmPerHeight / arial : 1;
        }
        var m = Affine.Scale(CadText.EmPerHeight, CadText.EmPerHeight).Then(place);
        c.InvisibleText(DrawingRenderer.FontName, encoded, scale, m, cursor / CadText.EmPerHeight);
    }

    /// <summary>The advances per encoded byte (Encode drops low surrogates, as the advances do).</summary>
    private static int CountEncoded(string text, List<double> advances, out double[] perByte)
    {
        var list = new List<double>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsLowSurrogate(text[i])) continue;
            list.Add(i < advances.Count ? advances[i] : 0);
        }
        perByte = [.. list];
        return perByte.Length;
    }
}

/// <summary>
/// Finds the fonts a drawing's text styles name. SHX fonts are not part of a drawing, and
/// Autodesk's may not be given away: they are looked for beside the drawing, in a folder
/// EASYPDF_FONTS names, and in the Fonts folders of CAD programs installed here (AutoCAD, DWG
/// TrueView, BricsCAD, GstarCAD and their viewers). A font not found is drawn in simplex.shx, as
/// AutoCAD draws it, or else in Arial; TrueType fonts are drawn in Arial.
/// </summary>
internal sealed class FontResolver(string? drawingFolder)
{
    private readonly Dictionary<string, TextFace> _faces = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each font a style named, and the file it was found in (null: not found).</summary>
    public Dictionary<string, string?> Used { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TextFace Face(string? fileName)
    {
        var key = fileName?.Trim() ?? string.Empty;
        if (_faces.TryGetValue(key, out var face)) return face;
        face = Resolve(key);
        _faces[key] = face;
        return face;
    }

    private TextFace Resolve(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('/', '\\'));
        if (name.Length == 0) return ArialFace.Regular;
        var extension = Path.GetExtension(name);
        if (extension.Length == 0)
        {
            name += ".shx";
            extension = ".shx";
        }
        if (!extension.Equals(".shx", StringComparison.OrdinalIgnoreCase))
        {
            return name.StartsWith("arialn", StringComparison.OrdinalIgnoreCase) ? ArialFace.Narrow : ArialFace.Regular;
        }

        var path = Locate(fileName, name);
        Used[name] = path;
        var font = path is null ? null : Load(path);
        var fallback = Alternate(name);
        if (font is null) return (TextFace?)fallback ?? ArialFace.Regular;
        return new ShxFace(font) { Fallback = fallback };
    }

    /// <summary>simplex.shx (AutoCAD's FONTALT), or else txt.shx, for what a font lacks or a font not found.</summary>
    private ShxFace? Alternate(string except)
    {
        foreach (var alternate in new[] { "simplex.shx", "txt.shx" })
        {
            if (alternate.Equals(except, StringComparison.OrdinalIgnoreCase)) continue;
            if (Locate(alternate, alternate) is { } path && Load(path) is { } font) return new ShxFace(font);
        }
        return null;
    }

    private string? Locate(string given, string name)
    {
        try
        {
            // An in-memory preview has no trusted drawing folder. Never follow a supplied path there.
            if (drawingFolder is not null && Path.IsPathFullyQualified(given) && File.Exists(given)) return given;
            if (drawingFolder is not null)
            {
                foreach (var folder in new[] { drawingFolder, Path.Combine(drawingFolder, "Fonts") })
                {
                    var candidate = Path.Combine(folder, name);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return Installed.Value.TryGetValue(name, out var installed) ? installed : null;
    }

    private static readonly ConcurrentDictionary<string, ShxFont?> Loaded = new(StringComparer.OrdinalIgnoreCase);

    private static ShxFont? Load(string path) => Loaded.GetOrAdd(path, p =>
    {
        try
        {
            var info = new FileInfo(p);
            return info.Length is > 0 and < (16 << 20) ? ShxFont.Read(File.ReadAllBytes(p)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    /// <summary>Every .shx in the font folders found on this computer, by file name; the first found wins.</summary>
    private static readonly Lazy<Dictionary<string, string>> Installed = new(FindInstalled);

    /// <summary>The folders looked in, for the checks.</summary>
    internal static IEnumerable<string> FontFolders()
    {
        if (Environment.GetEnvironmentVariable("EASYPDF_FONTS") is { Length: > 0 } extra)
        {
            foreach (var folder in extra.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) yield return folder;
        }

        // Program Files\<vendor>\<product>\Fonts, and Program Files\<vendor>\Fonts. Each Program
        // Files folder is listed once, and the vendors picked from the list.
        var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
        string[] vendors = ["Autodesk", "Bricsys", "Gstarsoft", "Gstarsoft*", "ODA", "Dassault Systemes", "progeCAD*", "ZWSOFT", "ZWCAD*", "IntelliCAD*", "nanoCAD*", "Nanosoft"];
        foreach (var root in roots)
        {
            string[] installed;
            try { installed = Directory.GetDirectories(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var pattern in vendors)
            {
                foreach (var vendor in installed)
                {
                    var name = Path.GetFileName(vendor);
                    var matches = pattern.EndsWith('*')
                        ? name.StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase)
                        : name.Equals(pattern, StringComparison.OrdinalIgnoreCase);
                    if (!matches) continue;

                    yield return Path.Combine(vendor, "Fonts");
                    string[] products;
                    try { products = Directory.GetDirectories(vendor); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                    // Newest first: "AutoCAD 2026" before "AutoCAD 2024".
                    foreach (var product in products.OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)) yield return Path.Combine(product, "Fonts");
                }
            }
        }
    }

    /// <summary>
    /// Starts looking for the installed fonts, on another thread: reading a drawing takes long
    /// enough for the list to be there by the time its first text is drawn.
    /// </summary>
    internal static void FindAhead()
    {
        if (!Installed.IsValueCreated) ThreadPool.UnsafeQueueUserWorkItem(static _ => _ = Installed.Value, null);
    }

    private static Dictionary<string, string> FindInstalled()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in FontFolders())
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.shx")) found.TryAdd(Path.GetFileName(file), file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
        return found;
    }
}
