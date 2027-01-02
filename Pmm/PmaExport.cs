using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using static Template;
using static Workspace;

internal sealed record RenderPmaBuildOptions(
    ProjectPhysicsBackend Physics = ProjectPhysicsBackend.BepuMmd,
    string? Style = null,
    IReadOnlyDictionary<int, string>? ModelStyles = null,
    IReadOnlyDictionary<int, string>? Roles = null,
    IReadOnlyDictionary<int, string>? ModelHeaders = null,
    bool IndoorLights = false,
    bool? AllowMissingDependencies = null,
    bool AutoShortModelHeaders = true,
    string ModelHeaderOptionHint = "modelHeaders");

internal sealed record RenderPmaBuildResult(
    int IndoorLightsAdded,
    string Style,
    bool AllowMissingDependencies);

internal sealed class PmaNoOpPhysicsProvider : IProjectPhysicsBackendProvider
{
    public int PoseInitializationSubsteps => 0;

    public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return new NoOpMutableBackend();
    }

    public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return new NoOpMutableBackend();
    }

    public ISoftBodyBackend CreateSoftBody(ProjectPhysicsSettings settings, EditableSceneObject item)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return new NoOpSoftBodyBackend();
    }

    private sealed class NoOpMutableBackend : ICharacterPhysicsMutableBackend, ICharacterSoftBodyProvider
    {
        private readonly Dictionary<int, Matrix4x4> bodies = new();
        private int nextBody;
        private int nextJoint;

        public string Name => "NoOp";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();

        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms)
        {
            bodies.Clear();
            nextBody = bodyWorldTransforms.Length;
            nextJoint = 0;
            for (int i = 0; i < bodyWorldTransforms.Length; i++)
                bodies[i] = CanonicalRigid(bodyWorldTransforms[i]);
        }

        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 worldTransform)
        {
            int slot = nextBody++;
            bodies[slot] = CanonicalRigid(worldTransform);
            return slot;
        }

        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 localFrameA, Matrix4x4 localFrameB)
            => nextJoint++;

        public void RemoveJoint(int jointIndex) { }

        public void RemoveBody(int bodyIndex) => bodies.Remove(bodyIndex);

        public void ResetBody(int bodyIndex, Matrix4x4 worldTransform)
            => bodies[bodyIndex] = CanonicalRigid(worldTransform);

        public void SetBodyKinematic(int bodyIndex, bool kinematic) { }

        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds)
            => bodies[bodyIndex] = CanonicalRigid(worldTransform);

        public Matrix4x4 GetBodyWorldTransform(int bodyIndex)
            => bodies.TryGetValue(bodyIndex, out var transform) ? transform : Matrix4x4.Identity;

        public void Step(float stepSeconds) { }

        public void ApplyImpulse(int bodyIndex, Vector3 linearImpulse, Vector3 angularImpulse) { }

        public void SetGravity(Vector3 gravity) { }

        public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> rigidBodySlots)
            => new NoOpSoftBodyBinding();

        public void Dispose() => bodies.Clear();

        private static Matrix4x4 CanonicalRigid(Matrix4x4 transform)
        {
            if (Matrix4x4.Decompose(transform, out _, out var rotation, out var translation)
                && float.IsFinite(translation.X) && float.IsFinite(translation.Y) && float.IsFinite(translation.Z))
            {
                float lenSq = rotation.LengthSquared();
                if (float.IsFinite(lenSq) && lenSq > 1e-12f)
                    return Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation)) * Matrix4x4.CreateTranslation(translation);
            }
            return Matrix4x4.Identity;
        }
    }

    private sealed class NoOpSoftBodyBinding : ICharacterSoftBodyBinding
    {
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, ReadOnlySpan<Vector3> worldSkinnedPositions) { }
        public void SetTargets(ReadOnlySpan<Vector3> worldSkinnedPositions) { }
        public IReadOnlyList<SoftBodySample> Sample() => Array.Empty<SoftBodySample>();
        public void SetFrozen(bool frozen) { }
        public void Rebase(Matrix4x4 worldDelta) { }
        public void Dispose() { }
    }

    private sealed class NoOpSoftBodyBackend : ISoftBodyBackend, ISoftBodyRigidProxyUpdater
    {
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, IReadOnlyList<PhysicsBodyDefinition> colliders) { }
        public void Reset(ReadOnlySpan<Vector3> globalSkinnedPositions, ReadOnlySpan<Matrix4x4> rigidWorlds) { }
        public void Step(float seconds, ReadOnlySpan<Vector3> globalSkinnedPositions, ReadOnlySpan<Matrix4x4> rigidWorlds) { }
        public IReadOnlyList<SoftBodySample> Sample() => Array.Empty<SoftBodySample>();
        public void SetGravity(Vector3 gravity) { }
        public void UpdateRigidProxies(ReadOnlySpan<Matrix4x4> rigidWorlds) { }
        public void Dispose() { }
    }
}

static class PmaExport
{
    private sealed record SkippedTextureEntry(int Model, int? Slot, string Reason);

    public static PmaClassifyResult ClassifyTemplate(Template scene, string? revision, ExternalPmx? selection = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var models = new Dictionary<byte, (string Status, PmxModel? Model, string? Path)>(scene.Doc.Models.Count);
        foreach (var m in scene.Doc.Models)
        {
            if (scene.Models.TryGetValue(m.Index, out var pair))
                models[m.Index] = ("present", pair.Model, pair.Path);
            else
                models[m.Index] = ("missing", null, null);
        }
        string templateFolder = Path.GetDirectoryName(scene.FileName)!;
        return PmaClassifier.Classify("ydlp", scene.Doc, templateFolder, revision, models, BuildExternalActorSet(scene.Doc, selection));
    }

    public static void RunClassify(string[] args, ExternalPmx? selection, CliReport? cli)
    {
        if (args.Length < 2)
        {
            cli?.At("arguments", 1);
            throw new ArgumentException("expected pma-classify <project.ydlp> | pma-classify <input.pmm> <page>");
        }

        string input = args[1];
        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(input, allowParentTraversal: true, out _), "invalid input path");

