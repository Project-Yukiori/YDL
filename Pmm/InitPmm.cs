using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

internal sealed record InitPmmRecipe(
    int? Codepage = null,
    int? Width = null,
    int? Height = null,
    int? EndFrame = null,
    int? PhysicsMode = null,
    float? Fps = null,
    InitPmmActor[]? Actors = null,
    InitPmmCamera? Camera = null,
    InitPmmLight? Light = null,
    InitPmmGravity? Gravity = null,
    InitPmmSelfShadow? SelfShadow = null,
    bool? SeedEndFrameKeys = null);

internal sealed record InitPmmActor(
    string? Path = null,
    string? Name = null,
    string? EnglishName = null,
    float[]? Position = null,
    float[]? RotationDeg = null,
    float[]? RotationQuat = null,
    bool? Visible = null,
    bool? IkEnabled = null,
    Dictionary<string, float>? InitialMorphs = null,
    float? EdgeWidth = null,
    bool? SelfShadow = null,
    InitPmmInitialBonePoses? InitialBonePoses = null,
    InitPmmBoneKey[]? BoneKeys = null,
    InitPmmMorphKey[]? MorphKeys = null,
    InitPmmStateKey[]? StateKeys = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement[]? OutsideParentSubjects = null);

[JsonConverter(typeof(InitPmmTargetRefConverter))]
internal sealed record InitPmmTargetRef(string? Name, int? Index);

internal sealed record InitPmmBonePoseEntry(
    InitPmmTargetRef Bone,
    float[]? Position = null,
    float[]? RotationDeg = null,
    float[]? RotationQuat = null);

internal sealed record InitPmmBonePoseValue(
    float[]? Position = null,
    float[]? RotationDeg = null,
    float[]? RotationQuat = null);

[JsonConverter(typeof(InitPmmInitialBonePosesConverter))]
internal sealed record InitPmmInitialBonePoses(InitPmmBonePoseEntry[] Entries);

[JsonConverter(typeof(InitPmmBoneCurvesConverter))]
internal sealed record InitPmmBoneCurves(
    int[]? Raw = null,
    int[]? X = null,
    int[]? Y = null,
    int[]? Z = null,
    int[]? Rotation = null);

internal sealed record InitPmmBoneKey(
    InitPmmTargetRef Bone,
    int Frame,
    float[]? Position = null,
    float[]? RotationDeg = null,
    float[]? RotationQuat = null,
    InitPmmBoneCurves? Curves = null);

internal sealed record InitPmmMorphKey(
    InitPmmTargetRef Morph,
    int Frame,
    double Weight);

internal sealed record InitPmmIkEntry(string Bone, bool Enabled);

[JsonConverter(typeof(InitPmmIkMapConverter))]
internal sealed record InitPmmIkMap(InitPmmIkEntry[] Entries);

internal sealed record InitPmmOutsideParentTarget(int Model, int Bone);

internal sealed record InitPmmOutsideParentEntry(string SubjectBone, InitPmmOutsideParentTarget? Target);

[JsonConverter(typeof(InitPmmOutsideParentMapConverter))]
internal sealed record InitPmmOutsideParentMap(InitPmmOutsideParentEntry[] Entries);

internal sealed record InitPmmStateKey(
    int Frame,
    bool? Visible = null,
    InitPmmIkMap? Ik = null,
    InitPmmOutsideParentMap? OutsideParents = null);

[JsonConverter(typeof(InitPmmCameraCurvesConverter))]
internal sealed record InitPmmCameraCurves(
    int[]? Raw = null,
    int[]? X = null,
    int[]? Y = null,
    int[]? Z = null,
    int[]? Rotation = null,
    int[]? Distance = null,
    int[]? Fov = null);

internal sealed record InitPmmCameraKey(
    int Frame,
    float[]? LookAt = null,
    float[]? AngleDeg = null,
    float[]? AngleRad = null,
    double? Distance = null,
    double? Fov = null,
    bool? Perspective = null,
    InitPmmCameraCurves? Curves = null);

internal sealed record InitPmmCamera(
    float[]? LookAt = null,
    float[]? AngleDeg = null,
    float[]? AngleRad = null,
    float? Distance = null,
    int? Fov = null,
    bool? Perspective = null,
    InitPmmCameraKey[]? Keys = null);

internal sealed record InitPmmLight(
    float[]? Color = null,
    float[]? Direction = null);

internal sealed record InitPmmGravity(
    float? Acceleration = null,
    float[]? Direction = null,
    int? Noise = null,
    bool? NoiseEnabled = null);

internal sealed record InitPmmSelfShadow(
    bool? Enabled = null,
    byte? Mode = null,
    float? Distance = null);

internal sealed class InitPmmTargetRefConverter : JsonConverter<InitPmmTargetRef>
{
    private sealed record TargetRefObject(string? Name = null, int? Index = null);

    public override InitPmmTargetRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new InitPmmTargetRef(reader.GetString()!, null);
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (!reader.TryGetInt32(out int index))
                throw new JsonException("expected integer index");
            return new InitPmmTargetRef(null, index);
        }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var obj = Workspace.DeserializeWithType<TargetRefObject>(ref reader, options)
                ?? throw new JsonException("expected target object");
            if ((obj.Name is null) == (obj.Index is null))
                throw new JsonException("expected exactly one of name or index");
            return new InitPmmTargetRef(obj.Name, obj.Index);
        }
        throw new JsonException("expected name string, integer index, or {name|index} object");
    }

    public override void Write(Utf8JsonWriter writer, InitPmmTargetRef value, JsonSerializerOptions options)
    {
        if (value.Name != null) writer.WriteStringValue(value.Name);
        else if (value.Index.HasValue) writer.WriteNumberValue(value.Index.Value);
        else writer.WriteNullValue();
    }
}

internal sealed class InitPmmInitialBonePosesConverter : JsonConverter<InitPmmInitialBonePoses>
{
    public override InitPmmInitialBonePoses Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var entries = new List<InitPmmBonePoseEntry>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                    return new InitPmmInitialBonePoses(entries.ToArray());
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new JsonException("expected bone pose object");
                var entry = Workspace.DeserializeWithType<InitPmmBonePoseEntry>(ref reader, options)
                    ?? throw new JsonException("expected bone pose object");
                entries.Add(entry);
            }
            throw new JsonException("unexpected end of JSON");
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var entries = new List<InitPmmBonePoseEntry>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    return new InitPmmInitialBonePoses(entries.ToArray());
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("expected bone property name");
                string boneKey = reader.GetString()!;
                if (!reader.Read())
                    throw new JsonException("unexpected end of JSON");
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new JsonException("expected bone pose object");
                var pose = Workspace.DeserializeWithType<InitPmmBonePoseValue>(ref reader, options)
                    ?? throw new JsonException("expected bone pose object");
                entries.Add(new InitPmmBonePoseEntry(
                    new InitPmmTargetRef(boneKey, null),
                    pose.Position,
                    pose.RotationDeg,
                    pose.RotationQuat));
            }
            throw new JsonException("unexpected end of JSON");
        }

        throw new JsonException("initialBonePoses must be an object or array");
    }

    public override void Write(Utf8JsonWriter writer, InitPmmInitialBonePoses value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.Entries, options);
}

internal static class InitPmmJsonHelpers
{
    public static int[] ReadIntArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("expected integer array");
        var values = new List<int>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
                return values.ToArray();
            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int v))
                throw new JsonException("expected integer value");
            values.Add(v);
        }
        throw new JsonException("unexpected end of JSON");
    }

    public static void WriteIntArray(Utf8JsonWriter writer, int[] values)
    {
        writer.WriteStartArray();
        foreach (int v in values)
            writer.WriteNumberValue(v);
        writer.WriteEndArray();
    }
}

internal sealed class InitPmmBoneCurvesConverter : JsonConverter<InitPmmBoneCurves>
{
    public override InitPmmBoneCurves Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
            return new InitPmmBoneCurves(Raw: InitPmmJsonHelpers.ReadIntArray(ref reader));

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            int[]? x = null, y = null, z = null, rotation = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    return new InitPmmBoneCurves(X: x, Y: y, Z: z, Rotation: rotation);
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("expected curve channel name");
                string key = reader.GetString()!;
                if (key is not ("x" or "y" or "z" or "rotation"))
                    throw Program.SafeUnmappedProperty("unknown bone curve channel (allowed: x, y, z, rotation)");
                if (!seen.Add(key))
                    throw new JsonException("duplicate curve channel");
                if (!reader.Read())
                    throw new JsonException("unexpected end of JSON");
                int[]? ch = reader.TokenType == JsonTokenType.Null
                    ? null
                    : InitPmmJsonHelpers.ReadIntArray(ref reader);
                switch (key)
                {
                    case "x": x = ch; break;
                    case "y": y = ch; break;
                    case "z": z = ch; break;
                    case "rotation": rotation = ch; break;
                }
            }
            throw new JsonException("unexpected end of JSON");
        }

        throw new JsonException("bone curves must be an array or object");
    }

    public override void Write(Utf8JsonWriter writer, InitPmmBoneCurves value, JsonSerializerOptions options)
    {
        if (value.Raw != null)
        {
            InitPmmJsonHelpers.WriteIntArray(writer, value.Raw);
            return;
        }
        writer.WriteStartObject();
        if (value.X != null) { writer.WritePropertyName("x"); InitPmmJsonHelpers.WriteIntArray(writer, value.X); }
        if (value.Y != null) { writer.WritePropertyName("y"); InitPmmJsonHelpers.WriteIntArray(writer, value.Y); }
        if (value.Z != null) { writer.WritePropertyName("z"); InitPmmJsonHelpers.WriteIntArray(writer, value.Z); }
        if (value.Rotation != null) { writer.WritePropertyName("rotation"); InitPmmJsonHelpers.WriteIntArray(writer, value.Rotation); }
        writer.WriteEndObject();
    }
}

