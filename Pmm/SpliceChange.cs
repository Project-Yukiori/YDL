using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;

[JsonConverter(typeof(SpliceCurvesConverter))]
sealed record SpliceCurves(
    int[]? X = null,
    int[]? Y = null,
    int[]? Z = null,
    int[]? Rotation = null,
    int[]? Distance = null,
    int[]? Fov = null,
    int[]? Raw = null)
{
    public byte[] ApplyTo(byte[] baseInterp, bool camera)
    {
        int expected = camera ? 24 : 16;
        Require(baseInterp.Length == expected, "invalid base interpolation");
        var result = baseInterp.ToArray();
        if (Raw != null)
        {
            Require(Raw.Length == expected && Raw.All(b => b is >= 0 and <= 127), "invalid curve");
            for (int i = 0; i < expected; i++) result[i] = (byte)Raw[i];
            return result;
        }
        if (!camera) Require(Distance == null && Fov == null, "unsupported curve channel for bone");
        void CopyChannel(int[]? ch, int offset)
        {
            if (ch == null) return;
            Require(ch.Length == 4 && ch.All(b => b is >= 0 and <= 127), "invalid curve");
            for (int i = 0; i < 4; i++) result[offset + i] = (byte)ch[i];
        }
        CopyChannel(X, 0);
        CopyChannel(Y, 4);
        CopyChannel(Z, 8);
        CopyChannel(Rotation, 12);
        if (camera)
        {
            CopyChannel(Distance, 16);
            CopyChannel(Fov, 20);
        }
        return result;
    }
}

sealed class SpliceCurvesConverter : JsonConverter<SpliceCurves>
{
    static int[] ReadIntArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("expected integer array");
        var list = new List<int>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return list.ToArray();
            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int v))
                throw new JsonException("expected integer");
            list.Add(v);
        }
        throw new JsonException("unexpected end of JSON array");
    }

    public override SpliceCurves Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
            return new SpliceCurves(Raw: ReadIntArray(ref reader));
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("expected curves object or byte array");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int[]? x = null, y = null, z = null, rotation = null, distance = null, fov = null;
        bool closed = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) { closed = true; break; }
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("expected property name");
            string name = reader.GetString()!;
            if (name is not ("x" or "y" or "z" or "rotation" or "distance" or "fov"))
                throw Program.SafeUnmappedProperty("unknown curve property (allowed: x, y, z, rotation, distance, fov)");
            if (!seen.Add(name)) throw new JsonException("duplicate curve property: " + name);
            if (!reader.Read()) throw new JsonException("unexpected end of JSON");
            if (reader.TokenType == JsonTokenType.Null)
                throw new JsonException("null curve property: " + name);
            switch (name)
            {
                case "x": x = ReadIntArray(ref reader); break;
                case "y": y = ReadIntArray(ref reader); break;
                case "z": z = ReadIntArray(ref reader); break;
                case "rotation": rotation = ReadIntArray(ref reader); break;
                case "distance": distance = ReadIntArray(ref reader); break;
                case "fov": fov = ReadIntArray(ref reader); break;
            }
        }
        if (!closed) throw new JsonException("unexpected end of curves object");
        return new SpliceCurves(x, y, z, rotation, distance, fov);
    }

    public override void Write(Utf8JsonWriter writer, SpliceCurves value, JsonSerializerOptions options)
    {
        if (value.Raw != null)
        {
            JsonSerializer.Serialize(writer, value.Raw, options);
            return;
        }
        writer.WriteStartObject();
        void WriteProp(string name, int[]? arr)
        {
            if (arr == null) return;
            writer.WritePropertyName(name);
            JsonSerializer.Serialize(writer, arr, options);
        }
        WriteProp("x", value.X);
        WriteProp("y", value.Y);
        WriteProp("z", value.Z);
        WriteProp("rotation", value.Rotation);
        WriteProp("distance", value.Distance);
        WriteProp("fov", value.Fov);
        writer.WriteEndObject();
    }
}

record SpliceOutsideParent(int Model, int Bone);

sealed class SpliceOutsideParentMapConverter : JsonConverter<Dictionary<string, SpliceOutsideParent?>>
{
    public override Dictionary<string, SpliceOutsideParent?> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("outsideParents must be an object");
        var map = new Dictionary<string, SpliceOutsideParent?>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return map;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("expected outsideParents property name");
            string key = reader.GetString()!;
            if (map.ContainsKey(key))
                throw new JsonException("duplicate outsideParents property");
            if (!reader.Read())
                throw new JsonException("unexpected end of JSON");
            if (reader.TokenType == JsonTokenType.Null)
            {
                map.Add(key, null);
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                var target = Workspace.DeserializeWithType<SpliceOutsideParent>(ref reader, options)
                    ?? throw new JsonException("invalid outsideParent target");
                map.Add(key, target);
            }
            else
            {
                throw new JsonException("outsideParent value must be an object or null");
            }
        }
        throw new JsonException("unexpected end of JSON");
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, SpliceOutsideParent?> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (k, v) in value)
        {
            writer.WritePropertyName(k);
            if (v is null) writer.WriteNullValue();
            else JsonSerializer.Serialize(writer, v, options);
        }
        writer.WriteEndObject();
    }
}

record SpliceEnvelopeSpec(
    int Onset,
    int Peak,
    double Weight,
    int Release,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HoldUntil = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Settle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SettleWeight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ReleaseTo = null);

record SpliceCameraPose(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? LookAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleDeg = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleRad = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Distance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Fov = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Perspective = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCurves? Curves = null);

record SpliceKeySpec(
    int Frame,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? Position = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? X = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Y = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Z = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? RotationQuat = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? RotationDeg = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PhysicsDisabled = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Weight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? LookAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleDeg = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleRad = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Distance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Fov = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Perspective = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCurves? Curves = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Visible = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, bool>? Ik = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] [property: JsonConverter(typeof(SpliceOutsideParentMapConverter))] Dictionary<string, SpliceOutsideParent?>? OutsideParents = null);

record SpliceCutSpec(
    int Frame,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCameraPose? From = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCameraPose? To = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? LookAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleDeg = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleRad = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Distance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Fov = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Perspective = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCurves? Curves = null);

readonly record struct SpliceInterval(int Left, int Right, bool Tail, bool ModifiedLeft);

