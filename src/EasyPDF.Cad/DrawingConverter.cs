using System.Globalization;
using System.Text;
using ACadSharp;
using ACadSharp.IO;
using ACadSharp.Objects;
using ACadSharp.Types.Units;

namespace EasyPDF.Cad;

/// <summary>What kind of drawing a file is, judged by its first bytes.</summary>
public enum DrawingKind
{
    None,
    Dwg,
    Dxf,
}

/// <summary>
/// A drawing as a PDF: the file, and what it was made from - among that, each SHX font its text
/// uses and the file it was found in (null: not found, drawn in another).
/// </summary>
public sealed record DrawingPdf(byte[] Pdf, int Pages, string Version, IReadOnlyDictionary<string, string?> Fonts)
{
    public Func<int, double, double, double, double, byte[]>? Detail { get; internal init; }
}

/// <summary>Why a drawing could not be shown: a version not read, or a file that is not one.</summary>
public sealed class DrawingException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Turns a DWG or DXF file into a PDF in memory: model space as the first page, sized to what it
/// draws, then every layout that has something on it, on its paper - each page labelled and
/// bookmarked with the layout's name. Text stays text, so it can be found and copied.
/// </summary>
public static class DrawingConverter
{
    /// <summary>The long side of model space's page: big enough to zoom deep into, small enough to fit a window at 10 %.</summary>
    private const double ModelPageMillimetres = 2000;

    private const double PointsPerMillimetre = 72 / 25.4;