internal sealed class InitPmmCameraCurvesConverter : JsonConverter<InitPmmCameraCurves>
{
    public override InitPmmCameraCurves Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
            return new InitPmmCameraCurves(Raw: InitPmmJsonHelpers.ReadIntArray(ref reader));

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            int[]? x = null, y = null, z = null, rotation = null, distance = null, fov = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    return new InitPmmCameraCurves(X: x, Y: y, Z: z, Rotation: rotation, Distance: distance, Fov: fov);
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("expected curve channel name");
                string key = reader.GetString()!;
                if (key is not ("x" or "y" or "z" or "rotation" or "distance" or "fov"))
                    throw Program.SafeUnmappedProperty("unknown camera curve channel (allowed: x, y, z, rotation, distance, fov)");
                if (!seen.Add(key))
                    throw new JsonException("duplicate curve channel");
                if (!reader.Read())
                    throw new JsonException("unexpected end of JSON");
                int[]? ch = reader.TokenType == JsonTokenType.Null
                    ? null
                    : InitPmmJsonHelpers.ReadIntArray(ref reader);
                switch (key)
                {
                    case "x": x = ch; break;
                    case "y": y = ch; break;
                    case "z": z = ch; break;
                    case "rotation": rotation = ch; break;
                    case "distance": distance = ch; break;
                    case "fov": fov = ch; break;
                }
            }
            throw new JsonException("unexpected end of JSON");
        }

        throw new JsonException("camera curves must be an array or object");
    }

    public override void Write(Utf8JsonWriter writer, InitPmmCameraCurves value, JsonSerializerOptions options)
    {
        if (value.Raw != null)
        {
            InitPmmJsonHelpers.WriteIntArray(writer, value.Raw);
            return;
        }
        writer.WriteStartObject();
        if (value.X != null) { writer.WritePropertyName("x"); InitPmmJsonHelpers.WriteIntArray(writer, value.X); }
        if (value.Y != null) { writer.WritePropertyName("y"); InitPmmJsonHelpers.WriteIntArray(writer, value.Y); }
        if (value.Z != null) { writer.WritePropertyName("z"); InitPmmJsonHelpers.WriteIntArray(writer, value.Z); }
        if (value.Rotation != null) { writer.WritePropertyName("rotation"); InitPmmJsonHelpers.WriteIntArray(writer, value.Rotation); }
        if (value.Distance != null) { writer.WritePropertyName("distance"); InitPmmJsonHelpers.WriteIntArray(writer, value.Distance); }
        if (value.Fov != null) { writer.WritePropertyName("fov"); InitPmmJsonHelpers.WriteIntArray(writer, value.Fov); }
        writer.WriteEndObject();
    }
}

internal sealed class InitPmmIkMapConverter : JsonConverter<InitPmmIkMap>
{
    public override InitPmmIkMap Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("ik must be an object");
        var entries = new List<InitPmmIkEntry>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return new InitPmmIkMap(entries.ToArray());
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("expected IK bone property name");
            string bone = reader.GetString()!;
            if (!reader.Read())
                throw new JsonException("unexpected end of JSON");
            if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                throw new JsonException("ik value must be a boolean");
            entries.Add(new InitPmmIkEntry(bone, reader.GetBoolean()));
        }
        throw new JsonException("unexpected end of JSON");
    }

    public override void Write(Utf8JsonWriter writer, InitPmmIkMap value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var entry in value.Entries)
            writer.WriteBoolean(entry.Bone, entry.Enabled);
        writer.WriteEndObject();
    }
}

internal sealed class InitPmmOutsideParentMapConverter : JsonConverter<InitPmmOutsideParentMap>
{
    public override InitPmmOutsideParentMap Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("outsideParents must be an object");
        var entries = new List<InitPmmOutsideParentEntry>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return new InitPmmOutsideParentMap(entries.ToArray());
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("expected outside-parent subject bone property name");
            string subjectBone = reader.GetString()!;
            if (!reader.Read())
                throw new JsonException("unexpected end of JSON");
            if (reader.TokenType == JsonTokenType.Null)
            {
                entries.Add(new InitPmmOutsideParentEntry(subjectBone, null));
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                var target = Workspace.DeserializeWithType<InitPmmOutsideParentTarget>(ref reader, options)
                    ?? throw new JsonException("invalid outsideParent target");
                entries.Add(new InitPmmOutsideParentEntry(subjectBone, target));
            }
            else
            {
                throw new JsonException("outsideParent value must be an object or null");
            }
        }
        throw new JsonException("unexpected end of JSON");
    }

    public override void Write(Utf8JsonWriter writer, InitPmmOutsideParentMap value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var entry in value.Entries)
        {
            writer.WritePropertyName(entry.SubjectBone);
            if (entry.Target is null) writer.WriteNullValue();
            else JsonSerializer.Serialize(writer, entry.Target, options);
        }
        writer.WriteEndObject();
    }
}

internal static class InitPmm
{
    public static object Run(string[] args, CliReport? cli = null)
    {
        if (args.Length < 3)
        {
            cli?.At("arguments", args.Length);
            throw new ArgumentException("expected init-pmm <recipe.json> <new.pmm> [--emit-pmx-map <new.json>]");
        }

        string recipePath = args[1];
        string outputPmmPath = args[2];
        string? emitPmxMapPath = null;
        int? mapArgIndex = null;

        if (args.Length == 5)
        {
            cli?.At("arguments", 3);
            if (args[3] != "--emit-pmx-map")
                throw new ArgumentException("unknown option");
            cli?.At("arguments", 4);
            emitPmxMapPath = args[4];
            mapArgIndex = 4;
        }
        else if (args.Length != 3)
        {
            cli?.At("arguments", 3);
            throw new ArgumentException("expected init-pmm <recipe.json> <new.pmm> [--emit-pmx-map <new.json>]");
        }

        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(recipePath, allowParentTraversal: true, out _), "invalid recipe path");
        string fullRecipePath = GetFullPathSafe(recipePath, "invalid recipe path");
        RejectReparsePointsSafe(fullRecipePath);
        Require(File.Exists(fullRecipePath), "recipe file not found");
        Require(new FileInfo(fullRecipePath).Length <= Package.MetadataLimit, "recipe exceeds 4 MiB");

        cli?.At("recipe", 1, jsonInput: true);
        var recipe = Load<InitPmmRecipe>(fullRecipePath, "empty recipe");
        cli?.At("recipe", 1);

