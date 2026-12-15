using System.IO;
using System.Resources;
using System.Windows;
using System.Windows.Media;
using EasyPDF.Interop;
using EasyPDF.Resources;

namespace EasyPDF.Pdf;

// Only managed values cross to the UI. Indices refer to the page after replaying
// the preceding edits in order, even if the native page was evicted and reloaded.
internal sealed record PageObject(int Page, int Index, Rect Bounds, string? Text, double Em, Color Color,
    Geometry? Path, double Thickness = 0);

public sealed unsafe partial class PdfDocument
{
    private Dictionary<int, PageEdit[]>? _previewEdits;
    private EditFonts? _editFonts;

    internal Task PreviewAsync(int index, PageEdit[] changes) => _engine.Run(JobPriority.Interactive, () =>
    {
        if (_closed) return;
        if (!CanModify) throw new IOException(Strings.Edit_Protected);
        var previous = _previewEdits?.GetValueOrDefault(index);
        var cached = _pages.Find(p => p.Index == index);
        void Drop()
        {
            if (cached is null) return;
            _pages.Remove(cached);
            ClosePageEntry(cached);
        }
        void Remember(PageEdit[]? sequence)
        {
            if (sequence is { Length: > 0 }) (_previewEdits ??= [])[index] = sequence;
            else _previewEdits?.Remove(index);
        }

        // Never regenerate PDF streams while editing. Mutate only a parsed page.
        // Undo reloads just this page, then reapplies the retained operations.
        var append = cached != null && changes.Length == (previous?.Length ?? 0) + 1 &&
            (previous is null || ReferenceEquals(previous[^1], changes[^2]));
        Remember(changes);
        try
        {
            if (append)
            {
                if (cached!.Text != 0) Pdfium.FPDFText_ClosePage(cached.Text);
                cached.Text = 0;
                ApplyContent(_doc, cached.Page, PageSizes[index], changes[^1], _editFonts ??= new EditFonts(_doc));
            }
            else
            {
                Drop();
                if (GetPage(index, true) is null) throw new IOException(Strings.Edit_ObjectFailed);
            }
        }
        catch
        {
            if (append) Drop();
            Remember(previous);
            throw;
        }
    });

    internal Task<PageObject?> PickAsync(int index, Point point, double slack, bool textOnly) =>
        _engine.Run(JobPriority.Interactive, () => Pick(index, point, slack, textOnly));

