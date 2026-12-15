using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EasyPDF.Pdf;

namespace EasyPDF.Viewer;

public sealed partial class PdfView
{
    private readonly List<PageEdit> _edits = [];
    private readonly Stack<PageEdit> _redo = new();
    private PageEdit? _savedThrough;
    private readonly List<Point> _stroke = [];
    private int _editPage;
    internal EditTool? Tool { get; private set; }
    internal event Action? EditsChanged;
    internal Func<string?>? RequestNote { get; set; }
    internal bool CanUndo => _edits.Count > 0;
    internal bool CanRedo => _redo.Count > 0;
    // History only appends or removes the last item. Identity distinguishes a new branch.
    internal bool HasUnsavedEdits => !ReferenceEquals(_savedThrough, _edits.LastOrDefault());
    internal PageEdit[] SnapshotEdits() => _edits.ToArray();

    internal void MarkSaved(PageEdit[] saved)
    {
        _savedThrough = saved.LastOrDefault();
        EditsChanged?.Invoke();
    }

    private void ResetEdits()
    {
        SetTool(null);
        _edits.Clear();
        _redo.Clear();
        _savedThrough = null;
        ContentUpdate = Task.FromResult(true);
        _pendingRun = null;
        EditsChanged?.Invoke();
    }

    private Cursor ToolCursor => Tool switch
    {
        EditTool.Text or EditTool.Type => Cursors.IBeam,
        null or EditTool.Select => Cursors.Arrow,
        _ => Cursors.Cross,
    };

    internal void SetTool(EditTool? tool)
    {
        EndPointerGesture();
        ClearObjectSelection();
        _pendingClick = null;
        SetHover(null);
        Tool = tool;
        IsManipulationEnabled = tool is null;
        if (tool is not null) ClearSelection();
        Cursor = ToolCursor;
        RefreshPointer();
    }

    internal void UndoEdit()
    {
        if (!CanUndo || ApplyingContent) return;
        _redo.Push(_edits[^1]);
        _edits.RemoveAt(_edits.Count - 1);
        RefreshEdits(_redo.Peek());
    }

    internal void RedoEdit()
    {
        if (ApplyingContent || !_redo.TryPop(out var edit)) return;
        _edits.Add(edit);
        RefreshEdits(edit);
    }

    private void CommitEdit(PageEdit edit)
    {
        _redo.Clear();
        _edits.Add(edit);
        RefreshEdits(edit);
    }

    private void RefreshEdits(PageEdit edit)
    {
        ClearObjectSelection();
        if (edit.IsContent) ContentUpdate = UpdateContent(edit);
        RedrawOverlays();
        EditsChanged?.Invoke();
    }

    private bool BeginEdit(Point point, EditTool tool)
    {
        if (_document is not { } document || DocumentPoint(point) is not { Inside: true } hit) return false;
        if (ApplyingContent && tool is not (EditTool.Select or EditTool.Type)) return false;
        var size = document.PageSizes[hit.Page];
        var start = new Point(hit.X * size.Width, hit.Y * size.Height);
        if (tool is EditTool.Type or EditTool.Select && !BeginObjectDrag(hit.Page, start))
        {
            _ = PickObject(document, hit.Page, start, tool);
            return false;
        }
        if (tool == EditTool.Text)
        {
            var text = RequestNote?.Invoke();
            if (!string.IsNullOrWhiteSpace(text) && document == _document)
                CommitEdit(PageEdit.Note(hit.Page, start, text, size));
            return false;
        }
        _gesture = Gesture.Editing;
        _editPage = hit.Page;
        _stroke.Add(start);
        return true;
    }

    private void ExtendEdit(Point point)
    {
        if (DocumentPoint(point) is not { } hit || hit.Page != _editPage) return;
        var size = _document!.PageSizes[hit.Page];
        var next = new Point(hit.X * size.Width, hit.Y * size.Height);
        if (_stroke[^1] == next) return;
        if (Tool is not (EditTool.Pen or EditTool.Path) && _stroke.Count == 2) _stroke[1] = next;
        else _stroke.Add(next);
        if (_visuals.TryGetValue(_editPage, out var visual)) DrawOverlay(visual);
    }

