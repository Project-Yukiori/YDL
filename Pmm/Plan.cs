using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;

record Guard(string Track, int Start, int End,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Pin = null);
record Scope(int Actor, int Start, int End, string[] Tracks, Guard[] Locks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Cuts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Accessories = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? OutsideParentSlots = null);
record Edit(string Track, int Frame, string Action, double[] Values);
record Book(string Format, string TemplateName, int Page, string Original, Dictionary<string, string> Files, Scope Scope, Step[] History);

// Older sidecars use one edit array per step. Keep its wire representation and revision hash.
[JsonConverter(typeof(StepConverter))]
record Step(Edit[]? Edits, RetimeRequest? Timing, TransferKeys? Transfer = null, Reuse? Clip = null,
    SpliceStep? Keys = null, DetachStep? Detach = null, GripStep? Grip = null, BakeStep? Bake = null);

sealed class StepConverter : JsonConverter<Step>
{
    public override Step Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.TryGetProperty("splice",out _))
                return new(null,null,Keys:root.Deserialize<SpliceStep>(options)!);
            if (root.TryGetProperty("detach",out _))
                return new(null,null,Detach:root.Deserialize<DetachStep>(options)!);
            if (root.TryGetProperty("grip",out _))
                return new(null,null,Grip:root.Deserialize<GripStep>(options)!);
            if (root.TryGetProperty("bake",out _))
                return new(null,null,Bake:root.Deserialize<BakeStep>(options) ?? throw new JsonException("invalid bake step"));
            if (root.TryGetProperty("clip",out _))
            {
                var reuse = root.Deserialize<Reuse>(options)!;
                return new(reuse.Edits,null,null,reuse);
            }
            return root.TryGetProperty("transfer",out _)
                ? new(null,null,root.Deserialize<TransferKeys>(options)!)
                : new(null,root.Deserialize<RetimeRequest>(options)!);
        }
        return reader.TokenType == JsonTokenType.StartArray
            ? new(JsonSerializer.Deserialize<Edit[]>(ref reader, options)!, null)
            : throw new JsonException("unknown step");
    }

    public override void Write(Utf8JsonWriter writer, Step step, JsonSerializerOptions options)
    {
        if (step.Keys != null) JsonSerializer.Serialize(writer,step.Keys,options);
        else if (step.Detach != null) JsonSerializer.Serialize(writer,step.Detach,options);
        else if (step.Grip != null) JsonSerializer.Serialize(writer,step.Grip,options);
        else if (step.Bake != null) JsonSerializer.Serialize(writer,step.Bake,options);
        else if (step.Clip != null) JsonSerializer.Serialize(writer,step.Clip,options);
        else if (step.Transfer != null) JsonSerializer.Serialize(writer,step.Transfer,options);
        else if (step.Edits != null) JsonSerializer.Serialize(writer, step.Edits, options);
        else JsonSerializer.Serialize(writer, step.Timing, options);
    }
}

static class Plan
{
    public static void Validate(Template t, Scope scope)
    {
        Require(t.Models.ContainsKey(scope.Actor), "unknown actor");
        Require(scope.Start >= 0 && scope.Start < scope.End, "invalid range");
        Require(scope.Tracks.Length > 0 && scope.Tracks.Distinct().Count() == scope.Tracks.Length, "track selection");
        foreach (var id in scope.Tracks)
            Require(t.Tracks.ContainsKey(id) && (id == "camera" || id.StartsWith($"m{scope.Actor}/", StringComparison.Ordinal)), "outside actor " + id);
        foreach (int slot in scope.OutsideParentSlots ?? [])
            Require((uint)slot<t.Doc.Models.Single(m=>m.Index==scope.Actor).OutsideParentSubjectBoneIndices.Count,
                "unknown outside parent slot");
        foreach (int id in scope.Accessories ?? [])
            Require(t.Doc.Accessories.Any(a=>a.Index==id),"unknown accessory authorization");
        var known = Clock.Tracks(t).Select(pair => pair.Key).ToHashSet();
        foreach (var g in scope.Locks)
            Require(known.Contains(g.Track) && g.Start >= 0 && g.Start < g.End &&
                g.Pin is null or "absolute" or "relative", "invalid manual lock " + g.Track);
        var camera = t.Tracks["camera"].Select(k => k.Frame).ToHashSet();
        var reserved = new HashSet<int>();
        foreach (int a in scope.Cuts ?? [])
            Require(a >= 0 && a < int.MaxValue && camera.Contains(a) && camera.Contains(a + 1)
                && reserved.Add(a) && reserved.Add(a + 1), $"invalid hard cut camera {a}/{(long)a + 1}");
    }

