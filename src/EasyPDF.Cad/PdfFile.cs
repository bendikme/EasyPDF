using System.Globalization;
using System.Text;

namespace EasyPDF.Cad;

/// <summary>
/// Writes a PDF: numbered objects one after the other, then the cross-reference table that says
/// where each one starts. The file only ever lives in memory, for PDFium to read.
/// </summary>
internal sealed class PdfFile
{
    private readonly MemoryStream _out = new();
    private readonly List<long> _offsets = [0];

    public PdfFile()
    {
        Ascii("%PDF-1.7\n%\xE2\xE3\xCF\xD3\n");
    }

    public long Length => _out.Length;

    /// <summary>A number for an object written later.</summary>
    public int Reserve()
    {
        _offsets.Add(-1);
        return _offsets.Count - 1;
    }

    public void Object(int number, string body)
    {
        Begin(number);
        Ascii(body);
        Ascii("\nendobj\n");
    }

    public void Object(int number, byte[] body)
    {
        Begin(number);
        _out.Write(body);
        Ascii("\nendobj\n");
    }

    /// <summary>
    /// A stream object: <paramref name="dictionary"/> holds what goes before /Length (without the
    /// brackets). The data is stored as it is. PDFium unpacks a form's stream every time the form
    /// is drawn - a block used a hundred times, a hundred times - so packed streams made a large
    /// drawing's pages a sixth slower to read, besides the time the packing took.
    /// </summary>
    public int Stream(int number, string dictionary, ReadOnlySpan<byte> data)
    {
        Begin(number);
        Ascii("<< ");
        Ascii(dictionary);
        Ascii($" /Length {data.Length} >>\nstream\n");
        var offset = checked((int)_out.Position);
        _out.Write(data);
        Ascii("\nendstream\nendobj\n");
        return offset;
    }

    public byte[] Finish(int root, int info)
    {
        var xref = _out.Position;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {_offsets.Count}\n0000000000 65535 f \n");
        for (var i = 1; i < _offsets.Count; i++)
        {
            // A number reserved and never written is a free entry; PDFium reads it as null.
            if (_offsets[i] < 0) sb.Append("0000000000 65535 f \n");
            else sb.Append(CultureInfo.InvariantCulture, $"{_offsets[i]:D10} 00000 n \n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {_offsets.Count} /Root {root} 0 R /Info {info} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        Ascii(sb.ToString());
        return _out.ToArray();
    }

    private void Begin(int number)
    {
        _offsets[number] = _out.Position;
        Ascii($"{number} 0 obj\n");
    }

    private void Ascii(string text) => _out.Write(Encoding.Latin1.GetBytes(text));

    /// <summary>A PDF text string: UTF-16 with its byte order mark, in hex, so any name survives.</summary>
    public static string TextString(string text)
    {
        var sb = new StringBuilder("<FEFF");
        foreach (var ch in text) sb.Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
        return sb.Append('>').ToString();
    }

    /// <summary>A number for a dictionary: no exponent, a few decimals.</summary>
    public static string Num(double value) =>
        double.IsFinite(value) ? Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture) : "0";
}
