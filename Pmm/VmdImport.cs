using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Scene;

static class Exchange
{
    // JSON consumers can parse -0 as an integer, discarding its sign.
    sealed class MotionFloat : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => reader.GetSingle();

        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
        {
            if (value == 0 && float.IsNegative(value)) writer.WriteRawValue("-0.0");
            else writer.WriteNumberValue(value);
        }
    }

    static readonly JsonElement NoLocks = JsonSerializer.SerializeToElement(Array.Empty<object>());

    static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new MotionFloat() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    internal static byte[] ReadSource(string source)
    {
        using var input = Package.Input(source);
        Require(input.Length <= Package.MetadataLimit, "exchange input exceeds 4 MiB");
        var original = new byte[input.Length];
        input.ReadExactly(original);
        return original;
    }

    public static void ImportFile(string source, string target, string? policy, CliReport? cli = null)
    {
        cli?.At("open", 1);
        var original = ReadSource(source);
        if (policy != null) cli?.At("locks", 3, jsonInput: true);
        JsonElement locks = policy == null ? NoLocks
            : Workspace.Load<JsonElement>(policy);
        cli?.At("decode");
        var data = Import(original, locks);
        var package = new Package(data, new Header(1, "embedded", Package.Hash(data), []), new());
        cli?.At("save", 2);
        package.Save(target);
        Report(data, original, "import-vmd", cli);
    }

    public static void ExportFile(string source, string target, bool motionOnly, CliReport? cli = null)
    {
        cli?.At("open", 1);
        var package = Package.Open(source);
        cli?.At("encode", 1);
        var bytes = ExportMotion(package.Source, motionOnly);
        // Re-read before publication so every output meets the same byte contract as import.
        VerifyCopy(bytes);
        cli?.At("save", 2);
        Workspace.Publish(target, bytes);
        Report(package.Source, bytes, "export-vmd", cli);
    }

    internal static void CheckRecordCount(long count) =>
        Require(count <= Package.MetadataLimit / 100, "too many records for the YDL size budget");

    internal static void VerifyCopy(byte[] bytes) => VerifyCopy(bytes, 932);

    internal static void VerifyCopy(byte[] bytes, int codePage)
    {
        Require(codePage is 932 or 936, "expected codePage 932 or 936");
        Require(bytes.Length <= Package.MetadataLimit, "exchange input exceeds 4 MiB");
        if (codePage == 932)
        {
            Import(bytes, NoLocks);
            return;
        }
        Require(bytes.AsSpan().StartsWith("Vocaloid Motion Data 0002"u8), "only VMD 0002 is supported");
        using var stream = new MemoryStream(bytes, writable: false);
        var parsed = VmdReader.Read(stream, new VmdReadOptions { AnsiCodePage = codePage });
        long recordCount = (long)parsed.BoneKeyframes.Count + parsed.MorphKeyframes.Count + parsed.CameraKeyframes.Count;
        CheckRecordCount(recordCount);
        Require(parsed.LightKeyframes.Count + parsed.SelfShadowKeyframes.Count + parsed.IkKeyframes.Count == 0,
            $"unsupported light={parsed.LightKeyframes.Count} shadow={parsed.SelfShadowKeyframes.Count} IK/visibility={parsed.IkKeyframes.Count}");
        Require(recordCount > 0, "empty motion");
        var roundtripped = VmdWriter.ToBytes(parsed, new VmdWriteOptions { AnsiCodePage = codePage, PreserveOriginalNames = false });
        Require(roundtripped.AsSpan().SequenceEqual(bytes), $"noncanonical CP{codePage} spelling, padding or unrepresented VMD bytes");
    }

    static void Report(byte[] data, byte[] bytes, string command, CliReport? cli)
    {
        using var scene = JsonDocument.Parse(data.AsMemory(data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0));
        var root = scene.RootElement;
        var tracks = root.GetProperty("tracks").EnumerateArray().Select(t => new
        {
            id = t.GetProperty("id").GetString(),
            name = t.GetProperty("name").GetString(),
            kind = t.GetProperty("kind").GetString()
        }).ToArray();
        bool camera = tracks.Any(t => t.kind == "camera");
        bool actor = tracks.Any(t => t.kind != "camera");
        if (cli != null)
        {
            cli.Success(new { version = "0002", codePage = 932, fps = 30, sha256 = Package.Hash(bytes),
                trackCount = tracks.Length, projectLocks = root.GetProperty("locks").GetArrayLength(),
                projectResources = root.GetProperty("resources").GetArrayLength() });
            return;
        }
        Workspace.Print(new
        {
            command,
            version = "0002",
            codePage = 932,
            fps = 30,
            sha256 = Package.Hash(bytes),
            source = camera ? actor ? "mixed" : "scene" : "model",
            header = root.GetProperty("vmd").GetProperty("model").GetString(),
            tracks,
            projectLocks = root.GetProperty("locks").GetArrayLength(),
            projectResources = root.GetProperty("resources").GetArrayLength(),
            limits = "VMD carries no locks, resources, beat or key IDs, indices or actor binding. Keep the YDLP1 master. Use Ydl show and preview for editing."
        });
    }

    internal static VmdMotion CheckedMotion(byte[] bytes)
    {
        Import(bytes, NoLocks, out var motion);
        return motion;
    }

    static byte[] Import(byte[] bytes, JsonElement locks) => Import(bytes, locks, out _);

    static byte[] Import(byte[] bytes, JsonElement locks, out VmdMotion motion)
    {
        Require(bytes.AsSpan().StartsWith("Vocaloid Motion Data 0002"u8), "only VMD 0002 is supported");
        motion = VmdReader.Read(new MemoryStream(bytes));
        CheckRecordCount((long)motion.BoneKeyframes.Count + motion.MorphKeyframes.Count + motion.CameraKeyframes.Count);
        Require(motion.LightKeyframes.Count + motion.SelfShadowKeyframes.Count + motion.IkKeyframes.Count == 0,
            $"unsupported light={motion.LightKeyframes.Count} shadow={motion.SelfShadowKeyframes.Count} IK/visibility={motion.IkKeyframes.Count}");
        var tracks = new List<object>();
        var groups = new Dictionary<(string, string), List<object>>();
        var writes = new List<object>();
        var slots = new HashSet<(string, string, uint)>();
        List<object> Track(string kind, string name, uint frame)
        {
            Require(slots.Add((kind, name, frame)), $"duplicate {kind}/{name}@{frame}");
            Require(frame < int.MaxValue, "frame outside supported range");
            if (!groups.TryGetValue((kind, name), out var keys))
            {
                int index = tracks.Count;
                string id = "t" + index;
                tracks.Add(new { id, actor = kind == "camera" ? null : "actor", kind, name, index });
                groups.Add((kind, name), keys = []);
                writes.Add(new { track = id, time = "timeline", keys });
            }
            return keys;
        }

        int order = 0;
        foreach (var k in motion.BoneKeyframes)
        {
            var p = k.Translation;
            var q = k.Rotation;
            var c = k.Interpolation;
            Track("bone", k.BoneName, k.Frame).Add(new
            {
                id = "b" + order,
                order,
                frame = k.Frame,
                value = new[] { p.X, p.Y, p.Z, q.X, q.Y, q.Z, q.W },
                curves = Enumerable.Range(0, 4).Select(i => new int[] { c[i], c[i + 4], c[i + 8], c[i + 12] }),
                tail = c.Skip(16).ToArray()
            });
            order++;
        }
        order = 0;
        foreach (var k in motion.MorphKeyframes)
        {
            Track("morph", k.MorphName, k.Frame).Add(new
            {
                id = "m" + order,
                order,
                frame = k.Frame,
                value = k.Weight,
                curves = Array.Empty<int>()
            });
            order++;
        }
        order = 0;
        foreach (var k in motion.CameraKeyframes)
        {
            var p = k.Interest;
            var r = k.Rotation;
            var c = k.Interpolation;
            Track("camera", "camera", k.Frame).Add(new
            {
                id = "c" + order,
                order,
                frame = k.Frame,
                perspective = k.Perspective,
                value = new[] { p.X, p.Y, p.Z, r.X, r.Y, r.Z, k.Distance, k.ViewAngle },
                curves = Enumerable.Range(0, 6).Select(i => new int[] { c[4 * i], c[4 * i + 2], c[4 * i + 1], c[4 * i + 3] })
            });
            order++;
        }
        Require(tracks.Count != 0, "empty motion");
        int missing = VmdWriter.ToBytes(motion).Length - bytes.Length;
        Require(missing >= 0 && missing % 4 == 0, "unrepresented VMD bytes");
        object[] empty = [];
        object[] actors = motion.BoneKeyframes.Count + motion.MorphKeyframes.Count == 0
            ? [] : [new { id = "actor", model = (string?)null }];
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 2,
            id = "raw",
            fps = 30,
            vmd = new { model = motion.ModelName, codePage = 932, omittedCounts = missing / 4 },
            resources = empty,
            actors,
            tracks,
            beats = new[] { new { id = "raw", frames = new int[] { 0, int.MaxValue }, write = writes, solve = empty, keep = empty } },
            locks
        }, Json);
        Require(data.Length <= Package.MetadataLimit, "YDL exceeds 4 MiB");
        Require(ExportMotion(data, true).AsSpan().SequenceEqual(bytes),
            "noncanonical CP932 spelling, padding or unrepresented VMD bytes");
        return data;
    }
}
