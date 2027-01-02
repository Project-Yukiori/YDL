using System.Text.Json;
using Yukiori.Application;
using static Template;

static class Workspace
{
    public const string Format = "YDL-PMM/1";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public static System.Text.Json.Nodes.JsonNode Schema<T>() =>
        System.Text.Json.Schema.JsonSchemaExporter.GetJsonSchemaAsNode(Json,typeof(T),new() { TreatNullObliviousAsNonNullable=true });
    public static T Load<T>(string path, string emptyMessage = "empty JSON input")
    {
        AssetPathSafety.RejectReparsePoints(Path.GetFullPath(path));
        using var file = File.OpenRead(path);
        if (typeof(T) == typeof(Book) && file.Length >= 5)
        {
            Span<byte> magic = stackalloc byte[5];
            file.ReadExactly(magic);
            Require(!magic.SequenceEqual("YDLP1"u8), "YDLP1 embedded package. Use Ydl info or Ydl show (byte 0). Select a YDL-PMM/1 project for PMM scripts");
            file.Position = 0;
        }
        using var reader = new StreamReader(file);
        return DeserializeJson<T>(reader.ReadToEnd(), emptyMessage);
    }
    internal static T DeserializeJson<T>(string json, string emptyMessage = "empty JSON input")
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(json, Json);
            if (value is null) throw new InvalidDataException(emptyMessage);
            return value;
        }
        catch (JsonException j)
        {
            if (!j.Data.Contains("YdlDtoType")) j.Data["YdlDtoType"] = typeof(T);
            throw;
        }
    }
    internal static T DeserializeElement<T>(JsonElement element, string emptyMessage = "empty JSON input")
    {
        var value = DeserializeWithType<T>(element, Json);
        if (value is null) throw new InvalidDataException(emptyMessage);
        return value;
    }
    internal static T? DeserializeWithType<T>(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(ref reader, options);
        }
        catch (JsonException j)
        {
            if (!j.Data.Contains("YdlDtoType")) j.Data["YdlDtoType"] = typeof(T);
            throw;
        }
    }
    internal static T? DeserializeWithType<T>(JsonElement element, JsonSerializerOptions options)
    {
        try
        {
            return element.Deserialize<T>(options);
        }
        catch (JsonException j)
        {
            if (!j.Data.Contains("YdlDtoType")) j.Data["YdlDtoType"] = typeof(T);
            throw;
        }
    }
    public static T Decode<T>(JsonElement element) => DeserializeWithType<T>(element, Json)!;
    public static byte[] Encode(object value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
    public static void Print(object value) => Console.OpenStandardOutput().Write(Encode(value));

    public static void Publish(string output, byte[] data)
    {
        string path = Path.GetFullPath(output);
        AssetPathSafety.RejectReparsePoints(path);
        Require(!Path.Exists(path), "destination exists");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file) { file.Write(data); file.Flush(true); }
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static void SameFolder(string source, string output, string ext)
    {
        Require(Path.GetDirectoryName(Path.GetFullPath(source)) == Path.GetDirectoryName(Path.GetFullPath(output))
            && Path.GetExtension(output).Equals(ext, StringComparison.OrdinalIgnoreCase), "save in template directory with " + ext);
    }
    public static void Save(string source, string output, Book book)
    {
        SameFolder(source, output, ".ydlp");
        Publish(output, Encode(book));
    }

    public static (Book Book, Template Current, Scope Scope, string Revision) Open(string path, ExternalPmx? selection = null, CliReport? cli = null, int projectArgIndex = 1)
    {
        cli?.At("open", projectArgIndex, jsonInput: true);
        var book = Load<Book>(path);
        cli?.At("open", projectArgIndex);
        Require(book.Files != null && book.Format == Format && book.TemplateName == Path.GetFileName(book.TemplateName)
            && book.TemplateName.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase), "invalid template reference");
        var file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, book.TemplateName);
        AssetPathSafety.RejectReparsePoints(file);
        Require(File.Exists(file), "missing template " + book.TemplateName + ". Move the original PMM and dependencies with this YDL-PMM/1 file");
        var current = new Template(file, book.Page, selection: selection, expected: book.Files,
            allowMissingDependencies: book.AllowMissingDependencies == true);
        Require(Hash(current.Bytes) == book.Original, "changed template");
        Plan.Validate(current, book.Scope);
        var scope = book.Scope;
        if (book.History == null) throw new InvalidDataException("invalid history");
        for (int i = 0; i < book.History.Length; i++)
        {
            var step = book.History[i];
            if (step == null) throw new InvalidDataException("invalid history step");
            if (step.Pipeline is { } pipe)
            {
                Require(pipe.Steps is { Length: >= 1 and <= 32 } && !string.IsNullOrEmpty(pipe.Output),
                    "invalid pipeline step");
                var runningBook = book with { History = book.History[..i] };
                foreach (var sub in pipe.Steps)
                {
                    if (sub == null) throw new InvalidDataException("invalid pipeline step");
                    Require(sub.Pipeline == null &&
                        sub.Clip == null && sub.Transfer == null && sub.Detach == null && sub.Grip == null &&
                        (sub.Keys != null || sub.Bake != null || sub.Timing != null || sub.Edits != null),
                        "unsupported pipeline sub-step");
                    ReplayStep(sub, runningBook, ref current, ref scope);
                    runningBook = runningBook with { History = [.. runningBook.History, sub] };
                }
                Require(Hash(current.Bytes) == pipe.Output, "replayed pipeline output mismatch");
            }
            else
            {
                var prior = book with { History = book.History[..i] };
                ReplayStep(step, prior, ref current, ref scope, standalone: true);
            }
        }
        return (book, current, scope, Hash(Encode(book)));
    }

    static void ReplayStep(Step step, Book prior, ref Template current, ref Scope scope, bool standalone = false)
    {
        if (step.Keys is { } splice)
        {
            var res = Splice.ApplyWithScope(current, scope, Hash(Encode(prior)), splice.Splice, replayStandalone: standalone);
            current = res.Scene;
            scope = res.Scope;
            Require(Hash(current.Bytes) == splice.Output, "splice replay differs");
        }
        else if (step.Detach is { } detach)
        {
            Require(detach.Detach.Revision == Hash(Encode(prior)), "stale detach history");
            current = detach.Replay(current, scope);
        }
        else if (step.Grip is { } grip)
        {
            current = Grip.Apply(current, scope, Hash(Encode(prior)), grip.Grip).Scene;
            Require(Hash(current.Bytes) == grip.Output, "grip replay differs");
        }
        else if (step.Bake is { } bake)
        {
            if (bake.Bake == null || bake.Edits == null || bake.Edits.Length == 0 ||
                bake.Edits.Any(e => e == null || string.IsNullOrEmpty(e.Track) || string.IsNullOrEmpty(e.Action) || e.Values == null) ||
                string.IsNullOrEmpty(bake.Output))
                throw new InvalidDataException("invalid bake step");
            var (baked, _, addedKeys) = Splice.Bake(current, scope, Hash(Encode(prior)), bake.Bake);
            Require(addedKeys > 0, "invalid bake step");
            current = baked.Rebuild(Plan.Apply(baked, scope, bake.Edits).Data);
            Require(Hash(current.Bytes) == bake.Output, "bake replay differs");
        }
        else if (step.Transfer is { } keys) current = keys.Apply(current, scope).Scene;
        else if (step.Timing is { } timing)
        {
            var result = Retime.Apply(current, scope, timing);
            current = result.Updated;
            scope = result.Scope;
        }
        else current = current.Rebuild(Plan.Apply(current, scope, step.Edits!).Data);
    }

    public static void Compare(Template source, byte[] proposal, string output, string list, Stage? stage=null, CliReport? report=null)
    {
        report?.At("arguments", 5);
        int[] frames = list.Split(',').Select(int.Parse).ToArray();
        Require(frames.All(f => f >= 0) && frames.Distinct().Count() == frames.Length, "invalid frame selection");
        PublishReview(source,proposal,output,frames.Select(f => new ReviewPair(f,f)).ToArray(),stage,report: report);
    }

    // One staging directory and one renderer per attempt, including both sides of every pair.
    public static void PublishReview(Template source, byte[] proposal, string output, ReviewPair[] pairs,
        Stage? stage, object? timeline = null, CliReport? report = null)
    {
        report?.At("save", 4);
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        AssetPathSafety.RejectReparsePoints(path);
        Require(!Path.Exists(path) && Directory.Exists(Path.GetDirectoryName(path)), "need new review directory under existing parent");
        report?.At("compare");
        string mode = Environment.GetEnvironmentVariable("YDL_RENDERER") ?? "auto";
        try { Attempt(null); }
        catch (BackendUnavailable ex) when (mode == "auto") { Attempt(ex.Message); }
        catch (BackendUnavailable ex) { throw new InvalidDataException("modern-v2 required: " + ex.Message); }

        void Attempt(string? reason)
        {
            string staging = path+"."+Guid.NewGuid().ToString("N")+".tmp";
            Require(!Path.Exists(staging),"review staging exists");
            try
            {
                using (var renderer = new ReviewRenderer(mode, reason))
                {
                    DrawReview(source, proposal, staging, pairs, stage, renderer, timeline != null);
                    if (timeline != null) Publish(Path.Combine(staging, "mapping.json"), Encode(timeline));
                    Publish(Path.Combine(staging, "renderer.json"), Encode(renderer.Report));
                }
                Directory.Move(staging,path);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    AssetPathSafety.RejectReparsePoints(staging);
                    foreach (var file in pairs.SelectMany(p => new[] { p.Left, p.Right })
                        .Concat(["world.json","compare.json","index.html","renderer.json","mapping.json"]))
                        File.Delete(Path.Combine(staging,file));
                    Directory.Delete(staging);
                }
            }
        }
    }

    static void DrawReview(Template source, byte[] proposal, string output, ReviewPair[] pairs,
        Stage? stage, ReviewRenderer renderer, bool mapped)
    {
        Require(!source.Doc.Settings.ImageEnabled && source.Doc.Settings.VideoEnabledRaw==0,"background media not rendered");
        using var a = source.Playback(source.Doc,stage!=null);
        using var b = source.Playback(Parse(proposal, source.Doc.AnsiCodePage),stage!=null);
        var faces = a.Plan.Models.Select(m =>
        {
            var other = b.Plan.Models.Single(actor => actor.Source.Index == m.Source.Index);
            var names = m.Model.Morphs.Select((morph, i) => (morph.Name, i))
                .GroupBy(v => v.Name, StringComparer.Ordinal)
                .Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
            return (actor: m.Source.Index, left: new MmdMorphMotionAdapter(names, m.Motion),
                right: new MmdMorphMotionAdapter(names, other.Motion));
        }).ToArray();
        Directory.CreateDirectory(output);
        var rows = new List<object>();
        var traces = new List<object>();
        foreach (var pair in pairs)
        {
            int f = pair.Source, target = pair.Target;
            a.Seek(f); b.Seek(target);
            if (mapped) Require(a.CurrentFrame == f && b.CurrentFrame == target, "inexact review frame");
            var left = renderer.Draw(stage?.Compose(a) ?? a.Frame, a.Camera, Path.Combine(output, pair.Left));
            var right = renderer.Draw(stage?.Compose(b) ?? b.Frame, b.Camera, Path.Combine(output, pair.Right));
            int changed = 0;
            for (int i = 0; i < left.Length; i += 4)
                if (!left.AsSpan(i, 3).SequenceEqual(right.AsSpan(i, 3))) changed++;
            var worldChanges = new List<string>();
            foreach (var actor in source.Doc.Models)
                foreach (int bone in Enumerable.Range(0, actor.BoneNames.Count))
                {
                    var first = a.GetBoneWorldTransform(actor.Index, bone);
                    var second = b.GetBoneWorldTransform(actor.Index, bone);

                    if (first != second) worldChanges.Add($"m{actor.Index}/b{bone}");
                    if (mapped)
                    {
                        traces.Add(new { f, target, track = $"m{actor.Index}/b{bone}",
                            before = new Pose(first).Describe(null), after = new Pose(second).Describe(null),
                            equal = first == second });
                        continue;
                    }
                    traces.Add(new
                    {
                        f,
                        track = $"m{actor.Index}/b{bone}",
                        positionA = new[] { first.M41, first.M42, first.M43 },
                        positionB = new[] { second.M41, second.M42, second.M43 },
                        zA = Math.Atan2(first.M12, first.M11) * 180 / Math.PI,
                        zB = Math.Atan2(second.M12, second.M11) * 180 / Math.PI,
                        equal = first == second
                    });
                }
            var morphs = faces.Select(m => new { m.actor, left = m.left.Evaluate(f), right = m.right.Evaluate(target) }).ToArray();
            if (mapped)
                rows.Add(new { f, target, pair.Left, pair.Right, changed, worldChanges, morphs,
                    cameraA = Observation.Camera(a).Describe(null), cameraB = Observation.Camera(b).Describe(null) });
            else rows.Add(new { f, changed, worldChanges, morphs, a = a.CameraPose.Distance, b = b.CameraPose.Distance });
        }
        Publish(Path.Combine(output, "compare.json"), Encode(rows));
        Publish(Path.Combine(output, "world.json"), Encode(traces));
        var page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "review.template"));
        if (mapped) page = page.Replace("同帧对照","重定时事件对照")
            .Replace("<header>","<p>按原帧 → 新帧配对，多对一不代表姿态相同。无原整数帧对应的新增帧不配对。<a href=\"mapping.json\">映射与缺口</a></p><header>");
        var cards = pairs.Select(p => $"""<article id="f{p.Source}"><h2>{p.Caption}</h2><div><a href="{p.Left}"><img src="{p.Left}" alt="before"></a><a href="{p.Right}"><img src="{p.Right}" alt="after"></a></div></article>""");
        var links = pairs.Select(p => $"""<a href="#f{p.Source}">{p.Source}</a>""");
        Publish(Path.Combine(output, "index.html"), System.Text.Encoding.UTF8.GetBytes(
            page.Replace("FRAME_LINKS", string.Join(" ", links)).Replace("FRAME_CARDS", string.Join("", cards))));
    }
}
