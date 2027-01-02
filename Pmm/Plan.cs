using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;

record Guard(string Track, int Start, int End,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Pin = null);
[JsonConverter(typeof(ScopeConverter))]
record Scope(int Actor, int Start, int End, string[] Tracks, Guard[] Locks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Cuts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Accessories = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? OutsideParentSlots = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Actors = null)
{
    public int[] EffectiveActors() => Actors ?? [Actor];
    public bool AllowsActor(int actor) => Actors is null ? actor == Actor : Array.IndexOf(Actors, actor) >= 0;
}

sealed class ScopeConverter : JsonConverter<Scope>
{
    sealed record ScopeLocksHolder(Guard[] Locks);

    static int ReadInt(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int value))
            throw new JsonException("expected integer");
        return value;
    }

    static int[] ReadIntArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("expected integer array");
        var list = new List<int>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return list.ToArray();
            list.Add(ReadInt(ref reader));
        }
        throw new JsonException("unexpected end of JSON array");
    }

    static string[] ReadStringArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("expected string array");
        var list = new List<string>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return list.ToArray();
            if (reader.TokenType != JsonTokenType.String) throw new JsonException("expected string");
            list.Add(reader.GetString()!);
        }
        throw new JsonException("unexpected end of JSON array");
    }

    static Guard[] ReadGuards(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("expected lock array");
        var list = new List<Guard>();
        int idx = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return list.ToArray();
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("expected lock object");
            try
            {
                var guard = Workspace.DeserializeWithType<Guard>(ref reader, options)
                    ?? throw new JsonException("null lock");
                list.Add(guard);
                idx++;
            }
            catch (JsonException j) when (Program.IsUnmappedPropertyException(j))
            {
                var wrapped = new JsonException(
                    "The JSON property could not be mapped to any .NET member contained in type 'Guard'.",
                    $"$.locks[{idx}].x", j.LineNumber, j.BytePositionInLine);
                wrapped.Data["YdlDtoType"] = typeof(ScopeLocksHolder);
                throw wrapped;
            }
        }
        throw new JsonException("unexpected end of JSON array");
    }

    public override Scope Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("expected scope object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int? actor = null, start = null, end = null;
        string[]? tracks = null;
        Guard[]? locks = null;
        int[]? cuts = null, accessories = null, outsideParentSlots = null, actors = null;
        bool closed = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) { closed = true; break; }
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("expected property name");
            string name = reader.GetString()!;
            if (name is not ("actor" or "actors" or "start" or "end" or "tracks" or "locks" or "cuts" or "accessories" or "outsideParentSlots"))
                throw Program.SafeUnmappedProperty("unknown scope property (allowed: actor, actors, start, end, tracks, locks, cuts, accessories, outsideParentSlots)");
            if (!seen.Add(name))
                throw new JsonException("duplicate scope property: " + name);
            if (!reader.Read())
                throw new JsonException("unexpected end of JSON");
            if (reader.TokenType == JsonTokenType.Null)
                throw new JsonException("null scope property: " + name);
            switch (name)
            {
                case "actor": actor = ReadInt(ref reader); break;
                case "actors": actors = ReadIntArray(ref reader); break;
                case "start": start = ReadInt(ref reader); break;
                case "end": end = ReadInt(ref reader); break;
                case "tracks": tracks = ReadStringArray(ref reader); break;
                case "locks": locks = ReadGuards(ref reader, options); break;
                case "cuts": cuts = ReadIntArray(ref reader); break;
                case "accessories": accessories = ReadIntArray(ref reader); break;
                case "outsideParentSlots": outsideParentSlots = ReadIntArray(ref reader); break;
            }
        }
        if (!closed) throw new JsonException("unexpected end of scope object");
        if (!start.HasValue || !end.HasValue || tracks is null || locks is null)
            throw new JsonException("missing required scope property");
        if (!actor.HasValue && actors is null)
            throw new JsonException("missing actor or actors");
        if (actors is not null)
        {
            Require(actors.Length > 0 && actors.Distinct().Count() == actors.Length
                && (!actor.HasValue || Array.IndexOf(actors, actor.Value) >= 0), "invalid actor scope");
        }
        return new Scope(actor ?? actors![0], start.Value, end.Value, tracks, locks,
            cuts, accessories, outsideParentSlots, actors);
    }

    public override void Write(Utf8JsonWriter writer, Scope value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("actor", value.Actor);
        writer.WriteNumber("start", value.Start);
        writer.WriteNumber("end", value.End);
        writer.WritePropertyName("tracks");
        JsonSerializer.Serialize(writer, value.Tracks, options);
        writer.WritePropertyName("locks");
        JsonSerializer.Serialize(writer, value.Locks, options);
        if (value.Cuts is not null)
        {
            writer.WritePropertyName("cuts");
            JsonSerializer.Serialize(writer, value.Cuts, options);
        }
        if (value.Accessories is not null)
        {
            writer.WritePropertyName("accessories");
            JsonSerializer.Serialize(writer, value.Accessories, options);
        }
        if (value.OutsideParentSlots is not null)
        {
            writer.WritePropertyName("outsideParentSlots");
            JsonSerializer.Serialize(writer, value.OutsideParentSlots, options);
        }
        if (value.Actors is not null)
        {
            writer.WritePropertyName("actors");
            JsonSerializer.Serialize(writer, value.Actors, options);
        }
        writer.WriteEndObject();
    }
}

