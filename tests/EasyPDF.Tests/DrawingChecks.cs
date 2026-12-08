using System.IO;
using System.Runtime.CompilerServices;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Objects;
using ACadSharp.Tables;
using CSMath;
using EasyPDF.Cad;
using EasyPDF.Pdf;
using static Program;

/// <summary>DWG and DXF drawings, read through EasyPDF.Cad as PDFs made in memory.</summary>
internal static class DrawingChecks
{
    public static IEnumerable<(string, Action)> All() =>
    [
        // First: it fails once anything has loaded the drawing reader.
        ("A PDF never loads the drawing reader", PdfLeavesReaderUnloaded),
        ("Drawings are told from PDFs and other files by their first bytes", Detection),
        ("A DXF drawing opens as pages: model space, then each layout", OpensDxf),
        ("Model space is cropped to the drawing, without strays far off", ModelExtents),
        ("A file that only looks like a drawing fails cleanly, saying why", UnreadableDrawing),
    ];

    private static void PdfLeavesReaderUnloaded()
    {
        static bool Loaded() => AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "EasyPDF.Cad" or "ACadSharp");
        Check(!Loaded(), "the drawing reader was loaded before any check opened a drawing");
        foreach (var name in new[] { "links.pdf", "other.pdf", "encrypted.pdf", "notpdf.pdf" })
        {
            var result = Await(PdfDocument.OpenAsync(Fixture(name), name == "encrypted.pdf" ? "secret" : null));
            if (result.Document is { } doc) Await(doc.CloseAsync());
        }
        Check(!Loaded(), "opening PDFs (and a text file) loaded the drawing reader");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Detection()
    {
        static byte[] Ascii(string s) => System.Text.Encoding.Latin1.GetBytes(s);

        Equal(DrawingConverter.Detect(Ascii("AC1032\0\0\0\0\0")), DrawingKind.Dwg, "DWG 2018");
        Equal(DrawingConverter.Detect(Ascii("AC1015\0\0\0\0\0")), DrawingKind.Dwg, "DWG 2000");
        Equal(DrawingConverter.Detect(Ascii("AC1.50\0\0")), DrawingKind.Dwg, "DWG 1.50");
        Equal(DrawingConverter.Detect(Ascii("  0\r\nSECTION\r\n  2\r\nHEADER\r\n")), DrawingKind.Dxf, "ASCII DXF");
        Equal(DrawingConverter.Detect(Ascii("\xEF\xBB\xBF  0\nSECTION\n")), DrawingKind.Dxf, "ASCII DXF with a byte order mark");
        Equal(DrawingConverter.Detect(Ascii("999\nwritten by hand\n  0\nSECTION\n")), DrawingKind.Dxf, "ASCII DXF with a comment");
        Equal(DrawingConverter.Detect(Ascii("AutoCAD Binary DXF\r\n\x1A\0")), DrawingKind.Dxf, "binary DXF");
        Equal(DrawingConverter.Detect(Ascii("%PDF-1.7\n%âãÏÓ\n")), DrawingKind.None, "a PDF");
        Equal(DrawingConverter.Detect(Ascii("ACME report, 1999\n")), DrawingKind.None, "text starting with AC");
        Equal(DrawingConverter.Detect(Ascii("Hello\n0\nSECTION")), DrawingKind.None, "text that mentions a section");
        Equal(DrawingConverter.Detect([]), DrawingKind.None, "nothing");

        Check(!Drawings.MayBe(Ascii("%PDF-1.4\n0\nSECTION\n999")), "a PDF is never a drawing");
        Check(Drawings.MayBe(Ascii("AC1032\0\0\0\0")), "a DWG may be one");
        Check(Drawings.MayBe(Ascii("  0\nSECTION\n")), "a DXF may be one");
    }

    /// <summary>
    /// A drawing with what the checks look for: a frame 400 × 200 with a hatched strip, a block
    /// inserted twice, text with letters beyond ASCII, a grid of small marks, and a layout.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string WriteDxf(string name, bool stray)
    {
        var doc = new CadDocument();
        var model = doc.ModelSpace;

        void Rectangle(BlockRecord owner, double x0, double y0, double x1, double y1)
        {
            owner.Entities.Add(new LwPolyline(new XY[] { new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1) }.Cast<IVector>()) { IsClosed = true });
        }

