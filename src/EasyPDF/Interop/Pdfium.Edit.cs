using System.Runtime.InteropServices;

namespace EasyPDF.Interop;

internal static unsafe partial class Pdfium
{
    public const int AnnotFreeText = 3;
    public const int AnnotHighlight = 9;
    public const int AnnotInk = 15;
    public const int AnnotPrint = 4;

    [LibraryImport(Lib)]
    public static partial uint FPDF_GetDocPermissions(nint document);

    [LibraryImport(Lib)]
    public static partial nint FPDFPage_CreateAnnot(nint page, int subtype);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_SetRect(nint annot, RectF* rect);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_SetColor(nint annot, int type, uint r, uint g, uint b, uint alpha);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_SetBorder(nint annot, float horizontal, float vertical, float width);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_SetFlags(nint annot, int flags);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_AppendAttachmentPoints(nint annot, QuadPointsF* quad);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_AddInkStroke(nint annot, float* points, nuint count);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_SetStringValue(nint annot, byte* key, char* value);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_SetAP(nint annot, int mode, char* appearance);
}
