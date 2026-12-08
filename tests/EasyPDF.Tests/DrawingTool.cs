using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using EasyPDF.Cad;
using EasyPDF.Pdf;

/// <summary>
/// --drawing file.dwg [...] [--out folder] [--px 2000]: turns each drawing into a PDF, timing the
/// reading and the writing, saves the PDF, then opens the drawing as the app does and renders
/// every page to a PNG, timing that too. --font-sample out.dxf writes a drawing with a line of
/// text in each of the common SHX fonts installed here, to look at.
/// </summary>
public static class DrawingTool
{
    public static int Run(string[] args)
    {
        if (Value(args, "--font-sample") is { } sample) return FontSample(sample);
        var outDir = Value(args, "--out") ?? Path.Combine(Program.Temp, "drawings");
        var px = int.TryParse(Value(args, "--px"), out var p) ? p : 2000;
        Directory.CreateDirectory(outDir);
        var files = args.Where((a, i) => !a.StartsWith("--", StringComparison.Ordinal) && (i == 0 || !args[i - 1].StartsWith("--", StringComparison.Ordinal))).ToList();

        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            Console.WriteLine($"=== {Path.GetFileName(file)} ({new FileInfo(file).Length / 1e6:0.0} MB)");
            var data = File.ReadAllBytes(file);

            var read = Stopwatch.StartNew();
            _ = DrawingConverter.Read(data, DrawingConverter.Detect(data.AsSpan(0, Math.Min(256, data.Length))));
            Console.WriteLine($"  read alone in {read.ElapsedMilliseconds} ms");
            var sw = Stopwatch.StartNew();
            var profile = new Dictionary<string, (long Count, long Bytes, long Ticks)>();
            DrawingRenderer.Profile = profile;
            var drawing = DrawingConverter.Convert(data, name, Path.GetDirectoryName(Path.GetFullPath(file)));
            foreach (var (font, found) in drawing.Fonts) Console.WriteLine($"    font {font}: {found ?? "not found"}");
            DrawingRenderer.Profile = null;
            foreach (var (type, (count, bytes, ticks)) in profile.OrderByDescending(kv => kv.Value.Ticks).Take(14))
                Console.WriteLine($"    {type,-22} {count,9} drawn {bytes / 1e6,9:0.00} MB {ticks * 1000.0 / Stopwatch.Frequency,9:0} ms");
            Console.WriteLine($"  converted in {sw.ElapsedMilliseconds} ms: {drawing.Pages} pages, AutoCAD {drawing.Version}, PDF {drawing.Pdf.Length / 1e6:0.00} MB");
            var pdfPath = Path.Combine(outDir, name + ".pdf");
            File.WriteAllBytes(pdfPath, drawing.Pdf);
            Console.WriteLine($"  wrote {pdfPath}");
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);

            sw.Restart();
            var opened = Program.Await(PdfDocument.OpenAsync(file), 600_000);
            if (opened.Document is not { } document)
            {
                Console.WriteLine($"  open failed: {opened.Failure} {opened.Detail}");
                continue;
            }
            Console.WriteLine($"  opened as the app opens it in {sw.ElapsedMilliseconds} ms; private memory {Process.GetCurrentProcess().PrivateMemorySize64 >> 20} MiB");

            for (var i = 0; i < document.PageCount; i++)
            {
                var size = document.PageSizes[i];
                var scale = px / Math.Max(size.Width, size.Height);
                var (w, h) = ((int)Math.Round(size.Width * scale), (int)Math.Round(size.Height * scale));
                sw.Restart();
                var bitmap = Program.Await(document.RenderPageAsync(i, w, h, 0, JobPriority.Interactive), 600_000);
                var first = sw.ElapsedMilliseconds;
                sw.Restart();
                _ = Program.Await(document.RenderPageAsync(i, w, h, 0, JobPriority.Interactive), 600_000);
                var second = sw.ElapsedMilliseconds;
                var png = Path.Combine(outDir, $"{name}.p{i + 1}.png");
                if (bitmap is not null) Save(bitmap, png);
                Console.WriteLine($"  page {i + 1}: {size.Width / 72 * 25.4:0} x {size.Height / 72 * 25.4:0} mm, {w}x{h} px rendered in {first} ms (again {second} ms) -> {png}");
            }
            Program.Await(document.CloseAsync());
        }
        return 0;
    }

    private static int FontSample(string path)
    {
        string[] common = ["txt", "simplex", "romans", "romanc", "isocp", "iso", "monotxt", "italic", "complex", "gdt", "gothice", "scripts", "txt1"];
        var fonts = FontResolver.FontFolders().Where(Directory.Exists)
            .SelectMany(f => Directory.EnumerateFiles(f, "*.shx"))
            .DistinctBy(f => Path.GetFileName(f).ToLowerInvariant())
            .Where(f => common.Contains(Path.GetFileNameWithoutExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

        var doc = new ACadSharp.CadDocument();
        var y = 0.0;
        ACadSharp.Tables.TextStyle? first = null;
        foreach (var file in fonts)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var style = new ACadSharp.Tables.TextStyle(name) { Filename = Path.GetFileName(file) };
            doc.TextStyles.Add(style);
            first ??= style;
            doc.ModelSpace.Entities.Add(new ACadSharp.Entities.TextEntity
            {
                Value = $"{name}: ABC xyz 0123 %%c25 45%%d %%p0.1 ÆØÅ æøå (Hg)",
                Height = 5,
                Style = style,
                InsertPoint = new CSMath.XYZ(0, y, 0),
            });
            doc.ModelSpace.Entities.Add(new ACadSharp.Entities.Line(new CSMath.XYZ(0, y, 0), new CSMath.XYZ(200, y, 0)) { Color = new ACadSharp.Color(8) });
            y -= 10;
        }
        doc.ModelSpace.Entities.Add(new ACadSharp.Entities.MText
        {
            Value = @"MText in {\Fromans.shx;romans} and {\Fiso.shx|c0;iso} and {\fArial|b0|i0;Arial}, wrapped in a box fifty wide",
            Height = 4,
            InsertPoint = new CSMath.XYZ(0, y - 5, 0),
            RectangleWidth = 50,
            Style = first ?? doc.TextStyles["Standard"],
        });
        using (var stream = File.Create(path)) ACadSharp.IO.DxfWriter.Write(stream, doc, false);
        Console.WriteLine($"{fonts.Count} fonts: {string.Join(", ", fonts.Select(Path.GetFileName))}");
        return 0;
    }

    private static string? Value(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void Save(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
