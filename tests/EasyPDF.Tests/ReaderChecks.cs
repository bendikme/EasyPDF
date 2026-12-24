using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using EasyPDF.Services;
using static Program;

/// <summary>
/// STEP, IGES and BREP files, read by EasyPDF.ModelReader.exe. The fixtures are one model: a red box
/// placed twice and a green cylinder, 300 x 100 x 100 mm. "split" keeps its parts in files of their own.
/// </summary>
internal static class ReaderChecks
{
    public static IEnumerable<(string, Action)> All() =>
    [
        ("A STEP file is read with its parts placed and in their colours, and says how far it has come", StepRead),
        ("IGES and BREP files are read too, and any name a file can have", OtherFormats),
        ("An assembly's parts are found in the files beside it, never where a path in it points", PartsBeside),
        ("A model file that is damaged, empty or gone says so", Damaged),
        ("Closing stops the reader at once", Stops),
    ];

    private sealed record Read(ModelReader.Kind End, ModelReader.Failure Reason, int Unread, int LeftOut,
        Dictionary<int, int> Colors, float[] Size, List<int> Progress)
    {
        public int Triangles => Colors.Values.Sum();
    }

    private static Read Model(string path) => Await(Task.Run(async () =>
    {
        using var reader = ModelReader.Start(path);
        var colors = new Dictionary<int, int>();
        var progress = new List<int>();
        float[] low = [float.MaxValue, float.MaxValue, float.MaxValue], high = [float.MinValue, float.MinValue, float.MinValue];
        while (true)
        {
            var message = await reader.NextAsync(CancellationToken.None);
            switch (message.Kind)
            {
                case ModelReader.Kind.Progress:
                    progress.Add(message.Percent);
                    break;
                case ModelReader.Kind.Triangles:
                    Take(message.Data.Span, colors, low, high);
                    break;
                case ModelReader.Kind.Failed:
                    return new Read(message.Kind, message.Reason, 0, 0, colors, [], progress);
                default:
                    return new Read(message.Kind, default, message.Unread, message.LeftOut, colors, [.. high.Zip(low, (h, l) => h - l)], progress);
            }
        }
    }), 30000);

    private static void Take(ReadOnlySpan<byte> data, Dictionary<int, int> colors, float[] low, float[] high)
    {
        // Nine numbers a triangle: four bytes each for its corners, then one each for their colours.
        Equal(data.Length % 45, 0, "whole triangles");
        var count = data.Length / 5;
        var xyz = MemoryMarshal.Cast<byte, float>(data[..(count * 4)]);
        for (var i = 0; i < count; i++)
        {
            low[i % 3] = Math.Min(low[i % 3], xyz[i]);
            high[i % 3] = Math.Max(high[i % 3], xyz[i]);
        }
        for (var i = count * 4; i < data.Length; i += 9)
        {
            var color = (data[i] << 16) | (data[i + 1] << 8) | data[i + 2];
            colors[color] = colors.GetValueOrDefault(color) + 1;
        }
    }

    private static void IsTheModel(Read read, string what)
    {
        Equal(read.End, ModelReader.Kind.Done, what);
        Equal((read.Unread, read.LeftOut), (0, 0), $"{what}: nothing missing");
        // Y is up here, Z in the file.
        Near(read.Size[0], 300, 0.1, $"{what}: its length");
        Near(read.Size[1], 100, 0.1, $"{what}: its height");
        Near(read.Size[2], 100, 0.1, $"{what}: its depth");
    }

    private static void StepRead()
    {
        var read = Model(Fixture("model.step"));
        IsTheModel(read, "a STEP assembly");
        Equal(read.Colors.Count, 2, "its colours");
        Equal(read.Colors.GetValueOrDefault(0xFF0000), 24, "twelve triangles for each red box");
        Check(read.Colors.GetValueOrDefault(0x00FF00) > 40, "and a round green cylinder");
        Check(read.Progress.Count > 1 && read.Progress.SequenceEqual(read.Progress.Distinct().Order()), $"progress only goes up: {string.Join(" ", read.Progress)}");
        Check(read.Progress[^1] is >= 90 and <= 100, "to the end");
    }