    public static IEnumerable<object> Diagnose(Template t, Scope scope)
    {
        foreach (var id in scope.Tracks)
        {
            var keys = t.Tracks[id];
            for (int i = 1; i < keys.Length - 1; i++)
            {
                var key = keys[i];
                if (key.Frame < scope.Start || key.Frame >= scope.End) continue;
                float Value(PmmKeyframe k) => k switch
                {
                    PmmBoneKeyframe b => b.Translation.X,
                    PmmCameraKeyframe c => c.Distance,
                    PmmMorphKeyframe m => m.Weight,
                    _ => throw new NotSupportedException()
                };
                var prev = keys[i - 1]; var next = keys[i + 1];
                double left = (Value(key) - Value(prev)) / (key.Frame - prev.Frame);
                double right = (Value(next) - Value(key)) / (next.Frame - key.Frame);
                double linear = Value(prev) + (Value(next) - Value(prev)) * (double)(key.Frame - prev.Frame) / (next.Frame - prev.Frame);
                yield return new
                {
                    track = id,
                    key.Frame,
                    value = Value(key),
                    leftSlope = left,
                    rightSlope = right,
                    reversal = left * right < 0,
                    residual = Value(key) - linear,
                    linearReference = linear,
                    incoming = key is PmmBoneKeyframe b ? b.Interpolation.Take(4).ToArray().Select(x => (int)x) : null,
                    impact = new[] { prev.Frame + 1, next.Frame }
                };
            }
        }
    }

    internal static byte[] LinearControls(int channels) =>
        Enumerable.Range(0,channels).SelectMany(_=>new byte[] { 20,20,107,107 }).ToArray();

    // Use the shortest round-trip decimal of the stored PMM value in JSON proposals.
    public static double CanonicalScalar(float value)
    {
        Require(float.IsFinite(value), "float32 loss");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return double.Parse(value.ToString("R", inv), inv);
    }

    internal static string Channel(string action) =>
        action is "turnZ" or "hingeX" or "hingeY" or "hingeZ" or "localQuaternion" ? "turnZ" : action;

    internal static bool IsCurve(string action) =>
        action is "curveX" or "curveY" or "curveZ" or "curveRotation"
            or "easeDistance" or "easeX" or "easeY" or "easeZ" or "easeRotation" or "easeFov";

    internal static byte[] Curve(double[] v)
    {
        Require(v.Length==4 && v.All(n=>n is >=0 and <=127 && n==Math.Truncate(n)) && v[0]<=v[2],"invalid curve");
        return v.Select(n=>(byte)n).ToArray();
    }

    // PMM 0002 camera keys have two parent indices before six incoming curves, then perspective and int32 fov.
    internal static (int Offset,double[] Values) CameraField(PmmCameraKeyframe c,string action)
    {
        int i = action switch
        {
            "easeX" => 0,
            "easeY" => 4,
            "easeZ" => 8,
            "easeRotation" => 12,
            "easeDistance" => 16,
            "easeFov" => 20,
            _ => -1
        };
        if (i>=0) return (52+i,c.Interpolation.Skip(i).Take(4).Select(n=>(double)n).ToArray());
        return action switch
        {
            "distance" => (16,[CanonicalScalar(c.Distance)]),
            "lookX" => (20,[CanonicalScalar(c.LookAt.X)]),
            "lookY" => (24,[CanonicalScalar(c.LookAt.Y)]),
            "lookZ" => (28,[CanonicalScalar(c.LookAt.Z)]),
            "rotX" => (32,[CanonicalScalar(c.Angle.X)]),
            "rotY" => (36,[CanonicalScalar(c.Angle.Y)]),
            "rotZ" => (40,[CanonicalScalar(c.Angle.Z)]),
            "perspective" => (76,[c.Perspective ? 1 : 0]),
            "fov" => (77,[c.Fov]),
            _ => throw new InvalidDataException("unsupported camera channel "+action)
        };
    }

    static byte[] Scalar(double d)
    {
        float v = (float)d;
        Require(CanonicalScalar(v) == d, "float32 loss");
        return BitConverter.GetBytes(v);
    }