record Edit(string Track, int Frame, string Action, double[] Values,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AllowBoundary = null);
record Book(string Format, string TemplateName, int Page, string Original, Dictionary<string, string> Files, Scope Scope, Step[] History,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AllowMissingDependencies = null);

record PipelineStep(Step[] Steps, string Output);

// Older sidecars use one edit array per step. Keep its wire representation and revision hash.
[JsonConverter(typeof(StepConverter))]
record Step(Edit[]? Edits, RetimeRequest? Timing, TransferKeys? Transfer = null, Reuse? Clip = null,
    SpliceStep? Keys = null, DetachStep? Detach = null, GripStep? Grip = null, BakeStep? Bake = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PipelineStep? Pipeline = null);

sealed class StepConverter : JsonConverter<Step>
{
    sealed record PipelineStepEnvelope(PipelineStep Pipeline);

    public override Step Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.TryGetProperty("pipeline",out _))
            {
                var env = Workspace.DeserializeWithType<PipelineStepEnvelope>(root, options)
                    ?? throw new JsonException("invalid pipeline step");
                if (env.Pipeline == null) throw new JsonException("invalid pipeline step");
                return new(null,null,Pipeline:env.Pipeline);
            }
            if (root.TryGetProperty("splice",out _))
                return new(null,null,Keys:Workspace.DeserializeWithType<SpliceStep>(root, options)!);
            if (root.TryGetProperty("detach",out _))
                return new(null,null,Detach:Workspace.DeserializeWithType<DetachStep>(root, options)!);
            if (root.TryGetProperty("grip",out _))
                return new(null,null,Grip:Workspace.DeserializeWithType<GripStep>(root, options)!);
            if (root.TryGetProperty("bake",out _))
                return new(null,null,Bake:Workspace.DeserializeWithType<BakeStep>(root, options) ?? throw new JsonException("invalid bake step"));
            if (root.TryGetProperty("clip",out _))
            {
                var reuse = Workspace.DeserializeWithType<Reuse>(root, options)!;
                return new(reuse.Edits,null,null,reuse);
            }
            return root.TryGetProperty("transfer",out _)
                ? new(null,null,Workspace.DeserializeWithType<TransferKeys>(root, options)!)
                : new(null,Workspace.DeserializeWithType<RetimeRequest>(root, options)!);
        }
        return reader.TokenType == JsonTokenType.StartArray
            ? new(Workspace.DeserializeWithType<Edit[]>(ref reader, options)!, null)
            : throw new JsonException("unknown step");
    }

    public override void Write(Utf8JsonWriter writer, Step step, JsonSerializerOptions options)
    {
        if (step.Pipeline != null) JsonSerializer.Serialize(writer,new PipelineStepEnvelope(step.Pipeline),options);
        else if (step.Keys != null) JsonSerializer.Serialize(writer,step.Keys,options);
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
        if (scope.Actors is not null)
            Require(scope.Actors.Length > 0 && scope.Actors.Distinct().Count() == scope.Actors.Length
                && Array.IndexOf(scope.Actors, scope.Actor) >= 0, "invalid actor scope");
        foreach (int a in scope.EffectiveActors())
            Require(t.Models.ContainsKey(a), "unknown actor");
        Require(scope.Start >= 0 && scope.Start < scope.End, "invalid range");
        Require(scope.Tracks.Length > 0 && scope.Tracks.Distinct().Count() == scope.Tracks.Length, "track selection");
        foreach (var id in scope.Tracks)
        {
            bool ok = id == "camera"
                || (Clock.TryParseActorTrack(id, out int trackActor) && scope.AllowsActor(trackActor)
                    && Clock.TryGetTrack(t, id, out _));
            Require(ok, "outside actor " + id);
            if (t.IsAmbiguousMorph(id)) _ = t.Bound(id);
        }
        foreach (int slot in scope.OutsideParentSlots ?? [])
            Require((uint)slot<t.Doc.Models.Single(m=>m.Index==scope.Actor).OutsideParentSubjectBoneIndices.Count,
                "unknown outside parent slot");
        foreach (int id in scope.Accessories ?? [])
            Require(t.Doc.Accessories.Any(a=>a.Index==id),"unknown accessory authorization");
        var known = Clock.Tracks(t).Select(pair => pair.Key).ToHashSet();
        foreach (var g in scope.Locks)
        {
            Require(known.Contains(g.Track) && g.Start >= 0 && g.Start < g.End &&
                g.Pin is null or "absolute" or "relative", "invalid manual lock " + g.Track);
            if (t.IsAmbiguousMorph(g.Track)) _ = t.Bound(g.Track);
        }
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
            if (Clock.TryParseStateTrack(id, out _)) continue;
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

    static int ActorOf(string track)
    {
        Require(Clock.TryParseActorTrack(track, out int actor), "invalid actor track " + track);
        return actor;
    }

    static (byte[] Data, List<object> Changes) Compile(Template t, Scope scope, Edit[] edits, List<Edit>? translations)
    {
        if (edits == null) throw new InvalidDataException("invalid edit");
        Require(edits.Length > 0, "empty plan");
        Require(edits.All(e => e != null && !string.IsNullOrEmpty(e.Track) && !string.IsNullOrEmpty(e.Action) && e.Values != null), "invalid edit");
        var result = t.Bytes.ToArray();
        var report = new List<object>();
        var arcs = new List<(int Actor, PmmBoneKeyframe Left, PmmBoneKeyframe Right)>();
        var seen = new HashSet<(string, int, string)>();
        // A group delay is simultaneous. Audit both neighbourhoods, without transient collisions.
        var destinations = new Dictionary<(string, int), int>();
        foreach (var e in edits.Where(e => e.Action == "move"))
        {
            Require(e.Values.Length == 1 && double.IsFinite(e.Values[0]) && Math.Floor(e.Values[0]) == e.Values[0]
                && e.Values[0] >= 0 && e.Values[0] <= int.MaxValue, "integer frame");
            Require(destinations.TryAdd((e.Track, e.Frame), (int)e.Values[0]), "duplicate move");
        }
        int To(string id, int frame) => destinations.GetValueOrDefault((id, frame), frame);
        foreach (string id in destinations.Keys.Select(k => k.Item1).Distinct())
        {
            Require(scope.Tracks.Contains(id), "outside selection");
            Require(!Clock.TryParseStateTrack(id, out _), "unsupported action or track type");
            var track = t.Tracks[id];
            for (int k = 1; k < track.Length; k++)
                Require(To(id, track[k - 1].Frame) < To(id, track[k].Frame), "crossing or duplicate key");
        }
        int? projectLast = null;
        foreach (var e in edits)
        {
            Require(scope.Tracks.Contains(e.Track), "outside selection " + e.Track);
            Require(!Clock.TryParseStateTrack(e.Track, out _), "unsupported action or track type");
            string channel = Channel(e.Action);
            Require(seen.Add((e.Track, e.Frame, channel)), "duplicate edit");
            var keys = t.Tracks[e.Track];
            bool allowBoundary = e.AllowBoundary == true;
            int i = Array.FindIndex(keys, k => k.Frame == e.Frame);
            if (allowBoundary) Require(i >= 0, "requires existing key");
            else Require(i > 0 && i + 1 < keys.Length, "requires existing interior key");
            var key = keys[i];
            bool isInitial = i == 0 && key switch
            {
                PmmBoneKeyframe => t.Doc.Models.Any(m => m.InitialBoneKeyframes.Any(k => ReferenceEquals(k, key))),
                PmmMorphKeyframe => t.Doc.Models.Any(m => m.InitialMorphKeyframes.Any(k => ReferenceEquals(k, key))),
                PmmCameraKeyframe => ReferenceEquals(t.Doc.Camera.InitialKeyframe, key),
                _ => false
            };
            if (!allowBoundary)
                Require(key.RecordIndex > 0 && !isInitial, "initial key");
            else if (e.Action == "move")
                Require(!isInitial && key.RecordIndex > 0, "initial key");
            bool cameraIncomingCurve = key is PmmCameraKeyframe && IsCurve(e.Action);
            bool boneIncomingCurve = key is PmmBoneKeyframe && IsCurve(e.Action);
            int start, end;
            bool tailHold;
            if (i > 0 && i + 1 < keys.Length)
            {
                int prev = keys[i - 1].Frame, next = keys[i + 1].Frame;
                int minPrev = Math.Min(prev, To(e.Track, prev));
                Require(minPrev < int.MaxValue, "integer frame");
                start = minPrev + 1;
                end = cameraIncomingCurve ? key.Frame : Math.Max(next, To(e.Track, next));
                tailHold = false;
            }
            else if (i == 0)
            {
                start = 0;
                if (keys.Length > 1)
                {
                    int next = keys[1].Frame;
                    end = cameraIncomingCurve || boneIncomingCurve ? 0 : Math.Max(next, To(e.Track, next));
                    tailHold = false;
                }
                else
                {
                    tailHold = !(cameraIncomingCurve || boneIncomingCurve);
                    if (tailHold)
                    {
                        int last = projectLast ??= Clock.Last(t.Doc, Clock.Tracks(t));
                        Require(last < scope.End, "interpolation outside selection");
                        end = Math.Max(0, last);
                    }
                    else
                    {
                        end = 0;
                    }
                }
            }
            else
            {
                int prev = keys[i - 1].Frame;
                int minPrev = Math.Min(prev, To(e.Track, prev));
                Require(minPrev < int.MaxValue, "integer frame");
                start = minPrev + 1;
                tailHold = !(cameraIncomingCurve || boneIncomingCurve);
                if (tailHold)
                {
                    int last = projectLast ??= Clock.Last(t.Doc, Clock.Tracks(t));
                    Require(last < scope.End, "interpolation outside selection");
                    end = Math.Max(Math.Max(key.Frame, To(e.Track, key.Frame)), last);
                }
                else
                {
                    end = key.Frame;
                }
            }
            Require(start >= scope.Start && end <= scope.End && key.Frame < scope.End, "interpolation outside selection");
            if (e.Action == "move")
            {
                int targetFrame = To(e.Track, key.Frame);
                Require(targetFrame >= scope.Start && targetFrame < scope.End, "interpolation outside selection");
                if (i + 1 == keys.Length && key is PmmBoneKeyframe or PmmMorphKeyframe)
                {
                    int modelLast = t.Doc.Models.Single(m => m.Index == ActorOf(e.Track)).LastFrame;
                    Require(targetFrame <= modelLast, "interpolation outside selection");
                }
            }
            foreach (var g in scope.Locks)
                Require(g.Track != e.Track || start >= g.End || (!tailHold && end <= g.Start && key.Frame < g.Start), "manual lock " + g.Track + " affected by frame " + e.Frame);
            var v = e.Values;
            Require(v.Length == (IsCurve(e.Action) || e.Action == "localQuaternion" ? 4 : 1), "invalid arity");
            // Additional PMM 0002 records have a 16-byte linked-key header; initial records omit the 4-byte object id.
            int offset = checked((int)key.Offset - (isInitial ? 4 : 0));
            byte[] bytes;
            object before;
            object after = v;
            switch (key, e.Action)
            {
                case (PmmBoneKeyframe b, "localQuaternion"):
                    int trackActor = ActorOf(e.Track);
                    int winStart = Math.Max(0, start - 1);
                    int winEnd = tailHold ? int.MaxValue : Math.Max(end, b.Frame);
                    var target = LocalRotation.Target(t, trackActor, e.Track, b.Rotation, v, winStart, winEnd);
                    if (i > 0) arcs.Add((trackActor, (PmmBoneKeyframe)keys[i - 1], b));
                    if (i + 1 < keys.Length) arcs.Add((trackActor, b, (PmmBoneKeyframe)keys[i + 1]));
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
                    long moveEnd = i + 1 < keys.Length
                        ? end
                        : Math.Min((long)scope.End, (long)t.Doc.Models.Single(m => m.Index == ActorOf(e.Track)).LastFrame + 1);
                    Require(double.IsFinite(v[0]) && Math.Floor(v[0]) == v[0] && v[0] >= start && v[0] < moveEnd, "crossing or duplicate key");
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
        foreach (var group in arcs.GroupBy(a => a.Actor))
            LocalRotation.CheckArcs(
                updated.Models.Single(m => m.Index == group.Key),
                group.Select(a => (a.Left, a.Right)).ToList());
        foreach (var m in updated.Models)
            Yukiori.Application.PmmMotionAdapter.ResolveTracks(m.InitialMorphKeyframes, m.MorphKeyframes, m.MorphNames.Count, "morph");
        return (result, report);
    }
}
