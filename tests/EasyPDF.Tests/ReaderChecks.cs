using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using EasyPDF.Services;
using static Program;

/// <summary>
/// STEP, IGES, BREP and IFC files, read by EasyPDF.ModelReader.exe. The fixtures are one model: a red box
/// placed twice and a green cylinder, 300 x 100 x 100 mm. "split" keeps its parts in files of their own;
/// in "glass" the cylinder is three quarters see-through.
/// </summary>
internal static class ReaderChecks
{
    public static IEnumerable<(string, Action)> All() =>
    [
        ("A STEP file is read with its parts placed and in their colours, and says how far it has come", StepRead),
        ("IGES and BREP files are read too, and any name a file can have", OtherFormats),
        ("A model's structure has its assemblies and parts by name, and says how large a unit is", Structures),
        ("An IFC file is read with its shapes placed, their normals outwards and their edges", IfcRead),
        ("What a STEP or IFC file says can be seen through can, and is kept apart from the rest", SeeThrough),
        ("An assembly's parts are found in the files beside it, never where a path in it points", PartsBeside),
        ("A model file that is damaged, empty or gone says so", Damaged),
        ("Closing stops the reader at once", Stops),
    ];

    private sealed record Read(ModelReader.Kind End, ModelReader.Failure Reason, int Unread, int LeftOut,
        Dictionary<int, int> Colors, float[] Size, List<int> Progress, int Edges, Dictionary<int, int> Clear, HashSet<int> Parts, string Structure, int Unit)
    {
        public int Triangles => Colors.Values.Sum();
    }

