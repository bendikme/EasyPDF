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
        ("SHX fonts: every command of a shape description is followed", ShxShapes),
        ("SHX text is stroked in its font, and can still be found where it is drawn", ShxText),
        ("Numbers written the quick way are the ones the exact way writes", QuickNumbers),
        ("A line continuing from the one before it still reaches from its start", ContinuedLineReach),
        ("A block's draw-order table is followed, read once", DrawOrder),
        ("A viewport is given only what shows in it, and draws the same pixels", ViewportViews),
        ("DWG deep zoom culls distant geometry and reuses a pan window", DrawingDetail),
        ("The collector is held off while a drawing is read, and let go after", CollectorHeld),
    ];

    // ===================================================================== speed

    private static void DrawingDetail()
    {
        var drawing = new CadDocument();
        var model = drawing.ModelSpace;
        var block = new BlockRecord("Details");
        drawing.BlockRecords.Add(block);
        var random = new Random(412);
        for (var i = 0; i < 60000; i++)
        {
            var x = random.Next(10000);
            var y = random.Next(10000);
            var owner = i < 40000 ? model : block;
            owner.Entities.Add(new Line(new XYZ(x, y, 0), new XYZ(x + 14, y + 10, 0)));
        }
        block.Entities.Add(new Circle { Center = new XYZ(5000, 5000, 0), Radius = 48, Color = new Color(5) });
        model.Entities.Add(new Insert(block) { InsertPoint = new XYZ(12, 5, 0) });
        model.Entities.Add(new Line(new XYZ(1, 4999, 0), new XYZ(10000, 5000, 0)) { Color = new Color(1) });
        model.Entities.Add(new TextEntity { Value = "ABC", InsertPoint = new XYZ(5010, 5010, 0), Height = 12 });
        var dwg = Path.Combine(Temp, "detail.dwg");
        DwgWriter.Write(dwg, drawing);
        var doc = Open(dwg);
        try
        {
            // The generated DWG has no annotations. Turning the annotation flag off
            // bypasses the drawing index and gives a full-page rendering as reference.
            byte[] Tile(int rotation, int dx, bool full, int edge = 64000) =>
                EngineChecks.CanvasRegion(doc, 0, edge, edge, rotation, (edge - 512) / 2 + dx, (edge - 512) / 2,
                    512, 512, full ? 0 : EasyPDF.Interop.Pdfium.FlagAnnot);
            Tile(0, 0, true);
            var fullTime = new System.Diagnostics.Stopwatch();
            var detailTime = new System.Diagnostics.Stopwatch();
            for (var rotation = 0; rotation < 4; rotation++)
            foreach (var dx in new[] { 0, 512, 3072, -1536 })
            {
                fullTime.Start();
                var reference = Tile(rotation, dx, true);
                fullTime.Stop();
                var builds = doc.DetailBuilds;
                detailTime.Start();
                var detail = Tile(rotation, dx, false);
                detailTime.Stop();
                Check(reference.AsSpan().SequenceEqual(detail), $"same pixels at {rotation}, {dx}");
                if (dx == 512 && rotation == 0) Equal(doc.DetailBuilds, builds, "adjacent tile reuses parsed window");
            }
            Check(doc.DetailBuilds > 0, "used the spatial index");
            var before = doc.DetailBuilds;
            for (var rotation = 0; rotation < 4; rotation++)
                Check(Tile(rotation, 0, true, 8000).AsSpan().SequenceEqual(Tile(rotation, 0, false, 8000)),
                    $"same pixels with a page-sized canvas at {rotation}");
            Check(doc.DetailBuilds > before, "also used the index with a page-sized canvas");
            Console.WriteLine($"     16 deep-zoom tiles on 60,000 lines, full {fullTime.Elapsed.TotalMilliseconds:0.0} ms, indexed {detailTime.Elapsed.TotalMilliseconds:0.0} ms");
        }
        finally { Await(doc.CloseAsync()); }

        var window = App.OpenEmptyWindow(null);
        window.Width = 1100;
        window.Height = 820;
        Pump(30);
        Check(Await(window.OpenAsync(dwg)), "open large DWG in viewer");
        var view = window.PageView;
        void Settle() => PumpUntil(() => view.IsScreenComplete() && !view.Tiles.IsBusy, "DWG tiles", 20000);
        Settle();
        view.SetZoom(32);
        view.ScrollTo(view.Layout!.Width(0) / 2, view.Layout.Height(0) / 2, animate: false);
        Settle();
        Check(window.Document!.DetailBuilds > 0, "viewer uses detail rendering");
        var start = new System.Windows.Point(900, 300);
        var origin = view.Offset;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var pass = 0; pass < 8; pass++)
        {
            Check(view.PointerDown(start, 1, false), "start drag");
            for (var step = 1; step <= 8; step++)
            {
                view.PointerMove(new System.Windows.Point(start.X - step * 64, start.Y - step * 8));
                PumpUntil(() => view.IsScreenComplete(), "panned pixels", 10000);
            }
            view.PointerUp(new System.Windows.Point(start.X - 512, start.Y - 64));
        }
        watch.Stop();
        Settle();
        Check(view.Offset.X > origin.X + 3000 && view.Offset.Y > origin.Y, "dragged in both axes");
        Check(view.Tiles.CachedBytes <= view.Tiles.Budget, "pan stays within tile budget");
        Console.WriteLine($"     64 DWG drag steps, {watch.Elapsed.TotalMilliseconds / 64:0.0} ms/step, {view.Tiles.CachedBytes >> 20} MiB of {view.Tiles.Budget >> 20} MiB in tiles");
    }

    private static void QuickNumbers()
    {
        // What Content.Number wrote before it had a quick way: the number formatted exactly.
        static string Exact(double value)
        {
            var magnitude = Math.Abs(value);
            var decimals = 4;
            if (magnitude >= 1e5) decimals = Math.Max(0, Math.Min(decimals, 9 - (int)Math.Floor(Math.Log10(magnitude)) - 1));
            var text = value.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture);
            if (decimals > 0) text = text.TrimEnd('0').TrimEnd('.');
            return text is "-0" or "" ? "0" : text;
        }

        var values = new List<double>
        {
            0, -0.0, 1, -1, 0.5, 0.00005, 0.00015, 0.00025, -0.00004, -0.00005, 0.99995, 0.99994999, 1.00005,
            12.34565, 12.34575, 99999.99995, 99999.99994, 100000, 123456.785, 123456.7850001, 1234567.85, 99999999.5,
            999999999.4, 999999999.5, 1e9, 1e10, 123456789012.7, -71536.55, 6375.4, 33208, 0.1, 0.2, 0.3, 1.0 / 3, 2.0 / 3,
        };
        var random = new Random(20261208);
        for (var i = 0; i < 100_000; i++)
        {
            // Every magnitude a drawing has, from a hundredth of a millimetre to past a thousand kilometres.
            var value = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-5, 11));
            values.Add(value);
            // And numbers a drawing is full of: a few decimals, some of them ending in a five.
            values.Add(Math.Round(value, random.Next(0, 6)));
            values.Add((Math.Round(value * 1000) / 1000) + 0.00005);
        }

        var content = new Content();
        foreach (var value in values) content.MoveTo(value, -value);
        var lines = System.Text.Encoding.ASCII.GetString(content.Bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Equal(lines.Length, values.Count, "one line a point");
        var wrong = 0;
        string? first = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var expected = $"{Exact(values[i])} {Exact(-values[i])} m";
            if (lines[i] == expected) continue;
            wrong++;
            first ??= $"{values[i]:R} written as '{lines[i]}', exactly '{expected}'";
        }
        Check(wrong == 0, $"{wrong} of {lines.Length} numbers differ: {first}");
    }

    private static void ContinuedLineReach()
    {
        var content = new Content();
        content.BeginStroke(new Rgb(0, 0, 0), 1, null);
        content.StartPiece();
        content.MoveTo(0, 0);
        content.LineTo(100, 0);

        // The next line starts where that one ended: nothing is written for its start, but it is the line's all the same.
        content.StartPiece();
        var before = content.Length;
        content.MoveTo(100, 0);
        Equal(content.Length, before, "the start of a continued line is not written again");
        content.LineTo(100, 50);
        var reach = content.Reach;
        Check(reach.MinX == 100 && reach.MaxX == 100 && reach.MinY == 0 && reach.MaxY == 50, $"its reach: {reach.MinX},{reach.MinY}..{reach.MaxX},{reach.MaxY}");
        var piece = content.Piece;
        Check(piece.MinY == 0 && piece.MaxY == 50, $"its box: {piece.MinY}..{piece.MaxY}");
    }

    private static void DrawOrder()
    {
        var doc = new CadDocument();
        var block = new BlockRecord("ORDERED");
        doc.BlockRecords.Add(block);
        var lines = new List<Line>();
        for (var i = 0; i < 6; i++)
        {
            var line = new Line(new XYZ(i, 0, 0), new XYZ(i, 1, 0));
            lines.Add(line);
            block.Entities.Add(line);
        }

        Check(DrawingRenderer.Entities(block).SequenceEqual(lines), "without a table: as the block holds them");

        // The table sends the first line to the top and the last to the bottom; two share a place
        // and keep the block's order; the rest go by their own handles.
        var table = block.CreateSortEntitiesTable();
        var top = lines.Max(l => l.Handle) + 10;
        var shared = lines[2].Handle;
        table.Add(lines[0], top);
        table.Add(lines[5], 1);
        table.Add(lines[3], shared);
        var order = DrawingRenderer.Entities(block).Cast<Line>().Select(l => lines.IndexOf(l)).ToList();
        Check(order.SequenceEqual([5, 1, 2, 3, 4, 0]), $"by the table: {string.Join(' ', order)}");
        Check(block.Entities.Cast<Line>().SequenceEqual(lines), "the block itself is left as it was");
    }

    private static void ViewportViews()
    {
        var doc = new CadDocument();
        var model = doc.ModelSpace;

        // A snake of lines, each starting where the one before ended, over 10 000 × 8 000: heavy
        // enough that a viewport showing a corner of it is given a copy without the rest. A
        // change of colour now and then makes it several paths.
        static XYZ Snake(int k, double dx, double dy)
        {
            var (row, column) = (k / 200, k % 200);
            if (row % 2 == 1) column = 199 - column;
            return new XYZ(dx + (column * 50), dy + (row * 40) + (k % 2 * 15), 0);
        }

        void Lines(BlockRecord owner, int count, double dx, double dy, short colour)
        {
            for (var k = 0; k < count; k++)
            {
                var line = new Line(Snake(k, dx, dy), Snake(k + 1, dx, dy));
                if (k / 700 % 3 == 1) line.Color = new Color(colour);
                owner.Entities.Add(line);
            }
        }

        Lines(model, 40_000, 0, 0, 1);

        // A heavy block lying across all of it: cut down in its turn, inside the view.
        var block = new BlockRecord("HEAVY");
        Lines(block, 40_000, 0, 0, 5);
        doc.BlockRecords.Add(block);
        model.Entities.Add(new Insert(block) { InsertPoint = new XYZ(25, 20, 0) });

        // Things that cross a window with both ends outside it, and things wholly inside one.
        model.Entities.Add(new Line(new XYZ(-100, 3000, 0), new XYZ(10100, 3050, 0)) { Color = new Color(3) });
        model.Entities.Add(new Line(new XYZ(2010, -100, 0), new XYZ(1990, 8100, 0)) { Color = new Color(6) });
        model.Entities.Add(new Circle { Center = new XYZ(2000, 3000, 0), Radius = 2000, Color = new Color(4) });
        model.Entities.Add(new Circle { Center = new XYZ(8000, 6000, 0), Radius = 60, Color = new Color(2) });
        model.Entities.Add(new TextEntity { Value = "Detail A", Height = 40, InsertPoint = new XYZ(1850, 3100, 0) });
        model.Entities.Add(new TextEntity { Value = "Detail B", Height = 20, InsertPoint = new XYZ(7900, 6050, 0) });

        var layout = new Layout("Details");
        doc.Layouts.Add(layout);
        var sheet = layout.AssociatedBlock;
        Viewport Port(double x, double y, double size, double viewX, double viewY, double viewHeight, double twist = 0)
        {
            var port = new Viewport
            {
                Center = new XYZ(x, y, 0), Width = size, Height = size,
                ViewTarget = XYZ.Zero, ViewCenter = new XY(viewX, viewY), ViewHeight = viewHeight, TwistAngle = twist,
            };
            sheet.Entities.Add(port);
            return port;
        }

        // The first viewport of a layout is the sheet itself.
        Port(210, 148.5, 420, 210, 148.5, 297);
        Port(100, 150, 150, 2000, 3000, 600);
        Port(300, 150, 150, 8000, 6000, 300);
        // Turned a little, at the edge of the drawing: part of its window is empty.
        Port(200, 40, 60, 9900, 100, 500, twist: 0.3);
        sheet.Entities.Add(new TextEntity { Value = "Sheet of details", Height = 5, InsertPoint = new XYZ(10, 10, 0) });

        byte[] cut, whole;
        try
        {
            cut = DrawingConverter.Write(doc, "views").Pdf;
            DrawingRenderer.CutsViews = false;
            whole = DrawingConverter.Write(doc, "views").Pdf;
        }
        finally
        {
            DrawingRenderer.CutsViews = true;
        }

        static int Forms(byte[] pdf)
        {
            var (count, at) = (0, 0);
            while (pdf.AsSpan(at).IndexOf("/Subtype /Form"u8) is >= 0 and var next)
            {
                count++;
                at += next + 1;
            }
            return count;
        }

        // Model space and the block, each cut for the three windows - less where two windows give the same.
        Check(Forms(cut) >= Forms(whole) + 4, $"views were made: {Forms(cut)} forms, {Forms(whole)} without");

        (byte[] Pixels, int Width, int Height, double Ms) Render(byte[] pdf, string name)
        {
            var file = Path.Combine(Temp, name);
            File.WriteAllBytes(file, pdf);
            var opened = Open(file);
            try
            {
                Equal(opened.PageCount, 2, "model space and the sheet");
                var size = opened.PageSizes[1];
                var (w, h) = (2400, (int)Math.Round(2400 * size.Height / size.Width));
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var pixels = PdfEngine.Instance.Invoke(() =>
                {
                    var buffer = new byte[w * h * 4];
                    unsafe
                    {
                        fixed (byte* p = buffer) opened.RenderRegion(1, w, h, 0, 0, 0, w, h, p, w * 4, keepPage: false);
                    }
                    return buffer;
                });
                return (pixels, w, h, watch.Elapsed.TotalMilliseconds);
            }
            finally
            {
                Await(opened.CloseAsync());
            }
        }

        var a = Render(cut, "views-cut.pdf");
        var b = Render(whole, "views-whole.pdf");
        Equal((a.Width, a.Height), (b.Width, b.Height), "the sheet's size");
        var differing = 0;
        var ink = 0;
        for (var i = 0; i < a.Pixels.Length; i += 4)
        {
            if (a.Pixels[i] != b.Pixels[i] || a.Pixels[i + 1] != b.Pixels[i + 1] || a.Pixels[i + 2] != b.Pixels[i + 2]) differing++;
            if (b.Pixels[i] < 128 || b.Pixels[i + 1] < 128 || b.Pixels[i + 2] < 128) ink++;
        }
        Check(ink > a.Width * a.Height / 500, $"the sheet has ink: {ink} pixels");
        Check(differing == 0, $"{differing} pixels differ between a cut view and the whole of model space");
    }

    private static void CollectorHeld()
    {
        Check(!DrawingHeap.Hold(binary: true, long.MaxValue / 1000), "a drawing larger than memory is read the ordinary way");
        Check(System.Runtime.GCSettings.LatencyMode != System.Runtime.GCLatencyMode.NoGCRegion, "nothing is held then");

        var held = DrawingHeap.Hold(binary: false, 100_000);
        try
        {
            Check(held, "a small drawing is read without collecting");
            Check(System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion, "the collector is held off");
            Check(!DrawingHeap.Hold(binary: false, 100_000), "one drawing at a time holds it");
            var collections = GC.CollectionCount(0);
            var kept = new List<byte[]>();
            for (var i = 0; i < 200; i++) kept.Add(new byte[50_000]);
            Equal(GC.CollectionCount(0), collections, "no collection while ten megabytes are allocated");
            GC.KeepAlive(kept);
        }
        finally
        {
            DrawingHeap.LetGo(held);
        }

        Check(System.Runtime.GCSettings.LatencyMode != System.Runtime.GCLatencyMode.NoGCRegion, "let go, the collector runs as before");
        var again = DrawingHeap.Hold(binary: false, 100_000);
        DrawingHeap.LetGo(again);
        Check(again, "and the next drawing can hold it");
    }

    // ===================================================================== SHX

    /// <summary>
    /// A unifont of a few glyphs, 9 units to a capital, each trying out one kind of command:
    /// I a vector, O an octant arc, S a subshape, B a bulge arc, '-' a command skipped in
    /// horizontal text, L a scale change, and a space.
    /// </summary>
    private static byte[] CheckFont()
    {
        var shapes = new List<(int Code, byte[] Spec)>
        {
            // 1: pen down, 9 north; pen up, 6 east and 9 south.
            ('I', [1, 0x94, 2, 8, 6, unchecked((byte)-9), 0]),
            // To (6,3), a full circle round (3,3), on to (9,0).
            ('O', [2, 8, 6, 3, 1, 10, 3, 0x00, 2, 8, 3, unchecked((byte)-3), 0]),
            // The I as a subshape, then one more unit.
            ('S', [7, 0, (byte)'I', 2, 8, 1, 0, 0]),
            // A half circle from (0,0) to (0,6), bulging east; on to (5,0).
            ('B', [1, 12, 0, 6, 127, 2, 8, 5, unchecked((byte)-6), 0]),
            // A move only vertical text makes (skipped), then 4 east, pen up, one more.
            ('-', [14, 8, 50, 50, 1, 0x40, 2, 0x10, 0]),
            // Twice the scale: 3 north is 6; back to 1: 2 east.
            ('L', [4, 2, 1, 0x34, 3, 2, 2, 8, 0, unchecked((byte)-6), 0x20, 0]),
            (' ', [2, 8, 6, 0, 0]),
        };
        using var ms = new MemoryStream();
        ms.Write("AutoCAD-86 unifont 1.0\r\n\x1A"u8);
        var writer = new BinaryWriter(ms);
        writer.Write(shapes.Count + 1);
        byte[] info = [.. "CHECK"u8, 0, 9, 3, 0, 0, 0, 0];
        writer.Write((ushort)info.Length);
        writer.Write(info);
        foreach (var (code, spec) in shapes)
        {
            writer.Write((ushort)code);
            writer.Write((ushort)(spec.Length + 1));
            writer.Write((byte)0); // no name
            writer.Write(spec);
        }
        return ms.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ShxShapes()
    {
        var font = ShxFont.Read(CheckFont());
        Check(font is not null, "the font is read");
        Equal(font!.Above, 9.0, "above");
        Equal(font.Below, 3.0, "below");

        (double MinX, double MinY, double MaxX, double MaxY) Box(char ch)
        {
            var g = font.GlyphFor(ch)!;
            var points = g.Strokes.SelectMany(s => s).ToList();
            return (points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
        }

        Equal(font.GlyphFor('I')!.Advance, 6.0, "I's advance");
        Check(Box('I') == (0, 0, 0, 9), $"I: {Box('I')}");

        Equal(font.GlyphFor('O')!.Advance, 9.0, "O's advance");
        var o = Box('O');
        Near(o.MinX, 0, 0.01, "O's left");
        Near(o.MaxX, 6, 0.01, "O's right");
        Near(o.MinY, 0, 0.01, "O's bottom");
        Near(o.MaxY, 6, 0.01, "O's top");
        Equal(font.GlyphFor('O')!.Strokes.Length, 1, "the circle is one stroke");

        Equal(font.GlyphFor('S')!.Advance, 7.0, "a subshape leaves the pen where it ends");
        Check(Box('S') == (0, 0, 0, 9), $"S draws the I: {Box('S')}");

        var b = Box('B');
        Near(b.MaxX, 3, 0.01, "the half circle bulges 3 east");
        Near(b.MaxY, 6, 0.01, "and ends 6 up");
        Equal(font.GlyphFor('B')!.Advance, 5.0, "B's advance");

        Equal(font.GlyphFor('-')!.Advance, 5.0, "the vertical-only move is skipped");
        Check(Box('-') == (0, 0, 4, 0), $"-: {Box('-')}");

        Check(Box('L') == (0, 0, 0, 6), $"L at twice the scale: {Box('L')}");
        Equal(font.GlyphFor('L')!.Advance, 2.0, "L back at its own scale");

        Equal(font.GlyphFor(' ')!.Advance, 6.0, "a space");
        Check(font.GlyphFor('Q') is null, "a glyph the font lacks");
        Check(ShxFont.Read("AutoCAD-86 bigfont 1.0\r\n\x1A\0\0\0\0"u8.ToArray()) is null, "a big font is not read as one");
        Check(ShxFont.Read(new byte[10]) is null, "nor is nothing");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ShxText()
    {
        var folder = Path.Combine(Temp, "shx");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "checkfont.shx"), CheckFont());

        var doc = new CadDocument();
        var style = new TextStyle("CHECK") { Filename = "checkfont.shx" };
        var missing = new TextStyle("GONE") { Filename = "no-such-font.shx" };
        doc.TextStyles.Add(style);
        doc.TextStyles.Add(missing);
        var model = doc.ModelSpace;
        // Height 9 on a font of 9 units to a capital: font units are drawing units.
        model.Entities.Add(new TextEntity { Value = "IOI SB", Height = 9, Style = style, InsertPoint = new XYZ(0, 0, 0) });
        // Right-aligned on x = 200 by the font's widths (21 for IOI), not Arial's.
        model.Entities.Add(new TextEntity
        {
            Value = "IOI", Height = 9, Style = style, HorizontalAlignment = TextHorizontalAlignment.Right,
            InsertPoint = new XYZ(200, -40, 0), AlignmentPoint = new XYZ(200, -40, 0),
        });
        model.Entities.Add(new TextEntity { Value = "Lost font", Height = 9, Style = missing, InsertPoint = new XYZ(0, -80, 0) });
        model.Entities.Add(new MText { Value = @"Arial {\Fcheckfont.shx;IOI}", Height = 9, InsertPoint = new XYZ(0, -100, 0) });
        // A line from 0 to 200 in twenty pieces: enough things for model space to be cropped to them exactly.
        for (var i = 0; i < 20; i++) model.Entities.Add(new Line(new XYZ(i * 10, -130, 0), new XYZ((i + 1) * 10, -130, 0)));
        var file = Path.Combine(folder, "shx.dxf");
        using (var stream = File.Create(file)) DxfWriter.Write(stream, doc, false);

        var drawing = DrawingConverter.Convert(File.ReadAllBytes(file), "shx", folder);
        Equal(drawing.Fonts["checkfont.shx"], Path.Combine(folder, "checkfont.shx"), "the font beside the drawing");
        Check(drawing.Fonts["no-such-font.shx"] is null, "a font not found is reported");

        var pdf = Open(file);
        try
        {
            var text = Await(pdf.GetTextAsync(0, 0, 0, -1));
            Check(text.Contains("IOI SB", StringComparison.Ordinal), $"the SHX text can be copied: {text}");
            Check(text.Contains("Lost font", StringComparison.Ordinal), $"text in a font not found is still drawn: {text}");

            // Model space runs 0..200 (the line) over 96 % of the page's width: a search's boxes in drawing units.
            static double X(float fraction) => (fraction - 0.02) / 0.96 * 200;
            // Each invisible character is Arial's, stretched to its glyph's advance: Arial's I (0.278 em
            // wide) starts 0.094 em right of its origin, its O (0.778) 0.048 em - stretched along.
            const double em = 9 / 0.716;
            var iStart = 0.094 * em * (6 / (0.278 * em));
            var oStart = 0.048 * em * (9 / (0.778 * em));

            // The first O begins 6 units in, after the I.
            var o = Await(pdf.SearchPageAsync(0, "O", true, false)).Select(m => X(m.Rects[0].X0)).Order().First();
            Near(o, 6 + oStart, 0.5, "the O over its glyph");

            // Right-aligned by the font's widths: IOI is 21 wide, so it starts at 179 (by Arial's, at 183).
            var right = Await(pdf.SearchPageAsync(0, "IOI", true, false)).Select(m => X(m.Rects[0].X0)).Max();
            Near(right, 179 + iStart, 0.5, "right-aligned SHX text starts where its glyphs do");

            // MText switching font with \F: Arial, then IOI in the SHX font.
            Check(Await(pdf.SearchPageAsync(0, "Arial IOI", true, false)).Count == 1, "MText in two fonts reads as one");
        }
        finally
        {
            Await(pdf.CloseAsync());
        }
    }

    private static void PdfLeavesReaderUnloaded()
    {
        static bool Loaded() => AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "EasyPDF.Cad" or "ACadSharp" or "Microsoft.Web.WebView2.Core" or "Microsoft.Web.WebView2.Wpf");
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

        // A note just below the square (one thing in a hundred, apart from the rest) stays on the page.
        pieces.Add(Box(0, -20, 60, -12));
        box = DrawingConverter.Extents(pieces, All(pieces));
        Check(box.MinY == -20 && box.MaxX == 95 && box.MaxY == 95, $"the note below: {box.MinX},{box.MinY}..{box.MaxX},{box.MaxY}");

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
