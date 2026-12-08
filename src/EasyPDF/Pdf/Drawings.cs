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
        if (DrawingConverter.Detect(head) == DrawingKind.None) return (file, null);

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var data = file.ReadAll();
            if (data is null)
            {
                file.Dispose();
                return (null, new OpenResult(null, OpenFailure.Damaged));
            }

            var drawing = DrawingConverter.Convert(data, Path.GetFileNameWithoutExtension(path));
            var source = FileSource.FromMemory(drawing.Pdf, file.Length);
            file.Dispose();
            AppLog.Info($"{Path.GetFileName(path)}: AutoCAD {drawing.Version} drawing, {drawing.Pages} pages, {drawing.Pdf.Length >> 10} KiB as PDF, in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms.");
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
            // Reading a large drawing takes the heap past a gigabyte for a moment; none of it is
            // needed any more, and a viewer should not sit on it.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
