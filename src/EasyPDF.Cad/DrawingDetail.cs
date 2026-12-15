using System.Text;

namespace EasyPDF.Cad;

/// <summary>A small, render-only PDF for a zoomed region. The original PDF remains
/// authoritative for text, search, printing and export. No CAD entities are retained.</summary>
internal sealed class DrawingDetail
{
    internal readonly record struct Part(Bounds Box, int Start, int End, int Style, int Geometry, int Child);
    private readonly Dictionary<string, Form> _forms = [];
    private readonly List<(string Name, Affine Place, double Width, double Height, byte[] Stream)> _pages = [];
    private byte[] _bytes = [];

    internal void AddForm(string name, int number, int offset, Bounds box, Content content) =>
        _forms.Add(name, new Form(number, offset, box, content.MaxLineWidth, content.Parts, content.Children));

    internal void AddPage(string name, Affine place, double width, double height, byte[] stream) =>
        _pages.Add((name, place, width, height, stream));

    internal void Bind(byte[] bytes) => _bytes = bytes;

    private sealed class Form(int number, int offset, Bounds box, double width, List<Part> parts, List<(string Name, Affine Place)> children)
    {
        public readonly int Number = number;
        public Bounds Box => box;

        // A coarse grid with one entry per subpath. Spanning parts go into the
        // overflow cell. Built on first detail view, only for large streams.
        private const int Side = 64;
        private List<int>?[]? _cells;
        private int X(double x) => Math.Clamp((int)((x - box.MinX) / box.Width * Side), 0, Side - 1);
        private int Y(double y) => Math.Clamp((int)((y - box.MinY) / box.Height * Side), 0, Side - 1);

        private void Index()
        {
            _cells = new List<int>?[Side * Side + 1];
            for (var k = 0; k < parts.Count; k++)
            {
                var b = parts[k].Box;
                var x = X(b.MinX);
                var y = Y(b.MinY);
                var slot = x == X(b.MaxX) && y == Y(b.MaxY) ? y * Side + x : Side * Side;
                (_cells[slot] ??= []).Add(k);
            }
        }

        public void Copy(byte[] bytes, Bounds area, MemoryStream output, Action<string, Affine> visit)
        {
            // Leave room for joins, coordinate rounding, and a pixel of antialiasing.
            var pad = width * 10 + Math.Max(area.Width, area.Height) * 0.02 + 0.001;
            var left = area.MinX - pad;
            var right = area.MaxX + pad;
            var bottom = area.MinY - pad;
            var top = area.MaxY + pad;
            int stroke = -1;

            void Emit(int i)
            {
                var p = parts[i];
                if (p.Box.MinX > right || p.Box.MaxX < left || p.Box.MinY > top || p.Box.MaxY < bottom) return;
                if (stroke != p.Style)
                {
                    if (stroke >= 0) output.Write("S\n"u8);
                    stroke = p.Style;
                    if (stroke >= 0) output.Write(bytes, offset + stroke, p.Geometry - stroke);
                }
                output.Write(bytes, offset + p.Start, p.End - p.Start);
                if (p.Child >= 0)
                {
                    var child = children[p.Child];
                    visit(child.Name, child.Place);
                }
            }

            if (parts.Count < 2048 || (right - left >= box.Width && top - bottom >= box.Height))
            {
                for (var i = 0; i < parts.Count; i++) Emit(i);
            }
            else
            {
                if (_cells is null) Index();
                var candidates = new List<int>();
                if (_cells![^1] is { } wide)
                {
                    foreach (var i in wide)
                    {
                        var b = parts[i].Box;
                        if (b.MinX <= right && b.MaxX >= left && b.MinY <= top && b.MaxY >= bottom) candidates.Add(i);
                    }
                }
                for (var y = Y(bottom); y <= Y(top); y++)
                for (var x = X(left); x <= X(right); x++)
                    if (_cells[y * Side + x] is { } cell) candidates.AddRange(cell);
                candidates.Sort();
                foreach (var i in candidates) Emit(i);
            }
            if (stroke >= 0) output.Write("S\n"u8);
        }
    }

    // Fractions of the displayed, unrotated sheet, origin at the top left.
    public byte[] Build(int index, double left, double top, double right, double bottom)
    {
        var sheet = _pages[index];
        var pdf = new PdfFile();
        var root = pdf.Reserve();
        var pages = pdf.Reserve();
        var resources = pdf.Reserve();
        var font = pdf.Reserve();
        var descriptor = pdf.Reserve();
        var info = pdf.Reserve();
        var page = pdf.Reserve();
        var content = pdf.Reserve();
        pdf.Object(root, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.Object(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.Object(info, "<< >>");
        pdf.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {PdfFile.Num(sheet.Width)} {PdfFile.Num(sheet.Height)}] /Resources {resources} 0 R /Contents {content} 0 R >>");
        pdf.Stream(content, "", sheet.Stream);
        var names = new StringBuilder();
        var pending = new PriorityQueue<string, int>();
        var windows = new Dictionary<string, Bounds>();

        // Child forms were written before their parents. Visiting in reverse order
        // lets every placement contribute to the child's window before it is cut.
        void Include(string name, Affine matrix, Bounds window)
        {
            if (!windows.TryGetValue(name, out var needed))
            {
                needed = Bounds.Empty;
                pending.Enqueue(name, -_forms[name].Number);
            }
            needed.Add(window, matrix.Inverse());
            if (!needed.IsFinite) throw new InvalidDataException();
            windows[name] = needed;
        }

        Include(sheet.Name, sheet.Place, new Bounds
        {
            MinX = left * sheet.Width, MaxX = right * sheet.Width,
            MinY = (1 - bottom) * sheet.Height, MaxY = (1 - top) * sheet.Height,
        });
        using var stream = new MemoryStream();
        while (pending.TryDequeue(out var name, out _))
        {
            var form = _forms[name];
            var area = windows[name];
            stream.SetLength(0);
            form.Copy(_bytes, area, stream, (child, place) => Include(child, place, area));
            var id = pdf.Reserve();
            var b = form.Box;
            pdf.Stream(id, $"/Type /XObject /Subtype /Form /BBox [{PdfFile.Num(b.MinX)} {PdfFile.Num(b.MinY)} {PdfFile.Num(b.MaxX)} {PdfFile.Num(b.MaxY)}] /Resources {resources} 0 R",
                stream.GetBuffer().AsSpan(0, (int)stream.Length));
            names.Append($"/{name} {id} 0 R ");
        }
        DrawingConverter.WriteResources(pdf, resources, font, descriptor, names);
        return pdf.Finish(root, info);
    }
}
