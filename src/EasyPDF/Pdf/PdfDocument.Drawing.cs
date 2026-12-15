using System.Windows;
using EasyPDF.Interop;
using EasyPDF.Services;
using EasyPDF.Viewer;

namespace EasyPDF.Pdf;

public sealed unsafe partial class PdfDocument
{
    internal bool IsDrawing => _source?.DrawingDetail is not null;
    private FileSource? _detailBytes;
    private nint _detailDoc, _detailPage;
    private Rect _detailArea;
    private int _detailIndex;
    internal int DetailBuilds { get; private set; }

    private void CloseDetail()
    {
        if (_detailPage != 0) Pdfium.FPDF_ClosePage(_detailPage);
        if (_detailDoc != 0) Pdfium.FPDF_CloseDocument(_detailDoc);
        _detailPage = _detailDoc = 0;
        _detailBytes?.Dispose();
        _detailBytes = null;
    }

    // Cache one overscanned window in sheet space. Nearby pans and successive zooms
    // reuse the parsed objects. Only the requested tile rectangle is rasterized.
    private bool TryDrawDetail(nint bitmap, int index, int pw, int ph, int rotation, int x, int y, int w, int h, bool pageCanvas = false)
    {
        if (_source?.DrawingDetail is not { } build || (long)w * h * 32 > (long)pw * ph ||
            _source.Length < 128 * 1024 || _previewEdits?.ContainsKey(index) == true) return false;
        var (x0, y0) = PageLayout.Unrotate((double)x / pw, (double)y / ph, rotation);
        var (x1, y1) = PageLayout.Unrotate((double)(x + w) / pw, (double)(y + h) / ph, rotation);
        var area = new Rect(new Point(x0, y0), new Point(x1, y1));
        var px = (rotation & 1) == 0 ? pw : ph;
        var py = (rotation & 1) == 0 ? ph : pw;
        area.Inflate(4.0 / px, 4.0 / py);

        if (_detailPage == 0 || _detailIndex != index || !_detailArea.Contains(area) ||
            _detailArea.Width * _detailArea.Height > 100 * area.Width * area.Height)
        {
            CloseDetail();
            area.Inflate(Math.Max(1024.0 / px, area.Width / 2), Math.Max(1024.0 / py, area.Height / 2));
            try
            {
                var bytes = build(index, area.Left, area.Top, area.Right, area.Bottom);
                _detailBytes = FileSource.FromMemory(bytes, bytes.Length);
                _detailDoc = Pdfium.FPDF_LoadCustomDocument(_detailBytes.Access, null);
                if (_detailDoc != 0) _detailPage = Pdfium.FPDF_LoadPage(_detailDoc, 0);
                if (_detailPage == 0) { CloseDetail(); return false; }
                _detailArea = area;
                _detailIndex = index;
                DetailBuilds++;
            }
            catch (Exception ex)
            {
                CloseDetail();
                AppLog.Warn("Rendering the drawing from its full page.", ex);
                return false;
            }
        }
        if (pageCanvas)
        {
            var matrix = DisplayMatrix(_detailPage, pw, ph, rotation);
            var clip = new Pdfium.RectF { Left = x, Top = y, Right = x + w, Bottom = y + h };
            Pdfium.FPDF_RenderPageBitmapWithMatrix(bitmap, _detailPage, &matrix, &clip, Pdfium.FlagAnnot);
        }
        else Pdfium.FPDF_RenderPageBitmap(bitmap, _detailPage, -x, -y, pw, ph, rotation & 3, Pdfium.FlagAnnot);
        return true;
    }
}