    private static Read Model(string path) => Await(Task.Run(async () =>
    {
        using var reader = ModelReader.Start(path);
        var colors = new Dictionary<int, int>();
        var clear = new Dictionary<int, int>();
        var parts = new HashSet<int>();
        var structure = string.Empty;
        var progress = new List<int>();
        var edges = 0;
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
                    Take(message.Data.Span, colors, clear, parts, low, high);
                    break;
                case ModelReader.Kind.Lines:
                    edges += Edges(message.Data.Span, parts);
                    break;
                case ModelReader.Kind.Structure:
                    structure = Encoding.UTF8.GetString(message.Data.Span);
                    break;
                case ModelReader.Kind.Failed:
                    return new Read(message.Kind, message.Reason, 0, 0, colors, [], progress, edges, clear, parts, structure, 0);
                default:
                    return new Read(message.Kind, default, message.Unread, message.LeftOut, colors, [.. high.Zip(low, (h, l) => h - l)], progress, edges, clear, parts, structure, message.Unit);
            }
        }
    }), 30000);

    /// <summary>Counts a message's triangles by colour, and those that can be seen through by how solid they are as well.</summary>
    private static void Take(ReadOnlySpan<byte> data, Dictionary<int, int> colors, Dictionary<int, int> clear, HashSet<int> parts, float[] low, float[] high)
    {
        var counts = MemoryMarshal.Cast<byte, int>(data[..12]);
        int points = counts[0], corners = counts[1], starts = counts[2];
        Equal(data.Length, 12 + (points * 24) + (corners * 4) + (starts * 8), "a whole message");
        var xyz = MemoryMarshal.Cast<byte, float>(data.Slice(12, points * 12));
        var indices = MemoryMarshal.Cast<byte, int>(data.Slice(12 + (points * 12), corners * 4));
        var normals = MemoryMarshal.Cast<byte, short>(data.Slice(12 + (points * 12) + (corners * 4), points * 8));
        var rgba = data.Slice(data.Length - (starts * 8) - (points * 4), points * 4);
        Parts(data[^(starts * 8)..], corners, 3, parts);
        for (var i = 0; i < xyz.Length; i++)
        {
            low[i % 3] = Math.Min(low[i % 3], xyz[i]);
            high[i % 3] = Math.Max(high[i % 3], xyz[i]);
        }
        for (var i = 7; i < rgba.Length; i += 4) Equal(rgba[i] < 255, rgba[3] < 255, "all of a message see-through, or none");
        for (var i = 0; i < corners; i += 3)
        {
            int a = indices[i] * 3, b = indices[i + 1] * 3, c = indices[i + 2] * 3;
            // The way round the corners and the normal agree on which side is out.
            var p = new System.Numerics.Vector3(xyz[a], xyz[a + 1], xyz[a + 2]);
            var across = System.Numerics.Vector3.Cross(new(xyz[b] - p.X, xyz[b + 1] - p.Y, xyz[b + 2] - p.Z), new(xyz[c] - p.X, xyz[c + 1] - p.Y, xyz[c + 2] - p.Z));
            var normal = new System.Numerics.Vector3(normals[indices[i] * 4], normals[(indices[i] * 4) + 1], normals[(indices[i] * 4) + 2]) / 32767;
            Near(normal.Length(), 1, 0.001, "a normal's length");
            Check(System.Numerics.Vector3.Dot(System.Numerics.Vector3.Normalize(across), normal) > 0.9, "a normal at right angles to its triangle, outwards");
            var at = indices[i] * 4;
            var color = (rgba[at] << 16) | (rgba[at + 1] << 8) | rgba[at + 2];
            colors[color] = colors.GetValueOrDefault(color) + 1;
            if (rgba[at + 3] < 255) clear[rgba[at + 3]] = clear.GetValueOrDefault(rgba[at + 3]) + 1;
        }
    }

    private static int Edges(ReadOnlySpan<byte> data, HashSet<int> parts)
    {
        var counts = MemoryMarshal.Cast<byte, int>(data[..8]);
        Equal(data.Length, 8 + (counts[0] * 12) + (counts[1] * 8), "a whole message of edges");
        Parts(data[^(counts[1] * 8)..], counts[0], 2, []);

        return counts[0] / 2;
    }

    /// <summary>Each part starts after the one before it, at a whole triangle or line, the first at the beginning.</summary>
    private static void Parts(ReadOnlySpan<byte> data, int end, int whole, HashSet<int> parts)
    {
        var starts = MemoryMarshal.Cast<byte, int>(data);
        Equal(starts[1], 0, "the first part starts the message");
        for (var i = 0; i < starts.Length; i += 2)
        {
            Check(starts[i + 1] % whole == 0 && starts[i + 1] < (i + 3 < starts.Length ? starts[i + 3] : end), "parts one after the other");
            parts.Add(starts[i]);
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
        Equal(string.Join(" ", read.Parts.Order()), "0 1 2", "three parts, each where it is placed one of its own");
        Equal(read.Colors.GetValueOrDefault(0xFF0000), 24, "twelve triangles for each red box");
        Check(read.Colors.GetValueOrDefault(0x00FF00) > 40, "and a round green cylinder");
        // Twelve edges for each box and two circles: not the seam down the cylinder's side.
        Check(read.Edges > 24 && (read.Edges - 24) % 2 == 0, $"the parts' edges: {read.Edges}");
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

    private static void IfcRead()
    {
        var read = Model(Fixture("plant.ifc"));
        Equal(read.End, ModelReader.Kind.Done, "an IFC file");
        Equal((read.Unread, read.LeftOut), (0, 0), "nothing missing");
        Equal(read.Triangles, 68, "its triangles");
        Equal(read.Edges, 66, "its edges");
        Check(read.Size.All(s => s > 0.5), $"its size: {string.Join(" x ", read.Size)}");
        Check(read.Progress.SequenceEqual(read.Progress.Distinct().Order()), "progress only goes up");
    }

    private static void Structures()
    {
        var step = Model(Fixture("model.step"));
        Equal(step.Structure, """{"names":["assembly","box","box","cylinder"],"parents":[-1,0,0,0],"parts":[-1,0,1,2]}""", "a STEP assembly");
        Equal(step.Unit, 1, "millimetres");
        // The site and the building have no shape of their own. Letters outside ASCII are written as codes in IFC.
        var path = Path.Combine(Temp, "names.ifc");
        File.WriteAllText(path, File.ReadAllText(Fixture("plant.ifc")).Replace("'Roller'", @"'R\X2\00F8\X0\r "" & \X2\90E8\X0\'"));
        var ifc = Model(path);
        Equal(ifc.Unit, 1000, "metres");
        using var json = System.Text.Json.JsonDocument.Parse(ifc.Structure);
        var names = json.RootElement.GetProperty("names").EnumerateArray().Select(n => n.GetString()).ToList();
        var parents = json.RootElement.GetProperty("parents").EnumerateArray().Select(n => n.GetInt32()).ToList();
        Equal(string.Join("/", names.Take(4)), "Fixture project/Fixture site/Fixture plant/Conveyor A:1", "from the project down");
        Check(names.Contains("Rør \" & 部"), $"a name with letters and marks: {string.Join(" ", names)}");
        Check(parents.Select((parent, i) => parent < i).All(before => before), "what holds something comes before it");
        Check(json.RootElement.GetProperty("parts").EnumerateArray().Select(n => n.GetInt32()).Where(n => n >= 0).ToHashSet().SetEquals(ifc.Parts), "every part that is drawn, and no others");
    }

    private static void SeeThrough()
    {
        var solid = Model(Fixture("model.step"));
        Equal(solid.Clear.Count, 0, "nothing in a solid model");
        var glass = Model(Fixture("model-glass.step"));
        IsTheModel(glass, "a STEP file with a glass cylinder");
        Equal(glass.Colors.GetValueOrDefault(0xFF0000), 24, "the boxes");
        Equal(glass.Clear.Keys.Single(), 64, "a quarter solid");
        Equal(glass.Clear[64], glass.Colors.GetValueOrDefault(0x00FF00), "all of the cylinder, and only that");

        var text = File.ReadAllText(Fixture("plant.ifc"));
        Equal(Model(Fixture("plant.ifc")).Clear.Count, 0, "nothing in a solid plant");
        Read Plant(string transparency)
        {
            var path = Path.Combine(Temp, $"plant {transparency}.ifc");
            File.WriteAllText(path, text.Replace("IFCSURFACESTYLERENDERING(#38, 0.,", $"IFCSURFACESTYLERENDERING(#38, {transparency},"));
            return Model(path);
        }

        Equal(Plant("0.6").Clear.Keys.Single(), 102, "an IFC colour of 60 per cent transparency");
        Equal(Plant("1.").Clear.Keys.Single(), 26, "all transparent is still shown, faintly");
        Equal(Plant("0.005").Clear.Count, 0, "all but solid is solid");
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

        foreach (var extension in new[] { "step", "igs", "brep", "ifc" })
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