    private static void OtherFormats()
    {
        IsTheModel(Model(Fixture("model.igs")), "an IGES file");
        IsTheModel(Model(Fixture("model.brep")), "a BREP file");
        var folder = Directory.CreateDirectory(Path.Combine(Temp, "Målte deler – 部品 'a' & b"));
        foreach (var name in new[] { "model.step", "model.igs", "model.brep" })
        {
            var copy = Path.Combine(folder.FullName, "Ærlig 100 % " + name.ToUpperInvariant());
            File.Copy(Fixture(name), copy);
            IsTheModel(Model(copy), copy);
        }
    }

    private static void PartsBeside()
    {
        var whole = Model(Fixture("model.step"));
        var split = Model(Fixture("model-split.step"));
        IsTheModel(split, "an assembly in three files");
        Equal(split.Triangles, whole.Triangles, "the same triangles as in one");

        // In the file a backslash is written twice.
        var folder = Directory.CreateDirectory(Path.Combine(Temp, "split")).FullName;
        var assembly = Path.Combine(folder, "assembly.step");
        var text = File.ReadAllText(Fixture("model-split.step"));
        foreach (var part in new[] { "box", "cylinder" }) File.Copy(Fixture($"model-part-{part}.stp"), Path.Combine(folder, $"model-part-{part}.stp"));
        foreach (var path in new[] { @"\\\\server.invalid\\share\\", "//server.invalid/share/", @"C:\\nowhere\\", @"..\\..\\" })
        {
            File.WriteAllText(assembly, text.Replace("'model-part-", "'" + path + "model-part-"));
            var started = Stopwatch.GetTimestamp();
            IsTheModel(Model(assembly), $"parts named {path}");
            Check(Stopwatch.GetElapsedTime(started).TotalSeconds < 10, "without waiting for a server");
        }

        // The same file, elsewhere, is not taken for the one that is not here.
        var elsewhere = Directory.CreateDirectory(Path.Combine(folder, "elsewhere")).FullName;
        File.Move(Path.Combine(folder, "model-part-cylinder.stp"), Path.Combine(elsewhere, "model-part-cylinder.stp"));
        File.WriteAllText(assembly, text.Replace("'model-part-", "'" + elsewhere.Replace(@"\", @"\\") + @"\\model-part-"));
        var missing = Model(assembly);
        Equal(missing.End, ModelReader.Kind.Done, "with a part missing the rest is shown");
        Equal(missing.Unread, 1, "and the missing file is counted");
        Equal(missing.Triangles, 24, "the boxes alone");
    }

    private static void Damaged()
    {
        void Fails(string name, byte[] data)
        {
            var path = Path.Combine(Temp, name);
            File.WriteAllBytes(path, data);
            var read = Model(path);
            Equal(read.End, ModelReader.Kind.Failed, name);
            Equal(read.Reason, ModelReader.Failure.NotReadable, $"{name}: why");
        }

        foreach (var extension in new[] { "step", "igs", "brep" })
        {
            Fails($"empty.{extension}", []);
            Fails($"garbage.{extension}", File.ReadAllBytes(Fixture("garbage.pdf")));
        }
        Fails("header.step", Encoding.ASCII.GetBytes(File.ReadAllText(Fixture("model.step"))[..300]));
        Equal(Model(Path.Combine(Temp, "gone.step")).Reason, ModelReader.Failure.NotReadable, "a file that is not there");
    }

    private static void Stops()
    {
        int Running() => Process.GetProcessesByName("EasyPDF.ModelReader").Length;
        var before = Running();
        // Large enough to be read for a while: the same data many times over.
        var path = Path.Combine(Temp, "long.step");
        var text = File.ReadAllText(Fixture("model.step"));
        var data = text[(text.IndexOf("DATA;", StringComparison.Ordinal) + 5)..text.LastIndexOf("ENDSEC;", StringComparison.Ordinal)];
        using (var writer = new StreamWriter(path))
        {
            writer.Write(text[..(text.IndexOf("DATA;", StringComparison.Ordinal) + 5)]);
            for (var i = 0; i < 1500; i++) writer.Write(data.Replace("#", "#" + (i + 1)));
            writer.Write("ENDSEC;\nEND-ISO-10303-21;\n");
        }
        var reader = ModelReader.Start(path);
        PumpUntil(() => Running() > before, "the reader to start");
        reader.Dispose();
        PumpUntil(() => Running() == before, "the reader to stop", 2000);
    }
}
