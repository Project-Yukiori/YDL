using System.Numerics;
using System.Text;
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
    InitPmmSelfShadow? SelfShadow = null);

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
    bool? SelfShadow = null);

internal sealed record InitPmmCamera(
    float[]? LookAt = null,
    float[]? AngleDeg = null,
    float[]? AngleRad = null,
    float? Distance = null,
    int? Fov = null,
    bool? Perspective = null);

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
            Vector3 Pos,
            Quaternion Rot,
            float[] MorphWeights,
            int PlaceIdx,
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
            Require(!(spec.RotationDeg != null && spec.RotationQuat != null),
                $"actors[{i}] rotationDeg and rotationQuat are mutually exclusive");
            Quaternion rot;
            if (spec.RotationDeg != null)
            {
                Vector3 deg = ParseVec3(spec.RotationDeg, Vector3.Zero, $"actors[{i}].rotationDeg");
                float rx = deg.X * (MathF.PI / 180f);
                float ry = deg.Y * (MathF.PI / 180f);
                float rz = deg.Z * (MathF.PI / 180f);
                rot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(ry, rx, rz));
            }
            else if (spec.RotationQuat != null)
            {
                Require(spec.RotationQuat.Length == 4
                    && float.IsFinite(spec.RotationQuat[0])
                    && float.IsFinite(spec.RotationQuat[1])
                    && float.IsFinite(spec.RotationQuat[2])
                    && float.IsFinite(spec.RotationQuat[3]),
                    $"actors[{i}].rotationQuat must have 4 finite values");
                var raw = new Quaternion(spec.RotationQuat[0], spec.RotationQuat[1], spec.RotationQuat[2], spec.RotationQuat[3]);
                float lenSq = raw.LengthSquared();
                Require(float.IsFinite(lenSq) && lenSq > 1e-12f, $"actors[{i}].rotationQuat must be non-zero");
                rot = Quaternion.Normalize(raw);
            }
            else
            {
                rot = Quaternion.Identity;
            }

            bool visible = spec.Visible ?? true;
            bool ikEnabled = spec.IkEnabled ?? true;
            float edgeWidth = spec.EdgeWidth ?? 1.0f;
            Require(float.IsFinite(edgeWidth) && edgeWidth >= 0f, $"actors[{i}].edgeWidth must be finite and >= 0");
            bool selfShadow = spec.SelfShadow ?? true;

            var morphWeights = new float[pmx.Morphs.Count];
            if (spec.InitialMorphs is { Count: > 0 })
            {
                var morphIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
                var duplicateMorphNames = new HashSet<string>(StringComparer.Ordinal);
                for (int m = 0; m < pmx.Morphs.Count; m++)
                {
                    if (!morphIndexByName.TryAdd(pmx.Morphs[m].Name, m))
                        duplicateMorphNames.Add(pmx.Morphs[m].Name);
                }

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

            string? placementBone = placeIdx >= 0 ? pmx.Bones[placeIdx].Name : null;
            loadedActors[i] = (spec, pmx, fullPmxPath, pos, rot, morphWeights, placeIdx, placementBone,
                visible, ikEnabled, edgeWidth, selfShadow);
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

            var boneNames = new PmmString[pmx.Bones.Count];
            var initialBones = new PmmBoneKeyframe[pmx.Bones.Count];
            var boneStates = new PmmBoneState[pmx.Bones.Count];
            var constraintIndices = new List<int>();
            var outsideParentIndices = new List<int>();

            for (int b = 0; b < pmx.Bones.Count; b++)
            {
                var bone = pmx.Bones[b];
                boneNames[b] = EncodePmmString(bone.Name, codepage);
                Vector3 t = b == a.PlaceIdx ? a.Pos : Vector3.Zero;
                Quaternion r = b == a.PlaceIdx ? a.Rot : Quaternion.Identity;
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
                    constraintIndices.Add(b);
                if ((bone.Flags & PmxBoneFlags.DeformOuterParent) != 0)
                    outsideParentIndices.Add(b);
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

            string modelName = a.Spec.Name ?? pmx.Name;
            string englishName = a.Spec.EnglishName ?? pmx.EnglishName;

            pmmModels[i] = new PmmModel
            {
                Index = (byte)i,
                Name = EncodePmmString(modelName, codepage),
                EnglishName = EncodePmmString(englishName, codepage),
                Path = EncodePmmString(storedPath, codepage, fixedWidth: 256),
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
                LastFrame = endFrame,
                InitialBoneKeyframes = initialBones,
                BoneKeyframes = [],
                InitialMorphKeyframes = initialMorphs,
                MorphKeyframes = [],
                InitialModelKeyframe = new PmmModelKeyframe
                {
                    ObjectIndex = 0,
                    Frame = 0,
                    PreviousIndex = 0,
                    NextIndex = 0,
                    Visible = a.Visible,
                    ConstraintEnabled = constraintEnabled,
                    OutsideParents = outsideParents,
                    Selected = false
                },
                ModelKeyframes = [],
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

        var camInitial = new PmmCameraKeyframe
        {
            ObjectIndex = 0,
            Frame = 0,
            PreviousIndex = 0,
            NextIndex = endFrame > 0 ? 1 : 0,
            Distance = camDistance,
            LookAt = camLookAt,
            Angle = camAngle,
            ParentModelIndex = -1,
            ParentBoneIndex = -1,
            Interpolation = Plan.LinearControls(6),
            Perspective = camPerspective,
            Fov = camFov,
            Selected = false
        };
        PmmCameraKeyframe[] camExtras = endFrame > 0
            ? [
                new PmmCameraKeyframe
                {
                    ObjectIndex = 1,
                    Frame = endFrame,
                    PreviousIndex = 0,
                    NextIndex = 0,
                    Distance = camDistance,
                    LookAt = camLookAt,
                    Angle = camAngle,
                    ParentModelIndex = -1,
                    ParentBoneIndex = -1,
                    Interpolation = Plan.LinearControls(6),
                    Perspective = camPerspective,
                    Fov = camFov,
                    Selected = false
                }
            ]
            : [];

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
            _ = new PmmSceneTracks(doc).SavedCamera.CreateCamera().ViewProjection(1, 1);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or InvalidDataException or InvalidOperationException)
        {
            throw new InvalidDataException("invalid camera configuration");
        }

        // Validate byte-exact roundtrip before publishing anything.
        var writeOpts = new PmmWriteOptions { AnsiCodePage = codepage, PreserveOriginalStringBytes = true };
        byte[] bytes;
        PmmDocument reparsed;
        try
        {
            bytes = PmmWriter.ToBytes(doc, writeOpts);
            reparsed = PmmReader.Read(new MemoryStream(bytes, writable: false), new PmmReadOptions { AnsiCodePage = codepage });
            byte[] reserialized = PmmWriter.ToBytes(reparsed, writeOpts);
            Require(reserialized.SequenceEqual(bytes), "PMM roundtrip mismatch");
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
                placementBone = loadedActors[i].PlacementBone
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
