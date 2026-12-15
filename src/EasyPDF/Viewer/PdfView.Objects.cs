using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EasyPDF.Pdf;
using EasyPDF.Resources;
using EasyPDF.Services;

namespace EasyPDF.Viewer;

public sealed partial class PdfView
{
    internal PageObject? SelectedObject { get; private set; }
    internal Color DrawingInk { get; set; } = Colors.Black;
    internal double DrawingWidth { get; set; } = 2;
    internal double TextSize { get; set; } = 14;
    internal event Action<PageObject, Point>? EditTextRequested;
    internal event Action<int>? ContentChanged;
    internal event Action<string>? EditProblem;
    internal Task<bool> ContentUpdate { get; private set; } = Task.FromResult(true);
    internal event Action<PageObject, string>? RestoreDraft;
    private PageObject? _pendingRun;
    internal bool ApplyingContent => !ContentUpdate.IsCompleted;
    private int _pickGeneration;
    private int _corner = -1;

    private async Task<bool> UpdateContent(PageEdit edit)
    {
        var doc = _document!;
        var page = edit.Page;
        try
        {
            await doc.PreviewAsync(page, _edits.Where(e => e.Page == page && e.IsContent).ToArray());
            if (_document != doc) return false;
        }
        catch (Exception ex)
        {
            if (_document != doc) return false;
            AppLog.Warn("Updating a page object failed.", ex);
            if (ReferenceEquals(_edits.LastOrDefault(), edit)) _edits.RemoveAt(_edits.Count - 1);
            else if (ReferenceEquals(_redo.FirstOrDefault(), edit)) _edits.Add(_redo.Pop());
            EditsChanged?.Invoke();
            if (_pendingRun != null && edit.Text != null) RestoreDraft?.Invoke(_pendingRun, edit.Text);
            EditProblem?.Invoke(ex.Message);
            return false;
        }
        finally
        {
            if (_document == doc) _pendingRun = null;
        }
        if (_drawingOverview?.Page == page) _drawingOverview = null;
        _tiles.InvalidatePage(page);
        _infoGeneration++;
        _infoLoading.Clear();
        _info.Remove(page);
        _infoStamp.Remove(page);
        ClearSelection();
        UpdateViewport();
        ContentChanged?.Invoke(page);
        return true;
    }

    private double ObjectScale => Math.Max(0.001, (_layout?.Scale ?? 1) / _dpi);

    internal void ClearObjectSelection()
    {
        _pickGeneration++;
        if (SelectedObject is null) return;
        SelectedObject = null;
        RedrawOverlays();
        EditsChanged?.Invoke();
    }

    private async Task PickObject(PdfDocument doc, int page, Point location, EditTool tool)
    {
        ClearObjectSelection();
        var generation = _pickGeneration;
        try
        {
            await ContentUpdate;
            if (generation != _pickGeneration || doc != _document) return;
            var hit = await doc.PickAsync(page, location, 4 / ObjectScale, tool == EditTool.Type);
            if (generation != _pickGeneration || _document != doc || Tool != tool) return;
            if (tool == EditTool.Type)
            {
                hit ??= new PageObject(page, -1, new Rect(location, new Size(0, TextSize)), "", TextSize, DrawingInk, null);
                EditTextRequested?.Invoke(hit, location);
                return;
            }
            SelectedObject = hit;
            if (hit is null) EditProblem?.Invoke(Strings.Edit_NoObject);
            RedrawOverlays();
            EditsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Selecting a page object failed.", ex);
            if (generation == _pickGeneration) EditProblem?.Invoke(Strings.Edit_ObjectFailed);
        }
    }

    internal void ReplaceText(PageObject run, string value)
    {
        if (_document is not { CanModify: true } || value == run.Text || ApplyingContent) return;
        _pendingRun = run;
        CommitEdit(new PageEdit(run.Page, EditTool.Type, [run.Bounds.TopLeft], value,
            ObjectIndex: run.Index, Ink: run.Color, Weight: run.Em));
    }