        string baseDir = Path.GetDirectoryName(fullRecipePath)!;
        return BuildAndWriteCore(
            recipe,
            baseDir,
            outputPmmPath,
            emitPmxMapPath,
            restrictActorsToBaseDir: false,
            cli: cli,
            outputArgIndex: 2,
            mapArgIndex: mapArgIndex);
    }

    internal static object BuildAndWrite(
        InitPmmRecipe recipe,
        string recipeBaseDir,
        string outputPmmPath,
        string? emitPmxMapPath,
        bool restrictActorsToBaseDir = false)
    {
        return BuildAndWriteCore(
            recipe,
            recipeBaseDir,
            outputPmmPath,
            emitPmxMapPath,
            restrictActorsToBaseDir,
            cli: null,
            outputArgIndex: null,
            mapArgIndex: null);
    }

    private static object BuildAndWriteCore(
        InitPmmRecipe recipe,
        string recipeBaseDir,
        string outputPmmPath,
        string? emitPmxMapPath,
        bool restrictActorsToBaseDir,
        CliReport? cli,
        int? outputArgIndex,
        int? mapArgIndex)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        Require(!string.IsNullOrWhiteSpace(recipeBaseDir), "invalid base directory");
        string fullBaseDir = GetFullPathSafe(recipeBaseDir, "invalid base directory");
        RejectReparsePointsSafe(fullBaseDir);
        Require(Directory.Exists(fullBaseDir), "base directory does not exist");

        // Validate output destination(s) before loading PMX models or building PMM bytes.
        cli?.At("save", outputArgIndex);
        Require(AssetPathSafety.TryValidatePath(outputPmmPath, allowParentTraversal: false, out _)
            && Path.GetExtension(outputPmmPath).Equals(".pmm", StringComparison.OrdinalIgnoreCase),
            "output must be a .pmm file");
        string fullOutputPmm = GetFullPathSafe(outputPmmPath, "invalid output path");
        string pmmDir = Path.GetDirectoryName(fullOutputPmm)!;
        Require(Directory.Exists(pmmDir), "output directory does not exist");
        RejectReparsePointsSafe(pmmDir);
        RejectReparsePointsSafe(fullOutputPmm);
        Require(!Path.Exists(fullOutputPmm), "destination exists");

        string? fullMapPath = null;
        string? mapDir = null;
        if (emitPmxMapPath != null)
        {
            cli?.At("save", mapArgIndex);
            Require(AssetPathSafety.TryValidatePath(emitPmxMapPath, allowParentTraversal: false, out _)
                && Path.GetExtension(emitPmxMapPath).Equals(".json", StringComparison.OrdinalIgnoreCase),
                "pmx map output must be a .json file");
            fullMapPath = GetFullPathSafe(emitPmxMapPath, "invalid pmx map path");
            Require(!AssetPathSafety.PathComparer.Equals(fullOutputPmm, fullMapPath),
                "pmx map path must differ from PMM output path");
            mapDir = Path.GetDirectoryName(fullMapPath)!;
            Require(Directory.Exists(mapDir), "pmx map directory does not exist");
            RejectReparsePointsSafe(mapDir);
            RejectReparsePointsSafe(fullMapPath);
            Require(!Path.Exists(fullMapPath), "pmx map destination exists");
        }

        // Validate recipe scalar & scene settings.
        cli?.At("recipe", 1);
        int codepage = recipe.Codepage ?? 936;
        Require(codepage is 936 or 932, "codepage must be 932 or 936");

        int width = recipe.Width ?? 1280;
        Require(width is >= 64 and <= 4096, "width must be in 64..4096");

        int height = recipe.Height ?? 720;
        Require(height is >= 64 and <= 4096, "height must be in 64..4096");

        int endFrame = recipe.EndFrame ?? 0;
        Require(endFrame is >= 0 and <= 1_000_000, "endFrame must be in 0..1000000");
        bool seedEndFrameKeys = recipe.SeedEndFrameKeys ?? false;

        int physicsMode = recipe.PhysicsMode ?? 0;
        Require(physicsMode is >= 0 and <= 3, "physicsMode must be in 0..3");

        float fps = recipe.Fps ?? 30f;
        Require(float.IsFinite(fps) && fps > 0f && fps <= 240f, "fps must be finite and in (0, 240]");

        Require(recipe.Actors is { Length: >= 1 and <= 255 }, "actors must contain 1..255 entries");
        for (int i = 0; i < recipe.Actors!.Length; i++)
            Require(recipe.Actors[i] != null, $"actor {i} is null");

        var camCfg = recipe.Camera ?? new InitPmmCamera();
        Vector3 camLookAt = ParseVec3(camCfg.LookAt, new Vector3(0f, 10f, 0f), "camera.lookAt");
        Require(!(camCfg.AngleDeg != null && camCfg.AngleRad != null),
            "camera.angleDeg and camera.angleRad are mutually exclusive");
        Vector3 camAngle = camCfg.AngleDeg != null
            ? ParseVec3(camCfg.AngleDeg, Vector3.Zero, "camera.angleDeg") * (MathF.PI / 180f)
            : ParseVec3(camCfg.AngleRad, Vector3.Zero, "camera.angleRad");
        float camDistance = camCfg.Distance ?? -45f;
        Require(float.IsFinite(camDistance), "camera.distance must be finite");
        int camFov = camCfg.Fov ?? 30;
        Require(camFov is >= 1 and <= 120, "camera.fov must be in 1..120");
        bool camPerspective = camCfg.Perspective ?? true;

        var parsedCamKeys = new List<(
            int Frame,
            Vector3? LookAt,
            Vector3? Angle,
            float? Distance,
            int? Fov,
            bool? Perspective,
            byte[] Curves)>();
        if (camCfg.Keys is { Length: > 0 } rawCamKeys)
        {
            var seenCamFrames = new HashSet<int>();
            for (int j = 0; j < rawCamKeys.Length; j++)
            {
                var ck = rawCamKeys[j];
                if (ck is null)
                    throw new InvalidDataException($"camera.keys[{j}] is null");
                string ctx = $"camera.keys[{j}]";
                Require(ck.Frame >= 0 && ck.Frame <= 1_000_000, $"{ctx}.frame must be in 0..1000000");
                Require(seenCamFrames.Add(ck.Frame), $"camera.keys duplicate frame {ck.Frame}");
                Require(!(ck.AngleDeg != null && ck.AngleRad != null),
                    $"{ctx} angleDeg and angleRad are mutually exclusive");

                Vector3? keyLookAt = ck.LookAt != null
                    ? ParseVec3(ck.LookAt, Vector3.Zero, $"{ctx}.lookAt")
                    : null;
                Vector3? keyAngle = null;
                if (ck.AngleDeg != null)
                {
                    Vector3 rad = ParseVec3(ck.AngleDeg, Vector3.Zero, $"{ctx}.angleDeg") * (MathF.PI / 180f);
                    Require(float.IsFinite(rad.X) && float.IsFinite(rad.Y) && float.IsFinite(rad.Z),
                        $"{ctx}.angleDeg must be finite");
                    keyAngle = rad;
                }
                else if (ck.AngleRad != null)
                {
                    keyAngle = ParseVec3(ck.AngleRad, Vector3.Zero, $"{ctx}.angleRad");
                }

                float? keyDist = null;
                if (ck.Distance is double rawDist)
                {
                    Require(double.IsFinite(rawDist), $"{ctx}.distance must be finite");
                    float fd = (float)rawDist;
                    Require(float.IsFinite(fd), $"{ctx}.distance must be finite");
                    keyDist = fd;
                }

                int? keyFov = null;
                if (ck.Fov is double rawFov)
                {
                    Require(double.IsFinite(rawFov) && rawFov > 0d && rawFov < 180d,
                        $"{ctx}.fov must be finite and in (0, 180)");
                    keyFov = Math.Clamp((int)Math.Round(rawFov, MidpointRounding.AwayFromZero), 1, 179);
                }

                byte[] curves = ParseCameraCurves(ck.Curves, $"{ctx}.curves");
                parsedCamKeys.Add((ck.Frame, keyLookAt, keyAngle, keyDist, keyFov, ck.Perspective, curves));
            }
            parsedCamKeys.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        }

        var lightCfg = recipe.Light ?? new InitPmmLight();
        Vector3 lightColor = ParseVec3(lightCfg.Color, new Vector3(0.602f, 0.602f, 0.602f), "light.color");
        Require(lightColor.X >= 0f && lightColor.Y >= 0f && lightColor.Z >= 0f, "light.color must be non-negative");
        Vector3 lightDir = ParseVec3(lightCfg.Direction, new Vector3(-0.5f, -1.0f, 0.5f), "light.direction");

        var gravCfg = recipe.Gravity ?? new InitPmmGravity();
        float gravAcc = gravCfg.Acceleration ?? 9.8f;
        Require(float.IsFinite(gravAcc), "gravity.acceleration must be finite");
        Vector3 gravDir = ParseVec3(gravCfg.Direction, new Vector3(0f, -1f, 0f), "gravity.direction");
        int gravNoise = gravCfg.Noise ?? 0;
        Require(gravNoise >= 0, "gravity.noise must be non-negative");
        bool gravNoiseEnabled = gravCfg.NoiseEnabled ?? false;

        var shadowCfg = recipe.SelfShadow ?? new InitPmmSelfShadow();
        bool shadowEnabled = shadowCfg.Enabled ?? true;
        byte shadowMode = shadowCfg.Mode ?? 1;
        Require(shadowMode <= 2, "selfShadow.mode must be in 0..2");
        float shadowDist = shadowCfg.Distance ?? 0.0113f;
        Require(float.IsFinite(shadowDist), "selfShadow.distance must be finite");

        // Load and validate each actor's PMX model.
        cli?.At("load");
        int actorCount = recipe.Actors.Length;
        var loadedActors = new (
            InitPmmActor Spec,
            PmxModel Pmx,
            string FullPath,
            Vector3[] InitialBonePos,
            Quaternion[] InitialBoneRot,
            float[] MorphWeights,
            List<(int Frame, Vector3 Translation, Quaternion Rotation, byte[] Interpolation)>[] BoneKeysByTrack,
            List<(int Frame, float Weight)>[] MorphKeysByTrack,
            Dictionary<string, int> BoneIndexByName,
            HashSet<string> DuplicateBoneNames,
            string? PlacementBone,
            bool Visible,
            bool IkEnabled,
            float EdgeWidth,
            bool SelfShadow)[actorCount];

        for (int i = 0; i < actorCount; i++)
        {
            var spec = recipe.Actors[i];
            if (string.IsNullOrWhiteSpace(spec.Path))
                throw new InvalidDataException($"actor {i} path is required");
            string specPath = spec.Path;
            Require(Path.GetExtension(specPath).Equals(".pmx", StringComparison.OrdinalIgnoreCase),
                $"actor {i} path must end with .pmx");

            string fullPmxPath;
            if (restrictActorsToBaseDir)
            {
                Require(AssetPathSafety.TryValidatePath(specPath, allowParentTraversal: false, out _),
                    $"actor {i} path is invalid");
                string? resolved = ModelTexturePath.Resolve(fullBaseDir, specPath);
                Require(resolved != null, $"actor {i} path is outside base directory");
                fullPmxPath = GetFullPathSafe(resolved!, $"actor {i} path is invalid");
            }
            else
            {
                Require(AssetPathSafety.TryValidatePath(specPath, allowParentTraversal: true, out _),
                    $"actor {i} path is invalid");
                fullPmxPath = Path.IsPathFullyQualified(specPath)
                    ? GetFullPathSafe(specPath, $"actor {i} path is invalid")
                    : GetFullPathSafe(Path.Combine(fullBaseDir, specPath), $"actor {i} path is invalid");
            }

            RejectReparsePointsSafe(fullPmxPath);
            Require(File.Exists(fullPmxPath), $"actor {i} PMX file not found");

            PmxModel pmx;
            try
            {
                using var stream = File.OpenRead(fullPmxPath);
                pmx = PmxReader.Read(stream);
            }
            catch (Exception ex) when (ex is PmxFormatException or EndOfStreamException or InvalidDataException)
            {
                throw new InvalidDataException($"actor {i} PMX is invalid or unreadable");
            }

            Vector3 pos = ParseVec3(spec.Position, Vector3.Zero, $"actors[{i}].position");
            Quaternion rot = ParseRotation(spec.RotationDeg, spec.RotationQuat, $"actors[{i}]");

            bool visible = spec.Visible ?? true;
            bool ikEnabled = spec.IkEnabled ?? true;
            float edgeWidth = spec.EdgeWidth ?? 1.0f;
            Require(float.IsFinite(edgeWidth) && edgeWidth >= 0f, $"actors[{i}].edgeWidth must be finite and >= 0");
            bool selfShadow = spec.SelfShadow ?? true;

            var (boneIndexByName, duplicateBoneNames) = BuildNameIndex(pmx.Bones.Select(b => b.Name));
            var (morphIndexByName, duplicateMorphNames) = BuildNameIndex(pmx.Morphs.Select(m => m.Name));

            var morphWeights = new float[pmx.Morphs.Count];
            if (spec.InitialMorphs is { Count: > 0 })
            {
                foreach (var (morphName, weight) in spec.InitialMorphs)
                {
                    Require(float.IsFinite(weight), $"actors[{i}].initialMorphs weight must be finite");
                    Require(morphIndexByName.TryGetValue(morphName, out int mIdx),
                        $"actors[{i}] unknown initial morph");
                    Require(!duplicateMorphNames.Contains(morphName),
                        $"actors[{i}] ambiguous initial morph name");
                    morphWeights[mIdx] = weight;
                }
            }

            int placeIdx = -1;
            for (int b = 0; b < pmx.Bones.Count; b++)
            {
                if (string.Equals(pmx.Bones[b].Name, "全ての親", StringComparison.Ordinal))
                {
                    placeIdx = b;
                    break;
                }
            }
            if (placeIdx < 0 && pmx.Bones.Count > 0)
                placeIdx = 0;

            if (placeIdx < 0)
            {
                bool hasPlacement = pos != Vector3.Zero
                    || MathF.Abs(rot.X) > 1e-6f || MathF.Abs(rot.Y) > 1e-6f || MathF.Abs(rot.Z) > 1e-6f;
                Require(!hasPlacement, $"actor {i} has no bones for non-zero placement");
            }

            var initialBonePos = new Vector3[pmx.Bones.Count];
            var initialBoneRot = new Quaternion[pmx.Bones.Count];
            for (int b = 0; b < pmx.Bones.Count; b++)
            {
                initialBonePos[b] = b == placeIdx ? pos : Vector3.Zero;
                initialBoneRot[b] = b == placeIdx ? rot : Quaternion.Identity;
            }

            if (spec.InitialBonePoses != null)
            {
                if (spec.InitialBonePoses.Entries is null)
                    throw new InvalidDataException($"actors[{i}].initialBonePoses is invalid");
                var seenPoseBones = new HashSet<int>();
                for (int j = 0; j < spec.InitialBonePoses.Entries.Length; j++)
                {
                    var entry = spec.InitialBonePoses.Entries[j];
                    if (entry is null || entry.Bone is null)
                        throw new InvalidDataException($"actors[{i}].initialBonePoses[{j}] is null");
                    string ctx = $"actors[{i}].initialBonePoses[{j}]";
                    int boneIdx = ResolveTargetIndex(
                        entry.Bone,
                        pmx.Bones.Count,
                        boneIndexByName,
                        duplicateBoneNames,
                        "bone",
                        ctx);
                    Require(seenPoseBones.Add(boneIdx), $"actors[{i}].initialBonePoses duplicate target bone");
                    Require(!(entry.RotationDeg != null && entry.RotationQuat != null),
                        $"{ctx} rotationDeg and rotationQuat are mutually exclusive");
                    if (entry.Position != null)
                        initialBonePos[boneIdx] = ParseVec3(entry.Position, Vector3.Zero, $"{ctx}.position");
                    if (entry.RotationDeg != null || entry.RotationQuat != null)
                        initialBoneRot[boneIdx] = ParseRotation(entry.RotationDeg, entry.RotationQuat, ctx);
                }
            }

            var boneKeysByTrack = new List<(int Frame, Vector3 Translation, Quaternion Rotation, byte[] Interpolation)>[pmx.Bones.Count];
            for (int b = 0; b < pmx.Bones.Count; b++)
                boneKeysByTrack[b] = [];

            if (spec.BoneKeys is { Length: > 0 } rawBoneKeys)
            {
                var seenBoneKeys = new HashSet<(int BoneIdx, int Frame)>();
                for (int j = 0; j < rawBoneKeys.Length; j++)
                {
                    var bk = rawBoneKeys[j];
                    if (bk is null || bk.Bone is null)
                        throw new InvalidDataException($"actors[{i}].boneKeys[{j}] is null");
                    string ctx = $"actors[{i}].boneKeys[{j}]";
                    Require(bk.Frame > 0 && bk.Frame <= 1_000_000, $"{ctx}.frame must be in 1..1000000");
                    int boneIdx = ResolveTargetIndex(
                        bk.Bone,
                        pmx.Bones.Count,
                        boneIndexByName,
                        duplicateBoneNames,
                        "bone",
                        ctx);
                    Require(seenBoneKeys.Add((boneIdx, bk.Frame)),
                        $"actors[{i}].boneKeys duplicate key at frame {bk.Frame}");
                    // Omitted translation/rotation on boneKeys follow standard MMD keyframe defaults: (0,0,0) / Identity.
                    Vector3 keyPos = ParseVec3(bk.Position, Vector3.Zero, $"{ctx}.position");
                    Quaternion keyRot = ParseRotation(bk.RotationDeg, bk.RotationQuat, ctx);
                    byte[] curves = ParseBoneCurves(bk.Curves, $"{ctx}.curves");
                    boneKeysByTrack[boneIdx].Add((bk.Frame, keyPos, keyRot, curves));
                }
                for (int b = 0; b < pmx.Bones.Count; b++)
                {
                    if (boneKeysByTrack[b].Count > 1)
                        boneKeysByTrack[b].Sort((x, y) => x.Frame.CompareTo(y.Frame));
                }
            }

            var morphKeysByTrack = new List<(int Frame, float Weight)>[pmx.Morphs.Count];
            for (int m = 0; m < pmx.Morphs.Count; m++)
                morphKeysByTrack[m] = [];

            if (spec.MorphKeys is { Length: > 0 } rawMorphKeys)
            {
                var seenMorphKeys = new HashSet<(int MorphIdx, int Frame)>();
                for (int j = 0; j < rawMorphKeys.Length; j++)
                {
                    var mk = rawMorphKeys[j];
                    if (mk is null || mk.Morph is null)
                        throw new InvalidDataException($"actors[{i}].morphKeys[{j}] is null");
                    string ctx = $"actors[{i}].morphKeys[{j}]";
                    Require(mk.Frame > 0 && mk.Frame <= 1_000_000, $"{ctx}.frame must be in 1..1000000");
                    int morphIdx = ResolveTargetIndex(
                        mk.Morph,
                        pmx.Morphs.Count,
                        morphIndexByName,
                        duplicateMorphNames,
                        "morph",
                        ctx);
                    Require(seenMorphKeys.Add((morphIdx, mk.Frame)),
                        $"actors[{i}].morphKeys duplicate key at frame {mk.Frame}");
                    Require(double.IsFinite(mk.Weight) && mk.Weight >= 0d && mk.Weight <= 1d,
                        $"{ctx}.weight must be finite in [0, 1]");
                    float w = (float)mk.Weight;
                    Require(float.IsFinite(w), $"{ctx}.weight must be finite in [0, 1]");
                    if (MathF.Abs(w) > 0f && duplicateMorphNames.Contains(pmx.Morphs[morphIdx].Name))
                        throw new InvalidDataException($"{ctx} ambiguous duplicate morph slot");
                    morphKeysByTrack[morphIdx].Add((mk.Frame, w));
                }
                for (int m = 0; m < pmx.Morphs.Count; m++)
                {
                    if (morphKeysByTrack[m].Count > 1)
                        morphKeysByTrack[m].Sort((x, y) => x.Frame.CompareTo(y.Frame));
                }
            }

            string? placementBone = placeIdx >= 0 ? pmx.Bones[placeIdx].Name : null;
            loadedActors[i] = (
                spec,
                pmx,
                fullPmxPath,
                initialBonePos,
                initialBoneRot,
                morphWeights,
                boneKeysByTrack,
                morphKeysByTrack,
                boneIndexByName,
                duplicateBoneNames,
                placementBone,
                visible,
                ikEnabled,
                edgeWidth,
                selfShadow);
        }

        // Build PMM 0002 document.
        cli?.At("build");
        var pmmModels = new PmmModel[actorCount];
        for (int i = 0; i < actorCount; i++)
        {
            var a = loadedActors[i];
            var pmx = a.Pmx;

            bool underOutDir = AssetPathSafety.IsPathWithinDirectory(a.FullPath, pmmDir)
                && !AssetPathSafety.PathComparer.Equals(
                    Path.TrimEndingDirectorySeparator(a.FullPath),
                    Path.TrimEndingDirectorySeparator(pmmDir));
            string storedPath = underOutDir ? Path.GetRelativePath(pmmDir, a.FullPath) : a.FullPath;

            var encodedPath = EncodePmmString(storedPath, codepage, fixedWidth: 256);
            // A fallback encoding may produce valid bytes naming a different local file.
            Require(encodedPath.Value == storedPath || (!underOutDir && fullMapPath != null),
                $"actor {i} model path does not round-trip in the selected code page");

            var boneNames = new PmmString[pmx.Bones.Count];
            var initialBones = new PmmBoneKeyframe[pmx.Bones.Count];
            var boneStates = new PmmBoneState[pmx.Bones.Count];
            var constraintIndices = new List<int>();
            var outsideParentIndices = new List<int>();
            var constraintSlotByBone = new Dictionary<int, int>();
            var outsideParentSlotByBone = new Dictionary<int, int>();

            for (int b = 0; b < pmx.Bones.Count; b++)
            {
                var bone = pmx.Bones[b];
                boneNames[b] = EncodePmmString(bone.Name, codepage);
                Vector3 t = a.InitialBonePos[b];
                Quaternion r = a.InitialBoneRot[b];
                initialBones[b] = new PmmBoneKeyframe
                {
                    ObjectIndex = b,
                    Frame = 0,
                    PreviousIndex = 0,
                    NextIndex = 0,
                    Interpolation = Plan.LinearControls(4),
                    Translation = t,
                    Rotation = r,
                    Selected = false,
                    PhysicsDisabled = false
                };
                boneStates[b] = new PmmBoneState(0, t, r, Dirty: false, PhysicsDisabled: false, SelectedTrackCount: 0);
                if ((bone.Flags & PmxBoneFlags.Ik) != 0)
                {
                    constraintSlotByBone[b] = constraintIndices.Count;
                    constraintIndices.Add(b);
                }
            }

            if (a.Spec.OutsideParentSubjects != null)
            {
                for (int j = 0; j < a.Spec.OutsideParentSubjects.Length; j++)
                {
                    string ctx = $"actors[{i}].outsideParentSubjects[{j}]";
                    var elem = a.Spec.OutsideParentSubjects[j];
                    int resolved;
                    if (elem.ValueKind == JsonValueKind.Number)
                    {
                        Require(elem.TryGetInt32(out int boneIdx),
                            $"{ctx} must be an integer bone index or bone name");
                        Require(boneIdx >= -1 && boneIdx < pmx.Bones.Count,
                            $"{ctx} bone index out of range");
                        resolved = boneIdx;
                    }
                    else if (elem.ValueKind == JsonValueKind.String)
                    {
                        string raw = elem.GetString()!;
                        Require(!string.IsNullOrWhiteSpace(raw), $"{ctx} must not be empty");
                        if (raw == "-1" || string.Equals(raw, "model", StringComparison.OrdinalIgnoreCase))
                        {
                            resolved = -1;
                        }
                        else if (a.BoneIndexByName.TryGetValue(raw, out int namedIdx))
                        {
                            Require(!a.DuplicateBoneNames.Contains(raw), $"{ctx} ambiguous bone name");
                            resolved = namedIdx;
                        }
                        else if (int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsedIdx)
                            && raw == parsedIdx.ToString(CultureInfo.InvariantCulture))
                        {
                            Require(parsedIdx >= -1 && parsedIdx < pmx.Bones.Count,
                                $"{ctx} bone index out of range");
                            resolved = parsedIdx;
                        }
                        else
                        {
                            throw new InvalidDataException($"{ctx} unknown bone");
                        }
                    }
                    else
                    {
                        throw new InvalidDataException($"{ctx} must be an integer bone index or bone name");
                    }

                    Require(outsideParentSlotByBone.TryAdd(resolved, outsideParentIndices.Count),
                        $"actors[{i}].outsideParentSubjects duplicate subject");
                    outsideParentIndices.Add(resolved);
                }
            }
            else
            {
                var ikLinks = new HashSet<int>();
                for (int b = 0; b < pmx.Bones.Count; b++)
                {
                    var bone = pmx.Bones[b];
                    if ((bone.Flags & PmxBoneFlags.Ik) != 0)
                    {
                        foreach (var link in bone.IkLinks)
                            ikLinks.Add(link.BoneIndex);
                    }
                }

                outsideParentSlotByBone[-1] = outsideParentIndices.Count;
                outsideParentIndices.Add(-1);
                const PmxBoneFlags mmdOpRequired = PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl;
                for (int b = 0; b < pmx.Bones.Count; b++)
                {
                    var bone = pmx.Bones[b];
                    bool mmdDefault = (bone.Flags & mmdOpRequired) == mmdOpRequired
                        && (bone.Flags & PmxBoneFlags.FixedAxis) == 0
                        && !ikLinks.Contains(b);
                    if (mmdDefault || (bone.Flags & PmxBoneFlags.DeformOuterParent) != 0)
                    {
                        outsideParentSlotByBone[b] = outsideParentIndices.Count;
                        outsideParentIndices.Add(b);
                    }
                }
            }

            int maxActorKeyFrame = 0;
            var boneExtras = new List<PmmBoneKeyframe>();
            int nextBoneObjId = pmx.Bones.Count;
            for (int b = 0; b < pmx.Bones.Count; b++)
            {
                var trackKeys = a.BoneKeysByTrack[b];
                if (seedEndFrameKeys && endFrame > 0)
                {
                    int lastFrame = trackKeys.Count > 0 ? trackKeys[^1].Frame : 0;
                    if (lastFrame < endFrame)
                    {
                        Vector3 holdPos = trackKeys.Count > 0 ? trackKeys[^1].Translation : initialBones[b].Translation;
                        Quaternion holdRot = trackKeys.Count > 0 ? trackKeys[^1].Rotation : initialBones[b].Rotation;
                        trackKeys.Add((endFrame, holdPos, holdRot, Plan.LinearControls(4)));
                    }
                }

                if (trackKeys.Count == 0)
                    continue;

                initialBones[b].NextIndex = nextBoneObjId;
                int prevId = b;
                for (int k = 0; k < trackKeys.Count; k++)
                {
                    var tk = trackKeys[k];
                    int objId = checked(nextBoneObjId++);
                    int nextId = k + 1 < trackKeys.Count ? nextBoneObjId : 0;
                    boneExtras.Add(new PmmBoneKeyframe
                    {
                        ObjectIndex = objId,
                        Frame = tk.Frame,
                        PreviousIndex = prevId,
                        NextIndex = nextId,
                        Interpolation = tk.Interpolation,
                        Translation = tk.Translation,
                        Rotation = tk.Rotation,
                        Selected = false,
                        PhysicsDisabled = false
                    });
                    prevId = objId;
                    if (tk.Frame > maxActorKeyFrame)
                        maxActorKeyFrame = tk.Frame;
                }
            }

            var morphNames = new PmmString[pmx.Morphs.Count];
            var initialMorphs = new PmmMorphKeyframe[pmx.Morphs.Count];
            var morphStates = new PmmMorphState[pmx.Morphs.Count];
            for (int m = 0; m < pmx.Morphs.Count; m++)
            {
                morphNames[m] = EncodePmmString(pmx.Morphs[m].Name, codepage);
                float w = a.MorphWeights[m];
                initialMorphs[m] = new PmmMorphKeyframe
                {
                    ObjectIndex = m,
                    Frame = 0,
                    PreviousIndex = 0,
                    NextIndex = 0,
                    Weight = w,
                    Selected = false
                };
                morphStates[m] = new PmmMorphState(0, w);
            }

            var morphExtras = new List<PmmMorphKeyframe>();
            int nextMorphObjId = pmx.Morphs.Count;
            for (int m = 0; m < pmx.Morphs.Count; m++)
            {
                var trackKeys = a.MorphKeysByTrack[m];
                if (seedEndFrameKeys && endFrame > 0)
                {
                    int lastFrame = trackKeys.Count > 0 ? trackKeys[^1].Frame : 0;
                    if (lastFrame < endFrame)
                    {
                        float holdWeight = trackKeys.Count > 0 ? trackKeys[^1].Weight : initialMorphs[m].Weight;
                        trackKeys.Add((endFrame, holdWeight));
                    }
                }

                if (trackKeys.Count == 0)
                    continue;

                initialMorphs[m].NextIndex = nextMorphObjId;
                int prevId = m;
                for (int k = 0; k < trackKeys.Count; k++)
                {
                    var tk = trackKeys[k];
                    int objId = checked(nextMorphObjId++);
                    int nextId = k + 1 < trackKeys.Count ? nextMorphObjId : 0;
                    morphExtras.Add(new PmmMorphKeyframe
                    {
                        ObjectIndex = objId,
                        Frame = tk.Frame,
                        PreviousIndex = prevId,
                        NextIndex = nextId,
                        Weight = tk.Weight,
                        Selected = false
                    });
                    prevId = objId;
                    if (tk.Frame > maxActorKeyFrame)
                        maxActorKeyFrame = tk.Frame;
                }
            }

            var constraintEnabled = new bool[constraintIndices.Count];
            var constraintStates = new PmmConstraintState[constraintIndices.Count];
            for (int c = 0; c < constraintIndices.Count; c++)
            {
                constraintEnabled[c] = a.IkEnabled;
                constraintStates[c] = new PmmConstraintState(0, a.IkEnabled);
            }

            var outsideParents = new PmmOutsideParent[outsideParentIndices.Count];
            var outsideParentStates = new PmmOutsideParentState[outsideParentIndices.Count];
            for (int p = 0; p < outsideParentIndices.Count; p++)
            {
                var emptyParent = new PmmOutsideParent(0, -1, -1);
                outsideParents[p] = emptyParent;
                outsideParentStates[p] = new PmmOutsideParentState(0, 0, 0, emptyParent);
            }

            var parsedStateKeys = new List<(
                int Frame,
                bool? Visible,
                List<(int Slot, bool Enabled)> IkChanges,
                List<(int Slot, PmmOutsideParent Parent)> OpChanges)>();
            if (a.Spec.StateKeys is { Length: > 0 } rawStateKeys)
            {
                var seenStateFrames = new HashSet<int>();
                for (int j = 0; j < rawStateKeys.Length; j++)
                {
                    var sk = rawStateKeys[j];
                    if (sk is null)
                        throw new InvalidDataException($"actors[{i}].stateKeys[{j}] is null");
                    string ctx = $"actors[{i}].stateKeys[{j}]";
                    Require(sk.Frame > 0 && sk.Frame <= 1_000_000, $"{ctx}.frame must be in 1..1000000");
                    Require(seenStateFrames.Add(sk.Frame), $"actors[{i}].stateKeys duplicate frame {sk.Frame}");

                    var ikChanges = new List<(int Slot, bool Enabled)>();
                    if (sk.Ik != null)
                    {
                        if (sk.Ik.Entries is null)
                            throw new InvalidDataException($"{ctx}.ik is invalid");
                        var seenIkSlots = new HashSet<int>();
                        for (int k = 0; k < sk.Ik.Entries.Length; k++)
                        {
                            var entry = sk.Ik.Entries[k];
                            if (entry is null || entry.Bone is null)
                                throw new InvalidDataException($"{ctx}.ik[{k}] is null");
                            int boneIdx = ResolveTargetIndex(
                                new InitPmmTargetRef(entry.Bone, null),
                                pmx.Bones.Count,
                                a.BoneIndexByName,
                                a.DuplicateBoneNames,
                                "bone",
                                $"{ctx}.ik");
                            Require(constraintSlotByBone.TryGetValue(boneIdx, out int slot),
                                $"{ctx}.ik bone is not an IK bone");
                            Require(seenIkSlots.Add(slot), $"{ctx}.ik duplicate IK bone");
                            ikChanges.Add((slot, entry.Enabled));
                        }
                    }

                    var opChanges = new List<(int Slot, PmmOutsideParent Parent)>();
                    if (sk.OutsideParents != null)
                    {
                        if (sk.OutsideParents.Entries is null)
                            throw new InvalidDataException($"{ctx}.outsideParents is invalid");
                        var seenOpSlots = new HashSet<int>();
                        for (int k = 0; k < sk.OutsideParents.Entries.Length; k++)
                        {
                            var entry = sk.OutsideParents.Entries[k];
                            if (entry is null || entry.SubjectBone is null)
                                throw new InvalidDataException($"{ctx}.outsideParents[{k}] is null");
                            int slot;
                            if (entry.SubjectBone.StartsWith("slot:", StringComparison.Ordinal))
                            {
                                Require(int.TryParse(entry.SubjectBone.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int parsedSlot)
                                    && entry.SubjectBone == $"slot:{parsedSlot}"
                                    && (uint)parsedSlot < (uint)outsideParentIndices.Count,
                                    $"{ctx}.outsideParents slot out of range");
                                slot = parsedSlot;
                            }
                            else if (entry.SubjectBone == "-1" || string.Equals(entry.SubjectBone, "model", StringComparison.OrdinalIgnoreCase))
                            {
                                Require(outsideParentSlotByBone.TryGetValue(-1, out slot),
                                    $"{ctx}.outsideParents bone is not an outside-parent subject bone");
                            }
                            else
                            {
                                int subjectBoneIdx = ResolveTargetIndex(
                                    new InitPmmTargetRef(entry.SubjectBone, null),
                                    pmx.Bones.Count,
                                    a.BoneIndexByName,
                                    a.DuplicateBoneNames,
                                    "bone",
                                    $"{ctx}.outsideParents");
                                Require(outsideParentSlotByBone.TryGetValue(subjectBoneIdx, out slot),
                                    $"{ctx}.outsideParents bone is not an outside-parent subject bone");
                            }
                            Require(seenOpSlots.Add(slot), $"{ctx}.outsideParents duplicate subject bone");

                            PmmOutsideParent parent;
                            if (entry.Target is null || (entry.Target.Model == -1 && entry.Target.Bone == -1))
                            {
                                parent = new PmmOutsideParent(0, -1, -1);
                            }
                            else if (entry.Target.Model == -2 && entry.Target.Bone == -1)
                            {
                                parent = new PmmOutsideParent(0, -2, -1);
                            }
                            else
                            {
                                int targetModel = entry.Target.Model;
                                int targetBone = entry.Target.Bone;
                                Require(targetModel >= 0 && targetModel < actorCount,
                                    $"{ctx}.outsideParents target model index out of range");
                                Require(targetBone >= 0 && targetBone < loadedActors[targetModel].Pmx.Bones.Count,
                                    $"{ctx}.outsideParents target bone index out of range");
                                parent = new PmmOutsideParent(0, targetModel, targetBone);
                            }
                            opChanges.Add((slot, parent));
                        }
                    }

                    parsedStateKeys.Add((sk.Frame, sk.Visible, ikChanges, opChanges));
                }
                parsedStateKeys.Sort((x, y) => x.Frame.CompareTo(y.Frame));
            }

            var modelKeyList = new List<PmmModelKeyframe>();
            bool curVisible = a.Visible;
            var curConstraints = (bool[])constraintEnabled.Clone();
            var curOutsideParents = CloneOutsideParents(outsideParents);
            foreach (var sk in parsedStateKeys)
            {
                if (sk.Visible.HasValue)
                    curVisible = sk.Visible.Value;
                foreach (var (slot, enabled) in sk.IkChanges)
                    curConstraints[slot] = enabled;
                foreach (var (slot, parent) in sk.OpChanges)
                    curOutsideParents[slot] = parent;

                modelKeyList.Add(new PmmModelKeyframe
                {
                    Frame = sk.Frame,
                    Visible = curVisible,
                    ConstraintEnabled = (bool[])curConstraints.Clone(),
                    OutsideParents = CloneOutsideParents(curOutsideParents),
                    Selected = false
                });
                if (sk.Frame > maxActorKeyFrame)
                    maxActorKeyFrame = sk.Frame;
            }

            if (seedEndFrameKeys && endFrame > 0)
            {
                int lastStateFrame = modelKeyList.Count > 0 ? modelKeyList[^1].Frame : 0;
                if (lastStateFrame < endFrame)
                {
                    modelKeyList.Add(new PmmModelKeyframe
                    {
                        Frame = endFrame,
                        Visible = curVisible,
                        ConstraintEnabled = (bool[])curConstraints.Clone(),
                        OutsideParents = CloneOutsideParents(curOutsideParents),
                        Selected = false
                    });
                    if (endFrame > maxActorKeyFrame)
                        maxActorKeyFrame = endFrame;
                }
            }

            var modelExtras = modelKeyList.ToArray();
            for (int k = 0; k < modelExtras.Length; k++)
            {
                modelExtras[k].ObjectIndex = k + 1;
                modelExtras[k].PreviousIndex = k;
                modelExtras[k].NextIndex = k + 1 < modelExtras.Length ? k + 2 : 0;
            }

            var initialModelKeyframe = new PmmModelKeyframe
            {
                ObjectIndex = 0,
                Frame = 0,
                PreviousIndex = 0,
                NextIndex = modelExtras.Length > 0 ? 1 : 0,
                Visible = a.Visible,
                ConstraintEnabled = constraintEnabled,
                OutsideParents = outsideParents,
                Selected = false
            };

            string modelName = a.Spec.Name ?? pmx.Name;
            string englishName = a.Spec.EnglishName ?? pmx.EnglishName;

            pmmModels[i] = new PmmModel
            {
                Index = (byte)i,
                Name = EncodePmmString(modelName, codepage),
                EnglishName = EncodePmmString(englishName, codepage),
                Path = encodedPath,
                FixedTrackCount = 0,
                BoneNames = boneNames,
                MorphNames = morphNames,
                ConstraintBoneIndices = constraintIndices.ToArray(),
                OutsideParentSubjectBoneIndices = outsideParentIndices.ToArray(),
                DrawOrderIndex = (byte)i,
                Visible = a.Visible,
                SelectedBoneIndex = 0,
                SelectedMorphIndices = [-1, -1, -1, -1],
                ExpansionStates = [],
                VerticalScroll = 0,
                LastFrame = Math.Max(endFrame, maxActorKeyFrame),
                InitialBoneKeyframes = initialBones,
                BoneKeyframes = boneExtras.ToArray(),
                InitialMorphKeyframes = initialMorphs,
                MorphKeyframes = morphExtras.ToArray(),
                InitialModelKeyframe = initialModelKeyframe,
                ModelKeyframes = modelExtras,
                BoneStates = boneStates,
                MorphStates = morphStates,
                ConstraintStates = constraintStates,
                OutsideParentStates = outsideParentStates,
                BlendEnabled = false,
                EdgeWidth = a.EdgeWidth,
                SelfShadowEnabled = a.SelfShadow,
                TransformOrderIndex = (byte)i
            };
        }

        Vector3 curCamLookAt = camLookAt;
        Vector3 curCamAngle = camAngle;
        float curCamDistance = camDistance;
        int curCamFov = camFov;
        bool curCamPerspective = camPerspective;
        byte[] initCamCurves = Plan.LinearControls(6);

        int camExtraStart = 0;
        if (parsedCamKeys.Count > 0 && parsedCamKeys[0].Frame == 0)
        {
            var fk0 = parsedCamKeys[0];
            curCamLookAt = fk0.LookAt ?? curCamLookAt;
            curCamAngle = fk0.Angle ?? curCamAngle;
            curCamDistance = fk0.Distance ?? curCamDistance;
            curCamFov = fk0.Fov ?? curCamFov;
            curCamPerspective = fk0.Perspective ?? curCamPerspective;
            initCamCurves = fk0.Curves;

            camLookAt = curCamLookAt;
            camAngle = curCamAngle;
            camDistance = curCamDistance;
            camFov = curCamFov;
            camPerspective = curCamPerspective;
            camExtraStart = 1;
        }

        var camKeyList = new List<PmmCameraKeyframe>();
        for (int k = camExtraStart; k < parsedCamKeys.Count; k++)
        {
            var ck = parsedCamKeys[k];
            curCamLookAt = ck.LookAt ?? curCamLookAt;
            curCamAngle = ck.Angle ?? curCamAngle;
            curCamDistance = ck.Distance ?? curCamDistance;
            curCamFov = ck.Fov ?? curCamFov;
            curCamPerspective = ck.Perspective ?? curCamPerspective;
            camKeyList.Add(new PmmCameraKeyframe
            {
                Frame = ck.Frame,
                Distance = curCamDistance,
                LookAt = curCamLookAt,
                Angle = curCamAngle,
                ParentModelIndex = -1,
                ParentBoneIndex = -1,
                Interpolation = ck.Curves,
                Perspective = curCamPerspective,
                Fov = curCamFov,
                Selected = false
            });
        }

        bool hasExtraUserCamKeys = camKeyList.Count > 0;
        int maxCamFrame = camKeyList.Count > 0 ? camKeyList[^1].Frame : 0;
        if (endFrame > 0 && maxCamFrame < endFrame && (!hasExtraUserCamKeys || seedEndFrameKeys))
        {
            camKeyList.Add(new PmmCameraKeyframe
            {
                Frame = endFrame,
                Distance = curCamDistance,
                LookAt = curCamLookAt,
                Angle = curCamAngle,
                ParentModelIndex = -1,
                ParentBoneIndex = -1,
                Interpolation = Plan.LinearControls(6),
                Perspective = curCamPerspective,
                Fov = curCamFov,
                Selected = false
            });
        }

        var camExtras = camKeyList.ToArray();
        for (int k = 0; k < camExtras.Length; k++)
        {
            camExtras[k].ObjectIndex = k + 1;
            camExtras[k].PreviousIndex = k;
            camExtras[k].NextIndex = k + 1 < camExtras.Length ? k + 2 : 0;
        }

        var camInitial = new PmmCameraKeyframe
        {
            ObjectIndex = 0,
            Frame = 0,
            PreviousIndex = 0,
            NextIndex = camExtras.Length > 0 ? 1 : 0,
            Distance = camDistance,
            LookAt = camLookAt,
            Angle = camAngle,
            ParentModelIndex = -1,
            ParentBoneIndex = -1,
            Interpolation = initCamCurves,
            Perspective = camPerspective,
            Fov = camFov,
            Selected = false
        };

        var doc = new PmmDocument
        {
            Version = 2,
            AnsiCodePage = codepage,
            OutputWidth = width,
            OutputHeight = height,
            TimelineWidth = 400,
            CameraFov = camFov,
            PanelStates = new byte[7],
            SelectedModelIndex = 0,
            Models = pmmModels,
            Camera = new PmmCamera
            {
                InitialKeyframe = camInitial,
                Keyframes = camExtras,
                LookAt = camLookAt,
                Position = new Vector3(0f, 0f, camDistance),
                Angle = camAngle,
                Perspective = camPerspective
            },
            Light = new PmmLight
            {
                InitialKeyframe = new PmmLightKeyframe
                {
                    ObjectIndex = 0,
                    Frame = 0,
                    PreviousIndex = 0,
                    NextIndex = 0,
                    Color = lightColor,
                    Direction = lightDir,
                    Selected = false
                },
                Keyframes = [],
                Color = lightColor,
                Direction = lightDir
            },
            AccessoryNames = [],
            Accessories = [],
            CurrentFrame = 0,
            Settings = new PmmSettings
            {
                EndFrameEnabled = endFrame > 0,
                EndFrame = endFrame,
                AudioPath = EncodePmmString("", codepage, fixedWidth: 256),
                VideoPath = EncodePmmString("", codepage, fixedWidth: 256),
                ImagePath = EncodePmmString("", codepage, fixedWidth: 256),
                PreferredFps = fps,
                PhysicsSimulationMode = (byte)physicsMode,
                EdgeColorRgb = [0, 0, 0],
                CameraLookAtModelIndex = -1,
                CameraLookAtBoneIndex = -1,
                UnknownMatrix = new byte[64],
                PhysicsGroundEnabled = true,
                SelectionTrailerFlag = 0
            },
            Gravity = new PmmGravity
            {
                Acceleration = gravAcc,
                Noise = gravNoise,
                Direction = gravDir,
                NoiseEnabled = gravNoiseEnabled,
                InitialKeyframe = new PmmGravityKeyframe
                {
                    ObjectIndex = 0,
                    Frame = 0,
                    PreviousIndex = 0,
                    NextIndex = 0,
                    NoiseEnabled = gravNoiseEnabled,
                    Noise = gravNoise,
                    Acceleration = gravAcc,
                    Direction = gravDir,
                    Selected = false
                },
                Keyframes = []
            },
            SelfShadow = new PmmSelfShadow
            {
                Enabled = shadowEnabled,
                Distance = shadowDist,
                InitialKeyframe = new PmmSelfShadowKeyframe
                {
                    ObjectIndex = 0,
                    Frame = 0,
                    PreviousIndex = 0,
                    NextIndex = 0,
                    Mode = shadowMode,
                    Distance = shadowDist,
                    Selected = false
                },
                Keyframes = []
            }
        };

        try
        {
            var sceneTracks = new PmmSceneTracks(doc);
            _ = sceneTracks.SavedCamera.CreateCamera().ViewProjection(1, 1);
            _ = sceneTracks.CameraAt(0).CreateCamera().ViewProjection(1, 1);
            foreach (var ck in doc.Camera.Keyframes)
                _ = sceneTracks.CameraAt(ck.Frame).CreateCamera().ViewProjection(1, 1);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or InvalidDataException or InvalidOperationException)
        {
            throw new InvalidDataException("invalid camera configuration");
        }

        // Validate byte-exact roundtrip and keyframe chain integrity before publishing anything.
        var writeOpts = new PmmWriteOptions { AnsiCodePage = codepage, PreserveOriginalStringBytes = true };
        byte[] bytes;
        PmmDocument reparsed;
        try
        {
            bytes = PmmWriter.ToBytes(doc, writeOpts);
            reparsed = PmmReader.Read(new MemoryStream(bytes, writable: false), new PmmReadOptions { AnsiCodePage = codepage });
            byte[] reserialized = PmmWriter.ToBytes(reparsed, writeOpts);
            Require(reserialized.SequenceEqual(bytes), "PMM roundtrip mismatch");
            ValidateReparsedLinks(reparsed);
        }
        catch (PmmFormatException ex)
        {
            throw new InvalidDataException(ex.Message);
        }

        byte[]? mapBytes = null;
        if (fullMapPath != null)
        {
            var entries = new PmxMapEntry[reparsed.Models.Count];
            for (int i = 0; i < reparsed.Models.Count; i++)
            {
                var m = reparsed.Models[i];
                entries[i] = new PmxMapEntry(m.Index, ExternalPmx.Record(m), loadedActors[i].FullPath);
            }
            mapBytes = Encode(new PmxMapManifest(entries));
        }

        // Stage both temp files first, re-verify both destinations, then atomically publish.
        cli?.At("save", outputArgIndex);
        string tempPmm = Path.Combine(pmmDir, ".ydl-pmm-" + Guid.NewGuid().ToString("N") + ".tmp");
        string? tempMap = fullMapPath != null
            ? Path.Combine(mapDir!, ".ydl-pmxmap-" + Guid.NewGuid().ToString("N") + ".tmp")
            : null;
        try
        {
            using (var pmmStream = new FileStream(tempPmm, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                pmmStream.Write(bytes);
                pmmStream.Flush(true);
            }

            if (tempMap != null && mapBytes != null)
            {
                cli?.At("save", mapArgIndex);
                using var mapStream = new FileStream(tempMap, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                mapStream.Write(mapBytes);
                mapStream.Flush(true);
            }

            cli?.At("save", outputArgIndex);
            RejectReparsePointsSafe(pmmDir);
            RejectReparsePointsSafe(fullOutputPmm);
            Require(!Path.Exists(fullOutputPmm), "destination exists");

            if (fullMapPath != null)
            {
                cli?.At("save", mapArgIndex);
                RejectReparsePointsSafe(mapDir!);
                RejectReparsePointsSafe(fullMapPath);
                Require(!Path.Exists(fullMapPath), "pmx map destination exists");
            }

            cli?.At("save", outputArgIndex);
            File.Move(tempPmm, fullOutputPmm, overwrite: false);

            if (tempMap != null && fullMapPath != null)
            {
                cli?.At("save", mapArgIndex);
                try
                {
                    File.Move(tempMap, fullMapPath, overwrite: false);
                }
                catch
                {
                    TryDeleteFile(fullOutputPmm);
                    throw;
                }
            }
        }
        finally
        {
            TryDeleteFile(tempPmm);
            if (tempMap != null) TryDeleteFile(tempMap);
        }

        var actorSummaries = new object[reparsed.Models.Count];
        for (int i = 0; i < reparsed.Models.Count; i++)
        {
            var m = reparsed.Models[i];
            actorSummaries[i] = new
            {
                index = (int)m.Index,
                record = ExternalPmx.Record(m),
                boneCount = m.BoneNames.Count,
                morphCount = m.MorphNames.Count,
                ikCount = m.ConstraintBoneIndices.Count,
                outsideParentCount = m.OutsideParentSubjectBoneIndices.Count,
                placementBone = loadedActors[i].PlacementBone,
                boneKeyCount = m.BoneKeyframes.Count,
                morphKeyCount = m.MorphKeyframes.Count,
                stateKeyCount = m.ModelKeyframes.Count
            };
        }

        return new
        {
            codepage,
            width,
            height,
            endFrame,
            fps,
            physicsMode,
            actorCount = reparsed.Models.Count,
            cameraKeyCount = reparsed.Camera.Keyframes.Count,
            sha256 = Hash(bytes),
            sizeBytes = bytes.LongLength,
            pmxMapEmitted = fullMapPath != null,
            actors = actorSummaries
        };
    }

    internal static PmmString EncodePmmString(string text, int primaryCodePage, int fixedWidth = -1)
    {
        ArgumentNullException.ThrowIfNull(text);
        Require(!text.Contains('\0'), "string contains NUL character");
        Require(primaryCodePage is 932 or 936, "codepage must be 932 or 936");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        int altCodePage = primaryCodePage == 936 ? 932 : 936;
        var primaryStrict = Encoding.GetEncoding(primaryCodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var altStrict = Encoding.GetEncoding(altCodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        var primaryPermissive = Encoding.GetEncoding(primaryCodePage);

        byte[] raw;
        try
        {
            raw = primaryStrict.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            try
            {
                raw = altStrict.GetBytes(text);
            }
            catch (EncoderFallbackException)
            {
                throw new InvalidDataException("text cannot be encoded in CP932/CP936");
            }
        }

        int maxBytes = fixedWidth < 0 ? 255 : fixedWidth;
        Require(raw.Length <= maxBytes, $"encoded string exceeds {maxBytes} bytes");
        Require(Array.IndexOf(raw, (byte)0) < 0, "encoded string contains NUL byte");

        string value = primaryPermissive.GetString(raw);
        if (fixedWidth >= 0)
        {
            var padded = new byte[fixedWidth];
            raw.CopyTo(padded, 0);
            return new PmmString(0, value, Array.AsReadOnly(padded));
        }

        return new PmmString(0, value, Array.AsReadOnly(raw));
    }

    private static readonly byte[] LinearChannel = [20, 20, 107, 107];

    private static (Dictionary<string, int> ByName, HashSet<string> Duplicates) BuildNameIndex(IEnumerable<string> names)
    {
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        int idx = 0;
        foreach (string name in names)
        {
            if (!byName.TryAdd(name, idx))
                duplicates.Add(name);
            idx++;
        }
        return (byName, duplicates);
    }

    private static int ResolveTargetIndex(
        InitPmmTargetRef target,
        int count,
        Dictionary<string, int> byName,
        HashSet<string> duplicates,
        string kind,
        string context)
    {
        if (target.Index is int explicitIdx)
        {
            Require(explicitIdx >= 0 && explicitIdx < count, $"{context} {kind} index out of range");
            return explicitIdx;
        }
        if (target.Name is string name)
        {
            if (byName.TryGetValue(name, out int namedIdx))
            {
                Require(!duplicates.Contains(name), $"{context} ambiguous {kind} name");
                return namedIdx;
            }
            if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedIdx))
            {
                Require(parsedIdx >= 0 && parsedIdx < count, $"{context} {kind} index out of range");
                return parsedIdx;
            }
            throw new InvalidDataException($"{context} unknown {kind}");
        }
        throw new InvalidDataException($"{context} invalid {kind} reference");
    }

    private static Quaternion ParseRotation(float[]? rotationDeg, float[]? rotationQuat, string fieldPrefix)
    {
        Require(!(rotationDeg != null && rotationQuat != null),
            $"{fieldPrefix} rotationDeg and rotationQuat are mutually exclusive");
        if (rotationDeg != null)
        {
            Vector3 deg = ParseVec3(rotationDeg, Vector3.Zero, $"{fieldPrefix}.rotationDeg");
            float rx = deg.X * (MathF.PI / 180f);
            float ry = deg.Y * (MathF.PI / 180f);
            float rz = deg.Z * (MathF.PI / 180f);
            Require(float.IsFinite(rx) && float.IsFinite(ry) && float.IsFinite(rz),
                $"{fieldPrefix}.rotationDeg must be finite");
            var rot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(ry, rx, rz));
            Require(float.IsFinite(rot.X) && float.IsFinite(rot.Y) && float.IsFinite(rot.Z) && float.IsFinite(rot.W),
                $"{fieldPrefix}.rotationDeg must produce a finite rotation");
            return rot;
        }
        if (rotationQuat != null)
        {
            Require(rotationQuat.Length == 4
                && float.IsFinite(rotationQuat[0])
                && float.IsFinite(rotationQuat[1])
                && float.IsFinite(rotationQuat[2])
                && float.IsFinite(rotationQuat[3]),
                $"{fieldPrefix}.rotationQuat must have 4 finite values");
            var raw = new Quaternion(rotationQuat[0], rotationQuat[1], rotationQuat[2], rotationQuat[3]);
            float lenSq = raw.LengthSquared();
            Require(float.IsFinite(lenSq) && lenSq > 1e-12f, $"{fieldPrefix}.rotationQuat must be non-zero");
            var rot = Quaternion.Normalize(raw);
            Require(float.IsFinite(rot.X) && float.IsFinite(rot.Y) && float.IsFinite(rot.Z) && float.IsFinite(rot.W),
                $"{fieldPrefix}.rotationQuat must produce a finite rotation");
            return rot;
        }
        return Quaternion.Identity;
    }

    private static byte[] ParseBoneCurves(InitPmmBoneCurves? curves, string field)
    {
        if (curves == null)
            return Plan.LinearControls(4);

        if (curves.Raw != null)
        {
            Require(curves.Raw.Length == 16, $"{field} must have 16 integers in 0..127");
            var raw = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                int v = curves.Raw[i];
                Require(v is >= 0 and <= 127, $"{field} values must be in 0..127");
                raw[i] = (byte)v;
            }
            return raw;
        }

        var result = new byte[16];
        WriteCurveChannel(result, 0, curves.X, $"{field}.x");
        WriteCurveChannel(result, 4, curves.Y, $"{field}.y");
        WriteCurveChannel(result, 8, curves.Z, $"{field}.z");
        WriteCurveChannel(result, 12, curves.Rotation, $"{field}.rotation");
        return result;
    }

    private static byte[] ParseCameraCurves(InitPmmCameraCurves? curves, string field)
    {
        if (curves == null)
            return Plan.LinearControls(6);

        if (curves.Raw != null)
        {
            Require(curves.Raw.Length == 24, $"{field} must have 24 integers in 0..127");
            var raw = new byte[24];
            for (int i = 0; i < 24; i++)
            {
                int v = curves.Raw[i];
                Require(v is >= 0 and <= 127, $"{field} values must be in 0..127");
                raw[i] = (byte)v;
            }
            return raw;
        }

        var result = new byte[24];
        WriteCurveChannel(result, 0, curves.X, $"{field}.x");
        WriteCurveChannel(result, 4, curves.Y, $"{field}.y");
        WriteCurveChannel(result, 8, curves.Z, $"{field}.z");
        WriteCurveChannel(result, 12, curves.Rotation, $"{field}.rotation");
        WriteCurveChannel(result, 16, curves.Distance, $"{field}.distance");
        WriteCurveChannel(result, 20, curves.Fov, $"{field}.fov");
        return result;
    }

    private static void WriteCurveChannel(byte[] destination, int offset, int[]? values, string field)
    {
        if (values == null)
        {
            LinearChannel.CopyTo(destination, offset);
            return;
        }
        Require(values.Length == 4, $"{field} must have 4 integers in 0..127");
        for (int i = 0; i < 4; i++)
        {
            int v = values[i];
            Require(v is >= 0 and <= 127, $"{field} values must be in 0..127");
            destination[offset + i] = (byte)v;
        }
    }

    private static PmmOutsideParent[] CloneOutsideParents(PmmOutsideParent[] source)
    {
        var copy = new PmmOutsideParent[source.Length];
        for (int i = 0; i < source.Length; i++)
            copy[i] = new PmmOutsideParent(0, source[i].ModelIndex, source[i].BoneIndex);
        return copy;
    }

    private static void ValidateReparsedLinks(PmmDocument doc)
    {
        foreach (var m in doc.Models)
        {
            ValidateResolvedTrackGroups(
                PmmMotionAdapter.ResolveTracks(m.InitialBoneKeyframes, m.BoneKeyframes, m.BoneNames.Count, "bone"),
                "bone");
            ValidateResolvedTrackGroups(
                PmmMotionAdapter.ResolveTracks(m.InitialMorphKeyframes, m.MorphKeyframes, m.MorphNames.Count, "morph"),
                "morph");
            ValidateResolvedTrackGroups(
                PmmMotionAdapter.ResolveTracks([m.InitialModelKeyframe], m.ModelKeyframes, 1, "model"),
                "model");
        }
        ValidateResolvedTrackGroups(
            PmmMotionAdapter.ResolveTracks([doc.Camera.InitialKeyframe], doc.Camera.Keyframes, 1, "camera"),
            "camera");
    }

    private static void ValidateResolvedTrackGroups<T>(IReadOnlyList<(T Key, int Track)> resolved, string kind)
        where T : PmmKeyframe
    {
        foreach (var group in resolved.GroupBy(x => x.Track))
        {
            var keys = group.Select(x => x.Key).OrderBy(k => k.Frame).ToArray();
            Require(keys.Length > 0 && keys[0].Frame == 0, $"PMM {kind} track missing frame 0");
            for (int i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                if (i > 0)
                {
                    Require(keys[i - 1].Frame < k.Frame, $"PMM {kind} track non-increasing frames");
                    Require(k.PreviousIndex == keys[i - 1].ObjectIndex, $"PMM {kind} track broken previous link");
                }
                int expectedNext = i + 1 == keys.Length ? 0 : keys[i + 1].ObjectIndex;
                Require(k.NextIndex == expectedNext, $"PMM {kind} track broken next link");
            }
        }
    }

    private static Vector3 ParseVec3(float[]? values, Vector3 fallback, string field)
    {
        if (values == null) return fallback;
        Require(values.Length == 3
            && float.IsFinite(values[0])
            && float.IsFinite(values[1])
            && float.IsFinite(values[2]),
            $"{field} must have 3 finite values");
        return new Vector3(values[0], values[1], values[2]);
    }

    private static string GetFullPathSafe(string path, string message)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new InvalidDataException(message);
        }
    }

    private static void RejectReparsePointsSafe(string path)
    {
        try
        {
            AssetPathSafety.RejectReparsePoints(path);
        }
        catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
        {
            throw new InvalidDataException("path must not traverse reparse points");
        }
        catch (PathTooLongException)
        {
            throw new InvalidDataException("invalid path");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("file or directory not found or inaccessible");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("invalid path");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
