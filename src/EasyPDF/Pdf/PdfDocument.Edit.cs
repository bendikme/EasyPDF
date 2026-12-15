using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using EasyPDF.Interop;
using EasyPDF.Resources;

namespace EasyPDF.Pdf;

internal enum EditTool { Pen, Highlight, Text, Type, Select, Line, Box, Oval, Path, Style }

/// <summary>Coordinates in displayed page points, before viewer zoom and rotation.</summary>
internal sealed record PageEdit(int Page, EditTool Tool, Point[] Points, string? Text = null, PathGeometry? Letters = null,
    int ObjectIndex = -1, Color? Ink = null, double Weight = 2)
{
    internal bool IsContent => Tool is not (EditTool.Pen or EditTool.Highlight or EditTool.Text);
    public const double StrokeWidth = 2;
    public const double FontSize = 14;

    public static PageEdit Note(int page, Point origin, string text, PageSize size)
    {
        var line = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), FontSize, Brushes.Black, 1) { MaxTextWidth = Math.Max(1, size.Width - 4) };
        origin.X = Math.Clamp(origin.X, 0, Math.Max(0, size.Width - line.Width - 2));
        origin.Y = Math.Clamp(origin.Y, 0, Math.Max(0, size.Height - line.Height - 2));
        // One outline for both the preview and the PDF appearance, including fallback glyphs.
        var letters = line.BuildGeometry(origin).GetFlattenedPathGeometry(0.04, ToleranceType.Absolute);
        letters.Freeze();
        return new PageEdit(page, EditTool.Text, [origin], text, letters);
    }
}

public sealed unsafe partial class PdfDocument
{
    internal bool CanAnnotate { get; private set; }
    internal bool CanModify { get; private set; }