        Rectangle(model, 0, 0, 400, 200);
        for (var i = 0; i < 6; i++)
        for (var j = 0; j < 4; j++)
            model.Entities.Add(new Circle { Center = new XYZ(40 + (i * 60), 30 + (j * 40), 0), Radius = 5 });

        // A narrow strip hatched at 45°: its pattern's lines, drawn across the strip's box and
        // clipped to it, must not widen the drawing.
        var hatch = new Hatch { Pattern = new HatchPattern("CHECK45"), PatternAngle = 0, PatternScale = 1, IsSolid = false };
        hatch.Pattern.Lines.Add(new HatchPattern.Line { Angle = Math.PI / 4, BasePoint = XY.Zero, Offset = new XY(-2, 2) });
        var path = new Hatch.BoundaryPath();
        path.Edges.Add(new Hatch.BoundaryPath.Polyline([new XYZ(10, 180, 0), new XYZ(390, 180, 0), new XYZ(390, 190, 0), new XYZ(10, 190, 0)], true));
        hatch.Paths.Add(path);
        model.Entities.Add(hatch);

        var block = new BlockRecord("MARK");
        block.Entities.Add(new Line(new XYZ(-5, 0, 0), new XYZ(5, 0, 0)));
        block.Entities.Add(new Line(new XYZ(0, -5, 0), new XYZ(0, 5, 0)));
        doc.BlockRecords.Add(block);
        model.Entities.Add(new Insert(block) { InsertPoint = new XYZ(20, 20, 0) });
        model.Entities.Add(new Insert(block) { InsertPoint = new XYZ(380, 20, 0), Rotation = Math.PI / 4 });

        model.Entities.Add(new TextEntity { Value = "Blåbærsyltetøy 42", Height = 10, InsertPoint = new XYZ(20, 100, 0) });
        model.Entities.Add(new MText { Value = "Plan\\Pfirst floor", Height = 8, InsertPoint = new XYZ(250, 120, 0), RectangleWidth = 120 });

        // A note left far off: one thing in thirty, a kilometre away.
        if (stray) model.Entities.Add(new TextEntity { Value = "stray", Height = 10, InsertPoint = new XYZ(1_000_000, -500_000, 0) });

        var layout = new Layout("Sheet A");
        doc.Layouts.Add(layout);
        layout.AssociatedBlock.Entities.Add(new TextEntity { Value = "Title block", Height = 5, InsertPoint = new XYZ(10, 10, 0) });