// Preserve exact wire serialization of the original 7 properties when new optional properties are omitted.
record SpliceOp(
    string Track,
    string Action,
    int Frame = 0,
    double? Value = null,
    int? End = null,
    int? Step = null,
    CurveLimit? Limit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? Position = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? X = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Y = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Z = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? RotationQuat = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? RotationDeg = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PhysicsDisabled = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Weight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? LookAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleDeg = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? AngleRad = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Distance = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Fov = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Perspective = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCurves? Curves = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Visible = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, bool>? Ik = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] [property: JsonConverter(typeof(SpliceOutsideParentMapConverter))] Dictionary<string, SpliceOutsideParent?>? OutsideParents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCameraPose? From = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCameraPose? To = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceKeySpec[]? Keys = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceCutSpec[]? Cuts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DeclareCut = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HoldUntil = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Onset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Peak = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Settle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SettleWeight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Release = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ReleaseTo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpliceEnvelopeSpec[]? Envelopes = null);

record SpliceRequest(
    string Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Actor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelSha256 = null,
    long SampleBudget = 100000,
    SpliceOp[]? Operations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ModelSha256ByActor = null);

record SpliceStep(SpliceRequest Splice, string Output);

sealed record SpliceChange(
    SpliceOp Op,
    SplicePartitionKind Kind,
    int? ActorIndex,
    PmmKeyframe[] Before,
    PmmKeyframe[] After,
    int Left,
    int Right,
    bool Tail,
    bool ModifiedLeft,
    int ReportFrame,
    SpliceCurve Original,
    int[]? DeclaredCuts = null,
    SpliceInterval[]? Intervals = null)
{
    sealed record Payload(
        int Frame,
        double? Value,
        double[]? Position,
        double? X,
        double? Y,
        double? Z,
        double[]? RotationQuat,
        double[]? RotationDeg,
        bool? PhysicsDisabled,
        double? Weight,
        double[]? LookAt,
        double[]? AngleDeg,
        double[]? AngleRad,
        double? Distance,
        double? Fov,
        bool? Perspective,
        SpliceCurves? Curves,
        bool? Visible,
        Dictionary<string, bool>? Ik,
        Dictionary<string, SpliceOutsideParent?>? OutsideParents)
    {
        public static Payload FromOp(SpliceOp op) => new(
            op.Frame, op.Value, op.Position, op.X, op.Y, op.Z, op.RotationQuat, op.RotationDeg,
            op.PhysicsDisabled, op.Weight, op.LookAt, op.AngleDeg, op.AngleRad, op.Distance,
            op.Fov, op.Perspective, op.Curves, op.Visible, op.Ik, op.OutsideParents);

        public static Payload FromSpec(SpliceKeySpec k) => new(
            k.Frame, k.Value, k.Position, k.X, k.Y, k.Z, k.RotationQuat, k.RotationDeg,
            k.PhysicsDisabled, k.Weight, k.LookAt, k.AngleDeg, k.AngleRad, k.Distance,
            k.Fov, k.Perspective, k.Curves, k.Visible, k.Ik, k.OutsideParents);

        public static Payload FromCameraPose(int frame, SpliceCameraPose? pose) => new(
            frame, null, null, null, null, null, null, null, null, null,
            pose?.LookAt, pose?.AngleDeg, pose?.AngleRad, pose?.Distance,
            pose?.Fov, pose?.Perspective, pose?.Curves, null, null, null);

        public static Payload FromCutSpec(SpliceCutSpec c) => new(
            c.Frame, null, null, null, null, null, null, null, null, null,
            c.LookAt, c.AngleDeg, c.AngleRad, c.Distance,
            c.Fov, c.Perspective, c.Curves, null, null, null);

        public static Payload FromMorphKey(int frame, double weight) => new(
            frame, null, null, null, null, null, null, null, null, weight,
            null, null, null, null, null, null, null, null, null, null);

        public bool HasAnyField =>
            Value != null || Position != null || X != null || Y != null || Z != null ||
            RotationQuat != null || RotationDeg != null || PhysicsDisabled != null || Weight != null ||
            LookAt != null || AngleDeg != null || AngleRad != null || Distance != null ||
            Fov != null || Perspective != null || Curves != null ||
            Visible != null || Ik != null || OutsideParents != null;

        public bool HasCameraField =>
            LookAt != null || AngleDeg != null || AngleRad != null || Distance != null ||
            Fov != null || Perspective != null || Curves != null;

        public bool HasNonCameraField =>
            Value != null || Position != null || X != null || Y != null || Z != null ||
            RotationQuat != null || RotationDeg != null || PhysicsDisabled != null || Weight != null ||
            Visible != null || Ik != null || OutsideParents != null;
    }

    static float ToFloat(double d, string error)
    {
        Require(double.IsFinite(d), error);
        float f = (float)d;
        Require(float.IsFinite(f), error);
        return f;
    }

    static Vector3 ParseVec3(double[] arr, string error)
    {
        Require(arr.Length == 3, error);
        return new Vector3(ToFloat(arr[0], error), ToFloat(arr[1], error), ToFloat(arr[2], error));
    }

    static void ValidatePayloadForKind(Payload p, SplicePartitionKind kind)
    {
        switch (kind)
        {
            case SplicePartitionKind.Bone:
                Require(p.Weight == null && p.LookAt == null && p.AngleDeg == null && p.AngleRad == null &&
                    p.Distance == null && p.Fov == null && p.Perspective == null &&
                    p.Visible == null && p.Ik == null && p.OutsideParents == null,
                    "unexpected payload for bone");
                Require(!(p.Position != null && (p.X != null || p.Y != null || p.Z != null)),
                    "cannot specify both position and x/y/z");
                int rotCount = (p.Value != null ? 1 : 0) + (p.RotationQuat != null ? 1 : 0) + (p.RotationDeg != null ? 1 : 0);
                Require(rotCount <= 1, "conflicting rotation fields");
                break;
            case SplicePartitionKind.Morph:
                Require(p.Position == null && p.X == null && p.Y == null && p.Z == null &&
                    p.RotationQuat == null && p.RotationDeg == null && p.PhysicsDisabled == null &&
                    p.LookAt == null && p.AngleDeg == null && p.AngleRad == null &&
                    p.Distance == null && p.Fov == null && p.Perspective == null && p.Curves == null &&
                    p.Visible == null && p.Ik == null && p.OutsideParents == null,
                    "unexpected payload for morph");
                Require(!(p.Value != null && p.Weight != null), "cannot specify both weight and value");
                break;
            case SplicePartitionKind.Camera:
                Require(!p.HasNonCameraField, "unexpected payload for camera");
                Require(!(p.AngleDeg != null && p.AngleRad != null), "cannot specify both angleDeg and angleRad");
                break;
            case SplicePartitionKind.State:
                Require(p.Value == null && p.Position == null && p.X == null && p.Y == null && p.Z == null &&
                    p.RotationQuat == null && p.RotationDeg == null && p.PhysicsDisabled == null &&
                    p.Weight == null && p.LookAt == null && p.AngleDeg == null && p.AngleRad == null &&
                    p.Distance == null && p.Fov == null && p.Perspective == null && p.Curves == null,
                    "unexpected payload for state");
                break;
        }
    }

    internal static bool HasActiveOutsideParentSlot(PmmModel model, int slot)
    {
        if ((uint)slot >= (uint)model.OutsideParentSubjectBoneIndices.Count) return false;
        if (slot < model.InitialModelKeyframe.OutsideParents.Count &&
            model.InitialModelKeyframe.OutsideParents[slot].ModelIndex != -1)
            return true;
        foreach (var k in model.ModelKeyframes)
        {
            if (slot < k.OutsideParents.Count && k.OutsideParents[slot].ModelIndex != -1)
                return true;
        }
        if (slot < model.OutsideParentStates.Count &&
            model.OutsideParentStates[slot].Parent.ModelIndex != -1)
            return true;
        return false;
    }

    internal static bool HasActiveOutsideParent(PmmModel model, int boneIndex)
    {
        for (int s = 0; s < model.OutsideParentSubjectBoneIndices.Count; s++)
        {
            int subject = model.OutsideParentSubjectBoneIndices[s];
            if (subject == boneIndex || subject == -1)
            {
                if (HasActiveOutsideParentSlot(model, s))
                    return true;
            }
        }
        return false;
    }

    internal static bool HasActiveWholeModelOutsideParent(PmmModel model)
    {
        for (int s = 0; s < model.OutsideParentSubjectBoneIndices.Count; s++)
        {
            if (model.OutsideParentSubjectBoneIndices[s] == -1 && HasActiveOutsideParentSlot(model, s))
                return true;
        }
        return false;
    }

    static int ResolveSlot(Template t, PmmModel model, IReadOnlyList<int> indices, string key, string label, bool allowWholeModel = false)
    {
        Require(!string.IsNullOrEmpty(key), "unknown " + label + " " + key);
        if (key.StartsWith("slot:", StringComparison.Ordinal))
        {
            Require(int.TryParse(key.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int slot) &&
                key == $"slot:{slot}" && (uint)slot < (uint)indices.Count, "unknown " + label + " " + key);
            return slot;
        }
        if (allowWholeModel && (key == "-1" || string.Equals(key, "model", StringComparison.OrdinalIgnoreCase)))
        {
            var matches = new List<int>();
            for (int s = 0; s < indices.Count; s++)
                if (indices[s] == -1) matches.Add(s);
            Require(matches.Count == 1, matches.Count == 0 ? "unknown " + label + " " + key : "ambiguous " + label + " " + key);
            return matches[0];
        }
        if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int boneIdx) &&
            key == boneIdx.ToString(CultureInfo.InvariantCulture))
        {
            var matches = new List<int>();
            for (int s = 0; s < indices.Count; s++)
                if (indices[s] == boneIdx) matches.Add(s);
            Require(matches.Count == 1, matches.Count == 0 ? "unknown " + label + " " + key : "ambiguous " + label + " " + key);
            return matches[0];
        }
        var pmx = t.Models[model.Index].Model;
        var nameMatches = new List<int>();
        for (int s = 0; s < indices.Count; s++)
        {
            int b = indices[s];
            if (b < 0 || b >= model.BoneNames.Count) continue;
            string pmmName = model.BoneNames[b].Value;
            string pmxName = pmx.Bones[t.Bound($"m{model.Index}/b{b}").PmxIndex].Name;
            if (string.Equals(pmmName, key, StringComparison.Ordinal) ||
                string.Equals(pmxName, key, StringComparison.Ordinal))
                nameMatches.Add(s);
        }
        Require(nameMatches.Count == 1, nameMatches.Count == 0 ? "unknown " + label + " " + key : "ambiguous " + label + " " + key);
        return nameMatches[0];
    }

    static PmmOutsideParent ResolveOutsideParentTarget(Template t, SpliceOutsideParent? target)
    {
        if (target == null || (target.Model == -1 && target.Bone == -1))
            return new PmmOutsideParent(0, -1, -1);
        if (target.Model == -2 && target.Bone == -1)
            return new PmmOutsideParent(0, -2, -1);
        Require(target.Model >= 0, "invalid outside parent target");
        var targetModel = t.Doc.Models.FirstOrDefault(m => m.Index == target.Model);
        Require(targetModel != null && target.Bone >= 0 && target.Bone < targetModel.BoneNames.Count,
            "invalid outside parent target");
        return new PmmOutsideParent(0, target.Model, target.Bone);
    }

    public static SpliceChange PlanChange(Template t, Scope scope, SpliceOp op, int last, ref long budget, bool replayStandalone)
    {
        string track = op.Track;
        Require(scope.Tracks.Contains(track), "outside splice selection");
        SplicePartitionKind kind;
        int? actorIndex;
        PmmModel? model;
        PmmKeyframe[] keys;
        if (track == "camera")
        {
            kind = SplicePartitionKind.Camera;
            actorIndex = null;
            model = null;
            keys = t.Tracks["camera"];
            Require(keys.Length > 0 && keys[0].Frame == 0 && keys[0].ObjectIndex == 0 && keys[0] is PmmCameraKeyframe,
                "unsupported initial key");
        }
        else if (Clock.TryParseStateTrack(track, out int stateActor))
        {
            Require(scope.AllowsActor(stateActor), "outside splice selection");
            if (!Clock.TryGetTrack(t, track, out var stateKeys))
                throw new InvalidDataException("outside splice selection");
            keys = stateKeys;
            kind = SplicePartitionKind.State;
            actorIndex = stateActor;
            model = t.Doc.Models.Single(m => m.Index == stateActor);
            Require(keys.Length > 0 && keys[0].Frame == 0 && keys[0].ObjectIndex == 0 && keys[0] is PmmModelKeyframe,
                "unsupported initial key");
        }
        else if (Clock.TryParseActorTrack(track, out int trackActor))
        {
            Require(scope.AllowsActor(trackActor), "outside splice selection");
            if (!t.Tracks.TryGetValue(track, out var foundKeys))
                throw new InvalidDataException("outside splice selection");
            keys = foundKeys;
            actorIndex = trackActor;
            model = t.Doc.Models.Single(m => m.Index == trackActor);
            bool bone = keys[0] is PmmBoneKeyframe;
            kind = bone ? SplicePartitionKind.Bone : SplicePartitionKind.Morph;
            int slot = keys[0].ObjectIndex;
            Require(keys[0].Frame == 0 && track == $"m{trackActor}/{(bone ? "b" : "f")}{slot}", "unsupported initial key");
            if (kind == SplicePartitionKind.Morph && t.IsAmbiguousMorph(track))
                _ = t.Bound(track);
        }
        else
        {
            throw new InvalidDataException("outside splice selection");
        }

        string action = op.Action;
        Require(action is "insert" or "delete" or "resample" or "append" or "upsert" or "cut" or "envelope", "unknown splice action");

        // Preserve strict legacy constraint/outside-parent restrictions for insert/delete/resample.
        if (kind == SplicePartitionKind.Bone && action is "insert" or "delete" or "resample")
        {
            int slot = keys[0].ObjectIndex;
            // Older standalone histories only guarded explicit subjects. Replay
            // still verifies the exact native result against the stored digest.
            bool legacySubject = replayStandalone && !model!.OutsideParentSubjectBoneIndices.Contains(slot);
            Require(!model!.ConstraintBoneIndices.Contains(slot) && (legacySubject || !HasActiveOutsideParent(model, slot)),
                "cannot splice constraint or outside-parent subject");
        }
        if (action == "resample")
            Require(kind is SplicePartitionKind.Bone or SplicePartitionKind.Morph, "unsupported splice action for track");
        if (action == "cut")
            Require(kind == SplicePartitionKind.Camera, "cut requires camera track");
        if (action == "envelope")
            Require(kind == SplicePartitionKind.Morph, "envelope requires morph track");

        bool hasInlineEnvelopeFields = op.HoldUntil != null || op.Onset != null || op.Peak != null ||
            op.Settle != null || op.SettleWeight != null || op.Release != null || op.ReleaseTo != null;
        bool hasEnvelopeFields = hasInlineEnvelopeFields || op.Envelopes != null;
        Require(action == "resample" || (op.End == null && op.Step == null && op.Limit == null), "unexpected sample options");
        Require(action == "cut" || (op.From == null && op.To == null && op.Cuts == null && op.DeclareCut == null), "unexpected cut options");
        Require(action == "envelope" || !hasEnvelopeFields, "unexpected envelope options");

        var topPayload = Payload.FromOp(op);
        if (action == "cut" && op.Cuts != null)
        {
            Require(op.Frame == 0 && op.From == null && op.To == null && op.Keys == null && !topPayload.HasAnyField,
                "conflicting camera cut fields");
        }

        Require(action is "append" or "upsert" || op.Keys == null, "unexpected keys array");
        Require(action is "insert" or "append" or "upsert" || op.Value == null, "unexpected value");

        if (action is "delete" or "resample")
            Require(!topPayload.HasAnyField, "unexpected value");

        Payload[] specs = [];
        (int Frame, bool HasFrom, Payload From, Payload To)[] cutItems = [];
        SpliceEnvelopeSpec[] envelopeItems = [];
        if (action is "insert" or "append" or "upsert")
        {
            if (op.Keys != null)
            {
                Require(op.Keys.Length > 0 && op.Keys.All(k => k != null), "empty splice keys");
                Require(op.Frame == 0 && !topPayload.HasAnyField, "cannot specify both top-level payload and keys");
                specs = op.Keys.Select(Payload.FromSpec).ToArray();
                for (int k = 1; k < specs.Length; k++)
                    Require(specs[k].Frame > specs[k - 1].Frame, "duplicate or unsorted splice frames");
            }
            else
            {
                specs = [topPayload];
            }
            foreach (var spec in specs) ValidatePayloadForKind(spec, kind);
        }
        else if (action == "envelope")
        {
            Require(op.Frame == 0, "unexpected frame for envelope");
            Require(!(topPayload with { Weight = null }).HasAnyField, "unexpected payload for envelope");
            if (op.Envelopes != null)
            {
                Require(!hasInlineEnvelopeFields && op.Weight == null, "conflicting envelope fields");
                Require(op.Envelopes.Length > 0 && op.Envelopes.All(e => e != null), "empty morph envelopes");
                envelopeItems = op.Envelopes;
            }
            else
            {
                if (op.Onset is not int onset || op.Peak is not int peak ||
                    op.Weight is not double weight || op.Release is not int release)
                    throw new InvalidDataException("incomplete morph envelope");
                envelopeItems =
                [
                    new SpliceEnvelopeSpec(
                        onset,
                        peak,
                        weight,
                        release,
                        op.HoldUntil,
                        op.Settle,
                        op.SettleWeight,
                        op.ReleaseTo)
                ];
            }

            var expanded = new List<Payload>(envelopeItems.Length * 5);
            int? prevRelease = null;
            foreach (var env in envelopeItems)
            {
                int holdFrame = env.HoldUntil ?? env.Onset;
                Require(holdFrame >= 0 && holdFrame <= env.Onset && env.Onset < env.Peak && env.Peak < env.Release,
                    "invalid envelope frames");
                if (env.Settle is int settleFrame)
                    Require(settleFrame > env.Peak && settleFrame < env.Release, "invalid envelope frames");
                else
                    Require(env.SettleWeight == null, "settleWeight requires settle");
                if (prevRelease.HasValue)
                    Require(prevRelease.Value < holdFrame, "overlapping or unsorted morph envelopes");
                prevRelease = env.Release;

                double peakWeight = env.Weight;
                double baseWeight = env.ReleaseTo ?? 0.0;
                double settleWeight = env.SettleWeight ?? peakWeight;
                Require(double.IsFinite(peakWeight) && peakWeight is >= 0 and <= 1 &&
                    double.IsFinite(baseWeight) && baseWeight is >= 0 and <= 1 &&
                    double.IsFinite(settleWeight) && settleWeight is >= 0 and <= 1,
                    "invalid or lossy weight");

                if (env.HoldUntil is int h && h < env.Onset)
                    expanded.Add(Payload.FromMorphKey(h, baseWeight));
                expanded.Add(Payload.FromMorphKey(env.Onset, baseWeight));
                expanded.Add(Payload.FromMorphKey(env.Peak, peakWeight));
                if (env.Settle is int s)
                    expanded.Add(Payload.FromMorphKey(s, settleWeight));
                expanded.Add(Payload.FromMorphKey(env.Release, baseWeight));
            }
            specs = expanded.ToArray();
        }
        else if (action == "cut")
        {
            if (op.Cuts != null)
            {
                Require(op.Cuts.Length > 0 && op.Cuts.All(c => c != null), "invalid camera cuts");
                var parsedCuts = new List<(int Frame, bool HasFrom, Payload From, Payload To)>(op.Cuts.Length);
                foreach (var c in op.Cuts)
                {
                    var cTop = Payload.FromCutSpec(c);
                    Require(!(c.To != null && cTop.HasCameraField), "cannot specify both to and top-level camera fields");
                    Require(c.Frame >= 0 && c.Frame < int.MaxValue, "invalid cut frame");
                    var cFrom = Payload.FromCameraPose(c.Frame, c.From);
                    var cTo = c.To != null
                        ? Payload.FromCameraPose(c.Frame + 1, c.To)
                        : cTop with { Frame = c.Frame + 1 };
                    ValidatePayloadForKind(cFrom, SplicePartitionKind.Camera);
                    ValidatePayloadForKind(cTo, SplicePartitionKind.Camera);
                    parsedCuts.Add((c.Frame, c.From != null, cFrom, cTo));
                }
                parsedCuts.Sort((a, b) => a.Frame.CompareTo(b.Frame));
                for (int ci = 1; ci < parsedCuts.Count; ci++)
                {
                    Require(parsedCuts[ci].Frame != parsedCuts[ci - 1].Frame, "duplicate camera cut frame");
                    Require(parsedCuts[ci].Frame - parsedCuts[ci - 1].Frame >= 2, "adjacent camera cuts");
                }
                cutItems = parsedCuts.ToArray();
            }
            else
            {
                Require(!topPayload.HasNonCameraField, "unexpected payload for camera");
                Require(!(op.To != null && topPayload.HasCameraField), "cannot specify both to and top-level camera fields");
                Require(op.Frame >= 0 && op.Frame < int.MaxValue, "invalid cut frame");
                var cutFrom = Payload.FromCameraPose(op.Frame, op.From);
                var cutTo = op.To != null
                    ? Payload.FromCameraPose(op.Frame + 1, op.To)
                    : topPayload with { Frame = op.Frame + 1 };
                ValidatePayloadForKind(cutFrom, SplicePartitionKind.Camera);
                ValidatePayloadForKind(cutTo, SplicePartitionKind.Camera);
                cutItems = [(op.Frame, op.From != null, cutFrom, cutTo)];
            }
        }

        int left, right;
        bool tail = false;
        bool modifiedLeft = false;
        int reportFrame = op.Frame;
        int frame = op.Frame;
        SpliceInterval[]? intervals = null;

        switch (action)
        {
            case "insert":
            {
                int i = Array.FindIndex(keys, k => k.Frame >= frame);
                Require(i > 0 && keys[i].Frame > frame, "need empty interior frame");
                if (kind == SplicePartitionKind.State) { left = frame; right = keys[i].Frame; modifiedLeft = true; }
                else { left = keys[i - 1].Frame; right = keys[i].Frame; }
                break;
            }
            case "delete":
            {
                int i = Array.FindIndex(keys, k => k.Frame >= frame);
                Require(i > 0 && keys[i].Frame == frame, "missing or initial key");
                if (kind is SplicePartitionKind.Bone or SplicePartitionKind.Morph)
                    Require(keys.Length > 2, "cannot delete only additional key");
                if (kind == SplicePartitionKind.Camera)
                    Require(!(scope.Cuts ?? []).Any(c => c == frame || c == frame - 1), "cannot delete declared camera hard cut");
                tail = i == keys.Length - 1;
                if (kind == SplicePartitionKind.State)
                {
                    left = frame;
                    right = tail ? last : keys[i + 1].Frame;
                    modifiedLeft = true;
                }
                else
                {
                    left = keys[i - 1].Frame;
                    right = tail ? last : keys[i + 1].Frame;
                }
                break;
            }
            case "resample":
            {
                int i = Array.FindIndex(keys, k => k.Frame >= frame);
                Require(i >= 0 && keys[i].Frame == frame && op.End > frame && keys.Any(k => k.Frame == op.End) &&
                    op.Step > 0 && op.Limit is { Degrees: >= 0, Position: >= 0, Weight: >= 0 } limit &&
                    double.IsFinite(limit.Degrees + limit.Position + limit.Weight),
                    "need two keyed anchors, step and error limits");
                left = frame;
                right = op.End!.Value;
                break;
            }
            case "append":
            {
                reportFrame = specs[0].Frame;
                int minF = specs[0].Frame, maxF = specs[^1].Frame;
                Require(minF > keys[^1].Frame, "need frame after last key");
                Require(minF >= scope.Start && maxF < scope.End, "influence outside splice selection");
                tail = true;
                if (kind == SplicePartitionKind.State)
                {
                    left = minF;
                    right = Math.Max(last, maxF);
                    modifiedLeft = true;
                }
                else
                {
                    left = keys[^1].Frame;
                    right = Math.Max(last, maxF);
                }
                break;
            }
            case "upsert":
            {
                reportFrame = specs[0].Frame;
                int minF = specs[0].Frame, maxF = specs[^1].Frame;
                Require(minF >= scope.Start && maxF < scope.End, "influence outside splice selection");
                if (kind == SplicePartitionKind.State)
                {
                    left = minF;
                    modifiedLeft = true;
                }
                else
                {
                    var prevKey = keys.LastOrDefault(k => k.Frame < minF);
                    if (prevKey != null) { left = prevKey.Frame; modifiedLeft = false; }
                    else { left = 0; modifiedLeft = true; }
                }
                var nextKey = keys.FirstOrDefault(k => k.Frame > maxF);
                if (nextKey != null) { right = nextKey.Frame; tail = false; }
                else { right = Math.Max(last, maxF); tail = true; }
                break;
            }
            case "cut":
            {
                reportFrame = cutItems[0].Frame + 1;
                var rawIntervals = new List<SpliceInterval>(cutItems.Length);
                foreach (var item in cutItems)
                {
                    int f0 = item.Frame, f1 = item.Frame + 1;
                    Require(f0 >= scope.Start && f1 < scope.End, "influence outside splice selection");
                    var prevKey = keys.LastOrDefault(k => k.Frame < f0);
                    int cLeft;
                    bool cModifiedLeft;
                    if (prevKey != null) { cLeft = prevKey.Frame; cModifiedLeft = false; }
                    else { cLeft = 0; cModifiedLeft = true; }
                    var nextKey = keys.FirstOrDefault(k => k.Frame > f1);
                    int cRight;
                    bool cTail;
                    if (nextKey != null) { cRight = nextKey.Frame; cTail = false; }
                    else { cRight = Math.Max(last, f1); cTail = true; }
                    Require(cLeft >= scope.Start && (cTail ? cRight < scope.End : cRight <= scope.End),
                        "influence outside splice selection");
                    foreach (var g in scope.Locks)
                    {
                        bool safe = g.Track != track || g.End <= cLeft || (!cTail && g.Start > cRight);
                        Require(safe, "manual lock in splice neighborhood");
                    }
                    rawIntervals.Add(new(cLeft, cRight, cTail, cModifiedLeft));
                }
                var merged = new List<SpliceInterval>(rawIntervals.Count);
                foreach (var iv in rawIntervals)
                {
                    if (merged.Count > 0 && iv.Left <= merged[^1].Right)
                    {
                        var prev = merged[^1];
                        merged[^1] = new(
                            prev.Left,
                            Math.Max(prev.Right, iv.Right),
                            prev.Tail || iv.Tail,
                            prev.ModifiedLeft || (iv.Left == prev.Left && iv.ModifiedLeft));
                    }
                    else
                    {
                        merged.Add(iv);
                    }
                }
                intervals = merged.ToArray();
                left = intervals[0].Left;
                right = intervals[^1].Right;
                tail = intervals[^1].Tail;
                modifiedLeft = intervals[0].ModifiedLeft;
                break;
            }
            case "envelope":
            {
                reportFrame = envelopeItems[0].Peak;
                var rawIntervals = new List<SpliceInterval>(envelopeItems.Length);
                foreach (var env in envelopeItems)
                {
                    int firstFrame = env.HoldUntil ?? env.Onset;
                    int lastFrame = env.Release;
                    Require(firstFrame >= scope.Start && lastFrame < scope.End, "influence outside splice selection");
                    var prevKey = keys.LastOrDefault(k => k.Frame < firstFrame);
                    int eLeft;
                    bool eModifiedLeft;
                    if (prevKey != null) { eLeft = prevKey.Frame; eModifiedLeft = false; }
                    else { eLeft = 0; eModifiedLeft = true; }
                    var nextKey = keys.FirstOrDefault(k => k.Frame > lastFrame);
                    int eRight;
                    bool eTail;
                    if (nextKey != null) { eRight = nextKey.Frame; eTail = false; }
                    else { eRight = Math.Max(last, lastFrame); eTail = true; }
                    Require(eLeft >= scope.Start && (eTail ? eRight < scope.End : eRight <= scope.End),
                        "influence outside splice selection");
                    foreach (var g in scope.Locks)
                    {
                        bool safe = g.Track != track || g.End <= eLeft || (!eTail && g.Start > eRight);
                        Require(safe, "manual lock in splice neighborhood");
                    }
                    rawIntervals.Add(new(eLeft, eRight, eTail, eModifiedLeft));
                }
                var merged = new List<SpliceInterval>(rawIntervals.Count);
                foreach (var iv in rawIntervals)
                {
                    if (merged.Count > 0 && iv.Left <= merged[^1].Right)
                    {
                        var prev = merged[^1];
                        merged[^1] = new(
                            prev.Left,
                            Math.Max(prev.Right, iv.Right),
                            prev.Tail || iv.Tail,
                            prev.ModifiedLeft || (iv.Left == prev.Left && iv.ModifiedLeft));
                    }
                    else
                    {
                        merged.Add(iv);
                    }
                }
                intervals = merged.ToArray();
                left = intervals[0].Left;
                right = intervals[^1].Right;
                tail = intervals[^1].Tail;
                modifiedLeft = intervals[0].ModifiedLeft;
                break;
            }
            default:
                throw new InvalidDataException("unknown splice action");
        }

        if (intervals != null)
        {
            foreach (var iv in intervals)
            {
                long count = 2L * ((long)iv.Right - iv.Left) + 1;
                Require(count <= budget, "sample budget");
                budget -= count;
            }
        }
        else
        {
            Require(left >= scope.Start && (tail ? right < scope.End : right <= scope.End), "influence outside splice selection");
            foreach (var g in scope.Locks)
            {
                bool pastSavedTail = replayStandalone && tail && action == "delete"
                    && kind is SplicePartitionKind.Bone or SplicePartitionKind.Morph && g.Start > right;
                bool safe = g.Track != track || g.End <= left || pastSavedTail
                    || (!tail && (kind == SplicePartitionKind.State ? g.Start >= right : g.Start > right));
                Require(safe, "manual lock in splice neighborhood");
            }
            long count = 2L * (right - left) + 1;
            Require(count <= budget, "sample budget");
            budget -= count;
        }

        if (kind == SplicePartitionKind.Bone && action is "insert" or "delete" or "resample")
        {
            var basisBone = (PmmBoneKeyframe)keys.Last(k => k.Frame <= left);
            Require(keys.Cast<PmmBoneKeyframe>().Where(k => k.Frame >= left && k.Frame <= right)
                .All(k => k.PhysicsDisabled == basisBone.PhysicsDisabled), "physics transition in splice");
        }

        var curve = new SpliceCurve(track, keys);
        var byFrame = new SortedDictionary<int, PmmKeyframe>();
        foreach (var k in keys) byFrame.Add(k.Frame, k);

        PmmBoneKeyframe BuildBone(int f, Payload p, PmmBoneKeyframe? existing)
        {
            Vector3 pos;
            Quaternion rot;
            byte[] interp;
            bool phys;
            if (existing != null)
            {
                pos = existing.Translation;
                rot = existing.Rotation;
                interp = existing.Interpolation.ToArray();
                phys = existing.PhysicsDisabled;
            }
            else
            {
                var sampled = curve.Read(f);
                pos = sampled.Position;
                rot = sampled.Rotation;
                interp = Plan.LinearControls(4);
                var prevBone = (PmmBoneKeyframe)byFrame.Values.Last(k => k.Frame < f);
                phys = prevBone.PhysicsDisabled;
            }
            if (p.Position != null) pos = ParseVec3(p.Position, "invalid position");
            else
            {
                if (p.X is double x) pos.X = ToFloat(x, "invalid position");
                if (p.Y is double y) pos.Y = ToFloat(y, "invalid position");
                if (p.Z is double z) pos.Z = ToFloat(z, "invalid position");
            }
            if (p.RotationQuat != null)
            {
                Require(p.RotationQuat.Length == 4 && p.RotationQuat.All(double.IsFinite), "invalid rotationQuat");
                double lenSq = p.RotationQuat[0] * p.RotationQuat[0] + p.RotationQuat[1] * p.RotationQuat[1] +
                    p.RotationQuat[2] * p.RotationQuat[2] + p.RotationQuat[3] * p.RotationQuat[3];
                Require(double.IsFinite(lenSq) && lenSq > 1e-12, "invalid rotationQuat");
                double len = Math.Sqrt(lenSq);
                rot = Quaternion.Normalize(new Quaternion(
                    (float)(p.RotationQuat[0] / len),
                    (float)(p.RotationQuat[1] / len),
                    (float)(p.RotationQuat[2] / len),
                    (float)(p.RotationQuat[3] / len)));
            }
            else if (p.RotationDeg != null)
            {
                Require(p.RotationDeg.Length == 3 && p.RotationDeg.All(double.IsFinite), "invalid rotationDeg");
                float rx = ToFloat(p.RotationDeg[0] * (Math.PI / 180.0), "invalid rotationDeg");
                float ry = ToFloat(p.RotationDeg[1] * (Math.PI / 180.0), "invalid rotationDeg");
                float rz = ToFloat(p.RotationDeg[2] * (Math.PI / 180.0), "invalid rotationDeg");
                rot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(ry, rx, rz));
            }
            else if (p.Value is double degrees)
            {
                var axis = Hinge.Axis(t, track, "Z");
                foreach (var k in keys.Cast<PmmBoneKeyframe>().Where(k => k.Frame == left || (!tail && k.Frame == right)))
                    Require(Math.Abs(Hinge.Angle(k.Rotation, axis) - degrees) < 180, "ambiguous rotation interval");
                rot = Hinge.Rotation(axis, degrees);
            }
            if (p.Curves != null) interp = p.Curves.ApplyTo(interp, camera: false);
            if (p.PhysicsDisabled is bool pd) phys = pd;
            if (existing != null &&
                pos == existing.Translation &&
                rot == existing.Rotation &&
                phys == existing.PhysicsDisabled &&
                interp.SequenceEqual(existing.Interpolation))
                return existing;
            return new PmmBoneKeyframe
            {
                Offset = existing?.Offset ?? 0,
                RecordIndex = existing?.RecordIndex ?? 0,
                ObjectIndex = existing?.ObjectIndex ?? -1,
                Frame = f,
                PreviousIndex = existing?.PreviousIndex ?? 0,
                NextIndex = existing?.NextIndex ?? 0,
                Selected = existing?.Selected ?? false,
                Translation = pos,
                Rotation = rot,
                PhysicsDisabled = phys,
                Interpolation = interp
            };
        }

        PmmMorphKeyframe BuildMorph(int f, Payload p, PmmMorphKeyframe? existing)
        {
            float weight = existing != null ? existing.Weight : curve.Read(f).Weight;
            if (p.Weight is double w)
            {
                Require(double.IsFinite(w) && w is >= 0 and <= 1, "invalid or lossy weight");
                weight = (float)w;
            }
            else if (p.Value is double specified)
            {
                weight = (float)specified;
                if (action == "insert")
                    Require(specified is >= 0 and <= 1 && Plan.CanonicalScalar(weight) == specified, "invalid or lossy weight");
                else
                    Require(double.IsFinite(specified) && specified is >= 0 and <= 1, "invalid or lossy weight");
            }
            if (existing != null && weight == existing.Weight) return existing;
            return new PmmMorphKeyframe
            {
                Offset = existing?.Offset ?? 0,
                RecordIndex = existing?.RecordIndex ?? 0,
                ObjectIndex = existing?.ObjectIndex ?? -1,
                Frame = f,
                PreviousIndex = existing?.PreviousIndex ?? 0,
                NextIndex = existing?.NextIndex ?? 0,
                Selected = existing?.Selected ?? false,
                Weight = weight
            };
        }

        PmmCameraKeyframe BuildCamera(int f, Payload p, PmmCameraKeyframe? existing, SpliceCurve sampleCurve)
        {
            Vector3 lookAt, angle;
            float distance;
            int fov, parentModel, parentBone;
            bool perspective;
            byte[] interp;
            if (existing != null)
            {
                lookAt = existing.LookAt;
                angle = existing.Angle;
                distance = existing.Distance;
                fov = existing.Fov;
                perspective = existing.Perspective;
                interp = existing.Interpolation.ToArray();
                parentModel = existing.ParentModelIndex;
                parentBone = existing.ParentBoneIndex;
            }
            else
            {
                var sampled = sampleCurve.ReadCamera(f);
                lookAt = sampled.LookAt;
                angle = sampled.Angle;
                distance = sampled.Distance;
                fov = Math.Clamp((int)Math.Round(sampled.Fov), 1, 179);
                perspective = sampled.Perspective;
                interp = Plan.LinearControls(6);
                parentModel = sampled.ParentModelIndex;
                parentBone = sampled.ParentBoneIndex;
            }
            if (p.LookAt != null) lookAt = ParseVec3(p.LookAt, "invalid lookAt");
            if (p.AngleDeg != null)
            {
                Require(p.AngleDeg.Length == 3 && p.AngleDeg.All(double.IsFinite), "invalid angleDeg");
                angle = new Vector3(
                    ToFloat(p.AngleDeg[0] * (Math.PI / 180.0), "invalid angleDeg"),
                    ToFloat(p.AngleDeg[1] * (Math.PI / 180.0), "invalid angleDeg"),
                    ToFloat(p.AngleDeg[2] * (Math.PI / 180.0), "invalid angleDeg"));
            }
            else if (p.AngleRad != null)
            {
                angle = ParseVec3(p.AngleRad, "invalid angleRad");
            }
            if (p.Distance is double d) distance = ToFloat(d, "invalid distance");
            if (p.Fov is double fv)
            {
                Require(double.IsFinite(fv) && fv is >= 1 and <= 179 && fv == Math.Truncate(fv), "invalid fov");
                fov = (int)fv;
            }
            if (p.Perspective is bool persp) perspective = persp;
            if (p.Curves != null) interp = p.Curves.ApplyTo(interp, camera: true);
            if (existing != null &&
                lookAt == existing.LookAt &&
                angle == existing.Angle &&
                distance == existing.Distance &&
                fov == existing.Fov &&
                perspective == existing.Perspective &&
                interp.SequenceEqual(existing.Interpolation))
                return existing;
            return new PmmCameraKeyframe
            {
                Offset = existing?.Offset ?? 0,
                RecordIndex = existing?.RecordIndex ?? 0,
                ObjectIndex = existing?.ObjectIndex ?? -1,
                Frame = f,
                PreviousIndex = existing?.PreviousIndex ?? 0,
                NextIndex = existing?.NextIndex ?? 0,
                Selected = existing?.Selected ?? false,
                Distance = distance,
                LookAt = lookAt,
                Angle = angle,
                ParentModelIndex = parentModel,
                ParentBoneIndex = parentBone,
                Interpolation = interp,
                Perspective = perspective,
                Fov = fov
            };
        }

        PmmModelKeyframe BuildState(int f, Payload p, PmmModelKeyframe? existing)
        {
            var sourceState = existing ?? (PmmModelKeyframe)byFrame.Values.Last(k => k.Frame < f);
            bool visible = p.Visible ?? sourceState.Visible;
            var ik = sourceState.ConstraintEnabled.ToArray();
            var ops = sourceState.OutsideParents
                .Select(o => new PmmOutsideParent(0, o.ModelIndex, o.BoneIndex))
                .ToArray();
            if (p.Ik != null)
            {
                var seenSlots = new HashSet<int>();
                foreach (var (k, v) in p.Ik)
                {
                    int slot = ResolveSlot(t, model!, model!.ConstraintBoneIndices, k, "IK bone");
                    Require(seenSlots.Add(slot), "duplicate IK bone " + k);
                    ik[slot] = v;
                }
            }
            if (p.OutsideParents != null)
            {
                var seenSlots = new HashSet<int>();
                foreach (var (k, v) in p.OutsideParents)
                {
                    int slot = ResolveSlot(t, model!, model!.OutsideParentSubjectBoneIndices, k, "outside parent subject", allowWholeModel: true);
                    Require(seenSlots.Add(slot), "duplicate outside parent subject " + k);
                    ops[slot] = ResolveOutsideParentTarget(t, v);
                }
            }
            var candidate = new PmmModelKeyframe
            {
                Offset = existing?.Offset ?? 0,
                RecordIndex = existing?.RecordIndex ?? 0,
                ObjectIndex = existing?.ObjectIndex ?? -1,
                Frame = f,
                PreviousIndex = existing?.PreviousIndex ?? 0,
                NextIndex = existing?.NextIndex ?? 0,
                Selected = existing?.Selected ?? false,
                Visible = visible,
                ConstraintEnabled = ik,
                OutsideParents = ops
            };
            if (existing != null && SpliceCurve.SameState(existing, candidate)) return existing;
            return candidate;
        }

        PmmKeyframe BuildKey(int f, Payload p, PmmKeyframe? existing) => kind switch
        {
            SplicePartitionKind.Bone => BuildBone(f, p, (PmmBoneKeyframe?)existing),
            SplicePartitionKind.Morph => BuildMorph(f, p, (PmmMorphKeyframe?)existing),
            SplicePartitionKind.Camera => BuildCamera(f, p, (PmmCameraKeyframe?)existing, curve),
            SplicePartitionKind.State => BuildState(f, p, (PmmModelKeyframe?)existing),
            _ => throw new InvalidDataException("unsupported splice partition kind")
        };

        if (action == "resample")
        {
            var emptyPayload = Payload.FromCameraPose(0, null);
            var existingMap = keys.ToDictionary(k => k.Frame);
            byFrame.Clear();
            foreach (var k in keys.Where(k => k.Frame <= left || k.Frame >= right))
                byFrame.Add(k.Frame, k);
            int step = op.Step!.Value;
            for (long f = (long)left + step; f < right; f += step)
                byFrame[(int)f] = existingMap.TryGetValue((int)f, out var k)
                    ? k
                    : BuildKey((int)f, emptyPayload with { Frame = (int)f }, null);
        }
        else if (action == "delete")
        {
            byFrame.Remove(frame);
        }
        else if (action == "cut")
        {
            for (int ci = 0; ci < cutItems.Length; ci++)
            {
                var item = cutItems[ci];
                var sampleCurve = ci == 0 ? curve : new SpliceCurve(track, byFrame.Values.ToArray());
                int f0 = item.Frame, f1 = item.Frame + 1;
                if (byFrame.TryGetValue(f0, out var ex0))
                {
                    if (item.HasFrom) byFrame[f0] = BuildCamera(f0, item.From, (PmmCameraKeyframe)ex0, sampleCurve);
                }
                else
                {
                    byFrame[f0] = BuildCamera(f0, item.From, null, sampleCurve);
                }
                byFrame[f1] = byFrame.TryGetValue(f1, out var ex1)
                    ? BuildCamera(f1, item.To, (PmmCameraKeyframe)ex1, sampleCurve)
                    : BuildCamera(f1, item.To, null, sampleCurve);
            }
        }
        else
        {
            foreach (var spec in specs)
            {
                byFrame.TryGetValue(spec.Frame, out var existing);
                byFrame[spec.Frame] = BuildKey(spec.Frame, spec, existing);
            }
        }

        var ordered = byFrame.Values.ToArray();
        Require(!keys.SequenceEqual(ordered), "unchanged key set");
        int[]? declaredCuts = action == "cut" && op.DeclareCut != false
            ? cutItems.Select(c => c.Frame).ToArray()
            : null;
        return new(op, kind, actorIndex, keys, ordered, left, right, tail, modifiedLeft, reportFrame, curve,
            declaredCuts, intervals is { Length: > 1 } ? intervals : null);
    }

    public object Check(Template output, int last)
    {
        Require(Clock.TryGetTrack(output, Op.Track, out var actual), "splice track readback mismatch");
        Require(actual.Select(k => (k.Frame, k.ObjectIndex)).SequenceEqual(After.Select(k => (k.Frame, k.ObjectIndex))),
            "splice track readback mismatch");
        var curve = new SpliceCurve(Op.Track, actual);
        object measure;
        if (Intervals is { Length: > 1 } multi)
        {
            var intervalMeasures = new object[multi.Length];
            var peak = new CurveLimit(0, 0, 0);
            long totalSamples = 0;
            for (int idx = 0; idx < multi.Length; idx++)
            {
                var iv = multi[idx];
                intervalMeasures[idx] = Original.Check(curve, iv.Left, iv.Right, last, iv.Tail, Op.Limit, iv.ModifiedLeft);
                totalSamples += 2L * ((long)iv.Right - iv.Left) + 1;
                long hStart = iv.Left * 2L, hEnd = iv.Right * 2L;
                for (long h = hStart; h <= hEnd; h++)
                {
                    double f = h * 0.5;
                    if (f > last) break;
                    var d = Kind switch
                    {
                        SplicePartitionKind.Camera => Original.ReadCamera(f).Difference(curve.ReadCamera(f)),
                        SplicePartitionKind.State => new CurveLimit(0, 0, 0),
                        _ => Original.Read(f).Difference(curve.Read(f))
                    };
                    peak = new(Math.Max(peak.Degrees, d.Degrees), Math.Max(peak.Position, d.Position), Math.Max(peak.Weight, d.Weight));
                }
            }
            object? tailHold = Tail
                ? new { frame = (double)Math.Min(Right, last), before = Original.DescribeAt(Math.Min(Right, last)), after = curve.DescribeAt(Math.Min(Right, last)) }
                : null;
            measure = new { peak, limit = Op.Limit, intervals = intervalMeasures, tailHold, samples = totalSamples };
        }
        else
        {
            measure = Original.Check(curve, Left, Right, last, Tail, Op.Limit, ModifiedLeft);
        }
        return new
        {
            Op.Track,
            Op.Action,
            Left,
            Right,
            Tail,
            oldLast = Before[^1].Frame,
            newLast = actual[^1].Frame,
            before = Original.DescribeAt(ReportFrame),
            after = curve.DescribeAt(ReportFrame),
            measure
        };
    }
}