    internal void StyleSelection(Color? color, double width = 0)
    {
        if (SelectedObject is not { } item || ApplyingContent) return;
        CommitEdit(new PageEdit(item.Page, EditTool.Style, [], ObjectIndex: item.Index, Ink: color, Weight: width));
    }

    internal void DeleteObject()
    {
        if (SelectedObject is not { } item || ApplyingContent) return;
        CommitEdit(new PageEdit(item.Page, EditTool.Select, [], ObjectIndex: item.Index));
    }

    private static Point[] Corners(Rect box) => [box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft];

    private bool BeginObjectDrag(int page, Point start)
    {
        if (SelectedObject is not { } item || item.Page != page) return false;
        var slack = 6 / ObjectScale;
        _corner = Array.FindIndex(Corners(item.Bounds), p => (p - start).Length <= slack);
        return _corner >= 0 || Rect.Inflate(item.Bounds, slack, slack).Contains(start);
    }

    private Rect SelectionBox(Rect bounds, Point start, Point end)
    {
        if (_corner >= 0) return new Rect(Corners(bounds)[(_corner + 2) % 4], end);
        return Rect.Offset(bounds, end - start);
    }

    private void TransformSelection(Point start, Point end)
    {
        if (SelectedObject is not { } item) return;
        var old = item.Bounds;
        var next = SelectionBox(old, start, end);
        if (next == old || (_corner >= 0 && (next.Width <= 0 || next.Height <= 0))) return;
        CommitEdit(new PageEdit(item.Page, EditTool.Select,
            [old.TopLeft, old.BottomRight, next.TopLeft, next.BottomRight], ObjectIndex: item.Index));
    }

    private void DrawSelection(DrawingContext dc, PageObject item)
    {
        var bounds = item.Bounds;
        if (_stroke.Count > 1) bounds = SelectionBox(bounds, _stroke[0], _stroke[1]);
        var unit = 1 / ObjectScale;
        var pen = new Pen(Brushes.DodgerBlue, unit);
        if (item.Path is { } path && item.Bounds.Width > 0 && item.Bounds.Height > 0)
        {
            var m = Matrix.Identity;
            m.Translate(-item.Bounds.X, -item.Bounds.Y);
            m.Scale(bounds.Width / item.Bounds.Width, bounds.Height / item.Bounds.Height);
            m.Translate(bounds.X, bounds.Y);
            dc.PushTransform(new MatrixTransform(m));
            dc.DrawGeometry(null, new Pen(Brushes.DodgerBlue, unit * 2), path);
            dc.Pop();
        }
        dc.DrawRectangle(null, pen, bounds);
        foreach (var p in Corners(bounds)) dc.DrawEllipse(Brushes.White, pen, p, 4 * unit, 4 * unit);
    }

    private void DrawVectorPreview(DrawingContext dc)
    {
        var pen = new Pen(new SolidColorBrush(DrawingInk), DrawingWidth)
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round,
        };
        var bounds = new Rect(_stroke[0], _stroke[^1]);
        if (Tool == EditTool.Box) dc.DrawRectangle(null, pen, bounds);
        else if (Tool == EditTool.Oval) dc.DrawGeometry(null, pen, new EllipseGeometry(bounds));
        else
        {
            var path = new StreamGeometry();
            using (var ctx = path.Open())
            {
                ctx.BeginFigure(_stroke[0], false, false);
                ctx.PolyLineTo(_stroke, true, false);
            }
            dc.DrawGeometry(null, pen, path);
        }
    }

    private static Point[] EllipsePoints(Rect b)
    {
        const double k = 0.5522847498307936;
        var x = b.X + b.Width / 2;
        var y = b.Y + b.Height / 2;
        var a = k * b.Width / 2;
        var d = k * b.Height / 2;
        return [new(x,b.Top), new(x+a,b.Top), new(b.Right,y-d), new(b.Right,y),
            new(b.Right,y+d), new(x+a,b.Bottom), new(x,b.Bottom),
            new(x-a,b.Bottom), new(b.Left,y+d), new(b.Left,y),
            new(b.Left,y-d), new(x-a,b.Top), new(x,b.Top)];
    }
}