    // Never change the cached pages or the document used by the renderer. Only publish a
    // completed copy, and never remove the security settings of a protected file.
    internal Task SaveEditsAsync(string destination, PageEdit[] edits) => _engine.Run(JobPriority.Interactive, () =>
    {
        if (edits.Any(e => e.IsContent ? !CanModify : !CanAnnotate)) throw new IOException(Strings.Edit_Protected);
        var path = Path.GetFullPath(destination);
        if (string.Equals(path, FilePath, StringComparison.OrdinalIgnoreCase)) throw new IOException(Strings.Edit_Original);
        if (_closed || _source is not { } source || source.ReadFailed || ChangedSinceOpened())
            throw new IOException(Strings.Edit_Changed);

        var copy = LoadNative(source, FilePath, _password);
        if (copy == 0) throw new IOException(Strings.Edit_Failed);
        try
        {
            ApplyEdits(copy, edits);
            var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            try
            {
                using (file) WritePdf(copy, file);
                if (source.ReadFailed || ChangedSinceOpened()) throw new IOException(Strings.Edit_Changed);
                VerifyCopy(temp);
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
        finally
        {
            Pdfium.FPDF_CloseDocument(copy);
        }
    });

    // Stream instead of keeping the entire output in memory. No managed exception may
    // escape a native callback, and any failed write must prevent publishing the file.
    private sealed class Output(FileStream file)
    {
        public FileStream File { get; } = file;
        public Exception? Failure;
    }

    private static void WritePdf(nint document, FileStream file)
    {
        var output = new Output(file);
        var handle = GCHandle.Alloc(output);
        try
        {
            var writer = new Pdfium.FileWrite { Version = 1, Context = GCHandle.ToIntPtr(handle), WriteBlock = &WriteBlock };
            var ok = Pdfium.FPDF_SaveAsCopy(document, &writer, Pdfium.SaveNoIncremental);
            if (output.Failure is { } failure) throw new IOException(failure.Message, failure);
            if (ok == 0) throw new IOException(Strings.Edit_Failed);
        }
        finally { handle.Free(); }
    }

    [UnmanagedCallersOnly]
    private static int WriteBlock(Pdfium.FileWrite* writer, void* data, uint size)
    {
        Output? output = null;
        try
        {
            output = (Output?)GCHandle.FromIntPtr(writer->Context).Target;
            if (output is null || output.Failure is not null) return 0;
            output.File.Write(new ReadOnlySpan<byte>(data, checked((int)size)));
            return 1;
        }
        catch (Exception ex)
        {
            if (output is not null) output.Failure = ex;
            return 0;
        }
    }

    private void VerifyCopy(string path)
    {
        using var source = FileSource.Open(path);
        var saved = LoadNative(source, path, _password);
        if (saved == 0) throw new IOException(Strings.Edit_Failed);
        try
        {
            if (Pdfium.FPDF_GetPageCount(saved) != PageCount ||
                (Pdfium.FPDF_GetSecurityHandlerRevision(saved) >= 0) != Metadata.IsEncrypted)
                throw new IOException(Strings.Edit_Failed);
        }
        finally { Pdfium.FPDF_CloseDocument(saved); }
    }

    internal Task ApplyPrintEditsAsync(PageEdit[] edits) => _engine.Run(JobPriority.Interactive, () =>
    {
        // This document belongs to a single print job. Reopening would lose its annotations.
        _recycleGrowth = long.MaxValue;
        ApplyEdits(_doc, edits);
    });

    private void ApplyEdits(nint doc, PageEdit[] edits)
    {
        using var fonts = new EditFonts(doc);
        foreach (var group in edits.GroupBy(edit => edit.Page))
        {
            var page = Pdfium.FPDF_LoadPage(doc, group.Key);
            if (page == 0) throw new IOException(Strings.Edit_Failed);
            try
            {
                var size = PageSizes[group.Key];
                if (group.Any(e => e.IsContent))
                {
                    foreach (var edit in group.Where(e => e.IsContent)) ApplyContent(doc, page, size, edit, fonts);
                    RequireEdit(Pdfium.FPDFPage_GenerateContent(page));
                }
                foreach (var edit in group.Where(e => !e.IsContent)) AddAnnotation(page, size, edit);
            }
            finally
            {
                Pdfium.FPDF_ClosePage(page);
            }
        }
    }

    private static void AddAnnotation(nint page, PageSize size, PageEdit edit)
    {
        static void Require(int result)
        {
            if (result == 0) throw new IOException(Strings.Edit_Failed);
        }

        // PDFium accounts for the crop box, page origin and intrinsic /Rotate.
        Point Map(Point p)
        {
            double x, y;
            Require(Pdfium.FPDF_DeviceToPage(page, 0, 0, FractionScale, FractionScale, 0,
                (int)Math.Round(p.X / size.Width * FractionScale), (int)Math.Round(p.Y / size.Height * FractionScale), &x, &y));
            return new Point(x, y);
        }

        var subtype = edit.Tool switch
        {
            EditTool.Pen => Pdfium.AnnotInk,
            EditTool.Highlight => Pdfium.AnnotHighlight,
            _ => Pdfium.AnnotFreeText,
        };
        var annot = Pdfium.FPDFPage_CreateAnnot(page, subtype);
        if (annot == 0) throw new IOException(Strings.Edit_Failed);
        try
        {
            Require(Pdfium.FPDFAnnot_SetFlags(annot, Pdfium.AnnotPrint));
            var bounds = edit.Letters?.Bounds ?? Rect.Empty;
            foreach (var point in edit.Points) bounds.Union(point);
            if (edit.Tool != EditTool.Highlight) bounds.Inflate(2, 2);
            var box = new Rect(Map(bounds.TopLeft), Map(bounds.BottomRight));
            var rect = new Pdfium.RectF { Left = (float)box.Left, Right = (float)box.Right, Top = (float)box.Bottom, Bottom = (float)box.Top };
            Require(Pdfium.FPDFAnnot_SetRect(annot, &rect));

            if (edit.Tool == EditTool.Highlight)
            {
                var quad = new Pdfium.QuadPointsF
                {
                    X1 = rect.Left, Y1 = rect.Top, X2 = rect.Right, Y2 = rect.Top,
                    X3 = rect.Left, Y3 = rect.Bottom, X4 = rect.Right, Y4 = rect.Bottom,
                };
                Require(Pdfium.FPDFAnnot_AppendAttachmentPoints(annot, &quad));
                Require(Pdfium.FPDFAnnot_SetColor(annot, 0, 255, 220, 0, 105));
            }
            else if (edit.Tool == EditTool.Pen)
            {
                var stroke = new float[edit.Points.Length * 2];
                for (var i = 0; i < edit.Points.Length; i++)
                {
                    var p = Map(edit.Points[i]);
                    stroke[2 * i] = (float)p.X;
                    stroke[2 * i + 1] = (float)p.Y;
                }
                fixed (float* data = stroke)
                    if (Pdfium.FPDFAnnot_AddInkStroke(annot, data, (nuint)edit.Points.Length) < 0)
                        throw new IOException(Strings.Edit_Failed);
                Require(Pdfium.FPDFAnnot_SetColor(annot, 0, 210, 35, 48, 255));
                Require(Pdfium.FPDFAnnot_SetBorder(annot, 0, 0, (float)PageEdit.StrokeWidth));
            }
            else
            {
                fixed (byte* key = "Contents"u8)
                fixed (char* value = edit.Text)
                    Require(Pdfium.FPDFAnnot_SetStringValue(annot, key, value));
                fixed (byte* key = "DA"u8)
                fixed (char* value = "/Helv 14 Tf 0 g")
                    Require(Pdfium.FPDFAnnot_SetStringValue(annot, key, value));

                var stream = new StringBuilder("0 g ");
                void Vertex(Point p, string op)
                {
                    var q = Map(p);
                    stream.Append(CultureInfo.InvariantCulture, $"{q.X:0.###} {q.Y:0.###} {op} ");
                }
                foreach (var figure in edit.Letters!.Figures)
                {
                    Vertex(figure.StartPoint, "m");
                    foreach (var segment in figure.Segments)
                    {
                        if (segment is LineSegment line) Vertex(line.Point, "l");
                        if (segment is PolyLineSegment lines)
                            foreach (var point in lines.Points) Vertex(point, "l");
                    }
                    stream.Append("h ");
                }
                stream.Append(edit.Letters.FillRule == FillRule.EvenOdd ? "f*" : "f");
                fixed (char* appearance = stream.ToString()) Require(Pdfium.FPDFAnnot_SetAP(annot, 0, appearance));
            }
        }
        finally
        {
            Pdfium.FPDFPage_CloseAnnot(annot);
        }
    }
}