    /// <summary>
    /// The kind of drawing <paramref name="head"/> (a file's first bytes) starts, or None. A DWG
    /// starts with its version ("AC1032"); a DXF is text that opens a section or a comment, or
    /// binary DXF's sentinel.
    /// </summary>
    public static DrawingKind Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 6 && head[0] == 'A' && head[1] == 'C' && IsVersionChar(head[2]) && IsVersionChar(head[3]) && IsVersionChar(head[4]) && IsVersionChar(head[5]))
            return DrawingKind.Dwg;
        if (head.StartsWith("AutoCAD Binary DXF"u8)) return DrawingKind.Dxf;

        // ASCII DXF: group code 0 (or 999, a comment) then SECTION, with whatever whitespace.
        var text = head[..Math.Min(head.Length, 256)];
        var i = 0;
        if (text.Length >= 3 && text[0] == 0xEF && text[1] == 0xBB && text[2] == 0xBF) i = 3;
        while (i < text.Length && text[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        if (text[i..].StartsWith("999"u8)) return DrawingKind.Dxf;
        if (!text[i..].StartsWith("0"u8)) return DrawingKind.None;
        i++;
        while (i < text.Length && text[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        return text[i..].StartsWith("SECTION"u8) ? DrawingKind.Dxf : DrawingKind.None;
    }

    private static bool IsVersionChar(byte b) => b is (>= (byte)'0' and <= (byte)'9') or (byte)'.';

    /// <summary>Reads a drawing from its bytes and writes it as a PDF titled <paramref name="title"/>.</summary>
    /// <param name="folder">The drawing's own folder, where its SHX fonts are looked for first.</param>
    public static DrawingPdf Convert(byte[] data, string title, string? folder = null, CancellationToken cancel = default)
    {
        var kind = Detect(data.AsSpan(0, Math.Min(data.Length, 256)));
        if (kind == DrawingKind.None) throw new DrawingException("The file is not a DWG or DXF drawing.");

        FontResolver.FindAhead();
        CadDocument doc;
        try
        {
            doc = Read(data, kind);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DrawingException(ex.Message, ex);
        }
        cancel.ThrowIfCancellationRequested();
        return Write(doc, title, folder, cancel);
    }

    /// <summary>The drawing in <paramref name="data"/>, without what is never drawn (summary info, unknown objects).</summary>
    internal static CadDocument Read(byte[] data, DrawingKind kind)
    {
        using var stream = new MemoryStream(data, writable: false);
        if (kind == DrawingKind.Dwg)
        {
            using var dwg = new DwgReader(stream);
            dwg.Configuration = new DwgReaderConfiguration
            {
                ReadSummaryInfo = false,
                KeepUnknownEntities = false,
                KeepUnknownNonGraphicalObjects = false,
            };
            return dwg.Read();
        }
        using var dxf = new DxfReader(stream);
        dxf.Configuration = new DxfReaderConfiguration
        {
            KeepUnknownEntities = false,
            KeepUnknownNonGraphicalObjects = false,
        };
        return dxf.Read();
    }

    private sealed record Page(string Label, double Width, double Height, string Form, Bounds Box, Affine Place);

    internal static DrawingPdf Write(CadDocument doc, string title, string? folder = null, CancellationToken cancel = default)
    {
        var pdf = new PdfFile();
        var catalog = pdf.Reserve();
        var pagesRoot = pdf.Reserve();
        var resources = pdf.Reserve();
        var font = pdf.Reserve();
        var fontDescriptor = pdf.Reserve();
        var info = pdf.Reserve();
        var outlines = pdf.Reserve();

        var fonts = new FontResolver(folder);
        var renderer = new DrawingRenderer(doc, pdf, resources, fonts, cancel);
        var pages = new List<Page>();

        foreach (var layout in doc.Layouts.OrderBy(l => l.TabOrder))
        {
            cancel.ThrowIfCancellationRequested();
            if (layout.AssociatedBlock is not { } block) continue;
            if (ReferenceEquals(block, doc.ModelSpace) || string.Equals(layout.Name, Layout.ModelLayoutName, StringComparison.OrdinalIgnoreCase))
            {
                if (ModelPage(doc, renderer) is { } model) pages.Add(model);
            }
            else if (PaperPage(layout, block, renderer, pdf, resources) is { } paper)
            {
                pages.Add(paper);
            }
        }

        // A file with no layouts (an old DXF, say) still has its model space.
        if (pages.Count == 0 && ModelPage(doc, renderer) is { } only) pages.Add(only);
        if (pages.Count == 0) throw new DrawingException("The drawing has nothing in it to show.");

        // Pages.
        var pageNumbers = new List<int>();
        foreach (var page in pages)
        {
            var content = new StringBuilder();
            var m = page.Place;
            content.Append(CultureInfo.InvariantCulture,
                $"q {Num6(m.A)} {Num6(m.B)} {Num6(m.C)} {Num6(m.D)} {PdfFile.Num(m.E)} {PdfFile.Num(m.F)} cm /{page.Form} Do Q\n");
            var contentNumber = pdf.Reserve();
            var bytes = Encoding.ASCII.GetBytes(content.ToString());
            renderer.Detail.AddPage(page.Form, page.Place, page.Width, page.Height, bytes);
            pdf.Stream(contentNumber, "", bytes);
            var number = pdf.Reserve();
            pdf.Object(number,
                $"<< /Type /Page /Parent {pagesRoot} 0 R /MediaBox [0 0 {PdfFile.Num(page.Width)} {PdfFile.Num(page.Height)}] /Resources {resources} 0 R /Contents {contentNumber} 0 R >>");
            pageNumbers.Add(number);
        }
        pdf.Object(pagesRoot, $"<< /Type /Pages /Kids [{string.Join(" ", pageNumbers.Select(n => $"{n} 0 R"))}] /Count {pages.Count} >>");

        // What every page and form draws with: the font, and every block.
        var xobjects = new StringBuilder();
        foreach (var (name, number) in renderer.FormNames) xobjects.Append(CultureInfo.InvariantCulture, $"/{name} {number} 0 R ");
        WriteResources(pdf, resources, font, fontDescriptor, xobjects);

        // The layouts by name: a bookmark each, and each page's label.
        var items = pages.Select(_ => pdf.Reserve()).ToList();
        for (var i = 0; i < pages.Count; i++)
        {
            var links = new StringBuilder();
            if (i > 0) links.Append(CultureInfo.InvariantCulture, $" /Prev {items[i - 1]} 0 R");
            if (i < pages.Count - 1) links.Append(CultureInfo.InvariantCulture, $" /Next {items[i + 1]} 0 R");
            pdf.Object(items[i], $"<< /Title {PdfFile.TextString(pages[i].Label)} /Parent {outlines} 0 R{links} /Dest [{pageNumbers[i]} 0 R /Fit] >>");
        }
        pdf.Object(outlines, $"<< /Type /Outlines /First {items[0]} 0 R /Last {items[^1]} 0 R /Count {items.Count} >>");

        var labels = new StringBuilder();
        for (var i = 0; i < pages.Count; i++) labels.Append(CultureInfo.InvariantCulture, $"{i} << /P {PdfFile.TextString(pages[i].Label)} >> ");
        pdf.Object(catalog, $"<< /Type /Catalog /Pages {pagesRoot} 0 R /Outlines {outlines} 0 R /PageLabels << /Nums [{labels}] >> >>");

        var version = VersionName(doc.Header.Version);
        pdf.Object(info, $"<< /Title {PdfFile.TextString(title)} /Creator {PdfFile.TextString($"AutoCAD drawing ({version})")} /Producer (EasyPDF) >>");

        var result = pdf.Finish(catalog, info);
        renderer.Detail.Bind(result);
        return new DrawingPdf(result, pages.Count, version, fonts.Used) { Detail = renderer.Detail.Build };
    }

    internal static void WriteResources(PdfFile pdf, int resources, int font, int fontDescriptor, StringBuilder xobjects)
    {
        pdf.Object(resources, $"<< /Font << /{DrawingRenderer.FontName} {font} 0 R >> /XObject << {xobjects}>> >>");

        var widths = string.Join(" ", CadText.Widths);
        pdf.Object(font, $"<< /Type /Font /Subtype /TrueType /BaseFont /Arial /FirstChar 32 /LastChar 255 /Widths [{widths}] /Encoding /WinAnsiEncoding /FontDescriptor {fontDescriptor} 0 R >>");
        pdf.Object(fontDescriptor, "<< /Type /FontDescriptor /FontName /Arial /Flags 32 /FontBBox [-665 -325 2000 1006] /ItalicAngle 0 /Ascent 905 /Descent -212 /CapHeight 716 /StemV 80 >>");
    }

    private static string Num6(double value) =>
        double.IsFinite(value) ? Math.Round(value, 9).ToString("0.#########", CultureInfo.InvariantCulture) : "0";

    /// <summary>Model space on a page whose long side is two metres, a margin round what it draws.</summary>
    private static Page? ModelPage(CadDocument doc, DrawingRenderer renderer)
    {
        if (renderer.ModelSpace() is not { } model) return null;
        var box = Extents(renderer.ModelPieces, model.Box);
        var size = Math.Max(box.Width, box.Height);
        if (!(size > 0) || !double.IsFinite(size)) return null;

        var longSide = ModelPageMillimetres * PointsPerMillimetre;
        var margin = longSide * 0.02;
        var scale = (longSide - (2 * margin)) / size;
        var place = Affine.Translate(-box.MinX, -box.MinY).Then(Affine.Scale(scale, scale)).Then(Affine.Translate(margin, margin));
        var width = Math.Max((box.Width * scale) + (2 * margin), 72);
        var height = Math.Max((box.Height * scale) + (2 * margin), 72);
        return new Page(Layout.ModelLayoutName, width, height, model.Name, model.Box, place);
    }

    /// <summary>
    /// The extents of model space, without what lies scattered far from the rest. Things drawn
    /// (an insert counting as one) that come within a gap of each other form a group; the gap is
    /// a twentieth of the span holding the middle 90 % of them. Groups holding 5 % of the things
    /// or more are the drawing, and so are smaller ones within a quarter of its size of it; the
    /// rest are strays (a block inserted far off by mistake, notes left a kilometre away), which
    /// would otherwise shrink the drawing to a corner of its page,
    /// as they do AutoCAD's "zoom extents". When strays are more than a tenth of all, the drawing
    /// is a scattered one and keeps all of it.
    /// </summary>
    internal static Bounds Extents(List<Bounds> pieces, Bounds all)
    {
        var n = pieces.Count;
        if (n < 20 || all.IsEmpty) return all;

        var cx = new double[n];
        var cy = new double[n];
        for (var i = 0; i < n; i++)
        {
            cx[i] = (pieces[i].MinX + pieces[i].MaxX) / 2;
            cy[i] = (pieces[i].MinY + pieces[i].MaxY) / 2;
        }
        Array.Sort(cx);
        Array.Sort(cy);
        int lo = n / 20, hi = n - 1 - (n / 20);
        var gap = Math.Max(cx[hi] - cx[lo], cy[hi] - cy[lo]) / 20;
        if (!(gap > 0) || !double.IsFinite(gap)) return all;

        // Each thing, grown by half the gap, marks the grid cells (a gap wide) it covers; things
        // sharing a cell join. A thing that would mark very many cells joins what it overlaps afterwards.
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
        void Join(int i, int j)
        {
            var (a, b) = (Find(i), Find(j));
            if (a != b) parent[a] = b;
        }
        const long MaxCells = 4096;
        var cells = new Dictionary<(long, long), int>();
        var big = new List<int>();
        var isBig = new bool[n];
        for (var i = 0; i < n; i++)
        {
            var p = pieces[i];
            var x0 = (long)Math.Floor((p.MinX - (gap / 2)) / gap);
            var x1 = (long)Math.Floor((p.MaxX + (gap / 2)) / gap);
            var y0 = (long)Math.Floor((p.MinY - (gap / 2)) / gap);
            var y1 = (long)Math.Floor((p.MaxY + (gap / 2)) / gap);
            if ((x1 - x0 + 1) * (y1 - y0 + 1) > MaxCells)
            {
                big.Add(i);
                isBig[i] = true;
                continue;
            }
            for (var x = x0; x <= x1; x++)
            {
                for (var y = y0; y <= y1; y++)
                {
                    if (cells.TryGetValue((x, y), out var other)) Join(i, other);
                    else cells[(x, y)] = i;
                }
            }
        }

        Dictionary<int, (int Count, Bounds Box)> Groups()
        {
            var groups = new Dictionary<int, (int Count, Bounds Box)>();
            for (var i = 0; i < n; i++)
            {
                if (isBig[i]) continue;
                var root = Find(i);
                var (count, box) = groups.GetValueOrDefault(root, (0, Bounds.Empty));
                Take(ref box, pieces[i]);
                groups[root] = (count + 1, box);
            }
            return groups;
        }
        if (big.Count > 0)
        {
            var groups = Groups();
            foreach (var i in big)
            {
                var p = pieces[i];
                foreach (var (root, group) in groups)
                {
                    var g = group.Box;
                    if (p.MinX - gap <= g.MaxX && g.MinX <= p.MaxX + gap && p.MinY - gap <= g.MaxY && g.MinY <= p.MaxY + gap) Join(i, root);
                }
            }
            Array.Clear(isBig);
        }

        var found = Groups().Values.ToList();
        var drawing = Bounds.Empty;
        foreach (var (count, box) in found)
        {
            if (count * 20 >= n) Take(ref drawing, box);
        }
        if (drawing.IsEmpty) return all;

        // A small group near the drawing is part of it (a note, a title); only one farther off
        // than a quarter of the drawing's size is a stray.
        var reach = Math.Max(drawing.Width, drawing.Height) / 4;
        var core = drawing;
        var strays = 0;
        foreach (var (count, box) in found)
        {
            if (count * 20 >= n) continue;
            var dx = Math.Max(0, Math.Max(core.MinX - box.MaxX, box.MinX - core.MaxX));
            var dy = Math.Max(0, Math.Max(core.MinY - box.MaxY, box.MinY - core.MaxY));
            if (Math.Max(dx, dy) <= reach) Take(ref drawing, box);
            else strays += count;
        }
        if (strays * 10 > n) return all;
        return drawing;
    }

    private static void Take(ref Bounds box, Bounds piece)
    {
        box.Add(piece.MinX, piece.MinY);
        box.Add(piece.MaxX, piece.MaxY);
    }

    /// <summary>
    /// A layout on its paper. Paper space's origin is the corner of the paper's printable area;
    /// a layout that draws outside its paper (or has none set) gets a page round what it draws.
    /// </summary>
    private static Page? PaperPage(Layout layout, ACadSharp.Tables.BlockRecord block, DrawingRenderer renderer, PdfFile pdf, int resources)
    {
        if (!block.Entities.Any(e => e is not ACadSharp.Entities.Viewport v || (v.Id != 1 && !v.RepresentsPaper))) return null;

        var content = new Content();
        renderer.PaperSpace(content, block);
        if (content.IsEmpty || content.Bounds.IsEmpty) return null;

        var drawn = content.Bounds;
        var unit = layout.PaperUnits == PlotPaperUnits.Inches ? 72 : PointsPerMillimetre;
        var paperWidth = layout.PaperWidth;
        var paperHeight = layout.PaperHeight;
        if (layout.PaperRotation is PlotRotation.Degrees90 or PlotRotation.Degrees270) (paperWidth, paperHeight) = (paperHeight, paperWidth);
        // Paper sizes are in millimetres whatever the layout's units.
        var paperW = paperWidth * PointsPerMillimetre / unit;
        var paperH = paperHeight * PointsPerMillimetre / unit;

        double originX, originY, width, height;
        var margin = layout.UnprintableMargin;
        var fits = paperW > 1 && paperH > 1;
        originX = -margin.Left / (layout.PaperUnits == PlotPaperUnits.Inches ? 25.4 : 1);
        originY = -margin.Bottom / (layout.PaperUnits == PlotPaperUnits.Inches ? 25.4 : 1);
        if (fits)
        {
            // What is drawn must lie (nearly all) on the paper, or the paper is not where it is drawn.
            var slack = Math.Max(paperW, paperH) * 0.05;
            fits = drawn.MinX >= originX - slack && drawn.MinY >= originY - slack &&
                drawn.MaxX <= originX + paperW + slack && drawn.MaxY <= originY + paperH + slack;
        }
        if (fits)
        {
            width = paperW;
            height = paperH;
        }
        else
        {
            var pad = Math.Max(drawn.Width, drawn.Height) * 0.02;
            originX = drawn.MinX - pad;
            originY = drawn.MinY - pad;
            width = drawn.Width + (2 * pad);
            height = drawn.Height + (2 * pad);
        }

        var number = pdf.Reserve();
        var name = $"X{number}";
        var box = drawn;
        var boxPad = Math.Max(Math.Max(box.Width, box.Height) * 0.01, 1e-6) + content.MaxLineWidth;
        box.MinX -= boxPad;
        box.MinY -= boxPad;
        box.MaxX += boxPad;
        box.MaxY += boxPad;
        var offset = pdf.Stream(number,
            $"/Type /XObject /Subtype /Form /BBox [{PdfFile.Num(box.MinX)} {PdfFile.Num(box.MinY)} {PdfFile.Num(box.MaxX)} {PdfFile.Num(box.MaxY)}] /Resources {resources} 0 R",
            content.Bytes);
        renderer.Detail.AddForm(name, number, offset, box, content);
        renderer.FormNames.Add((name, number));

        var place = Affine.Translate(-originX, -originY).Then(Affine.Scale(unit, unit));
        return new Page(layout.Name, Math.Max(width * unit, 36), Math.Max(height * unit, 36), name, box, place);
    }

    private static string VersionName(ACadVersion version) => version switch
    {
        ACadVersion.AC1009 => "R12",
        ACadVersion.AC1012 => "R13",
        ACadVersion.AC1014 => "R14",
        ACadVersion.AC1015 => "2000",
        ACadVersion.AC1018 => "2004",
        ACadVersion.AC1021 => "2007",
        ACadVersion.AC1024 => "2010",
        ACadVersion.AC1027 => "2013",
        ACadVersion.AC1032 => "2018",
        _ => version.ToString(),
    };
}