    private PageObject? Pick(int index, Point point, double slack, bool textOnly)
    {
        if (!CanModify || GetPage(index, true) is not { } entry) return null;
        EnsureMatrix(entry);
        var size = PageSizes[index];
        Point Display(double x, double y)
        {
            var (u, v) = ToFraction(entry, x, y);
            return new Point(u * size.Width, v * size.Height);
        }
        for (var i = Pdfium.FPDFPage_CountObjects(entry.Page) - 1; i >= 0; i--)
        {
            var obj = Pdfium.FPDFPage_GetObject(entry.Page, i);
            var type = Pdfium.FPDFPageObj_GetType(obj);
            if (type != Pdfium.ObjectText && (textOnly || type != Pdfium.ObjectPath)) continue;
            float l, b, r, t;
            if (Pdfium.FPDFPageObj_GetBounds(obj, &l, &b, &r, &t) == 0 ||
                !float.IsFinite(l + b + r + t)) continue;
            var bounds = new Rect(Display(l, b), Display(r, t));
            if (!Rect.Inflate(bounds, slack, slack).Contains(point)) continue;
            Pdfium.Matrix matrix;
            if (Pdfium.FPDFPageObj_GetMatrix(obj, &matrix) == 0) continue;
            var m = matrix;
            var scale = Math.Sqrt((double)m.C * m.C + (double)m.D * m.D);
            if (type == Pdfium.ObjectText)
            {
                float fontSize;
                if (Pdfium.FPDFTextObj_GetTextRenderMode(obj) is < 0 or >= 3 ||
                    Pdfium.FPDFTextObj_GetFontSize(obj, &fontSize) == 0) continue;
                var value = ReadRun(obj, TextOf(entry));
                if (string.IsNullOrWhiteSpace(value)) continue;
                return new PageObject(index, i, bounds, value, fontSize * scale, ObjectColor(obj), null);
            }
            // A path's bounds can cover the entire sheet. Only hit painted pixels.
            int fill, stroke;
            if (Pdfium.FPDFPath_GetDrawMode(obj, &fill, &stroke) == 0) continue;
            var count = Pdfium.FPDFPath_CountSegments(obj);
            if (count is < 2 or > 200000) continue;
            var shape = new StreamGeometry { FillRule = fill == 2 ? FillRule.Nonzero : FillRule.EvenOdd };
            using (var ctx = shape.Open())
            {
                Point Read(nint segment)
                {
                    float x, y;
                    RequireEdit(Pdfium.FPDFPathSegment_GetPoint(segment, &x, &y));
                    return Display(m.A * x + m.C * y + m.E, m.B * x + m.D * y + m.F);
                }
                Point start = default;
                for (var k = 0; k < count; k++)
                {
                    var segment = Pdfium.FPDFPath_GetPathSegment(obj, k);
                    var p = Read(segment);
                    var kind = Pdfium.FPDFPathSegment_GetType(segment);
                    if (kind == 2 || k == 0) ctx.BeginFigure(start = p, fill != 0, false);
                    else if (kind == 1 && k + 2 < count)
                    {
                        var second = Read(Pdfium.FPDFPath_GetPathSegment(obj, ++k));
                        segment = Pdfium.FPDFPath_GetPathSegment(obj, ++k);
                        ctx.BezierTo(p, second, Read(segment), true, false);
                    }
                    else ctx.LineTo(p, true, false);
                    if (Pdfium.FPDFPathSegment_GetClose(segment) != 0) ctx.LineTo(start, true, false);
                }
            }
            shape.Freeze();
            float width = 0;
            Pdfium.FPDFPageObj_GetStrokeWidth(obj, &width);
            if ((fill != 0 && shape.FillContains(point)) ||
                (stroke != 0 && shape.StrokeContains(new Pen(Brushes.Black, width * scale + slack * 2), point)))
                return new PageObject(index, i, bounds, null, 0, ObjectColor(obj, stroke != 0), shape,
                    stroke == 0 ? 0 : width * scale);
        }
        return null;
    }