    // A straight swipe across a line should still leave a visible band. Larger
    // drags select the full rectangle, in either direction.
    private Rect HighlightArea(int page, IList<Point> points)
    {
        var area = new Rect(points[0], points[1]);
        var size = _document!.PageSizes[page];
        if (area.Width >= 8 && area.Height < 10) area.Inflate(0, (10 - area.Height) / 2);
        else if (area.Height >= 8 && area.Width < 10) area.Inflate((10 - area.Width) / 2, 0);
        area.Intersect(new Rect(0, 0, size.Width, size.Height));
        return area;
    }

    private void FinishEdit(Point point)
    {
        ExtendEdit(point);
        var points = _stroke.ToArray();
        EndPointerGesture();
        if (points.Length < 2) return;
        if (Tool == EditTool.Highlight)
        {
            var area = HighlightArea(_editPage, points);
            if (area.Width < 1 || area.Height < 1) return;
            points = [area.TopLeft, area.BottomRight];
        }
        if (Tool == EditTool.Select) TransformSelection(points[0], points[1]);
        else if (Tool is EditTool.Line or EditTool.Box or EditTool.Oval or EditTool.Path)
        {
            var box = new Rect(points[0], points[1]);
            if (Tool is EditTool.Box or EditTool.Oval && (box.Width == 0 || box.Height == 0)) return;
            if (Tool == EditTool.Box) points = [box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft];
            if (Tool == EditTool.Oval) points = EllipsePoints(box);
            CommitEdit(new PageEdit(_editPage, Tool.Value, points, Ink: DrawingInk, Weight: DrawingWidth));
        }
        else CommitEdit(new PageEdit(_editPage, Tool!.Value, points));
    }

    private void DrawEdits(DrawingContext dc, PageLayout layout, int page)
    {
        if (_edits.Count == 0 && _stroke.Count == 0 && SelectedObject is null) return;
        var size = _document!.PageSizes[page];
        var width = layout.Width(page);
        var height = layout.Height(page);
        var matrix = new Matrix();
        matrix.Rotate(layout.Rotation * 90);
        var turned = Rect.Transform(new Rect(0, 0, size.Width, size.Height), matrix);
        matrix.Translate(-turned.X, -turned.Y);
        matrix.Scale(width / turned.Width, height / turned.Height);
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
        dc.PushTransform(new MatrixTransform(matrix));
        foreach (var edit in _edits)
        {
            if (edit.Page != page || edit.IsContent) continue;
            if (edit.Letters is { } letters) dc.DrawGeometry(Brushes.Black, null, letters);
            else DrawStroke(dc, edit.Tool, edit.Points);
        }
        if (SelectedObject is { } selected && selected.Page == page) DrawSelection(dc, selected);
        if (_editPage == page && _stroke.Count > 1)
        {
            if (Tool == EditTool.Highlight) dc.DrawRectangle(HighlightFill, null, HighlightArea(page, _stroke));
            else if (Tool == EditTool.Pen) DrawStroke(dc, EditTool.Pen, _stroke);
            else if (Tool != EditTool.Select) DrawVectorPreview(dc);
        }
        dc.Pop();
        dc.Pop();
    }

    private static readonly Brush HighlightFill = Frozen(new SolidColorBrush(Color.FromArgb(105, 255, 220, 0)));

    private static void DrawStroke(DrawingContext dc, EditTool tool, IList<Point> points)
    {
        if (tool == EditTool.Highlight)
        {
            dc.DrawRectangle(HighlightFill, null, new Rect(points[0], points[1]));
            return;
        }
        var path = new StreamGeometry();
        using (var context = path.Open())
        {
            context.BeginFigure(points[0], false, false);
            context.PolyLineTo(points, true, false);
        }
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(210, 35, 48)), PageEdit.StrokeWidth)
        {
            LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round,
        };
        dc.DrawGeometry(null, pen, path);
    }
}
