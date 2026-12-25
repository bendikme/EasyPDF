using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace EasyPDF.Services;

/// <summary>
/// Reads a STEP, IGES, BREP or IFC file in EasyPDF.ModelReader.exe (src/ModelReader), which says how far
/// it has come and then hands over the model's triangles. Disposing it stops the reading.
/// </summary>
internal sealed class ModelReader : IDisposable
{
    internal enum Kind
    {
        /// <summary><see cref="Message.Percent"/> of the way.</summary>
        Progress = 1,

        /// <summary><see cref="Message.Data"/>: points, the triangles between them, normals and colours, as ModelReader.cpp says.</summary>
        Triangles = 2,

        /// <summary>That was all of it.</summary>
        Done = 3,

        /// <summary>It cannot be shown, because of <see cref="Message.Reason"/>.</summary>
        Failed = 4,

        /// <summary><see cref="Message.Data"/>: the parts' edges, float xyz for both ends of each piece.</summary>
        Lines = 5,

        /// <summary><see cref="Message.Data"/>: what the model is made of, as JSON.</summary>
        Structure = 6,
    }

    internal enum Failure
    {
        NotReadable = 1,
        NothingToDraw = 2,
        OutOfMemory = 3,
    }

    /// <summary>What the reader said. The data is the reader's own buffer: good until the next message.</summary>
    internal readonly record struct Message(Kind Kind, ReadOnlyMemory<byte> Data)
    {
        public int Percent => Number(0);
        public Failure Reason => (Failure)Number(0);

        /// <summary>With <see cref="Kind.Done"/>: bodies and files of the model that could not be read.</summary>
        public int Unread => Number(2);

        /// <summary>With <see cref="Kind.Done"/>: small parts left out of a model larger than can be drawn.</summary>
        public int LeftOut => Number(3);

        /// <summary>With <see cref="Kind.Done"/>: how many millimetres one of the points' units is.</summary>
        public int Unit => Number(4);

        private int Number(int index) => (int)BinaryPrimitives.ReadUInt32LittleEndian(Data.Span[(index * 4)..]);
    }

    /// <summary>More than the reader ever puts in one message: anything longer is not its.</summary>
    private const uint LongestMessage = 256 << 20;

    private readonly Process _process;
    private readonly Stream _output;
    private readonly StringBuilder _log = new();
    private readonly string _name;
    private byte[] _buffer = new byte[4096];

    private ModelReader(Process process, string name)
    {
        _process = process;
        _name = name;
        _output = process.StandardOutput.BaseStream;
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_log)
                if (_log.Length < 4000) _log.Append(_log.Length > 0 ? "; " : string.Empty).Append(e.Data.Trim());
        };
        process.BeginErrorReadLine();
    }

    internal static bool Reads(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".step" or ".stp" or ".iges" or ".igs" or ".brep" or ".ifc";

    /// <summary>Starts reading. Not on the UI thread: a virus scanner may want to see the program first.</summary>
    internal static ModelReader Start(string path)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "ModelReader");
        var info = new ProcessStartInfo(Path.Combine(folder, "EasyPDF.ModelReader.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = folder,
            // Never written to: it closes with EasyPDF, and the reader then stops.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add(Path.GetFullPath(path));
        var process = Process.Start(info) ?? throw new InvalidOperationException("The model reader did not start.");
        try
        {
            // It uses every core there is. Windows and what else is open go first.
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Done already, or not allowed: it reads all the same.
        }
        return new ModelReader(process, Path.GetFileName(path));
    }

    /// <summary>The next message. After <see cref="Kind.Done"/> or <see cref="Kind.Failed"/> there are no more.</summary>
    internal async Task<Message> NextAsync(CancellationToken cancel)
    {
        try
        {
            await _output.ReadExactlyAsync(_buffer.AsMemory(0, 8), cancel);
            var kind = (Kind)BinaryPrimitives.ReadUInt32LittleEndian(_buffer);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(4));
            if (!Enum.IsDefined(kind) || length > LongestMessage) throw new InvalidDataException("The model reader sent something else than a model.");
            if (_buffer.Length < length) _buffer = new byte[length];
            var data = _buffer.AsMemory(0, (int)length);
            await _output.ReadExactlyAsync(data, cancel);
            if (kind is Kind.Done or Kind.Failed)
            {
                await _process.WaitForExitAsync(cancel);
                lock (_log) AppLog.Info($"{_name}: {(kind == Kind.Done ? "read as a 3D model" : $"no 3D model ({(Failure)BinaryPrimitives.ReadUInt32LittleEndian(data.Span)})")}. {_log}");
            }
            return new Message(kind, data);
        }
        catch (EndOfStreamException)
        {
            // It fell over in the middle.
            await _process.WaitForExitAsync(cancel);
            lock (_log) throw new InvalidDataException($"The model reader ended with 0x{_process.ExitCode:X8}. {_log}");
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited) _process.Kill();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Gone in the meantime.
        }
        _process.Dispose();
    }
}