        bool isYdlp = input.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = input.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);
        PmaClassifyResult result;

        if (isYdlp)
        {
            if (args.Length != 2)
            {
                cli?.At("arguments", 2);
                throw new ArgumentException("expected pma-classify <project.ydlp>");
            }
            var loaded = OpenWorkspaceSafe(input, selection, cli);
            cli?.At("classify");
            result = ClassifyTemplate(loaded.Current, loaded.Revision, selection);
        }
        else if (isPmm)
        {
            if (args.Length != 3)
            {
                cli?.At("arguments", args.Length < 3 ? 2 : 3);
                throw new ArgumentException("expected pma-classify <input.pmm> <page>");
            }
            cli?.At("arguments", 2);
            Require(int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int page) && page is 932 or 936,
                "expected 932 or 936");
            cli?.At("open", 1);
            var (doc, folder) = OpenTemplateSafe(input, page, selection);
            cli?.At("classify");
            var models = new Dictionary<byte, (string Status, PmxModel? Model, string? Path)>(doc.Models.Count);
            foreach (var m in doc.Models)
            {
                string? resolved = selection?.FileFor(m) ?? ModelTexturePath.Resolve(folder, m.Path.Value);
                var (status, _, pmx) = ExternalPmx.ReadCandidate(resolved);
                Require(models.TryAdd(m.Index, (status, pmx, resolved)), $"duplicate actor {m.Index}");
            }
            result = PmaClassifier.Classify("pmm", doc, folder, null, models, BuildExternalActorSet(doc, selection));
        }
        else
        {
            cli?.At("arguments", 1);
            throw new ArgumentException("expected .ydlp or .pmm input");
        }

        if (cli == null) Print(result);
        else cli.Success(PmaClassifier.ProjectSummary(result));
    }

    public static void RunExport(string[] args, ExternalPmx? selection, CliReport? cli)
    {
        if (args.Length < 2)
        {
            cli?.At("arguments", 1);
            throw new ArgumentException("expected export-pma <project.ydlp> <output.pma> [options...] | export-pma <input.pmm> <page> <output.pma> [options...]");
        }

        string input = args[1];
        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(input, allowParentTraversal: true, out _), "invalid input path");

        bool isYdlp = input.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = input.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);
        if (!isYdlp && !isPmm)
        {
            cli?.At("arguments", 1);
            throw new ArgumentException("expected .ydlp or .pmm input");
        }

        int page = 0;
        int outputIndex;
        int optStart;
        if (isYdlp)
        {
            if (args.Length < 3)
            {
                cli?.At("arguments", 2);
                throw new ArgumentException("expected export-pma <project.ydlp> <output.pma> [options...]");
            }
            outputIndex = 2;
            optStart = 3;
        }
        else
        {
            if (args.Length < 4)
            {
                cli?.At("arguments", args.Length < 3 ? 2 : 3);
                throw new ArgumentException("expected export-pma <input.pmm> <page> <output.pma> [options...]");
            }
            cli?.At("arguments", 2);
            Require(int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out page) && page is 932 or 936,
                "expected 932 or 936");
            outputIndex = 3;
            optStart = 4;
        }

        string output = args[outputIndex];
        string inputKind = isYdlp ? "ydlp" : "pmm";

        ProjectPhysicsBackend physicsBackend = ProjectPhysicsBackend.BepuMmd;
        bool hasPhysics = false;
        RenderingPresetReference defaultStyle = RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd);
        bool hasStyle = false;
        var modelStyles = new Dictionary<byte, RenderingPresetReference>();
        var roleOverrides = new Dictionary<byte, ModelPurpose>();
        var modelHeaders = new Dictionary<byte, string>();
        bool allowMissingDependencies = false;
        bool verify = false;
        bool indoorLights = false;

        for (int i = optStart; i < args.Length; i++)
        {
            cli?.At("arguments", i);
            switch (args[i])
            {
                case "--physics":
                {
                    if (hasPhysics) throw new ArgumentException("duplicate --physics option");
                    if (i + 1 >= args.Length) throw new ArgumentException("missing value for --physics");
                    i++;
                    cli?.At("arguments", i);
                    physicsBackend = ParsePhysics(args[i]);
                    hasPhysics = true;
                    break;
                }
                case "--style":
                {
                    if (hasStyle) throw new ArgumentException("duplicate --style option");
                    if (i + 1 >= args.Length) throw new ArgumentException("missing value for --style");
                    i++;
                    cli?.At("arguments", i);
                    defaultStyle = ParseStyle(args[i]);
                    hasStyle = true;
                    break;
                }
                case "--model-style":
                {
                    if (i + 1 >= args.Length) throw new ArgumentException("missing value for --model-style");
                    i++;
                    cli?.At("arguments", i);
                    var (actorIndex, styleValue) = ParseActorPair(args[i], "--model-style");
                    var styleRef = ParseStyle(styleValue);
                    Require(modelStyles.TryAdd(actorIndex, styleRef), "duplicate --model-style actor");
                    break;
                }
                case "--role":
                {
                    if (i + 1 >= args.Length) throw new ArgumentException("missing value for --role");
                    i++;
                    cli?.At("arguments", i);
                    var (actorIndex, roleSpec) = ParseActorPair(args[i], "--role");
                    var purpose = ParseRoleSpec(actorIndex, roleSpec);
                    Require(roleOverrides.TryAdd(actorIndex, purpose), "duplicate --role actor");
                    break;
                }
                case "--model-header":
                {
                    if (i + 1 >= args.Length) throw new ArgumentException("missing value for --model-header");
                    i++;
                    cli?.At("arguments", i);
                    var (actorIndex, shortName) = ParseActorPair(args[i], "--model-header");
                    Require(!string.IsNullOrWhiteSpace(shortName), "empty --model-header value");
                    Require(modelHeaders.TryAdd(actorIndex, shortName), "duplicate --model-header actor");
                    break;
                }
                case "--allow-missing-dependencies":
                {
                    if (allowMissingDependencies) throw new ArgumentException("duplicate --allow-missing-dependencies option");
                    allowMissingDependencies = true;
                    break;
                }
                case "--verify":
                {
                    if (verify) throw new ArgumentException("duplicate --verify option");
                    verify = true;
                    break;
                }
                case "--indoor-lights":
                {
                    if (indoorLights) throw new ArgumentException("duplicate --indoor-lights option");
                    indoorLights = true;
                    break;
                }
                default:
                    throw new ArgumentException("unknown option");
            }
        }

        var core = ExportCore(
            input,
            isYdlp,
            page,
            output,
            outputIndex,
            selection,
            physicsBackend,
            defaultStyle,
            modelStyles,
            roleOverrides,
            modelHeaders,
            allowMissingDependencies,
            verify,
            indoorLights,
            enforceSameFolderWithSelection: true,
            cli);

        var result = new
        {
            inputKind,
            sha256 = core.Sha256,
            sizeBytes = core.SizeBytes,
            fileCount = core.FileCount,
            actorCount = core.ActorCount,
            physics = physicsBackend.ToString(),
            style = defaultStyle.StableId,
            modelStyles = modelStyles
                .OrderBy(kv => kv.Key)
                .ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value.StableId),
            verified = verify,
            physicsVerified = core.PhysicsVerified,
            indoorLightsAdded = core.IndoorLightsAdded,
            allowMissingDependencies,
            skippedTextureCount = core.SkippedTextures.Length,
            skippedTextures = core.SkippedTextures.Select(s => new
            {
                model = s.Model,
                slot = s.Slot,
                reason = s.Reason
            }).ToArray(),
            mediaCount = core.MediaCount,
            roles = core.RoleSummary,
            videoExportPrompt = VideoExportPresets.BuildUserPrompt(core.DurationFrames, 0, core.DurationFrames)
        };

        if (cli == null) Print(result);
        else cli.Success(result);
    }

    internal static RenderPmaBuildResult BuildTempPmaForRender(
        string inputPath,
        int? pmmCodePage,
        string outputPmaPath,
        ExternalPmx? selection,
        RenderPmaBuildOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Require(AssetPathSafety.TryValidatePath(inputPath, allowParentTraversal: true, out _), "invalid input path");

        bool isYdlp = inputPath.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = inputPath.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);
        if (!isYdlp && !isPmm)
            throw new ArgumentException("expected .ydlp or .pmm input");

        int page = 0;
        if (isYdlp)
        {
            Require(pmmCodePage is null, "pmmCodePage must be null for .ydlp input");
        }
        else
        {
            if (pmmCodePage is not int validPage || validPage is not (932 or 936))
                throw new InvalidDataException("expected 932 or 936");
            page = validPage;
        }

        Require(options.Physics is ProjectPhysicsBackend.Bullet or ProjectPhysicsBackend.BepuMmd or ProjectPhysicsBackend.Bepu,
            "physics must be Bullet, BepuMmd or Bepu");

        RenderingPresetReference defaultStyle = string.IsNullOrWhiteSpace(options.Style)
            ? RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd)
            : ParseStyle(options.Style);

        var modelStyles = new Dictionary<byte, RenderingPresetReference>();
        if (options.ModelStyles != null)
        {
            foreach (var (actorInt, styleValue) in options.ModelStyles)
            {
                Require(actorInt is >= 0 and <= 255, "invalid modelStyles actor");
                byte actorIdx = (byte)actorInt;
                Require(modelStyles.TryAdd(actorIdx, ParseStyle(styleValue)), "duplicate modelStyles actor");
            }
        }

        var roleOverrides = new Dictionary<byte, ModelPurpose>();
        if (options.Roles != null)
        {
            foreach (var (actorInt, roleSpec) in options.Roles)
            {
                Require(actorInt is >= 0 and <= 255, "invalid roles actor");
                byte actorIdx = (byte)actorInt;
                Require(roleOverrides.TryAdd(actorIdx, ParseRoleSpec(actorIdx, roleSpec)), "duplicate roles actor");
            }
        }

        string headerHint = string.IsNullOrWhiteSpace(options.ModelHeaderOptionHint)
            ? "modelHeaders"
            : options.ModelHeaderOptionHint;

        var modelHeaders = new Dictionary<byte, string>();
        if (options.ModelHeaders != null)
        {
            foreach (var (actorInt, shortName) in options.ModelHeaders)
            {
                Require(actorInt is >= 0 and <= 255, $"invalid {headerHint} actor");
                Require(!string.IsNullOrWhiteSpace(shortName), $"empty {headerHint} value");
                byte actorIdx = (byte)actorInt;
                Require(modelHeaders.TryAdd(actorIdx, shortName), $"duplicate {headerHint} actor");
            }
        }

        var core = ExportCore(
            inputPath,
            isYdlp,
            page,
            outputPmaPath,
            outputIndex: 0,
            selection,
            options.Physics,
            defaultStyle,
            modelStyles,
            roleOverrides,
            modelHeaders,
            options.AllowMissingDependencies,
            verify: false,
            options.IndoorLights,
            enforceSameFolderWithSelection: false,
            cli: null,
            autoShortModelHeaders: options.AutoShortModelHeaders,
            modelHeaderOptionHint: headerHint,
            roleOptionHint: "roles",
            modelStyleOptionHint: "modelStyles",
            missingDependenciesOptionHint: "allowMissingDependencies");

        return new RenderPmaBuildResult(core.IndoorLightsAdded, defaultStyle.StableId, core.AllowMissingDependencies);
    }

    internal static int ApplyIndoorLights(
        SceneProjectSession session,
        IReadOnlyDictionary<Guid, PmxModel> pmxByObjectId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(pmxByObjectId);
        if (session.Lighting.Lights.Count > 0) return 0;

        var purposes = new Dictionary<Guid, ModelPurpose>(session.Objects.Count);
        foreach (var obj in session.Objects)
            purposes[obj.Id] = session.GetModelPurpose(obj.Id);

        if (!TryComputeIndoorRoomBounds(session.Objects, pmxByObjectId, purposes, out _, out _))
            return 0;

        var focusPositions = CollectActorFocusPositions(session, pmxByObjectId, purposes);

        int added = 0;
        session.Edit(edit => added = ApplyIndoorLights(edit, pmxByObjectId, purposes, focusPositions));
        return added;
    }

    internal static int ApplyIndoorLights(
        SceneProjectEdit edit,
        IReadOnlyDictionary<Guid, PmxModel> pmxByObjectId,
        IReadOnlyDictionary<Guid, ModelPurpose> purposesByObjectId,
        IReadOnlyList<Vector3>? focusPositions = null)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentNullException.ThrowIfNull(pmxByObjectId);
        ArgumentNullException.ThrowIfNull(purposesByObjectId);

        if (edit.Lighting.Snapshot.Lights.Count > 0) return 0;
        if (!TryComputeIndoorRoomBounds(edit.Composition.Objects, pmxByObjectId, purposesByObjectId, out var min, out var max))
            return 0;

        var interior = AnalyzeIndoorInterior(
            edit.Composition.Objects,
            pmxByObjectId,
            purposesByObjectId,
            min,
            max,
            focusPositions);

        float effMinX = interior.EffectiveRoomMinX;
        float effMaxX = interior.EffectiveRoomMaxX;
        float effMinZ = interior.EffectiveRoomMinZ;
        float effMaxZ = interior.EffectiveRoomMaxZ;
        float effSizeX = MathF.Max(effMaxX - effMinX, 1f);
        float effSizeZ = MathF.Max(effMaxZ - effMinZ, 1f);

        bool alongX = effSizeX >= effSizeZ;
        float longMin = alongX ? effMinX : effMinZ;
        float longMax = alongX ? effMaxX : effMaxZ;
        float longSpan = alongX ? effSizeX : effSizeZ;
        float shortMin = alongX ? effMinZ : effMinX;
        float shortMax = alongX ? effMaxZ : effMaxX;
        float shortSpan = alongX ? effSizeZ : effSizeX;
        float focusLongSpan = alongX ? interior.FocusSpanX : interior.FocusSpanZ;

        float effectiveFloorY = interior.EffectiveFloorY;
        float effectiveCeilingY = interior.EffectiveCeilingY;
        float actualHeight = MathF.Max(effectiveCeilingY - effectiveFloorY, 1f);
        float roomHeight = MathF.Max(actualHeight, 4f);
        float clearance = Math.Clamp(actualHeight * 0.08f, MathF.Min(1.0f, actualHeight * 0.25f), 4.0f);
        float yLight = effectiveCeilingY - clearance;
        yLight = MathF.Max(yLight, effectiveFloorY + actualHeight * 0.5f);

        int n = Math.Clamp((int)MathF.Round(longSpan / MathF.Max(shortSpan, 1f)), 1, 4);

        float crossPos = interior.HasFocus
            ? Math.Clamp(alongX ? interior.FocusCenterZ : interior.FocusCenterX, shortMin + shortSpan * 0.25f, shortMax - shortSpan * 0.25f)
            : 0.5f * (shortMin + shortMax);

        Span<float> longPositions = stackalloc float[n];
        if (n == 1)
        {
            longPositions[0] = interior.HasFocus
                ? Math.Clamp(alongX ? interior.FocusCenterX : interior.FocusCenterZ, longMin + longSpan * 0.15f, longMax - longSpan * 0.15f)
                : 0.5f * (longMin + longMax);
        }
        else if (interior.HasFocus)
        {
            float focusLong = alongX ? interior.FocusCenterX : interior.FocusCenterZ;
            float maxHalf = 0.5f * longSpan * ((n - 1f) / n);
            float desiredHalf = MathF.Min(
                maxHalf,
                MathF.Max(focusLongSpan * 0.5f + roomHeight, shortSpan * 0.75f * (n - 1f) * 0.5f));
            float safeMin = longMin + longSpan * 0.10f;
            float safeMax = longMax - longSpan * 0.10f;
            float clampedHalf = MathF.Min(desiredHalf, 0.5f * MathF.Max(safeMax - safeMin, 0f));
            float centerLo = safeMin + clampedHalf;
            float centerHi = safeMax - clampedHalf;
            float stripCenter = centerLo >= centerHi
                ? 0.5f * (safeMin + safeMax)
                : Math.Clamp(focusLong, centerLo, centerHi);
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / (n - 1);
                longPositions[i] = stripCenter - clampedHalf + 2f * clampedHalf * t;
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                float frac = (i + 0.5f) / n;
                longPositions[i] = longMin + longSpan * frac;
            }
        }

        int shadowIndex = n / 2;
        if (interior.HasFocus)
        {
            float bestDistSq = float.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                float lx = alongX ? longPositions[i] : crossPos;
                float lz = alongX ? crossPos : longPositions[i];
                float dx = lx - interior.FocusCenterX;
                float dz = lz - interior.FocusCenterZ;
                float dSq = dx * dx + dz * dz;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    shadowIndex = i;
                }
            }
        }

        var warmColor = new Vector3(1.0f, 0.94f, 0.86f);
        var areaSize = new Vector2(
            Math.Clamp(shortSpan * 0.35f, 4f, 24f),
            Math.Clamp((longSpan / n) * 0.4f, 4f, 24f));
        float diag = MathF.Sqrt(effSizeX * effSizeX + roomHeight * roomHeight + effSizeZ * effSizeZ);
        float range = Math.Clamp(MathF.Max(diag * 0.9f, roomHeight * 2.2f), 40f, 450f);
        float intensity = Math.Clamp(1.35f / MathF.Sqrt(n), 0.85f, 1.35f);

        for (int i = 0; i < n; i++)
        {
            float cx = alongX ? longPositions[i] : crossPos;
            float cz = alongX ? crossPos : longPositions[i];
            var pos = new Vector3(cx, yLight, cz);
            var target = new Vector3(cx, effectiveFloorY, cz);

            var light = new NativeSceneLight(
                Id: Guid.NewGuid(),
                Name: $"Indoor Ceiling {i + 1}",
                Kind: SceneLightKind.Area,
                Position: pos,
                Rotation: Quaternion.Identity,
                Color: warmColor,
                Intensity: intensity,
                Range: range,
                Enabled: true,
                CastShadows: i == shadowIndex,
                Receivers: null,
                AreaSize: areaSize);
            edit.Lighting.Add(SceneLightAim.AimAt(light, target));
        }

        var currentSettings = edit.Lighting.Snapshot.Settings;
        if (currentSettings.EnvironmentStrength < 0.20f)
            edit.Lighting.UpdateSettings(new SceneLightingSettings(0.22f, currentSettings.ExposureEv));

        return n;
    }

    private readonly record struct IndoorInteriorAnalysis(
        float EffectiveFloorY,
        float EffectiveCeilingY,
        float EffectiveRoomMinX,
        float EffectiveRoomMaxX,
        float EffectiveRoomMinZ,
        float EffectiveRoomMaxZ,
        bool HasFocus,
        float FocusCenterX,
        float FocusCenterZ,
        float FocusSpanX,
        float FocusSpanZ);

    private readonly record struct RayVerticalHit(double Y, double Ny, bool TwoSided);

    private static IReadOnlyList<Vector3>? CollectActorFocusPositions(
        SceneProjectSession session,
        IReadOnlyDictionary<Guid, PmxModel> pmxByObjectId,
        IReadOnlyDictionary<Guid, ModelPurpose> purposesByObjectId)
    {
        const float MaxFocusCoord = 1e6f;
        var motions = session.CaptureAuthoredContent().Motions;
        var motionByObjectId = new Dictionary<Guid, SceneActorMotion>(motions.Count);
        foreach (var m in motions)
            motionByObjectId.TryAdd(m.ObjectId, m);

        List<Vector3>? characterPositions = null;
        List<Vector3>? otherPositions = null;

        foreach (var obj in session.Objects)
        {
            if (!purposesByObjectId.TryGetValue(obj.Id, out var purpose))
                continue;
            if (purpose.Role == ModelRole.Environment)
                continue;

            Vector3 restCenter = Vector3.Zero;
            if (pmxByObjectId.TryGetValue(obj.Id, out var pmx) && pmx.Vertices.Count > 0)
            {
                double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxZ = double.NegativeInfinity;
                bool anyV = false;
                var verts = pmx.Vertices;
                for (int v = 0; v < verts.Count; v++)
                {
                    Vector3 p = verts[v].Position;
                    if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
                    if (MathF.Abs(p.X) > MaxFocusCoord || MathF.Abs(p.Y) > MaxFocusCoord || MathF.Abs(p.Z) > MaxFocusCoord) continue;
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.Z < minZ) minZ = p.Z;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Z > maxZ) maxZ = p.Z;
                    anyV = true;
                }
                if (anyV)
                {
                    restCenter = new Vector3(
                        (float)(0.5 * (minX + maxX)),
                        (float)minY,
                        (float)(0.5 * (minZ + maxZ)));
                }
            }

            Vector3 boneOffset = Vector3.Zero;
            if (motionByObjectId.TryGetValue(obj.Id, out var actorMotion)
                && actorMotion.Model.Bones.Count > 0
                && actorMotion.Motion.BoneKeyframes.Count > 0)
            {
                boneOffset = ComputeFrame0RootOffset(actorMotion.Model.Bones, actorMotion.Motion);
            }

            Vector3 worldPos = restCenter + boneOffset;
            if (obj.World != Matrix4x4.Identity)
                worldPos = Vector3.Transform(worldPos, obj.World);

            if (!float.IsFinite(worldPos.X) || !float.IsFinite(worldPos.Y) || !float.IsFinite(worldPos.Z)
                || MathF.Abs(worldPos.X) > MaxFocusCoord
                || MathF.Abs(worldPos.Y) > MaxFocusCoord
                || MathF.Abs(worldPos.Z) > MaxFocusCoord)
            {
                continue;
            }

            if (purpose.Role == ModelRole.Character)
                (characterPositions ??= []).Add(worldPos);
            else
                (otherPositions ??= []).Add(worldPos);
        }

        if (characterPositions is { Count: > 0 })
            return characterPositions;
        if (otherPositions is { Count: > 0 })
            return otherPositions;
        return null;
    }

    private static Vector3 ComputeFrame0RootOffset(IReadOnlyList<PmxBone> bones, VmdMotion motion)
    {
        int boneCount = bones.Count;
        var subtreeSize = new int[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            int cur = i;
            int steps = 0;
            while (cur >= 0 && cur < boneCount && steps < boneCount)
            {
                subtreeSize[cur]++;
                int p = bones[cur].ParentIndex;
                if (p == cur) break;
                cur = p;
                steps++;
            }
        }

        int rootIdx = -1;
        int bestRootSize = -1;
        for (int i = 0; i < boneCount; i++)
        {
            if (bones[i].ParentIndex != -1 || (bones[i].Flags & PmxBoneFlags.Ik) != 0)
                continue;
            if (subtreeSize[i] > bestRootSize)
            {
                bestRootSize = subtreeSize[i];
                rootIdx = i;
            }
        }
        if (rootIdx < 0)
            rootIdx = 0;

        int centerIdx = -1;
        int bestCenterSize = 2; // require at least 3 bones in subtree
        for (int i = 0; i < boneCount; i++)
        {
            if (bones[i].ParentIndex != rootIdx || (bones[i].Flags & PmxBoneFlags.Ik) != 0)
                continue;
            if (subtreeSize[i] > bestCenterSize)
            {
                bestCenterSize = subtreeSize[i];
                centerIdx = i;
            }
        }

        var (rootTrans, rootRot) = SampleFrame0BoneTransform(motion, bones[rootIdx].Name);
        if (centerIdx >= 0)
        {
            var (centerTrans, _) = SampleFrame0BoneTransform(motion, bones[centerIdx].Name);
            Vector3 combined = rootTrans + Vector3.Transform(centerTrans, rootRot);
            if (float.IsFinite(combined.X) && float.IsFinite(combined.Y) && float.IsFinite(combined.Z))
                return combined;
        }
        return rootTrans;
    }

    private static (Vector3 Translation, Quaternion Rotation) SampleFrame0BoneTransform(VmdMotion motion, string boneName)
    {
        if (string.IsNullOrEmpty(boneName))
            return (Vector3.Zero, Quaternion.Identity);

        bool found = false;
        uint bestFrame = uint.MaxValue;
        Vector3 bestTrans = Vector3.Zero;
        Quaternion bestRot = Quaternion.Identity;
        var keyframes = motion.BoneKeyframes;
        for (int i = 0; i < keyframes.Count; i++)
        {
            var kf = keyframes[i];
            if (!string.Equals(kf.BoneName, boneName, StringComparison.Ordinal))
                continue;
            if (found && kf.Frame > bestFrame)
                continue;
            if (!float.IsFinite(kf.Translation.X) || !float.IsFinite(kf.Translation.Y) || !float.IsFinite(kf.Translation.Z))
                continue;

            bestFrame = kf.Frame;
            bestTrans = kf.Translation;
            float qLenSq = kf.Rotation.LengthSquared();
            bestRot = float.IsFinite(kf.Rotation.X) && float.IsFinite(kf.Rotation.Y)
                && float.IsFinite(kf.Rotation.Z) && float.IsFinite(kf.Rotation.W)
                && float.IsFinite(qLenSq) && qLenSq > 1e-12f
                ? Quaternion.Normalize(kf.Rotation)
                : Quaternion.Identity;
            found = true;
        }
        return (bestTrans, bestRot);
    }

    private static IndoorInteriorAnalysis AnalyzeIndoorInterior(
        IEnumerable<EditableSceneObject> objects,
        IReadOnlyDictionary<Guid, PmxModel> pmxByObjectId,
        IReadOnlyDictionary<Guid, ModelPurpose> purposesByObjectId,
        Vector3 min,
        Vector3 max,
        IReadOnlyList<Vector3>? focusPositions)
    {
        Vector3 size = max - min;
        float roomMidX = 0.5f * (min.X + max.X);
        float roomMidZ = 0.5f * (min.Z + max.Z);
        bool isLargeHoriz = size.X > 200f || size.Z > 200f;
        bool isLargeStage = isLargeHoriz || size.Y > 200f;
        bool originInXZ = min.X <= 0f && max.X >= 0f && min.Z <= 0f && max.Z >= 0f;
        bool originInY = min.Y <= 0f && max.Y >= 0f;

        bool hasFocus = false;
        float focusCenterX = roomMidX;
        float focusCenterZ = roomMidZ;
        float focusSpanX = 0f;
        float focusSpanZ = 0f;

        double anchorX = isLargeStage && originInXZ ? 0.0 : roomMidX;
        double anchorZ = isLargeStage && originInXZ ? 0.0 : roomMidZ;
        double anchorY = isLargeStage && originInY ? 0.0 : min.Y;

        if (focusPositions is { Count: > 0 })
        {
            double sumX = 0, sumZ = 0;
            double fMinX = double.PositiveInfinity, fMaxX = double.NegativeInfinity;
            double fMinZ = double.PositiveInfinity, fMaxZ = double.NegativeInfinity;
            double fMinY = double.PositiveInfinity;
            int validCount = 0;
            for (int i = 0; i < focusPositions.Count; i++)
            {
                Vector3 fp = focusPositions[i];
                if (!float.IsFinite(fp.X) || !float.IsFinite(fp.Z)) continue;
                if (fp.X < min.X || fp.X > max.X || fp.Z < min.Z || fp.Z > max.Z) continue;
                sumX += fp.X;
                sumZ += fp.Z;
                if (fp.X < fMinX) fMinX = fp.X;
                if (fp.X > fMaxX) fMaxX = fp.X;
                if (fp.Z < fMinZ) fMinZ = fp.Z;
                if (fp.Z > fMaxZ) fMaxZ = fp.Z;
                if (float.IsFinite(fp.Y) && fp.Y < fMinY) fMinY = fp.Y;
                validCount++;
            }

            if (validCount > 0)
            {
                hasFocus = true;
                focusCenterX = (float)(sumX / validCount);
                focusCenterZ = (float)(sumZ / validCount);
                focusSpanX = (float)(fMaxX - fMinX);
                focusSpanZ = (float)(fMaxZ - fMinZ);
                anchorX = focusCenterX;
                anchorZ = focusCenterZ;
                if (double.IsFinite(fMinY))
                    anchorY = Math.Clamp(fMinY, min.Y, max.Y);
            }
        }

        // Never let a giant skybox margin (e.g. 5% of 5956 = 298u) push the local probe box away from anchor.
        double marginX = Math.Min(size.X * 0.05, 2.0);
        double marginZ = Math.Min(size.Z * 0.05, 2.0);
        double halfSpanX;
        double halfSpanZ;
        if (isLargeHoriz)
        {
            double rawHalfX = hasFocus ? Math.Max(focusSpanX * 0.6, 12.0) : 20.0;
            double rawHalfZ = hasFocus ? Math.Max(focusSpanZ * 0.6, 12.0) : 20.0;
            halfSpanX = Math.Clamp(rawHalfX, 12.0, 35.0);
            halfSpanZ = Math.Clamp(rawHalfZ, 12.0, 35.0);
        }
        else if (hasFocus)
        {
            double maxHalfX = size.X * 0.40;
            double maxHalfZ = size.Z * 0.40;
            halfSpanX = Math.Clamp(Math.Max(focusSpanX * 0.6, Math.Min(size.X * 0.25, 30.0)), Math.Min(2.0, maxHalfX), maxHalfX);
            halfSpanZ = Math.Clamp(Math.Max(focusSpanZ * 0.6, Math.Min(size.Z * 0.25, 30.0)), Math.Min(2.0, maxHalfZ), maxHalfZ);
        }
        else
        {
            halfSpanX = 0.25 * size.X;
            halfSpanZ = 0.25 * size.Z;
        }

        double clampLoX = min.X + marginX;
        double clampHiX = max.X - marginX;
        double clampLoZ = min.Z + marginZ;
        double clampHiZ = max.Z - marginZ;
        double sampleMinX = clampLoX < clampHiX ? Math.Clamp(anchorX - halfSpanX, clampLoX, clampHiX) : min.X;
        double sampleMaxX = clampLoX < clampHiX ? Math.Clamp(anchorX + halfSpanX, clampLoX, clampHiX) : max.X;
        double sampleMinZ = clampLoZ < clampHiZ ? Math.Clamp(anchorZ - halfSpanZ, clampLoZ, clampHiZ) : min.Z;
        double sampleMaxZ = clampLoZ < clampHiZ ? Math.Clamp(anchorZ + halfSpanZ, clampLoZ, clampHiZ) : max.Z;
        if (sampleMaxX - sampleMinX < 1e-3)
        {
            double fallbackHalfX = Math.Min(0.25 * size.X, 35.0);
            sampleMinX = Math.Max(min.X, anchorX - fallbackHalfX);
            sampleMaxX = Math.Min(max.X, anchorX + fallbackHalfX);
        }
        if (sampleMaxZ - sampleMinZ < 1e-3)
        {
            double fallbackHalfZ = Math.Min(0.25 * size.Z, 35.0);
            sampleMinZ = Math.Max(min.Z, anchorZ - fallbackHalfZ);
            sampleMaxZ = Math.Min(max.Z, anchorZ + fallbackHalfZ);
        }

        const int GridN = 7;
        const int CellCount = GridN * GridN;
        double stepX = (sampleMaxX - sampleMinX) / GridN;
        double stepZ = (sampleMaxZ - sampleMinZ) / GridN;
        if (stepX <= 1e-6 || stepZ <= 1e-6)
        {
            return new IndoorInteriorAnalysis(
                min.Y, max.Y,
                min.X, max.X, min.Z, max.Z,
                hasFocus, focusCenterX, focusCenterZ, focusSpanX, focusSpanZ);
        }

        var indoorMeshes = new List<(PmxModel Pmx, Matrix4x4 World, bool HasWorld)>();
        foreach (var obj in objects)
        {
            if (!purposesByObjectId.TryGetValue(obj.Id, out var purpose)) continue;
            if (purpose.Role != ModelRole.Environment || purpose.EnvironmentIndoor != true) continue;
            if (!pmxByObjectId.TryGetValue(obj.Id, out var pmx)) continue;
            if (pmx.Faces.Count == 0 || pmx.Vertices.Count == 0) continue;
            indoorMeshes.Add((pmx, obj.World, obj.World != Matrix4x4.Identity));
        }

        Span<double> rayX = stackalloc double[GridN];
        Span<double> rayZ = stackalloc double[GridN];
        for (int i = 0; i < GridN; i++)
        {
            rayX[i] = sampleMinX + (i + 0.5) * stepX;
            rayZ[i] = sampleMinZ + (i + 0.5) * stepZ;
        }
        double rayMinX = rayX[0];
        double rayMaxX = rayX[GridN - 1];
        double rayMinZ = rayZ[0];
        double rayMaxZ = rayZ[GridN - 1];

        var hitsPerRay = new List<RayVerticalHit>?[CellCount];

        for (int m = 0; m < indoorMeshes.Count; m++)
        {
            var (pmx, world, hasWorld) = indoorMeshes[m];
            var vertices = pmx.Vertices;
            int vertexCount = vertices.Count;
            var faces = pmx.Faces;

            int matIdx = 0;
            int matFaceEnd = 0;
            bool matTwoSided = false;

            for (int f = 0; f < faces.Count; f++)
            {
                while (f >= matFaceEnd && matIdx < pmx.Materials.Count)
                {
                    var mat = pmx.Materials[matIdx++];
                    matFaceEnd += Math.Max(0, mat.FaceVertexCount / 3);
                    matTwoSided = (mat.DrawMode & PmxDrawModeFlags.BothFaces) != 0;
                }
                bool twoSided = f < matFaceEnd && matTwoSided;

                var face = faces[f];
                if ((uint)face.A >= (uint)vertexCount || (uint)face.B >= (uint)vertexCount || (uint)face.C >= (uint)vertexCount)
                    continue;
                Vector3 a = vertices[face.A].Position;
                Vector3 b = vertices[face.B].Position;
                Vector3 c = vertices[face.C].Position;
                if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(a.Z)
                    || !float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Z)
                    || !float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z))
                {
                    continue;
                }

                if (hasWorld)
                {
                    a = Vector3.Transform(a, world);
                    b = Vector3.Transform(b, world);
                    c = Vector3.Transform(c, world);
                    if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(a.Z)
                        || !float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Z)
                        || !float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z))
                    {
                        continue;
                    }
                }

                double triMinX = Math.Min(a.X, Math.Min(b.X, c.X));
                double triMaxX = Math.Max(a.X, Math.Max(b.X, c.X));
                if (triMaxX < rayMinX || triMinX > rayMaxX) continue;
                double triMinZ = Math.Min(a.Z, Math.Min(b.Z, c.Z));
                double triMaxZ = Math.Max(a.Z, Math.Max(b.Z, c.Z));
                if (triMaxZ < rayMinZ || triMinZ > rayMaxZ) continue;

                double dGx0 = Math.Ceiling((triMinX - rayMinX) / stepX - 1e-6);
                double dGx1 = Math.Floor((triMaxX - rayMinX) / stepX + 1e-6);
                double dGz0 = Math.Ceiling((triMinZ - rayMinZ) / stepZ - 1e-6);
                double dGz1 = Math.Floor((triMaxZ - rayMinZ) / stepZ + 1e-6);
                if (dGx0 > GridN - 1 || dGx1 < 0 || dGx0 > dGx1
                    || dGz0 > GridN - 1 || dGz1 < 0 || dGz0 > dGz1)
                {
                    continue;
                }

                double e1x = (double)b.X - a.X, e1y = (double)b.Y - a.Y, e1z = (double)b.Z - a.Z;
                double e2x = (double)c.X - a.X, e2y = (double)c.Y - a.Y, e2z = (double)c.Z - a.Z;
                double nx = e1y * e2z - e1z * e2y;
                double nyRaw = e1z * e2x - e1x * e2z;
                double nz = e1x * e2y - e1y * e2x;
                double lenSq = nx * nx + nyRaw * nyRaw + nz * nz;
                if (!double.IsFinite(lenSq) || lenSq <= 1e-12)
                    continue;
                double ny = nyRaw / Math.Sqrt(lenSq);
                if (Math.Abs(ny) <= 0.25)
                    continue;

                double det = -nyRaw;
                if (Math.Abs(det) <= 1e-12)
                    continue;
                double invDet = 1.0 / det;

                int gx0 = (int)Math.Max(0.0, dGx0);
                int gx1 = (int)Math.Min(GridN - 1.0, dGx1);
                int gz0 = (int)Math.Max(0.0, dGz0);
                int gz1 = (int)Math.Min(GridN - 1.0, dGz1);

                for (int gz = gz0; gz <= gz1; gz++)
                {
                    double dz = rayZ[gz] - a.Z;
                    int rowBase = gz * GridN;
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        double dx = rayX[gx] - a.X;
                        double u = (dx * e2z - e2x * dz) * invDet;
                        if (u < -1e-5 || u > 1.0 + 1e-5) continue;
                        double v = (e1x * dz - dx * e1z) * invDet;
                        if (v < -1e-5 || u + v > 1.0 + 1e-5) continue;

                        double hitY = a.Y + u * e1y + v * e2y;
                        if (!double.IsFinite(hitY) || hitY < min.Y - 1.0 || hitY > max.Y + 1.0)
                            continue;

                        int cell = rowBase + gx;
                        var list = hitsPerRay[cell];
                        if (list is null)
                            hitsPerRay[cell] = list = new List<RayVerticalHit>(8);
                        list.Add(new RayVerticalHit(hitY, ny, twoSided));
                    }
                }
            }
        }

        double localNearLo = anchorY - 5.0;
        double localNearHi = anchorY + 5.0;
        double localFloorMin = anchorY - 25.0;
        double localFloorMax = anchorY + 12.0;
        double localAnyMin = anchorY - 30.0;
        double localAnyMax = anchorY + 20.0;
        double floorBandMax = min.Y + Math.Max(8.0, size.Y * 0.25);

        // Keep paired local (floor+ceiling), unpaired local, and global fallback samples strictly separated
        // so rays outside a compact room inside a giant skybox never pollute effectiveFloorY with skybox bottom hits.
        var pairedFloorSamples = new List<double>(CellCount);
        var pairedCeilingSamples = new List<double>(CellCount);
        var localFloorSamples = new List<double>(CellCount);
        var localCeilingSamples = new List<double>(CellCount);
        var elevatedPairedFloors = new List<double>(CellCount);
        var elevatedPairedCeilings = new List<double>(CellCount);
        var globalFloorSamples = new List<double>(CellCount);
        var globalCeilingSamples = new List<double>(CellCount);

        for (int cell = 0; cell < CellCount; cell++)
        {
            var hits = hitsPerRay[cell];
            if (hits is null || hits.Count == 0)
                continue;

            double bestNearFloor = double.NaN;
            double bestNearDist = double.PositiveInfinity;
            double bestLocalUpFloor = double.NaN;
            double bestLocalUpDist = double.PositiveInfinity;
            double lowestLocalAnyFloor = double.PositiveInfinity;
            double lowestGlobalUpFloor = double.PositiveInfinity;
            double lowestGlobalAnyFloor = double.PositiveInfinity;

            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                bool isUpward = h.Ny > 0.25 || (h.TwoSided && Math.Abs(h.Ny) > 0.25);

                if (h.Y >= localAnyMin && h.Y <= localAnyMax && h.Y < lowestLocalAnyFloor)
                    lowestLocalAnyFloor = h.Y;

                if (isUpward && h.Y >= localFloorMin && h.Y <= localFloorMax)
                {
                    double dist = Math.Abs(h.Y - anchorY);
                    if (h.Y >= localNearLo && h.Y <= localNearHi && dist < bestNearDist)
                    {
                        bestNearDist = dist;
                        bestNearFloor = h.Y;
                    }
                    if (dist < bestLocalUpDist)
                    {
                        bestLocalUpDist = dist;
                        bestLocalUpFloor = h.Y;
                    }
                }

                if (!isLargeStage && h.Y <= floorBandMax)
                {
                    if (h.Y < lowestGlobalAnyFloor) lowestGlobalAnyFloor = h.Y;
                    if (isUpward && h.Y < lowestGlobalUpFloor) lowestGlobalUpFloor = h.Y;
                }
            }

            // Local floor hit (strictly within local band around anchorY; never falls back to outer skybox bottom).
            double localBaseFloor = double.NaN;
            double localSlabCap = localFloorMax;
            if (double.IsFinite(bestNearFloor))
            {
                localBaseFloor = bestNearFloor;
            }
            else if (double.IsFinite(bestLocalUpFloor))
            {
                localBaseFloor = bestLocalUpFloor;
            }
            else if (double.IsFinite(lowestLocalAnyFloor))
            {
                localBaseFloor = lowestLocalAnyFloor;
                localSlabCap = localAnyMax;
            }

            double localRayFloorY = double.NaN;
            if (double.IsFinite(localBaseFloor))
            {
                double slabTop = Math.Min(localSlabCap, localBaseFloor + 3.0);
                double topOfFloor = localBaseFloor;
                for (int i = 0; i < hits.Count; i++)
                {
                    var h = hits[i];
                    if (h.Y >= localBaseFloor && h.Y <= slabTop && h.Y > topOfFloor)
                        topOfFloor = h.Y;
                }
                localRayFloorY = topOfFloor;
                localFloorSamples.Add(localRayFloorY);
            }

            // Global floor fallback candidate (compact stages only; never pull outer skybox bottom on large stages).
            double globalRayFloorY = double.NaN;
            if (!isLargeStage)
            {
                double globalBaseFloor = double.IsFinite(lowestGlobalUpFloor) ? lowestGlobalUpFloor : lowestGlobalAnyFloor;
                if (double.IsFinite(globalBaseFloor))
                {
                    double slabTop = Math.Min(floorBandMax, globalBaseFloor + 3.0);
                    double topOfFloor = globalBaseFloor;
                    for (int i = 0; i < hits.Count; i++)
                    {
                        var h = hits[i];
                        if (h.Y >= globalBaseFloor && h.Y <= slabTop && h.Y > topOfFloor)
                            topOfFloor = h.Y;
                    }
                    globalRayFloorY = topOfFloor;
                    globalFloorSamples.Add(globalRayFloorY);
                }
            }

            // Cast upward strictly above head height (floorY + 12) to find the LOWEST inner ceiling hit,
            // preferring hits strictly below floorY + 250 so outer skybox domes are ignored.
            double refFloorY = double.IsFinite(localRayFloorY)
                ? localRayFloorY
                : (isLargeStage ? anchorY : (double.IsFinite(globalRayFloorY) ? globalRayFloorY : min.Y));
            double minCeilingY = refFloorY + 12.0;
            double maxLocalCeilingY = refFloorY + 250.0;
            double lowestLocalDownCeiling = double.PositiveInfinity;
            double lowestLocalAnyCeiling = double.PositiveInfinity;
            double lowestGlobalDownCeiling = double.PositiveInfinity;
            double lowestGlobalAnyCeiling = double.PositiveInfinity;

            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                if (h.Y < minCeilingY) continue;
                bool isDownward = h.Ny < -0.25 || (h.TwoSided && Math.Abs(h.Ny) > 0.25);

                if (h.Y < maxLocalCeilingY)
                {
                    if (h.Y < lowestLocalAnyCeiling) lowestLocalAnyCeiling = h.Y;
                    if (isDownward && h.Y < lowestLocalDownCeiling) lowestLocalDownCeiling = h.Y;
                }
                if (!isLargeStage)
                {
                    if (h.Y < lowestGlobalAnyCeiling) lowestGlobalAnyCeiling = h.Y;
                    if (isDownward && h.Y < lowestGlobalDownCeiling) lowestGlobalDownCeiling = h.Y;
                }
            }

            double localCeilingHit = double.IsFinite(lowestLocalDownCeiling) ? lowestLocalDownCeiling
                : double.IsFinite(lowestLocalAnyCeiling) ? lowestLocalAnyCeiling
                : double.NaN;
            if (double.IsFinite(localCeilingHit))
            {
                localCeilingSamples.Add(localCeilingHit);
                if (double.IsFinite(localRayFloorY))
                {
                    pairedFloorSamples.Add(localRayFloorY);
                    pairedCeilingSamples.Add(localCeilingHit);
                }
            }

            if (!isLargeStage)
            {
                double globalCeilingHit = double.IsFinite(lowestGlobalDownCeiling) ? lowestGlobalDownCeiling
                    : double.IsFinite(lowestGlobalAnyCeiling) ? lowestGlobalAnyCeiling
                    : double.NaN;
                if (double.IsFinite(globalCeilingHit))
                    globalCeilingSamples.Add(globalCeilingHit);
            }
            else if (!double.IsFinite(localRayFloorY))
            {
                // Elevated local room fallback (e.g. room at Y in [25, 50] with no character at anchorY = 0):
                // find lowest upward/two-sided floor in [anchorY - 50, anchorY + 120] paired with a valid inner ceiling.
                double elevMinY = anchorY - 50.0;
                double elevMaxY = anchorY + 120.0;
                double elevBase = double.PositiveInfinity;
                for (int i = 0; i < hits.Count; i++)
                {
                    var h = hits[i];
                    if (h.Y < elevMinY || h.Y > elevMaxY) continue;
                    if ((h.Ny > 0.25 || (h.TwoSided && Math.Abs(h.Ny) > 0.25)) && h.Y < elevBase)
                        elevBase = h.Y;
                }
                if (double.IsFinite(elevBase))
                {
                    double elevSlabTop = Math.Min(elevMaxY, elevBase + 3.0);
                    double elevFloor = elevBase;
                    for (int i = 0; i < hits.Count; i++)
                    {
                        var h = hits[i];
                        if (h.Y >= elevBase && h.Y <= elevSlabTop && h.Y > elevFloor)
                            elevFloor = h.Y;
                    }
                    double elevCeilMin = elevFloor + 12.0;
                    double elevCeilMax = elevFloor + 250.0;
                    double elevCeil = double.PositiveInfinity;
                    for (int i = 0; i < hits.Count; i++)
                    {
                        var h = hits[i];
                        if (h.Y < elevCeilMin || h.Y >= elevCeilMax) continue;
                        if ((h.Ny < -0.25 || (h.TwoSided && Math.Abs(h.Ny) > 0.25)) && h.Y < elevCeil)
                            elevCeil = h.Y;
                    }
                    if (double.IsFinite(elevCeil))
                    {
                        elevatedPairedFloors.Add(elevFloor);
                        elevatedPairedCeilings.Add(elevCeil);
                    }
                }
            }
        }

        bool useElevatedPair = isLargeStage
            && pairedFloorSamples.Count == 0
            && localFloorSamples.Count == 0
            && elevatedPairedFloors.Count > 0;

        float effectiveFloorY = pairedFloorSamples.Count > 0 ? ComputeMedian(pairedFloorSamples)
            : localFloorSamples.Count > 0 ? ComputeMedian(localFloorSamples)
            : useElevatedPair ? ComputeMedian(elevatedPairedFloors)
            : (!isLargeStage && globalFloorSamples.Count > 0) ? ComputeMedian(globalFloorSamples)
            : (isLargeStage ? (float)Math.Clamp(anchorY, min.Y, max.Y) : min.Y);

        float effectiveCeilingY = pairedCeilingSamples.Count > 0 ? ComputeMedian(pairedCeilingSamples)
            : useElevatedPair ? ComputeMedian(elevatedPairedCeilings)
            : localCeilingSamples.Count > 0 ? ComputeMedian(localCeilingSamples)
            : (!isLargeStage && globalCeilingSamples.Count > 0) ? ComputeMedian(globalCeilingSamples)
            : (isLargeStage ? MathF.Min(max.Y, effectiveFloorY + 60f) : max.Y);

        if (!float.IsFinite(effectiveFloorY) || !float.IsFinite(effectiveCeilingY)
            || effectiveCeilingY <= effectiveFloorY + 1f)
        {
            if (isLargeStage && size.Y > 250f)
            {
                effectiveFloorY = (float)Math.Clamp(anchorY, min.Y, Math.Max(min.Y, max.Y - 1f));
                effectiveCeilingY = MathF.Min(max.Y, effectiveFloorY + 60f);
            }
            else
            {
                effectiveFloorY = min.Y;
                effectiveCeilingY = max.Y;
            }
        }
        else
        {
            float floorMax = MathF.Max(min.Y, max.Y - 1f);
            effectiveFloorY = Math.Clamp(effectiveFloorY, min.Y, floorMax);
            float ceilMin = MathF.Min(max.Y, effectiveFloorY + 1f);
            effectiveCeilingY = Math.Clamp(effectiveCeilingY, ceilMin, max.Y);
        }

        // Pass 2: Measure local inner room wall extents on -X, +X, -Z, +Z around (anchorX, anchorZ)
        // so lighting placement, area size, and range match the playable interior rather than an outer skybox.
        var (effMinX, effMaxX, effMinZ, effMaxZ) = MeasureLocalInnerRoomWalls(
            indoorMeshes,
            min,
            max,
            anchorX,
            anchorZ,
            effectiveFloorY,
            effectiveCeilingY);

        return new IndoorInteriorAnalysis(
            effectiveFloorY,
            effectiveCeilingY,
            effMinX,
            effMaxX,
            effMinZ,
            effMaxZ,
            hasFocus,
            focusCenterX,
            focusCenterZ,
            focusSpanX,
            focusSpanZ);
    }

    private static (float MinX, float MaxX, float MinZ, float MaxZ) MeasureLocalInnerRoomWalls(
        List<(PmxModel Pmx, Matrix4x4 World, bool HasWorld)> indoorMeshes,
        Vector3 min,
        Vector3 max,
        double anchorX,
        double anchorZ,
        float effectiveFloorY,
        float effectiveCeilingY)
    {
        Vector3 size = max - min;
        bool largeX = size.X > 200f;
        bool largeZ = size.Z > 200f;

        float defaultMinX = largeX ? (float)Math.Max(min.X, anchorX - 60.0) : min.X;
        float defaultMaxX = largeX ? (float)Math.Min(max.X, anchorX + 60.0) : max.X;
        float defaultMinZ = largeZ ? (float)Math.Max(min.Z, anchorZ - 60.0) : min.Z;
        float defaultMaxZ = largeZ ? (float)Math.Min(max.Z, anchorZ + 60.0) : max.Z;

        double roomH = (double)effectiveCeilingY - effectiveFloorY;
        if (indoorMeshes.Count == 0 || !double.IsFinite(roomH) || roomH < 1.0)
            return (defaultMinX, defaultMaxX, defaultMinZ, defaultMaxZ);

        double wallBandLo = effectiveFloorY + Math.Min(4.0, 0.20 * roomH);
        double wallBandHi = effectiveCeilingY - Math.Min(2.0, 0.15 * roomH);
        if (wallBandHi <= wallBandLo + 0.1)
        {
            wallBandLo = effectiveFloorY + 0.20 * roomH;
            wallBandHi = effectiveCeilingY - 0.15 * roomH;
        }

        const int HeightCount = 5;
        const int OffsetCount = 5;
        const int RayCount = HeightCount * OffsetCount;
        const double MinWallDist = 2.0;
        const double MaxWallDist = 260.0;

        ReadOnlySpan<double> heightFracs = [0.20, 0.40, 0.60, 0.75, 0.88];
        ReadOnlySpan<double> offsetFracs = [-1.0, -0.5, 0.0, 0.5, 1.0];
        Span<double> rayYs = stackalloc double[HeightCount];
        for (int i = 0; i < HeightCount; i++)
            rayYs[i] = wallBandLo + (wallBandHi - wallBandLo) * heightFracs[i];

        double latMaxZ = Math.Clamp(Math.Min(size.Z * 0.25, 12.0), 0.5, 12.0);
        double latMaxX = Math.Clamp(Math.Min(size.X * 0.25, 12.0), 0.5, 12.0);
        double zLoClamp = min.Z + Math.Min(0.5, size.Z * 0.1);
        double zHiClamp = max.Z - Math.Min(0.5, size.Z * 0.1);
        double xLoClamp = min.X + Math.Min(0.5, size.X * 0.1);
        double xHiClamp = max.X - Math.Min(0.5, size.X * 0.1);

        Span<double> rayZsForX = stackalloc double[OffsetCount];
        Span<double> rayXsForZ = stackalloc double[OffsetCount];
        for (int i = 0; i < OffsetCount; i++)
        {
            rayZsForX[i] = zLoClamp < zHiClamp ? Math.Clamp(anchorZ + offsetFracs[i] * latMaxZ, zLoClamp, zHiClamp) : anchorZ;
            rayXsForZ[i] = xLoClamp < xHiClamp ? Math.Clamp(anchorX + offsetFracs[i] * latMaxX, xLoClamp, xHiClamp) : anchorX;
        }

        double minRy = rayYs[0], maxRy = rayYs[HeightCount - 1];
        double minRz = rayZsForX[0], maxRz = rayZsForX[OffsetCount - 1];
        double minRx = rayXsForZ[0], maxRx = rayXsForZ[OffsetCount - 1];

        double ceilYLo = effectiveCeilingY - 6.0;
        double ceilYHi = effectiveCeilingY + 6.0;
        double ceilMinFloorY = effectiveFloorY + Math.Min(8.0, 0.5 * roomH);
        const double CeilCentroidRadius = 180.0;
        const double CeilVertexRadius = 200.0;
        var localCeilingTris = new List<(double MinX, double MaxX, double MinZ, double MaxZ)>();

        Span<double> nearNegX = stackalloc double[RayCount];
        Span<double> nearPosX = stackalloc double[RayCount];
        Span<double> nearNegZ = stackalloc double[RayCount];
        Span<double> nearPosZ = stackalloc double[RayCount];
        Span<double> nearNegXAny = stackalloc double[RayCount];
        Span<double> nearPosXAny = stackalloc double[RayCount];
        Span<double> nearNegZAny = stackalloc double[RayCount];
        Span<double> nearPosZAny = stackalloc double[RayCount];
        nearNegX.Fill(double.PositiveInfinity);
        nearPosX.Fill(double.PositiveInfinity);
        nearNegZ.Fill(double.PositiveInfinity);
        nearPosZ.Fill(double.PositiveInfinity);
        nearNegXAny.Fill(double.PositiveInfinity);
        nearPosXAny.Fill(double.PositiveInfinity);
        nearNegZAny.Fill(double.PositiveInfinity);
        nearPosZAny.Fill(double.PositiveInfinity);

        for (int m = 0; m < indoorMeshes.Count; m++)
        {
            var (pmx, world, hasWorld) = indoorMeshes[m];
            var vertices = pmx.Vertices;
            int vertexCount = vertices.Count;
            var faces = pmx.Faces;

            int matIdx = 0;
            int matFaceEnd = 0;
            bool matTwoSided = false;

            for (int f = 0; f < faces.Count; f++)
            {
                while (f >= matFaceEnd && matIdx < pmx.Materials.Count)
                {
                    var mat = pmx.Materials[matIdx++];
                    matFaceEnd += Math.Max(0, mat.FaceVertexCount / 3);
                    matTwoSided = (mat.DrawMode & PmxDrawModeFlags.BothFaces) != 0;
                }
                bool twoSided = f < matFaceEnd && matTwoSided;

                var face = faces[f];
                if ((uint)face.A >= (uint)vertexCount || (uint)face.B >= (uint)vertexCount || (uint)face.C >= (uint)vertexCount)
                    continue;
                Vector3 a = vertices[face.A].Position;
                Vector3 b = vertices[face.B].Position;
                Vector3 c = vertices[face.C].Position;
                if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(a.Z)
                    || !float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Z)
                    || !float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z))
                {
                    continue;
                }

                if (hasWorld)
                {
                    a = Vector3.Transform(a, world);
                    b = Vector3.Transform(b, world);
                    c = Vector3.Transform(c, world);
                    if (!float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(a.Z)
                        || !float.IsFinite(b.X) || !float.IsFinite(b.Y) || !float.IsFinite(b.Z)
                        || !float.IsFinite(c.X) || !float.IsFinite(c.Y) || !float.IsFinite(c.Z))
                    {
                        continue;
                    }
                }

                double triMinY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
                double triMaxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
                bool inWallBand = triMaxY >= minRy - 1e-5 && triMinY <= maxRy + 1e-5;
                bool inCeilBand = triMaxY >= ceilYLo && triMinY <= ceilYHi && triMinY >= ceilMinFloorY;
                if (!inWallBand && !inCeilBand)
                    continue;

                double e1x = (double)b.X - a.X, e1y = (double)b.Y - a.Y, e1z = (double)b.Z - a.Z;
                double e2x = (double)c.X - a.X, e2y = (double)c.Y - a.Y, e2z = (double)c.Z - a.Z;
                double nxRaw = e1y * e2z - e1z * e2y;
                double nyRaw = e1z * e2x - e1x * e2z;
                double nzRaw = e1x * e2y - e1y * e2x;
                double lenSq = nxRaw * nxRaw + nyRaw * nyRaw + nzRaw * nzRaw;
                if (!double.IsFinite(lenSq) || lenSq <= 1e-12)
                    continue;

                double invLen = 1.0 / Math.Sqrt(lenSq);
                double ny = nyRaw * invLen;

                // Record local inner-ceiling face footprints to bound open panoramic window sides cleanly.
                if (inCeilBand && (ny < -0.25 || (twoSided && Math.Abs(ny) > 0.25)))
                {
                    double cy = ((double)a.Y + b.Y + c.Y) / 3.0;
                    if (cy >= ceilYLo && cy <= ceilYHi)
                    {
                        double cx = ((double)a.X + b.X + c.X) / 3.0;
                        double cz = ((double)a.Z + b.Z + c.Z) / 3.0;
                        if (Math.Abs(cx - anchorX) <= CeilCentroidRadius && Math.Abs(cz - anchorZ) <= CeilCentroidRadius)
                        {
                            double triMinX = Math.Min(a.X, Math.Min(b.X, c.X));
                            double triMaxX = Math.Max(a.X, Math.Max(b.X, c.X));
                            double triMinZ = Math.Min(a.Z, Math.Min(b.Z, c.Z));
                            double triMaxZ = Math.Max(a.Z, Math.Max(b.Z, c.Z));
                            if (Math.Max(Math.Abs(triMinX - anchorX), Math.Abs(triMaxX - anchorX)) <= CeilVertexRadius
                                && Math.Max(Math.Abs(triMinZ - anchorZ), Math.Abs(triMaxZ - anchorZ)) <= CeilVertexRadius)
                            {
                                localCeilingTris.Add((triMinX, triMaxX, triMinZ, triMaxZ));
                            }
                        }
                    }
                }

                if (!inWallBand || Math.Abs(ny) >= 0.35)
                    continue;

                double nx = nxRaw * invLen;
                double nz = nzRaw * invLen;

                // Horizontal X-rays (intersect YZ triangle; Cramer det = e1y*e2z - e2y*e1z = nxRaw)
                if (Math.Abs(nx) > 0.35 && Math.Abs(nxRaw) > 1e-12)
                {
                    double triMinZ = Math.Min(a.Z, Math.Min(b.Z, c.Z));
                    double triMaxZ = Math.Max(a.Z, Math.Max(b.Z, c.Z));
                    if (triMaxZ >= minRz - 1e-5 && triMinZ <= maxRz + 1e-5)
                    {
                        double invDet = 1.0 / nxRaw;
                        for (int yi = 0; yi < HeightCount; yi++)
                        {
                            double hy = rayYs[yi];
                            if (hy < triMinY - 1e-5 || hy > triMaxY + 1e-5) continue;
                            double dy = hy - a.Y;
                            int rowBase = yi * OffsetCount;
                            for (int oi = 0; oi < OffsetCount; oi++)
                            {
                                double rz = rayZsForX[oi];
                                if (rz < triMinZ - 1e-5 || rz > triMaxZ + 1e-5) continue;
                                double dz = rz - a.Z;
                                double u = (dy * e2z - e2y * dz) * invDet;
                                if (u < -1e-5 || u > 1.0 + 1e-5) continue;
                                double v = (e1y * dz - dy * e1z) * invDet;
                                if (v < -1e-5 || u + v > 1.0 + 1e-5) continue;

                                double hitX = a.X + u * e1x + v * e2x;
                                if (!double.IsFinite(hitX)) continue;
                                double d = hitX - anchorX;
                                int ri = rowBase + oi;
                                if (d <= -MinWallDist && d >= -MaxWallDist)
                                {
                                    double ad = -d;
                                    if (ad < nearNegXAny[ri]) nearNegXAny[ri] = ad;
                                    if ((twoSided || nx > 0.35) && ad < nearNegX[ri]) nearNegX[ri] = ad;
                                }
                                else if (d >= MinWallDist && d <= MaxWallDist)
                                {
                                    if (d < nearPosXAny[ri]) nearPosXAny[ri] = d;
                                    if ((twoSided || nx < -0.35) && d < nearPosX[ri]) nearPosX[ri] = d;
                                }
                            }
                        }
                    }
                }

                // Horizontal Z-rays (intersect XY triangle; Cramer det = e1x*e2y - e2x*e1y = nzRaw)
                if (Math.Abs(nz) > 0.35 && Math.Abs(nzRaw) > 1e-12)
                {
                    double triMinX = Math.Min(a.X, Math.Min(b.X, c.X));
                    double triMaxX = Math.Max(a.X, Math.Max(b.X, c.X));
                    if (triMaxX >= minRx - 1e-5 && triMinX <= maxRx + 1e-5)
                    {
                        double invDet = 1.0 / nzRaw;
                        for (int yi = 0; yi < HeightCount; yi++)
                        {
                            double hy = rayYs[yi];
                            if (hy < triMinY - 1e-5 || hy > triMaxY + 1e-5) continue;
                            double dy = hy - a.Y;
                            int rowBase = yi * OffsetCount;
                            for (int oi = 0; oi < OffsetCount; oi++)
                            {
                                double rx = rayXsForZ[oi];
                                if (rx < triMinX - 1e-5 || rx > triMaxX + 1e-5) continue;
                                double dx = rx - a.X;
                                double u = (dx * e2y - e2x * dy) * invDet;
                                if (u < -1e-5 || u > 1.0 + 1e-5) continue;
                                double v = (e1x * dy - dx * e1y) * invDet;
                                if (v < -1e-5 || u + v > 1.0 + 1e-5) continue;

                                double hitZ = a.Z + u * e1z + v * e2z;
                                if (!double.IsFinite(hitZ)) continue;
                                double d = hitZ - anchorZ;
                                int ri = rowBase + oi;
                                if (d <= -MinWallDist && d >= -MaxWallDist)
                                {
                                    double ad = -d;
                                    if (ad < nearNegZAny[ri]) nearNegZAny[ri] = ad;
                                    if ((twoSided || nz > 0.35) && ad < nearNegZ[ri]) nearNegZ[ri] = ad;
                                }
                                else if (d >= MinWallDist && d <= MaxWallDist)
                                {
                                    if (d < nearPosZAny[ri]) nearPosZAny[ri] = d;
                                    if ((twoSided || nz < -0.35) && d < nearPosZ[ri]) nearPosZ[ri] = d;
                                }
                            }
                        }
                    }
                }
            }
        }

        static double? DetectWallPlane(
            ReadOnlySpan<double> preferred,
            ReadOnlySpan<double> fallback,
            double anchor,
            double sign,
            float boundMin,
            float boundMax)
        {
            var samples = new List<double>(preferred.Length);
            for (int i = 0; i < preferred.Length; i++)
            {
                if (double.IsFinite(preferred[i]))
                    samples.Add(preferred[i]);
            }
            if (samples.Count < 3)
            {
                samples.Clear();
                for (int i = 0; i < fallback.Length; i++)
                {
                    if (double.IsFinite(fallback[i]))
                        samples.Add(fallback[i]);
                }
            }
            if (samples.Count < 3)
                return null;

            double dist = ComputeMedian(samples);
            double worldPlane = anchor + sign * dist;
            return double.IsFinite(worldPlane) ? Math.Clamp(worldPlane, boundMin, boundMax) : null;
        }

        double? hitMinX = DetectWallPlane(nearNegX, nearNegXAny, anchorX, -1.0, min.X, max.X);
        double? hitMaxX = DetectWallPlane(nearPosX, nearPosXAny, anchorX, +1.0, min.X, max.X);
        double? hitMinZ = DetectWallPlane(nearNegZ, nearNegZAny, anchorZ, -1.0, min.Z, max.Z);
        double? hitMaxZ = DetectWallPlane(nearPosZ, nearPosZAny, anchorZ, +1.0, min.Z, max.Z);

        // Compute the inner-ceiling horizontal footprint strictly within any detected closed walls.
        double ceilMinX = double.PositiveInfinity, ceilMaxX = double.NegativeInfinity;
        double ceilMinZ = double.PositiveInfinity, ceilMaxZ = double.NegativeInfinity;
        for (int i = 0; i < localCeilingTris.Count; i++)
        {
            var ct = localCeilingTris[i];
            if (hitMinX is double wm && ct.MaxX <= wm + 0.5) continue;
            if (hitMaxX is double wp && ct.MinX >= wp - 0.5) continue;
            if (hitMinZ is double zm && ct.MaxZ <= zm + 0.5) continue;
            if (hitMaxZ is double zp && ct.MinZ >= zp - 0.5) continue;
            if (ct.MinX < ceilMinX) ceilMinX = ct.MinX;
            if (ct.MaxX > ceilMaxX) ceilMaxX = ct.MaxX;
            if (ct.MinZ < ceilMinZ) ceilMinZ = ct.MinZ;
            if (ct.MaxZ > ceilMaxZ) ceilMaxZ = ct.MaxZ;
        }

        static float ResolveWallOrOpenSide(
            double? detectedWall,
            double? oppositeWall,
            double ceilEdge,
            double anchor,
            double sign,
            bool largeAxis,
            float defaultPlane,
            float boundMin,
            float boundMax)
        {
            if (detectedWall is double w)
                return (float)w;

            // Open wall / panoramic window: bound to actual local inner-ceiling overhang first so lights
            // never spill outside the room into mid-air; otherwise cap by opposite wall distance (<= 60u).
            bool hasCeilEdge = double.IsFinite(ceilEdge) && (sign > 0.0 ? ceilEdge > anchor : ceilEdge < anchor);
            if (hasCeilEdge)
                return (float)Math.Clamp(ceilEdge, boundMin, boundMax);

            if (oppositeWall is double opp && largeAxis)
            {
                double oppDist = Math.Abs(anchor - opp);
                double capped = anchor + sign * Math.Min(oppDist, 60.0);
                if (double.IsFinite(capped))
                    return (float)Math.Clamp(capped, boundMin, boundMax);
            }

            return defaultPlane;
        }

        float effMinX = ResolveWallOrOpenSide(hitMinX, hitMaxX, ceilMinX, anchorX, -1.0, largeX, defaultMinX, min.X, max.X);
        float effMaxX = ResolveWallOrOpenSide(hitMaxX, hitMinX, ceilMaxX, anchorX, +1.0, largeX, defaultMaxX, min.X, max.X);
        float effMinZ = ResolveWallOrOpenSide(hitMinZ, hitMaxZ, ceilMinZ, anchorZ, -1.0, largeZ, defaultMinZ, min.Z, max.Z);
        float effMaxZ = ResolveWallOrOpenSide(hitMaxZ, hitMinZ, ceilMaxZ, anchorZ, +1.0, largeZ, defaultMaxZ, min.Z, max.Z);

        if (!float.IsFinite(effMinX) || !float.IsFinite(effMaxX) || effMaxX - effMinX < 4f)
        {
            effMinX = defaultMinX;
            effMaxX = defaultMaxX;
        }
        if (!float.IsFinite(effMinZ) || !float.IsFinite(effMaxZ) || effMaxZ - effMinZ < 4f)
        {
            effMinZ = defaultMinZ;
            effMaxZ = defaultMaxZ;
        }

        return (effMinX, effMaxX, effMinZ, effMaxZ);
    }

    private static float ComputeMedian(List<double> values)
    {
        values.Sort();
        int mid = values.Count / 2;
        double median = (values.Count & 1) == 1
            ? values[mid]
            : 0.5 * (values[mid - 1] + values[mid]);
        return (float)median;
    }

    private static bool TryComputeIndoorRoomBounds(
        IEnumerable<EditableSceneObject> objects,
        IReadOnlyDictionary<Guid, PmxModel> pmxByObjectId,
        IReadOnlyDictionary<Guid, ModelPurpose> purposesByObjectId,
        out Vector3 min,
        out Vector3 max)
    {
        const float MaxIndoorCoord = 1e6f;
        const double MaxIndoorSpan = 1e6;
        min = Vector3.Zero;
        max = Vector3.Zero;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        bool any = false;

        foreach (var obj in objects)
        {
            if (!purposesByObjectId.TryGetValue(obj.Id, out var purpose)) continue;
            if (purpose.Role != ModelRole.Environment || purpose.EnvironmentIndoor != true) continue;
            if (!pmxByObjectId.TryGetValue(obj.Id, out var pmx)) continue;

            Matrix4x4 world = obj.World;
            bool hasWorld = world != Matrix4x4.Identity;
            var vertices = pmx.Vertices;
            for (int v = 0; v < vertices.Count; v++)
            {
                Vector3 p = vertices[v].Position;
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
                if (hasWorld)
                {
                    p = Vector3.Transform(p, world);
                    if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
                }
                if (MathF.Abs(p.X) > MaxIndoorCoord || MathF.Abs(p.Y) > MaxIndoorCoord || MathF.Abs(p.Z) > MaxIndoorCoord)
                    continue;
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Z < minZ) minZ = p.Z;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
                if (p.Z > maxZ) maxZ = p.Z;
                any = true;
            }
        }

        if (!any) return false;
        double sx = maxX - minX, sy = maxY - minY, sz = maxZ - minZ;
        if (!double.IsFinite(sx) || !double.IsFinite(sy) || !double.IsFinite(sz)
            || sx is < 1.0 or > MaxIndoorSpan
            || sy is < 1.0 or > MaxIndoorSpan
            || sz is < 1.0 or > MaxIndoorSpan)
            return false;

        min = new Vector3((float)minX, (float)minY, (float)minZ);
        max = new Vector3((float)maxX, (float)maxY, (float)maxZ);
        Vector3 size = max - min;
        return float.IsFinite(size.X) && float.IsFinite(size.Y) && float.IsFinite(size.Z)
            && size.X >= 1f && size.Y >= 1f && size.Z >= 1f
            && size.X <= MaxIndoorCoord && size.Y <= MaxIndoorCoord && size.Z <= MaxIndoorCoord;
    }

    private sealed record ExportCoreResult(
        string Sha256,
        long SizeBytes,
        int FileCount,
        int ActorCount,
        string? PhysicsVerified,
        int IndoorLightsAdded,
        SkippedTextureEntry[] SkippedTextures,
        int MediaCount,
        object[] RoleSummary,
        bool AllowMissingDependencies,
        int DurationFrames);

    private static ExportCoreResult ExportCore(
        string input,
        bool isYdlp,
        int page,
        string output,
        int outputIndex,
        ExternalPmx? selection,
        ProjectPhysicsBackend physicsBackend,
        RenderingPresetReference defaultStyle,
        IReadOnlyDictionary<byte, RenderingPresetReference> modelStyles,
        IReadOnlyDictionary<byte, ModelPurpose> roleOverrides,
        IReadOnlyDictionary<byte, string> modelHeaders,
        bool? allowMissingDependencies,
        bool verify,
        bool indoorLights,
        bool enforceSameFolderWithSelection,
        CliReport? cli,
        bool autoShortModelHeaders = false,
        string modelHeaderOptionHint = "--model-header",
        string roleOptionHint = "--role",
        string modelStyleOptionHint = "--model-style",
        string missingDependenciesOptionHint = "--allow-missing-dependencies")
    {
        string inputKind = isYdlp ? "ydlp" : "pmm";

        // Validate output path before loading or encoding any heavy assets.
        cli?.At("save", outputIndex);
        Require(AssetPathSafety.TryValidatePath(output, false, out _)
            && Path.GetExtension(output).Equals(".pma", StringComparison.OrdinalIgnoreCase),
            "output must be a .pma file");
        string fullOutput;
        try
        {
            fullOutput = Path.GetFullPath(output);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new InvalidDataException("invalid output path");
        }
        if (enforceSameFolderWithSelection && selection != null)
        {
            try
            {
                Workspace.SameFolder(input, output, ".pma");
            }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
                throw new InvalidDataException("invalid input path");
            }
        }
        string destDir = Path.GetDirectoryName(fullOutput)!;
        Require(Directory.Exists(destDir), "output directory does not exist");
        RejectReparsePointsSafe(destDir);
        RejectReparsePointsSafe(fullOutput);
        Require(!Path.Exists(fullOutput), "destination exists");

        // Open input (.ydlp or .pmm).
        PmmDocument doc;
        string templateFolder;
        string? revision;
        Book? loadedBook = null;
        var models = new Dictionary<byte, (string Status, PmxModel? Model, string? Path)>();

        if (isYdlp)
        {
            var loaded = OpenWorkspaceSafe(input, selection, cli);
            loadedBook = loaded.Book;
            doc = loaded.Current.Doc;
            templateFolder = Path.GetDirectoryName(loaded.Current.FileName)!;
            revision = loaded.Revision;
            foreach (var m in doc.Models)
            {
                Require(loaded.Current.Models.TryGetValue(m.Index, out var pair), $"actor {m.Index} PMX is missing");
                Require(models.TryAdd(m.Index, ("present", pair.Model, pair.Path)), $"duplicate actor {m.Index}");
            }
        }
        else
        {
            cli?.At("open", 1);
            var opened = OpenTemplateSafe(input, page, selection);
            doc = opened.Doc;
            templateFolder = opened.Folder;
            revision = null;
            foreach (var m in doc.Models)
            {
                string? resolved = selection?.FileFor(m) ?? ModelTexturePath.Resolve(templateFolder, m.Path.Value);
                var (status, _, pmx) = ExternalPmx.ReadCandidate(resolved);
                Require(status == "present" && pmx != null && resolved != null, $"actor {m.Index} PMX is {status}");
                Require(models.TryAdd(m.Index, (status, pmx, resolved)), $"duplicate actor {m.Index}");
            }
        }

        bool effectiveAllowMissingDependencies = allowMissingDependencies ?? (loadedBook?.AllowMissingDependencies == true);

        // Preflight validation & actor option validation.
        cli?.At("validate");
        Require(doc.Version == 2, "requires PMM 0002");
        Require(doc.Models.Count > 0, "PMM requires at least one model");
        Require(PmaClassifier.CountOrdinaryAccessories(doc) == 0, "ordinary PMM accessories cannot be converted");
        Require(!PmaClassifier.HasBackgroundTransform(doc), "PMM background image/video offsets or scaling cannot be converted");
        Require(doc.CurrentFrame >= 0, "PMM current frame must be non-negative");

        foreach (var m in doc.Models)
        {
            bool isExternal = selection?.FileFor(m) != null;
            var (_, pmxRaw, fullPathRaw) = models[m.Index];
            string modelDir = Path.GetDirectoryName(Path.GetFullPath(fullPathRaw!))!;
            foreach (string token in PmxOriginalStyleAdapter.RequestedTextures(pmxRaw!))
            {
                if (!PmaClassifier.IsBenignLocalOutsideTexture(modelDir, token, isExternal))
                    _ = ExternalPmx.ValidateModelTexture(modelDir, token, external: isExternal);
            }
        }

        var validActors = doc.Models.Select(m => m.Index).ToHashSet();
        foreach (byte idx in roleOverrides.Keys)
            Require(validActors.Contains(idx), $"unknown actor {idx} in {roleOptionHint}");
        foreach (byte idx in modelStyles.Keys)
            Require(validActors.Contains(idx), $"unknown actor {idx} in {modelStyleOptionHint}");
        foreach (byte idx in modelHeaders.Keys)
            Require(validActors.Contains(idx), $"unknown actor {idx} in {modelHeaderOptionHint}");

        foreach (var (idx, header) in modelHeaders)
            Require(PmaClassifier.VmdHeaderFits20Bytes(header, doc.AnsiCodePage),
                $"{modelHeaderOptionHint} for actor {idx} exceeds 20 bytes or cannot be encoded in CP{doc.AnsiCodePage}");

        try
        {
            _ = new PmmSceneTracks(doc).SavedCamera.CreateCamera().ViewProjection(1, 1);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException or InvalidDataException or InvalidOperationException)
        {
            throw new InvalidDataException("invalid PMM camera configuration");
        }

        var classification = PmaClassifier.Classify(inputKind, doc, templateFolder, revision, models, BuildExternalActorSet(doc, selection));
        var classByIndex = classification.Actors.ToDictionary(a => a.Index);
        var finalPurposes = new Dictionary<byte, ModelPurpose>(doc.Models.Count);
        foreach (var m in doc.Models)
        {
            if (roleOverrides.TryGetValue(m.Index, out var overriddenPurpose))
            {
                finalPurposes[m.Index] = overriddenPurpose;
            }
            else
            {
                var actorClass = classByIndex[m.Index];
                var (_, pmx, fullPath) = models[m.Index];
                ModelPurpose autoPurpose = Enum.TryParse<ModelRole>(actorClass.Role, ignoreCase: true, out var parsedRole)
                    ? new ModelPurpose(parsedRole, actorClass.EnvironmentIndoor, actorClass.PhysicalStage)
                    : PmaClassifier.ClassifyActor(doc, m, pmx, fullPath, "present").Purpose;
                SceneLightingEditor.ValidatePurpose($"actor:{m.Index}", autoPurpose.Role, autoPurpose.EnvironmentIndoor, autoPurpose.PhysicalStage);
                finalPurposes[m.Index] = autoPurpose;
            }
        }

        // Build SceneProjectSession.
        cli?.At("encode");
        var orderedModels = doc.Models
            .OrderBy(m => m.DrawOrderIndex)
            .ThenBy(m => m.Index)
            .ToArray();

        PmmEffectivePhysicsSettings effectivePhysics;
        try
        {
            effectivePhysics = PmmPhysicsSettings.Resolve(doc);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            throw new InvalidDataException("invalid PMM gravity settings");
        }
        var layout = new SceneCompositionEditor();
        var lighting = new SceneLightingEditor();
        var actors = new List<SceneActorMotion>(orderedModels.Length);
        var sources = new List<ScenePmmActorSource>(orderedModels.Length);
        var actorIdByIndex = new Dictionary<byte, Guid>(orderedModels.Length);
        var objectIdToActorIndex = new Dictionary<Guid, byte>(orderedModels.Length);
        var pmxByObjectId = new Dictionary<Guid, PmxModel>(orderedModels.Length);

        foreach (var m in orderedModels)
        {
            var (_, pmxRaw, fullPmxPathRaw) = models[m.Index];
            PmxModel pmx = pmxRaw!;
            string fullPmxPath = Path.GetFullPath(fullPmxPathRaw!);

            Require(pmx.Bones.Select(b => b.Name).Distinct(StringComparer.Ordinal).Count() == pmx.Bones.Count,
                $"actor {m.Index} PMX contains duplicate bone names");

            PmxModel active;
            OriginalFrameScene restScene;
            try
            {
                active = ApplySelfShadowFlag(m, pmx);
                restScene = CreateRestScene(active);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException or NotSupportedException or OverflowException)
            {
                throw new InvalidDataException($"actor {m.Index} PMX geometry or hierarchy is invalid");
            }

            var purpose = finalPurposes[m.Index];
            string displayName = string.IsNullOrWhiteSpace(m.Name.Value) ? $"Model {m.Index}" : m.Name.Value;

            var item = layout.Add(displayName, fullPmxPath, purpose.Role, restScene);
            lighting.SetModelRole(item.Key, purpose.Role, purpose.EnvironmentIndoor, purpose.PhysicalStage);

            PmmModel sanitizedModel = SanitizeUnusedDuplicateMorphs(m, active);

            VmdMotion motion;
            try
            {
                motion = SanitizeLongTrackOriginalNames(PmmMotionAdapter.Convert(sanitizedModel, active));
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException($"actor {m.Index} PMM motion could not be bound to PMX");
            }

            string? modelHeaderOverride = modelHeaders.GetValueOrDefault(m.Index);
            if (modelHeaderOverride is null
                && autoShortModelHeaders
                && (!PmaClassifier.VmdHeaderFits20Bytes(motion.ModelName, doc.AnsiCodePage)
                    || !PmaClassifier.VmdHeaderFits20Bytes(m.Name.Value, doc.AnsiCodePage)))
            {
                modelHeaderOverride = SynthesizeShortModelHeader(m, motion.ModelName);
            }

            SceneMotionAsset motionAsset;
            try
            {
                motionAsset = SceneMotionAsset.FromActorMotion(active, motion, "actor.vmd", new VmdWriteOptions
                {
                    AnsiCodePage = doc.AnsiCodePage,
                    ModelNameOverride = modelHeaderOverride
                });
            }
            catch (ArgumentException ex) when (ex.ParamName == "header.modelName")
            {
                throw new InvalidDataException(modelHeaderOptionHint == "--model-header"
                    ? $"actor {m.Index} model name exceeds 20 bytes or cannot be encoded in CP{doc.AnsiCodePage}; pass --model-header {m.Index}=<shortName>"
                    : $"actor {m.Index} model name exceeds 20 bytes or cannot be encoded in CP{doc.AnsiCodePage}; set {modelHeaderOptionHint} in request JSON");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
            {
                throw new InvalidDataException($"actor {m.Index} motion could not be encoded as VMD");
            }

            actors.Add(new SceneActorMotion(item.Id, active, motionAsset.Motion, PhysicsEnabled: effectivePhysics.Enabled, Asset: motionAsset));
            sources.Add(new ScenePmmActorSource(item.Id, m.Index, active));
            actorIdByIndex[m.Index] = item.Id;
            objectIdToActorIndex[item.Id] = m.Index;
            pmxByObjectId[item.Id] = active;
        }

        ScenePmmControlState controls;
        try
        {
            controls = ScenePmmControlState.Create(doc, sources);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
        {
            throw new InvalidDataException("invalid PMM control metadata");
        }

        var settings = BuildSettings(doc, effectivePhysics, physicsBackend);
        SceneMotionAsset sceneMotion;
        try
        {
            sceneMotion = SceneMotionAsset.FromMotion(
                PmmProjectImport.SceneMotionFromPmm(doc),
                "pmm-scene.vmd",
                new VmdWriteOptions { AnsiCodePage = 932 });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or OverflowException or NotSupportedException)
        {
            throw new InvalidDataException("PMM scene motion could not be encoded as VMD");
        }

        var mediaTracks = LoadMediaTracks(doc, templateFolder);

        using var session = CreateSceneSession(
            layout,
            lighting,
            actors,
            settings,
            sceneMotion,
            mediaTracks,
            doc.CurrentFrame,
            controls,
            objectIdToActorIndex);

        session.EditRenderingStyles(edit =>
        {
            edit.DefaultStyle = defaultStyle;
            foreach (var (actorIdx, st) in modelStyles)
                edit.ModelOverrides[actorIdByIndex[actorIdx]] = st;
        });

        int indoorLightsAdded = indoorLights ? ApplyIndoorLights(session, pmxByObjectId) : 0;
        int sessionDurationFrames = checked((int)Math.Min(session.DurationFrames, int.MaxValue));

        // Stage, inspect, optionally verify, and atomically publish.
        cli?.At("save", outputIndex);
        string workTemp = Path.Combine(Path.GetTempPath(), "ydl-pma-" + Guid.NewGuid().ToString("N"));
        string saveCache = Path.Combine(workTemp, "save");
        string verifyCache = Path.Combine(workTemp, "verify");
        string stagePath = Path.Combine(destDir, ".ydl-stage-" + Guid.NewGuid().ToString("N") + ".pma");

        SkippedTextureEntry[] skippedTextures;
        PmaPackageMetadataSummary meta;
        string? physicsVerified = null;
        string sha256;
        long sizeBytes;

        try
        {
            try
            {
                using var snapshot = PmaProjectStore.CaptureSnapshot(session, new PmaSaveOptions
                {
                    ReportSkippedTextures = true,
                    LeaveMissingModelDependenciesEmpty = effectiveAllowMissingDependencies,
                    CacheDirectory = saveCache
                });
                snapshot.SaveNewCopy(stagePath);
            }
            catch (PmaSaveCommittedException)
            {
                throw new IOException("temporary package cleanup failed before publication");
            }
            catch (IOException ex) when (!effectiveAllowMissingDependencies && MissingModelDependencyException.Find(ex) is not null)
            {
                throw new InvalidDataException(missingDependenciesOptionHint == "--allow-missing-dependencies"
                    ? "missing model dependency; pass --allow-missing-dependencies to leave missing textures empty"
                    : $"missing model dependency; set {missingDependenciesOptionHint} in request JSON to leave missing textures empty");
            }
            catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
            {
                throw new InvalidDataException("path must not traverse reparse points");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("failed to write staged PMA package");
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException)
            {
                throw new InvalidDataException("failed to package PMA archive");
            }

            try
            {
                meta = PmaProjectStore.InspectPackageMetadata(stagePath);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new InvalidDataException("staged PMA metadata inspection failed");
            }
            skippedTextures = ParseSkippedTextures(meta, orderedModels);
            if (!effectiveAllowMissingDependencies && skippedTextures.Length > 0)
                throw new InvalidDataException(missingDependenciesOptionHint == "--allow-missing-dependencies"
                    ? "missing or outside-model textures detected; pass --allow-missing-dependencies to leave them empty"
                    : $"missing or outside-model textures detected; set {missingDependenciesOptionHint} in request JSON to leave them empty");

            if (verify)
            {
                cli?.At("verify", outputIndex);
                physicsVerified = VerifyStagedPackage(
                    stagePath,
                    verifyCache,
                    doc.Models.Count,
                    physicsBackend,
                    defaultStyle,
                    modelStyles,
                    actorIdByIndex,
                    finalPurposes,
                    indoorLightsAdded);
            }

            cli?.At("save", outputIndex);
            using (var stagedStream = File.OpenRead(stagePath))
            {
                sizeBytes = stagedStream.Length;
                sha256 = Convert.ToHexString(SHA256.HashData(stagedStream));
            }

            RejectReparsePointsSafe(destDir);
            RejectReparsePointsSafe(fullOutput);
            Require(!Path.Exists(fullOutput), "destination exists");
            try
            {
                File.Move(stagePath, fullOutput, overwrite: false);
            }
            catch (IOException) when (Path.Exists(fullOutput))
            {
                throw new InvalidDataException("destination exists");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("failed to publish PMA package");
            }
        }
        finally
        {
            TryDeleteFile(stagePath);
            TryDeleteDirectory(workTemp);
        }

        var roleSummary = doc.Models.Select(m => (object)new
        {
            index = (int)m.Index,
            record = ExternalPmx.Record(m),
            role = finalPurposes[m.Index].Role.ToString(),
            environmentIndoor = finalPurposes[m.Index].EnvironmentIndoor,
            physicalStage = finalPurposes[m.Index].PhysicalStage,
            confidence = classByIndex[m.Index].Confidence,
            overridden = roleOverrides.ContainsKey(m.Index)
        }).ToArray();

        return new ExportCoreResult(
            Sha256: sha256,
            SizeBytes: sizeBytes,
            FileCount: meta.FileCount,
            ActorCount: doc.Models.Count,
            PhysicsVerified: physicsVerified,
            IndoorLightsAdded: indoorLightsAdded,
            SkippedTextures: skippedTextures,
            MediaCount: mediaTracks.Count,
            RoleSummary: roleSummary,
            AllowMissingDependencies: effectiveAllowMissingDependencies,
            DurationFrames: sessionDurationFrames);
    }

    private static PmmModel SanitizeUnusedDuplicateMorphs(PmmModel model, PmxModel pmx)
    {
        var analysis = PmaClassifier.AnalyzeMorphBindings(model, pmx);
        if (analysis.HasUsedDuplicateMorph)
            throw new InvalidDataException($"actor {model.Index} PMX contains duplicate morph names");
        if (analysis.HasAmbiguousEncoding || analysis.HasInvalidMorphTrackLinks || analysis.UnusedDuplicateSlots.Length == 0)
            return model;

        var clonedMorphNames = new PmmString[model.MorphNames.Count];
        for (int i = 0; i < clonedMorphNames.Length; i++)
            clonedMorphNames[i] = model.MorphNames[i];

        var emptyName = new PmmString(0, "", Array.Empty<byte>());
        foreach (int slot in analysis.UnusedDuplicateSlots)
            clonedMorphNames[slot] = emptyName;

        return new PmmModel
        {
            Offset = model.Offset,
            Index = model.Index,
            Name = model.Name,
            EnglishName = model.EnglishName,
            Path = model.Path,
            FixedTrackCount = model.FixedTrackCount,
            BoneNames = model.BoneNames,
            MorphNames = Array.AsReadOnly(clonedMorphNames),
            ConstraintBoneIndices = model.ConstraintBoneIndices,
            OutsideParentSubjectBoneIndices = model.OutsideParentSubjectBoneIndices,
            DrawOrderIndex = model.DrawOrderIndex,
            Visible = model.Visible,
            SelectedBoneIndex = model.SelectedBoneIndex,
            SelectedMorphIndices = model.SelectedMorphIndices,
            ExpansionStates = model.ExpansionStates,
            VerticalScroll = model.VerticalScroll,
            LastFrame = model.LastFrame,
            InitialBoneKeyframes = model.InitialBoneKeyframes,
            BoneKeyframes = model.BoneKeyframes,
            InitialMorphKeyframes = model.InitialMorphKeyframes,
            MorphKeyframes = model.MorphKeyframes,
            InitialModelKeyframe = model.InitialModelKeyframe,
            ModelKeyframes = model.ModelKeyframes,
            BoneStates = model.BoneStates,
            MorphStates = model.MorphStates,
            ConstraintStates = model.ConstraintStates,
            OutsideParentStates = model.OutsideParentStates,
            BlendEnabled = model.BlendEnabled,
            EdgeWidth = model.EdgeWidth,
            SelfShadowEnabled = model.SelfShadowEnabled,
            TransformOrderIndex = model.TransformOrderIndex,
        };
    }

    private static string SynthesizeShortModelHeader(PmmModel model, string pmxModelName)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> idxSpan = stackalloc byte[1];
        idxSpan[0] = model.Index;
        hasher.AppendData(idxSpan);
        if (model.Name.RawBytes.Count > 0)
        {
            byte[] raw = model.Name.RawBytes as byte[] ?? model.Name.RawBytes.ToArray();
            hasher.AppendData(raw);
        }
        if (!string.IsNullOrEmpty(pmxModelName))
            hasher.AppendData(Encoding.UTF8.GetBytes(pmxModelName));
        string shortHash8 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant()[..8];
        return FormattableString.Invariant($"ydl_m{model.Index}_{shortHash8}");
    }

    private static ProjectPhysicsBackend ParsePhysics(string value) => value switch
    {
        "Bullet" => ProjectPhysicsBackend.Bullet,
        "BepuMmd" => ProjectPhysicsBackend.BepuMmd,
        "Bepu" => ProjectPhysicsBackend.Bepu,
        _ => throw new InvalidDataException("physics must be Bullet, BepuMmd or Bepu")
    };

    private static RenderingPresetReference ParseStyle(string value)
    {
        try
        {
            return new RenderingPresetReference(value);
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException("invalid style identifier");
        }
    }

    private static (byte ActorIndex, string Value) ParseActorPair(string raw, string flag)
    {
        int sep = raw.IndexOf('=');
        if (sep < 1 || !byte.TryParse(raw.AsSpan(0, sep), NumberStyles.None, CultureInfo.InvariantCulture, out byte actorIndex))
            throw new InvalidDataException($"invalid {flag} specification");
        return (actorIndex, raw[(sep + 1)..]);
    }

    private static ModelPurpose ParseRoleSpec(byte actorIndex, string spec)
    {
        ModelPurpose purpose = spec.ToLowerInvariant() switch
        {
            "character" => new(ModelRole.Character),
            "environment" => new(ModelRole.Environment),
            "environment:indoor" => new(ModelRole.Environment, EnvironmentIndoor: true),
            "environment:outdoor" => new(ModelRole.Environment, EnvironmentIndoor: false),
            "environment:physical" => new(ModelRole.Environment, EnvironmentIndoor: null, PhysicalStage: true),
            "prop" => new(ModelRole.Prop),
            "unspecified" => new(ModelRole.Unspecified),
            _ => throw new InvalidDataException("invalid model role specification")
        };
        SceneLightingEditor.ValidatePurpose($"actor:{actorIndex}", purpose.Role, purpose.EnvironmentIndoor, purpose.PhysicalStage);
        return purpose;
    }

    private static PmxModel ApplySelfShadowFlag(PmmModel source, PmxModel model)
    {
        const PmxDrawModeFlags shadow = PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow;
        if (source.SelfShadowEnabled) return model;
        var changes = new List<PmxMaterialPropertyChange>();
        for (int index = 0; index < model.Materials.Count; index++)
        {
            var mode = model.Materials[index].DrawMode;
            if ((mode & shadow) != 0)
                changes.Add(new() { MaterialIndex = index, DrawMode = mode & ~shadow });
        }
        return changes.Count == 0 ? model : new PmxMaterialEditPatch { MaterialChanges = changes }.Apply(model);
    }

    private static OriginalFrameScene CreateRestScene(PmxModel model)
    {
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        return new(surface, outline, new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));
    }

    private static SceneAnimationModelAsset LoadPackagedModel(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        var model = Path.GetExtension(path).Equals(".pmd", StringComparison.OrdinalIgnoreCase)
            ? PmdPmxAdapter.Convert(PmdReader.Read(input), Path.GetDirectoryName(Path.GetFullPath(path)))
            : PmxReader.Read(input);
        return new SceneAnimationModelAsset(model, CreateRestScene(model));
    }

    private static ProjectSettings BuildSettings(PmmDocument doc, PmmEffectivePhysicsSettings effectivePhysics, ProjectPhysicsBackend physicsBackend)
    {
        float fps = doc.Settings.PreferredFps;
        if (!float.IsFinite(fps) || fps <= 0f || fps > int.MaxValue)
            throw new InvalidDataException("PMM output frame rate is out of supported rational range");
        decimal rate = (decimal)fps;
        if (rate <= 0m)
            throw new InvalidDataException("PMM output frame rate is out of supported rational range");
        int denominator = 1;
        while (rate != decimal.Truncate(rate) && denominator <= 100_000_000)
        {
            rate *= 10;
            denominator *= 10;
        }
        Require(rate > 0m && rate <= int.MaxValue && rate == decimal.Truncate(rate),
            "PMM output frame rate is out of supported rational range");
        int numerator = checked((int)rate);
        int a = numerator, b = denominator;
        while (b != 0) (a, b) = (b, a % b);
        var gravity = effectivePhysics.Gravity;
        bool black = doc.Settings.BlackBackgroundEnabled;
        var settings = new ProjectSettings
        {
            Width = doc.OutputWidth,
            Height = doc.OutputHeight,
            FpsNumerator = numerator / a,
            FpsDenominator = denominator / a,
            BackgroundRed = black ? 0 : 1,
            BackgroundGreen = black ? 0 : 1,
            BackgroundBlue = black ? 0 : 1,
            GroundShadowEnabled = doc.Settings.GroundShadowShown,
            Physics = new ProjectPhysicsSettings
            {
                Backend = physicsBackend,
                DefaultRigidBackend = null,
                GroundEnabled = effectivePhysics.GroundEnabled,
                GravityX = gravity.X,
                GravityY = gravity.Y,
                GravityZ = gravity.Z
            }
        };
        try
        {
            settings.Validate();
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            throw new InvalidDataException("invalid PMM project settings");
        }
        return settings;
    }

    private static List<SceneMediaTrack> LoadMediaTracks(PmmDocument doc, string templateFolder)
    {
        var tracks = new List<SceneMediaTrack>();
        void Add(PmmString reference, SceneMediaKind kind, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(reference.Value)) return;
            string? resolved = ModelTexturePath.Resolve(templateFolder, reference.Value);
            if (resolved is null)
                throw new InvalidDataException($"PMM {kind} path is outside the project directory");
            if (AssetPathSafety.CheckReparsePoints(resolved).Status != ReparsePointCheckStatus.Safe)
                throw new InvalidDataException($"PMM {kind} path is unsafe or inaccessible");
            Require(File.Exists(resolved), $"PMM {kind} file is missing");
            SceneMediaAsset? asset;
            try
            {
                asset = PmmMediaImport.LoadIfSupported(kind, resolved, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                throw new InvalidDataException($"PMM {kind} could not be loaded");
            }
            if (asset is null)
                throw new InvalidDataException($"unsupported PMM {kind} format");
            if (kind == SceneMediaKind.Audio)
            {
                try
                {
                    _ = PcmWaveInfo.Read(asset);
                }
                catch (InvalidDataException)
                {
                    throw new InvalidDataException("unsupported PMM Audio format; requires PCM WAV");
                }
            }
            tracks.Add(new SceneMediaTrack(Guid.NewGuid(), kind, asset, 0, enabled));
        }

        Add(doc.Settings.AudioPath, SceneMediaKind.Audio, doc.Settings.AudioEnabled);
        Add(doc.Settings.VideoPath, SceneMediaKind.Video, doc.Settings.VideoEnabledRaw != 0);
        Add(doc.Settings.ImagePath, SceneMediaKind.BackgroundImage, doc.Settings.ImageEnabled);
        return tracks;
    }

    private static SkippedTextureEntry[] ParseSkippedTextures(PmaPackageMetadataSummary meta, PmmModel[] orderedModels)
    {
        if (!meta.OptionalExtensions.TryGetValue(PmaProjectStore.SkippedTexturesExtensionName, out var element))
            return [];
        if (element.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("invalid skipped textures metadata in PMA package");
        var list = new List<SkippedTextureEntry>();
        foreach (var item in element.EnumerateArray())
        {
            int rawModel = item.GetProperty("model").GetInt32();
            int model = (uint)rawModel < (uint)orderedModels.Length ? orderedModels[rawModel].Index : rawModel;
            int? slot = item.TryGetProperty("slot", out var slotProp) && slotProp.ValueKind != JsonValueKind.Null
                ? slotProp.GetInt32()
                : null;
            string rawReason = item.GetProperty("reason").GetString() ?? "skipped";
            string safeReason = rawReason is "missing" or "outside-model" ? rawReason : "skipped";
            list.Add(new SkippedTextureEntry(model, slot, safeReason));
        }
        return list.ToArray();
    }

    private static string VerifyStagedPackage(
        string stagePath,
        string verifyCache,
        int expectedActorCount,
        ProjectPhysicsBackend expectedPhysics,
        RenderingPresetReference expectedDefaultStyle,
        IReadOnlyDictionary<byte, RenderingPresetReference> expectedModelStyles,
        IReadOnlyDictionary<byte, Guid> actorIdByIndex,
        IReadOnlyDictionary<byte, ModelPurpose> expectedPurposes,
        int expectedIndoorLightsAdded)
    {
        try
        {
            bool useBepuRuntime = expectedPhysics is ProjectPhysicsBackend.BepuMmd or ProjectPhysicsBackend.Bepu;
            IProjectPhysicsBackendProvider provider = useBepuRuntime
                ? ProjectPhysicsRuntime.CreateProjectProvider(120)
                : new PmaNoOpPhysicsProvider();
            using var loaded = PmaProjectStore.Load(stagePath, verifyCache, LoadPackagedModel, provider);
            var verifiedSession = loaded.Session;
            _ = verifiedSession.Frame;
            foreach (var track in verifiedSession.Media)
            {
                if (track.Kind == SceneMediaKind.Audio)
                    _ = PcmWaveInfo.Read(track.Asset);
            }
            Require(verifiedSession.Objects.Count == expectedActorCount, "verified PMA actor count mismatch");
            Require(verifiedSession.Settings.Physics.EffectiveBackend == expectedPhysics, "verified PMA physics backend mismatch");
            Require(verifiedSession.Settings.Physics.DefaultRigidBackend is null, "verified PMA physics default backend should be null");
            Require(verifiedSession.RenderingStyles.DefaultStyle == expectedDefaultStyle, "verified PMA default style mismatch");
            if (expectedIndoorLightsAdded > 0)
                Require(verifiedSession.Lighting.Lights.Count >= expectedIndoorLightsAdded, "verified PMA indoor lights mismatch");
            foreach (var (actorIdx, expectedStyle) in expectedModelStyles)
            {
                Guid objectId = actorIdByIndex[actorIdx];
                Require(verifiedSession.GetRenderingStyle(objectId) == expectedStyle, $"verified PMA model style mismatch for actor {actorIdx}");
            }
            foreach (var (actorIdx, expectedPurpose) in expectedPurposes)
            {
                Guid objectId = actorIdByIndex[actorIdx];
                Require(verifiedSession.GetModelPurpose(objectId) == expectedPurpose, $"verified PMA model role mismatch for actor {actorIdx}");
            }
            return useBepuRuntime ? "bepu-runtime" : "metadata-only";
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("verified PMA ", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException("staged PMA verification failed");
        }
    }

    private static VmdMotion SanitizeLongTrackOriginalNames(VmdMotion motion)
    {
        bool anyBone = false;
        foreach (var k in motion.BoneKeyframes)
        {
            if (k.OriginalName is { Bytes.Count: > 15 })
            {
                anyBone = true;
                break;
            }
        }
        bool anyMorph = false;
        foreach (var k in motion.MorphKeyframes)
        {
            if (k.OriginalName is { Bytes.Count: > 15 })
            {
                anyMorph = true;
                break;
            }
        }
        if (!anyBone && !anyMorph) return motion;

        var bones = anyBone
            ? Array.AsReadOnly(motion.BoneKeyframes.Select(k => k.OriginalName is { Bytes.Count: > 15 }
                ? new VmdBoneKeyframe
                {
                    BoneName = k.BoneName,
                    OriginalName = null,
                    Frame = k.Frame,
                    Translation = k.Translation,
                    Rotation = k.Rotation,
                    Interpolation = k.Interpolation
                }
                : k).ToArray())
            : motion.BoneKeyframes;

        var morphs = anyMorph
            ? Array.AsReadOnly(motion.MorphKeyframes.Select(k => k.OriginalName is { Bytes.Count: > 15 }
                ? new VmdMorphKeyframe
                {
                    MorphName = k.MorphName,
                    OriginalName = null,
                    Frame = k.Frame,
                    Weight = k.Weight
                }
                : k).ToArray())
            : motion.MorphKeyframes;

        return new VmdMotion
        {
            ModelName = motion.ModelName,
            OriginalModelName = motion.OriginalModelName,
            BoneKeyframes = bones,
            MorphKeyframes = morphs,
            CameraKeyframes = motion.CameraKeyframes,
            LightKeyframes = motion.LightKeyframes,
            SelfShadowKeyframes = motion.SelfShadowKeyframes,
            IkKeyframes = motion.IkKeyframes,
            Diagnostics = motion.Diagnostics
        };
    }

    private static HashSet<byte>? BuildExternalActorSet(PmmDocument doc, ExternalPmx? selection)
    {
        if (selection is null) return null;
        HashSet<byte>? external = null;
        foreach (var m in doc.Models)
        {
            if (selection.FileFor(m) is not null)
                (external ??= []).Add(m.Index);
        }
        return external;
    }

    private static SceneProjectSession CreateSceneSession(
        SceneCompositionEditor layout,
        SceneLightingEditor lighting,
        IReadOnlyList<SceneActorMotion> actors,
        ProjectSettings settings,
        SceneMotionAsset sceneMotion,
        IReadOnlyList<SceneMediaTrack> mediaTracks,
        double initialFrame,
        ScenePmmControlState controls,
        IReadOnlyDictionary<Guid, byte> objectIdToActorIndex)
    {
        try
        {
            return new SceneProjectSession(
                layout,
                lighting,
                actors,
                new PmaNoOpPhysicsProvider(),
                settings,
                outsideParents: null,
                sceneMotion: sceneMotion,
                media: mediaTracks,
                initialFrame: initialFrame,
                pmmControls: controls);
        }
        catch (SceneActorAnimationException ex)
        {
            if (objectIdToActorIndex.TryGetValue(ex.ObjectId, out byte actorIdx))
                throw new InvalidDataException($"actor {actorIdx} PMX skeleton or animation binding is invalid");
            throw new InvalidDataException("scene actor PMX skeleton or animation binding is invalid");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("scene session could not be created for PMA export");
        }
    }

    private static (Book Book, Template Current, Scope Scope, string Revision) OpenWorkspaceSafe(
        string input, ExternalPmx? selection, CliReport? cli)
    {
        try
        {
            return Workspace.Open(input, selection, cli);
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("missing template ", StringComparison.Ordinal))
        {
            throw new InvalidDataException("missing template PMM referenced by project");
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("missing dependency ", StringComparison.Ordinal))
        {
            throw new InvalidDataException("missing project dependency file");
        }
        catch (PmxFormatException)
        {
            throw new InvalidDataException("invalid or unreadable PMX model in project");
        }
        catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
        {
            throw new InvalidDataException("path must not traverse reparse points");
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("truncated or invalid input file");
        }
        catch (PathTooLongException)
        {
            throw new InvalidDataException("invalid input path");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("input or dependency file not found or inaccessible");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("invalid input path");
        }
    }

    private static (PmmDocument Doc, string Folder) OpenTemplateSafe(
        string input, int page, ExternalPmx? selection)
    {
        try
        {
            return ExternalPmx.OpenTemplate(input, page, selection);
        }
        catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
        {
            throw new InvalidDataException("path must not traverse reparse points");
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("truncated or invalid input file");
        }
        catch (PathTooLongException)
        {
            throw new InvalidDataException("invalid input path");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("input or dependency file not found or inaccessible");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("invalid input path");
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
            throw new InvalidDataException("invalid input path");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("input or dependency file not found or inaccessible");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("invalid input path");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
