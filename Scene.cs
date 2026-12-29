using System.Text.Json;
using J = System.Text.Json.JsonElement;

static partial class Scene
{
    public static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    static float Single(J n, string id)
    {
        float value = n.GetSingle();
        Require(float.IsFinite(value) && double.Parse(value.ToString("R",System.Globalization.CultureInfo.InvariantCulture),
            System.Globalization.CultureInfo.InvariantCulture) == n.GetDouble(), id + ": float32 precision loss");
        return value;
    }

    static void Shape(this J item, string fields)
    {
        var expected = fields.Split(' ').ToHashSet();
        foreach (var p in item.EnumerateObject())
            Require(expected.Remove(p.Name), $"unsupported or duplicate field {p.Name}");
        Require(expected.Count == 0, "missing " + string.Join(',', expected));
    }

    static string Text(this J value)
    {
        var s = value.GetString();
        Require(!string.IsNullOrWhiteSpace(s) && s == s.Trim() && !s.Any(char.IsControl), "invalid text");
        return s!;
    }

    static string S(this J obj, string name) => obj.GetProperty(name).Text();
    static int N(this J obj, string name) => obj.GetProperty(name).GetInt32();
    static J.ArrayEnumerator List(this J obj, string name) => obj.GetProperty(name).EnumerateArray();

    static Dictionary<string,J> Index(J doc, string name)
    {
        var map = new Dictionary<string,J>();
        foreach (var item in doc.List(name))
            Require(map.TryAdd(item.S("id"), item), "duplicate id in " + name + ": " + item.S("id"));
        return map;
    }