    public static (byte[] Data, List<object> Changes) Apply(Template t, Scope scope, Edit[] edits) =>
        Compile(t,scope,edits,null);

    // A handoff specifies destination X values even when the actor is already there.
    // Validate the full request, but persist only keys that require writing.
    public static (Template Stage, List<Edit> Edits) Translations(Template scene, Scope scope, Edit[] goals)
    {
        var required = new List<Edit>();
        Require(goals.All(e=>e.Action=="x"),"expected translation goals");
        var data = Compile(scene,scope,goals,required).Data;
        var stage = required.Count==0 ? scene : scene.Rebuild(data);
        return (stage,required);
    }

    static (byte[] Data, List<object> Changes) Compile(Template t, Scope scope, Edit[] edits, List<Edit>? translations)
    {
        if (edits == null) throw new InvalidDataException("invalid edit");
        Require(edits.Length > 0, "empty plan");
        Require(edits.All(e => e != null && !string.IsNullOrEmpty(e.Track) && !string.IsNullOrEmpty(e.Action) && e.Values != null), "invalid edit");
        var result = t.Bytes.ToArray();
        var report = new List<object>();
        var arcs = new List<(PmmBoneKeyframe Left, PmmBoneKeyframe Right)>();
        var seen = new HashSet<(string, int, string)>();
        // A group delay is simultaneous. Audit both neighbourhoods, without transient collisions.
        var destinations = new Dictionary<(string, int), int>();
        foreach (var e in edits.Where(e => e.Action == "move"))
        {
            Require(e.Values.Length == 1 && e.Values[0] == Math.Truncate(e.Values[0]), "integer frame");
            Require(destinations.TryAdd((e.Track, e.Frame), checked((int)e.Values[0])), "duplicate move");
        }
        int To(string id, int frame) => destinations.GetValueOrDefault((id, frame), frame);
        foreach (string id in destinations.Keys.Select(k => k.Item1).Distinct())
        {
            Require(scope.Tracks.Contains(id), "outside selection");
            var track = t.Tracks[id];
            for (int k = 1; k < track.Length; k++)
                Require(To(id, track[k - 1].Frame) < To(id, track[k].Frame), "crossing or duplicate key");
        }
        foreach (var e in edits)
        {
            Require(scope.Tracks.Contains(e.Track), "outside selection " + e.Track);
            string channel = Channel(e.Action);
            Require(seen.Add((e.Track, e.Frame, channel)), "duplicate edit");
            var keys = t.Tracks[e.Track];
            int i = Array.FindIndex(keys, k => k.Frame == e.Frame);
            Require(i > 0 && i + 1 < keys.Length, "requires existing interior key");
            var key = keys[i];
            Require(key.RecordIndex > 0 && !t.Doc.Models.Any(m => m.InitialBoneKeyframes.Any(k => k == key) || m.InitialMorphKeyframes.Any(k => k == key)), "initial key");
            int prev = keys[i - 1].Frame, next = keys[i + 1].Frame;
            int start = checked(Math.Min(prev, To(e.Track, prev)) + 1), end = Math.Max(next, To(e.Track, next));
            if (key is PmmCameraKeyframe && IsCurve(e.Action)) end = key.Frame;
            Require(start >= scope.Start && end <= scope.End && key.Frame<scope.End, "interpolation outside selection");
            foreach (var g in scope.Locks)
                Require(g.Track != e.Track || start >= g.End || end <= g.Start && key.Frame<g.Start, "manual lock " + g.Track + " affected by frame " + e.Frame);
            var v = e.Values;
            Require(v.Length == (IsCurve(e.Action) || e.Action == "localQuaternion" ? 4 : 1), "invalid arity");
            int offset = checked((int)key.Offset);
            byte[] bytes;
            object before;
            object after = v;
            // Additional PMM 0002 records have a 16-byte linked-key header.
            switch (key, e.Action)
            {
                case (PmmBoneKeyframe b, "localQuaternion"):
                    var target = LocalRotation.Target(t, scope.Actor, e.Track, b.Rotation, v);
                    arcs.Add(((PmmBoneKeyframe)keys[i - 1], b));
                    arcs.Add((b, (PmmBoneKeyframe)keys[i + 1]));
                    before = LocalRotation.Components(b.Rotation);
                    after = LocalRotation.Components(target);
                    offset += 44; bytes = Director.Bytes(target); break;
                case (PmmBoneKeyframe b, "hingeX" or "hingeY" or "hingeZ"):
                    var hinge = Hinge.Axis(t, e.Track, e.Action[^1].ToString());
                    before = Hinge.Angle(b.Rotation, hinge);
                    offset += 44; bytes = Director.Bytes(Hinge.Rotation(hinge, v[0])); break;
                case (PmmBoneKeyframe b, "turnZ"):
                    before = Director.Angle(b);
                    Require(v[0] is > -180 and < 180, "invalid angle");
                    offset += 44; bytes = Director.Bytes(v[0]); break;
                case (PmmBoneKeyframe b, "x"):
                    offset += 32; before = b.Translation.X; bytes = Scalar(v[0]);
                    if (translations!=null && b.Translation.X==BitConverter.ToSingle(bytes)) continue;
                    translations?.Add(e);
                    break;
                case (PmmBoneKeyframe b, "y"):
                    offset += 36; before = b.Translation.Y; bytes = Scalar(v[0]); break;
                case (PmmBoneKeyframe b, "z"):
                    offset += 40; before = b.Translation.Z; bytes = Scalar(v[0]); break;
                case (PmmBoneKeyframe b, "curveX" or "curveY" or "curveZ" or "curveRotation"):
                    int ci = e.Action switch { "curveX" => 0, "curveY" => 4, "curveZ" => 8, _ => 12 };
                    offset += 16 + ci;
                    var prior = b.Interpolation.Skip(ci).Take(4).ToArray();
                    Require(t.Bytes.AsSpan(offset, 4).SequenceEqual(prior), "bone curve layout");
                    before = prior.Select(n => (int)n).ToArray();
                    bytes = Curve(v);
                    break;
                case (PmmBoneKeyframe or PmmMorphKeyframe, "move"):
                    Require(v[0] == Math.Truncate(v[0]) && v[0] >= start && v[0] < end, "crossing or duplicate key");
                    offset += 4; before = key.Frame; bytes = BitConverter.GetBytes((int)v[0]); break;
                case (PmmMorphKeyframe m, "weight"):
                    Require(v[0] is >= 0 and <= 1, "weight range");
                    offset += 16; before = m.Weight; bytes = Scalar(v[0]); break;
                case (PmmCameraKeyframe c, _):
                    var field = CameraField(c,e.Action);
                    offset += field.Offset;
                    if (IsCurve(e.Action))
                    {
                        Require(t.Bytes.AsSpan(offset,4).SequenceEqual(field.Values.Select(n=>(byte)n).ToArray()),"camera curve layout");
                        before = field.Values;
                        bytes = Curve(v);
                    }
                    else if (e.Action == "fov")
                    {
                        Require(BitConverter.ToInt32(t.Bytes, offset) == c.Fov, "camera fov layout");
                        Require(v[0] is >= 1 and <= 179 && v[0] == Math.Truncate(v[0]), "invalid fov");
                        before = c.Fov;
                        bytes = BitConverter.GetBytes((int)v[0]);
                    }
                    else if (e.Action == "perspective")
                    {
                        Require(t.Bytes[offset] is 0 or 1 && (t.Bytes[offset] == 0) == c.Perspective, "camera perspective layout");
                        Require(!double.IsNegative(v[0]) && v[0] is 0 or 1, "invalid perspective");
                        before = c.Perspective ? 1 : 0;
                        bytes = [(byte)(v[0] == 1 ? 0 : 1)];
                    }
                    else
                    {
                        before = field.Values[0];
                        bytes = Scalar(v[0]);
                    }
                    break;
                default: throw new InvalidDataException("unsupported action or track type");
            }
            Require(!bytes.AsSpan().SequenceEqual(result.AsSpan(offset, bytes.Length)), "unchanged edit");
            bytes.CopyTo(result, offset);
            report.Add(new { e.Track, e.Frame, targetFrame = To(e.Track, e.Frame), e.Action, key.ObjectIndex, before, after, impact = new[] { start, end }, offset });
        }
        var updated = Parse(result, t.Doc.AnsiCodePage);
        if (arcs.Count > 0) LocalRotation.CheckArcs(updated.Models.Single(m => m.Index == scope.Actor), arcs);
        foreach (var m in updated.Models)
            Yukiori.Application.PmmMotionAdapter.ResolveTracks(m.InitialMorphKeyframes, m.MorphKeyframes, m.MorphNames.Count, "morph");
        return (result, report);
    }
}
