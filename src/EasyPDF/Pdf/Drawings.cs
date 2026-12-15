using System.IO;
using System.Runtime;
using System.Runtime.CompilerServices;
using EasyPDF.Cad;
using EasyPDF.Services;

namespace EasyPDF.Pdf;

/// <summary>
/// DWG and DXF drawings, opened by turning them into a PDF in memory that PDFium then reads as it
/// reads any file. Only a file that does not start as a PDF is ever looked at here, and nothing of
/// EasyPDF.Cad or ACadSharp is loaded until one turns out to be a drawing: opening a PDF costs
/// what it always did.
/// </summary>
internal static class Drawings
{
    /// <summary>
    /// Whether a file starting with <paramref name="head"/> could be a drawing, judged without
    /// loading the drawing reader: a PDF never is, and a drawing starts with its version (DWG),
    /// binary DXF's sentinel, or a section or comment (ASCII DXF).
    /// </summary>
    public static bool MayBe(ReadOnlySpan<byte> head) =>
        head.Length >= 6 && !head.StartsWith("%PDF-"u8) &&
        (head.StartsWith("AC"u8) || head.StartsWith("AutoCAD"u8) || head.IndexOf("SECTION"u8) >= 0 || head.IndexOf("999"u8) >= 0);

    /// <summary>
    /// Reads the drawing in <paramref name="file"/> and returns the PDF made of it as the source
    /// to open, the file itself closed. A file that is no drawing after all comes back as it was.
    /// On the thread that opens files, never PDFium's: a large drawing takes seconds.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static (FileSource? Source, OpenResult? Failure) Convert(FileSource file, string path)
    {
        var head = file.ReadHead(256);
        var kind = DrawingConverter.Detect(head);
        if (kind == DrawingKind.None) return (file, null);

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var held = DrawingHeap.Hold(kind == DrawingKind.Dwg || head.AsSpan().StartsWith("AutoCAD Binary DXF"u8), file.Length);
        try
        {
            var data = file.ReadAll();
            if (data is null)
            {
                file.Dispose();
                return (null, new OpenResult(null, OpenFailure.Damaged));
            }

            var drawing = DrawingConverter.Convert(data, Path.GetFileNameWithoutExtension(path), Path.GetDirectoryName(path));
            var source = FileSource.FromMemory(drawing.Pdf, file.Length);
            source.DrawingDetail = drawing.Detail;
            file.Dispose();
            AppLog.Info($"{Path.GetFileName(path)}: AutoCAD {drawing.Version} drawing, {drawing.Pages} pages, {drawing.Pdf.Length >> 10} KiB as PDF, in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms{(held ? " without collecting" : "")}.");
            var missing = drawing.Fonts.Where(f => f.Value is null).Select(f => f.Key).ToList();
            if (missing.Count > 0) AppLog.Info($"{Path.GetFileName(path)}: SHX fonts not found, drawn in another: {string.Join(", ", missing)}.");
            return (source, null);
        }
        catch (DrawingException ex)
        {
            file.Dispose();
            AppLog.Warn($"{path} could not be read as a drawing.", ex);
            return (null, new OpenResult(null, OpenFailure.DrawingUnreadable, ex.Message));
        }
        catch (Exception ex)
        {
            file.Dispose();
            AppLog.Error($"Turning {path} into a PDF failed.", ex);
            return (null, new OpenResult(null, OpenFailure.DrawingUnreadable, ex.Message));
        }
        finally
        {
            DrawingHeap.LetGo(held);
        }
    }
}

/// <summary>
/// The heap while a drawing is read, and after.
/// <para>The reader builds the whole drawing as millions of small objects, all of them alive
/// until the PDF is written: every collection among them only moves them, and that took more time
/// than the reading itself (three of the five seconds a 38 MB DWG needed). So the collector is
/// held off while a drawing is read and written, when the computer has the memory for it: with
/// nothing collected until the drawing is let go, nothing is moved, and what is collected then
/// is nearly all garbage, quickly gone.</para>
/// <para>It costs memory while it lasts: measured on drawings of 10 to 170 MB, 80-100 times a
/// DWG's size in small objects and 25-42 times in large ones, 16 and 5-6 times an ASCII DXF's. A
/// little more than that is set aside, and only when it is well within what is free. A drawing
/// that needs more than was set aside is collected from there on as always.</para>
/// <para>Afterwards the heap - a gigabyte and more for a large drawing - is collected whole and
/// given back at once: not for a viewer to sit on. At once, too, because the first ordinary
/// collection over all that a held conversion leaves took three seconds, where this full one
/// takes a quarter of one. (Doing it while PDFium parses the first page gained nothing: PDFium
/// reads the file through managed code, which a collection stops.)</para>
/// </summary>
internal static class DrawingHeap
{
    /// <summary>1 while the collector is held off for a drawing: one at a time, the process has one collector.</summary>
    private static int _holding;

    /// <summary>Holds the collector off for a drawing of <paramref name="length"/> bytes, if the memory is there. False when it is not held.</summary>
    public static bool Hold(bool binary, long length)
    {
        const long Spare = 64L << 20;
        var large = (length * (binary ? 50 : 8)) + Spare;
        var total = (length * (binary ? 120 : 20)) + Spare + large;
        var (physical, commit) = ProcessMemory.Available();
        if (total > physical / 5 * 3 || total > commit / 5 * 3) return false;
        if (Interlocked.CompareExchange(ref _holding, 1, 0) != 0) return false;

        try
        {
            if (GC.TryStartNoGCRegion(total, large)) return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
        }
        Volatile.Write(ref _holding, 0);
        return false;
    }

    /// <summary>The drawing is done with: the hold ends, if there was one, and its heap is collected and given back.</summary>
    public static void LetGo(bool held)
    {
        if (held)
        {
            try
            {
                // Over already when the drawing needed more than was set aside.
                if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion) GC.EndNoGCRegion();
            }
            catch (InvalidOperationException)
            {
            }
        }

        // Now and then the first collection frees everything and yet gives little of it back to
        // Windows (seen with another thread at work meanwhile); a second one does.
        for (var pass = 0; pass < 2; pass++)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var info = GC.GetGCMemoryInfo();
            if (info.TotalCommittedBytes - info.HeapSizeBytes < 256L << 20) break;
        }
        if (held) Volatile.Write(ref _holding, 0);
    }
}