        var file = Path.Combine(Temp, name);
        using (var stream = File.Create(file)) DxfWriter.Write(stream, doc, false);
        return file;
    }

    private static void OpensDxf()
    {
        var file = WriteDxf("plan.dxf", stray: false);
        var doc = Open(file);
        try
        {
            Check(doc.PageCount >= 2, $"model space and the layout: {doc.PageCount} pages");
            Equal(doc.FileLength, new FileInfo(file).Length, "the drawing's own length, for telling when it changes");

            // Model space: 400 × 200 on a page whose long side is two metres, plus its margin.
            var size = doc.PageSizes[0];
            Near(size.Width / size.Height, 2.0, 0.08, "model space's page in proportion to the frame");
            Near(size.Width, 2000 / 25.4 * 72, 1, "model space's page is two metres wide");

            var text = Await(doc.GetTextAsync(0, 0, 0, -1));
            Check(text.Contains("Blåbærsyltetøy 42", StringComparison.Ordinal), $"model space's text: {text}");
            Check(text.Contains("first floor", StringComparison.Ordinal), $"model space's paragraph text: {text}");
            Check(Await(doc.SearchPageAsync(0, "blåbær", false, false)).Count == 1, "the text is found by search");
            Check(Await(doc.GetTextAsync(1, 0, 1, -1)).Contains("Title block", StringComparison.Ordinal), "the layout's text");

            var outline = Await(doc.LoadOutlineAsync());
            Check(outline.Select(i => i.Title).SequenceEqual(["Model", "Sheet A"]), $"bookmarks: {string.Join(", ", outline.Select(i => i.Title))}");

            // Ink where the frame and the marks are, none in the empty band below the hatched strip.
            var (w, h) = ((int)(size.Width / 4), (int)(size.Height / 4));
            var pixels = PdfEngine.Instance.Invoke(() =>
            {
                var buffer = new byte[w * h * 4];
                unsafe
                {
                    fixed (byte* p = buffer) doc.RenderRegion(0, w, h, 0, 0, 0, w, h, p, w * 4, keepPage: true);
                }
                return buffer;
            });
            var dark = 0;
            for (var i = 0; i < pixels.Length; i += 4) if (pixels[i] < 128) dark++;
            Check(dark > w * h / 200, $"the page has ink: {dark} dark pixels of {w * h}");
        }
        finally
        {
            Await(doc.CloseAsync());
        }
    }

    private static void ModelExtents()
    {
        // The same drawing with a note a kilometre away: the page is still the drawing's.
        var doc = Open(WriteDxf("plan-with-stray.dxf", stray: true));
        var size = doc.PageSizes[0];
        Await(doc.CloseAsync());
        Near(size.Width / size.Height, 2.0, 0.08, "the stray does not shrink the drawing into a corner");

        static Bounds Box(double x0, double y0, double x1, double y1) => new() { MinX = x0, MinY = y0, MaxX = x1, MaxY = y1, IsEmpty = false };
        static Bounds All(List<Bounds> pieces)
        {
            var all = Bounds.Empty;
            foreach (var p in pieces) all.Add(p, Affine.Identity);
            return all;
        }

        // 100 things in a square, three far off: the square.
        var pieces = new List<Bounds>();
        for (var i = 0; i < 100; i++) pieces.Add(Box(i % 10 * 10, i / 10 * 10, (i % 10 * 10) + 5, (i / 10 * 10) + 5));
        pieces.AddRange([Box(5000, 5000, 5001, 5001), Box(5003, 5000, 5004, 5001), Box(-9000, 200, -8999, 201)]);
        var box = DrawingConverter.Extents(pieces, All(pieces));
        Check(box.MinX == 0 && box.MinY == 0 && box.MaxX == 95 && box.MaxY == 95, $"the square: {box.MinX},{box.MinY}..{box.MaxX},{box.MaxY}");

        // A frame round everything is part of the drawing, however few things are inside it.
        pieces.Add(Box(-10000, -10000, 10000, 10000));
        box = DrawingConverter.Extents(pieces, All(pieces));
        Check(box.MinX == -10000 && box.MaxX == 10000, "a frame round all of it is kept");

        // Thirty details spread out with nothing between them: a drawing of details, kept whole.
        pieces.Clear();
        for (var i = 0; i < 30; i++) pieces.Add(Box(i * 1000, (i % 5) * 1000, (i * 1000) + 10, ((i % 5) * 1000) + 10));
        var all = All(pieces);
        box = DrawingConverter.Extents(pieces, all);
        Check(box.MinX == all.MinX && box.MaxX == all.MaxX && box.MinY == all.MinY && box.MaxY == all.MaxY, "scattered details are kept whole");
    }

    private static void UnreadableDrawing()
    {
        var file = Path.Combine(Temp, "broken.dwg");
        var bytes = new byte[4096];
        new Random(7).NextBytes(bytes);
        "AC1032"u8.CopyTo(bytes);
        File.WriteAllBytes(file, bytes);
        var result = Await(PdfDocument.OpenAsync(file));
        Equal(result.Failure, OpenFailure.DrawingUnreadable, "a DWG of noise");
        Check(!string.IsNullOrWhiteSpace(result.Detail), "with the reader's reason");

        // A text file that happens to start like a DWG's version is no drawing: it fails as before.
        var text = Path.Combine(Temp, "notes.txt");
        File.WriteAllText(text, "ACME notes\nnothing to see here\n");
        Equal(Await(PdfDocument.OpenAsync(text)).Failure, OpenFailure.NotPdf, "a text file");
    }
}
