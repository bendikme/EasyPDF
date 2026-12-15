using System.Runtime.InteropServices;

namespace EasyPDF.Interop;

internal static unsafe partial class Pdfium
{
    internal const int ObjectText = 1;
    internal const int ObjectPath = 2;

    [LibraryImport(Lib)]
    public static partial int FPDFPage_CountObjects(nint page);

    [LibraryImport(Lib)]
    public static partial nint FPDFPage_GetObject(nint page, int index);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetType(nint obj);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetBounds(nint obj, float* left, float* bottom, float* right, float* top);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetMatrix(nint obj, Matrix* matrix);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetMatrix(nint obj, Matrix* matrix);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_TransformF(nint obj, Matrix* matrix);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_RemoveObject(nint page, nint obj);

    [LibraryImport(Lib)]
    public static partial void FPDFPageObj_Destroy(nint obj);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_InsertObjectAtIndex(nint page, nint obj, nuint index);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_GenerateContent(nint page);

    [LibraryImport(Lib)]
    public static partial uint FPDFTextObj_GetText(nint obj, nint text, char* chars, uint bytes);

    [LibraryImport(Lib)]
    public static partial int FPDFTextObj_GetFontSize(nint obj, float* size);

    [LibraryImport(Lib)]
    public static partial int FPDFTextObj_SetFontSize(nint obj, float size);

    [LibraryImport(Lib)]
    public static partial int FPDFTextObj_GetTextRenderMode(nint obj);

    [LibraryImport(Lib)]
    public static partial int FPDFText_SetText(nint obj, char* text);

    [LibraryImport(Lib)]
    public static partial nint FPDFText_LoadFont(nint doc, byte* bytes, uint size, int type, int cid);

    [LibraryImport(Lib)]
    public static partial void FPDFFont_Close(nint font);

    [LibraryImport(Lib)]
    public static partial nint FPDFPageObj_CreateTextObj(nint doc, nint font, float size);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetFillColor(nint obj, uint* red, uint* green, uint* blue, uint* alpha);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetStrokeColor(nint obj, uint* red, uint* green, uint* blue, uint* alpha);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetFillColor(nint obj, uint red, uint green, uint blue, uint alpha);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetStrokeColor(nint obj, uint red, uint green, uint blue, uint alpha);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetStrokeWidth(nint obj, float width);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetStrokeWidth(nint obj, float* width);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetLineJoin(nint obj, int join);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_SetLineCap(nint obj, int cap);

    [LibraryImport(Lib)]
    public static partial nint FPDFPageObj_CreateNewPath(float x, float y);

    [LibraryImport(Lib)]
    public static partial int FPDFPath_LineTo(nint path, float x, float y);

    [LibraryImport(Lib)]
    public static partial int FPDFPath_BezierTo(nint path, float x1, float y1, float x2, float y2, float x3, float y3);

    [LibraryImport(Lib)]
    public static partial int FPDFPath_Close(nint path);

    [LibraryImport(Lib)]
    public static partial int FPDFPath_SetDrawMode(nint path, int fill, int stroke);

    [LibraryImport(Lib)]
    public static partial int FPDFPath_GetDrawMode(nint path, int* fill, int* stroke);

    [LibraryImport(Lib)]
    public static partial int FPDFPath_CountSegments(nint path);

    [LibraryImport(Lib)]
    public static partial nint FPDFPath_GetPathSegment(nint path, int index);

    [LibraryImport(Lib)]
    public static partial int FPDFPathSegment_GetPoint(nint segment, float* x, float* y);

    [LibraryImport(Lib)]
    public static partial int FPDFPathSegment_GetType(nint segment);

    [LibraryImport(Lib)]
    public static partial int FPDFPathSegment_GetClose(nint segment);
}