    public record Asset(string Id, string Path, string[] Requires);
    public static Asset[] Validate(byte[] bytes)
    {
        int skip = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        using var doc = JsonDocument.Parse(bytes.AsMemory(skip), new() { AllowDuplicateProperties = false });
        J root = doc.RootElement;
        bool exchange = root.N("version") == 2;
        root.Shape("version id fps resources actors tracks beats locks" + (exchange ? " vmd" : ""));
        Require(root.N("version") is 1 or 2 && root.N("fps") > 0, "unsupported YDL version or fps");
        if (exchange)
        {
            var vmd = root.GetProperty("vmd");
            vmd.Shape("model codePage omittedCounts");
            Require(vmd.N("omittedCounts") is >= 0 and <= 5, "invalid omitted section count");
            Require(vmd.N("codePage") == 932 && vmd.GetProperty("model").GetString() != null, "expected CP932 model");
        }
        root.S("id");
        var resources = Index(root, "resources");
        var assets = new List<Asset>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, r) in resources)
        {
            r.Shape("id path requires");
            string path = r.S("path");
            Package.CheckLogical(path);
            Require(paths.Add(path), "duplicate resource path");
            string[] deps = r.List("requires").Select(v => v.Text()).ToArray();
            Require(deps.Distinct().Count() == deps.Length && deps.All(d => d != id && resources.ContainsKey(d)),
                "missing or invalid dependency for " + id);
            assets.Add(new(id, path, deps));
        }
        foreach (string path in paths)
            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                Require(!paths.Contains(path[..i]), "file/directory collision");

        var actors = Index(root, "actors");
        foreach (var actor in actors.Values)
        {
            actor.Shape("id model");
            if (!exchange || actor.GetProperty("model").ValueKind != JsonValueKind.Null)
                Require(resources.ContainsKey(actor.S("model")), "unknown model");
        }
        var tracks = Index(root, "tracks");
        foreach (var t in tracks.Values)
        {
            t.Shape("id actor kind name index");
            string kind = t.S("kind");
            Require(kind is "camera" or "bone" or "morph" or "ik", "unsupported track");
            Require(kind == "camera" ? t.GetProperty("actor").ValueKind == JsonValueKind.Null :
                actors.ContainsKey(t.S("actor")), "unknown actor");
            Require(t.N("index") >= 0 && t.GetProperty("name").GetString()?.Length > 0, "invalid mapping");
        }

        var beats = Index(root, "beats");
        var spans = Resolve(beats);
        var ids = new HashSet<string>();
        var occupied = new HashSet<(string,int)>();
        foreach (var (id, b) in beats)
        {
            var (start, end) = spans[id];
            var used = new HashSet<string>();
            foreach (var k in b.List("keep"))
                Require(tracks.ContainsKey(k.Text()) && used.Add(k.Text()), id + ": invalid keep");
            foreach (var s in b.List("solve"))
            {
                s.Shape("track target easeInFrames easeOutFrames");
                s.S("target");
                Require(tracks.ContainsKey(s.S("track")) && used.Add(s.S("track")) &&
                    s.N("easeInFrames") >= 0 && s.N("easeOutFrames") >= 0 &&
                    (long)s.N("easeInFrames") + s.N("easeOutFrames") <= end-start, id + ": invalid solve");
            }
            foreach (var w in b.List("write"))
            {
                w.Shape("track time keys");
                string track = w.S("track"), time = w.S("time");
                Require(used.Add(track) && time is "beat" or "timeline", id + ": track conflict or time");
                string kind = tracks[track].S("kind");
                foreach (var key in w.List("keys"))
                {
                    key.Shape("id frame value curves" + (exchange ? kind switch {
                        "camera" => " order perspective", "bone" => " order tail", _ => " order"
                    } : ""));
                    if (exchange)
                    {
                        Require(key.N("order") >= 0, "negative record order");
                        if (kind == "camera") _ = key.GetProperty("perspective").GetBoolean();
                        if (kind == "bone") Require(key.GetProperty("tail").GetBytesFromBase64().Length == 48, "invalid bone tail");
                    }
                    int frame = checked(key.N("frame") + (time == "beat" ? start : 0));
                    Require(ids.Add(key.S("id")), "duplicate key ID " + key.S("id"));
                    Require(occupied.Add((track,frame)) && frame >= start && frame < end,
                        $"{id}/{track}/{key.S("id")}@{frame}: duplicate or out-of-range key");
                    ValidateKey(kind, key);
                }
            }
        }
        foreach (var (id, l) in Index(root, "locks"))
        {
            bool relative = l.S("pin") == "beat";
            l.Shape(relative ? "id track pin beat frames" : "id track pin frames");
            Require((relative || l.S("pin") == "timeline") && tracks.ContainsKey(l.S("track")), id + ": invalid lock");
            var (_, end) = Interval(l.GetProperty("frames"), id);
            if (relative)
            {
                var span = spans[l.S("beat")];
                Require(end <= span.End - span.Start, id + ": lock outside beat");
            }
        }
        return assets.ToArray();
    }

    static (int Start,int End) Interval(J frames, string id)
    {
        Require(frames.GetArrayLength() == 2, id + ": expected interval");
        int a = frames[0].GetInt32(), b = frames[1].GetInt32();
        Require(a >= 0 && b > a, id + ": invalid interval");
        return (a,b);
    }

    static Dictionary<string,(int Start,int End)> Resolve(Dictionary<string,J> beats)
    {
        var spans = new Dictionary<string,(int Start,int End)>();
        foreach (string first in beats.Keys)
        {
            var chain = new Stack<string>();
            var seen = new HashSet<string>();
            string id = first;
            while (!spans.ContainsKey(id))
            {
                Require(seen.Add(id) && beats.ContainsKey(id), first + ": cycle or missing beat " + id);
                J b = beats[id];
                if (b.TryGetProperty("frames", out var frames))
                {
                    b.Shape("id frames write solve keep");
                    spans[id] = Interval(frames,id);
                    break;
                }
                b.Shape("id after offsetFrames durationFrames write solve keep");
                chain.Push(id);
                string after = b.S("after");
                Require(after.EndsWith(".end", StringComparison.Ordinal), id + ": expected beat.end");
                id = after[..^4];
            }
            int end = spans[id].End;
            foreach (string next in chain)
            {
                J b = beats[next];
                int start = checked(end + b.N("offsetFrames"));
                end = checked(start + b.N("durationFrames"));
                Require(start >= 0 && end > start, next + ": invalid interval");
                spans[next] = (start,end);
            }
        }
        return spans;
    }

    static void ValidateKey(string kind, J key)
    {
        J v = key.GetProperty("value"), curves = key.GetProperty("curves");
        if (kind == "ik") _ = v.GetBoolean();
        else if (kind == "morph") Require(double.IsFinite(v.GetDouble()), "invalid weight");
        else
        {
            int count = kind == "camera" ? 8 : 7;
            Require(v.GetArrayLength() == count && v.EnumerateArray().All(n => double.IsFinite(n.GetDouble())), "invalid pose");
            if (kind == "camera") Require(v[7].GetDouble() is > 0 and < 180, "invalid FOV");
            else Require(v.EnumerateArray().Skip(3).Any(x => x.GetDouble() != 0), "zero quaternion");
        }
        int channels = kind switch { "camera" => 6, "bone" => 4, _ => 0 };
        Require(curves.GetArrayLength() == 0 || curves.GetArrayLength() == channels, "invalid curve count");
        foreach (var curve in curves.EnumerateArray())
            Require(curve.GetArrayLength() == 4 && curve.EnumerateArray().All(x => x.GetInt32() is >= 0 and <= 127),
                "invalid control points");
    }
}