    private static Color ObjectColor(nint obj, bool stroke = false)
    {
        uint r, g, b, a;
        var ok = stroke ? Pdfium.FPDFPageObj_GetStrokeColor(obj, &r, &g, &b, &a)
            : Pdfium.FPDFPageObj_GetFillColor(obj, &r, &g, &b, &a);
        return ok != 0
            ? Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b) : Colors.Black;
    }

    private static string ReadRun(nint obj, nint text)
    {
        var length = Pdfium.FPDFTextObj_GetText(obj, text, null, 0);
        if (length is <= 2 or > 1048576) return "";
        var value = new char[length / 2];
        fixed (char* chars = value)
            if (Pdfium.FPDFTextObj_GetText(obj, text, chars, length) != length) return "";
        return new string(value, 0, value.Length - 1);
    }

    private static void RequireEdit(int result)
    {
        if (result == 0) throw new IOException(Strings.Edit_ObjectFailed);
    }

    private static Point NativePoint(nint page, PageSize size, Point p)
    {
        double x, y;
        RequireEdit(Pdfium.FPDF_DeviceToPage(page, 0, 0, FractionScale, FractionScale, 0,
            (int)Math.Round(p.X / size.Width * FractionScale), (int)Math.Round(p.Y / size.Height * FractionScale), &x, &y));
        return new Point(x, y);
    }

    private static void ApplyContent(nint doc, nint page, PageSize size, PageEdit edit, EditFonts fonts)
    {
        var obj = edit.ObjectIndex < 0 ? 0 : Pdfium.FPDFPage_GetObject(page, edit.ObjectIndex);
        if (edit.ObjectIndex >= 0 && obj == 0) throw new IOException(Strings.Edit_ObjectFailed);
        var points = edit.Points;
        if (edit.Tool == EditTool.Select)
        {
            if (points.Length == 0) { RemoveObject(page, obj); return; }
            var from = new Rect(NativePoint(page, size, points[0]), NativePoint(page, size, points[1]));
            var to = new Rect(NativePoint(page, size, points[2]), NativePoint(page, size, points[3]));
            var sx = from.Width > 0 ? to.Width / from.Width : 1;
            var sy = from.Height > 0 ? to.Height / from.Height : 1;
            var transform = new Pdfium.Matrix { A = (float)sx, D = (float)sy,
                E = (float)(to.X - from.X * sx), F = (float)(to.Y - from.Y * sy) };
            RequireEdit(Pdfium.FPDFPageObj_TransformF(obj, &transform));
        }
        else if (edit.Tool == EditTool.Style)
        {
            var text = Pdfium.FPDFPageObj_GetType(obj) == Pdfium.ObjectText;
            int fill = 1, stroke = 0;
            if (!text) RequireEdit(Pdfium.FPDFPath_GetDrawMode(obj, &fill, &stroke));
            if (edit.Ink is { } color)
            {
                if (fill != 0) RequireEdit(Pdfium.FPDFPageObj_SetFillColor(obj, color.R, color.G, color.B, color.A));
                if (stroke != 0) RequireEdit(Pdfium.FPDFPageObj_SetStrokeColor(obj, color.R, color.G, color.B, color.A));
            }
            else
            {
                Pdfium.Matrix matrix;
                RequireEdit(Pdfium.FPDFPageObj_GetMatrix(obj, &matrix));
                var scale = Math.Sqrt((double)matrix.C * matrix.C + (double)matrix.D * matrix.D);
                if (scale < 1e-8 || !double.IsFinite(scale)) throw new IOException(Strings.Edit_ObjectFailed);
                var width = (float)(edit.Weight / scale);
                if (text) RequireEdit(Pdfium.FPDFTextObj_SetFontSize(obj, width));
                else
                {
                    RequireEdit(Pdfium.FPDFPageObj_SetStrokeWidth(obj, width));
                    if (stroke == 0) RequireEdit(Pdfium.FPDFPath_SetDrawMode(obj, fill, 1));
                }
            }
        }
        else if (edit.Tool == EditTool.Type) WriteText(doc, page, size, edit, obj, fonts);
        else DrawVector(page, size, edit);
    }

    private static void RemoveObject(nint page, nint obj)
    {
        RequireEdit(Pdfium.FPDFPage_RemoveObject(page, obj));
        Pdfium.FPDFPageObj_Destroy(obj);
    }

    private sealed class EditFonts(nint document) : IDisposable
    {
        private nint _font;
        public nint Get()
        {
            if (_font != 0) return _font;
            var assets = new ResourceManager("EasyPDF.g", typeof(PdfDocument).Assembly);
            using var data = assets.GetStream("assets/fonts/roboto-regular.ttf") ?? throw new IOException(Strings.Edit_ObjectFailed);
            _font = Pdfium.FPDFText_LoadFont(document, data.PositionPointer, checked((uint)data.Length), 2, 1);
            if (_font == 0) throw new IOException(Strings.Edit_ObjectFailed);
            return _font;
        }

        public void Dispose()
        {
            if (_font != 0) Pdfium.FPDFFont_Close(_font);
        }
    }

    private static bool SetRun(nint page, nint obj, string value)
    {
        fixed (char* chars = value)
            if (Pdfium.FPDFText_SetText(obj, chars) == 0) return false;
        var text = Pdfium.FPDFText_LoadPage(page);
        if (text == 0) return false;
        try { return ReadRun(obj, text) == value; }
        finally { Pdfium.FPDFText_ClosePage(text); }
    }

    private static void WriteText(nint doc, nint page, PageSize size, PageEdit edit, nint original, EditFonts fonts)
    {
        var value = edit.Text ?? "";
        if (value.Length == 0) { if (original != 0) RemoveObject(page, original); return; }
        var lines = value.ReplaceLineEndings("\n").Split('\n');
        var color = edit.Ink ?? Colors.Black;
        var index = Pdfium.FPDFPage_CountObjects(page);
        var em = (float)edit.Weight;
        Pdfium.Matrix matrix;
        if (original != 0)
        {
            if (Pdfium.FPDFPageObj_GetType(original) != Pdfium.ObjectText) throw new IOException(Strings.Edit_ObjectFailed);
            // Prefer the exact font, text matrix, colour and stacking position. A subset
            // may silently drop new characters, so check the actual Unicode mapping.
            if (lines.Length == 1 && SetRun(page, original, value)) return;
            RequireEdit(Pdfium.FPDFPageObj_GetMatrix(original, &matrix));
            RequireEdit(Pdfium.FPDFTextObj_GetFontSize(original, &em));
            color = ObjectColor(original);
            index = edit.ObjectIndex;
            RemoveObject(page, original);
        }
        else
        {
            var origin = NativePoint(page, size, edit.Points[0] + new Vector(0, em));
            matrix = (Pdfium.FPDFPage_GetRotation(page) & 3) switch
            {
                1 => new Pdfium.Matrix { B = 1, C = -1 },
                2 => new Pdfium.Matrix { A = -1, D = -1 },
                3 => new Pdfium.Matrix { B = -1, C = 1 },
                _ => new Pdfium.Matrix { A = 1, D = 1 },
            };
            matrix.E = (float)origin.X;
            matrix.F = (float)origin.Y;
        }

        foreach (var line in lines)
        {
            if (line.Length != 0)
            {
                var obj = Pdfium.FPDFPageObj_CreateTextObj(doc, fonts.Get(), em);
                if (obj == 0) throw new IOException(Strings.Edit_ObjectFailed);
                RequireEdit(Pdfium.FPDFPage_InsertObjectAtIndex(page, obj, (nuint)index++));
                RequireEdit(Pdfium.FPDFPageObj_SetFillColor(obj, color.R, color.G, color.B, color.A));
                RequireEdit(Pdfium.FPDFPageObj_SetMatrix(obj, &matrix));
                if (!SetRun(page, obj, line)) throw new IOException(Strings.Edit_Characters);
            }
            matrix.E -= matrix.C * em * 1.2f;
            matrix.F -= matrix.D * em * 1.2f;
        }
    }

    private static void DrawVector(nint page, PageSize size, PageEdit edit)
    {
        var start = NativePoint(page, size, edit.Points[0]);
        var path = Pdfium.FPDFPageObj_CreateNewPath((float)start.X, (float)start.Y);
        if (path == 0) throw new IOException(Strings.Edit_ObjectFailed);
        try
        {
            ConfigurePath(page, size, path, edit);
        }
        catch
        {
            Pdfium.FPDFPageObj_Destroy(path);
            throw;
        }
        RequireEdit(Pdfium.FPDFPage_InsertObjectAtIndex(page, path, (nuint)Pdfium.FPDFPage_CountObjects(page)));
    }

    private static void ConfigurePath(nint page, PageSize size, nint path, PageEdit edit)
    {
        Point Map(Point point) => NativePoint(page, size, point);
        var p = edit.Points;
        var ink = edit.Ink ?? Colors.Black;
        RequireEdit(Pdfium.FPDFPageObj_SetStrokeColor(path, ink.R, ink.G, ink.B, ink.A));
        RequireEdit(Pdfium.FPDFPageObj_SetStrokeWidth(path, (float)edit.Weight));
        RequireEdit(Pdfium.FPDFPageObj_SetLineJoin(path, 1));
        RequireEdit(Pdfium.FPDFPageObj_SetLineCap(path, 1));
        if (edit.Tool == EditTool.Oval)
        {
            for (var i = 1; i < p.Length; i += 3)
            {
                var a = Map(p[i]);
                var b = Map(p[i + 1]);
                var c = Map(p[i + 2]);
                RequireEdit(Pdfium.FPDFPath_BezierTo(path, (float)a.X, (float)a.Y, (float)b.X, (float)b.Y, (float)c.X, (float)c.Y));
            }
        }
        else
        {
            for (var i = 1; i < p.Length; i++)
            {
                var q = Map(p[i]);
                RequireEdit(Pdfium.FPDFPath_LineTo(path, (float)q.X, (float)q.Y));
            }
        }
        if (edit.Tool is EditTool.Box or EditTool.Oval) RequireEdit(Pdfium.FPDFPath_Close(path));
        RequireEdit(Pdfium.FPDFPath_SetDrawMode(path, 0, 1));
    }
}
