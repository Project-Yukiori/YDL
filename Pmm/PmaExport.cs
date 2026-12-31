using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Yukiori.Physics;
using static Template;
using static Workspace;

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
                default:
                    throw new ArgumentException("unknown option");
            }
        }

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
        if (selection != null)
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
        var models = new Dictionary<byte, (string Status, PmxModel? Model, string? Path)>();

        if (isYdlp)
        {
            var loaded = OpenWorkspaceSafe(input, selection, cli);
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

        // Preflight validation & actor option validation.
        cli?.At("validate");
        Require(doc.Version == 2, "requires PMM 0002");
        Require(doc.Models.Count > 0, "PMM requires at least one model");
        Require(PmaClassifier.CountOrdinaryAccessories(doc) == 0, "ordinary PMM accessories cannot be converted");
        Require(!PmaClassifier.HasBackgroundTransform(doc), "PMM background image/video offsets or scaling cannot be converted");
        Require(doc.CurrentFrame >= 0, "PMM current frame must be non-negative");

        foreach (var m in doc.Models)
        {
            if (selection?.FileFor(m) != null)
            {
                var (_, pmxRaw, fullPathRaw) = models[m.Index];
                string modelDir = Path.GetDirectoryName(Path.GetFullPath(fullPathRaw!))!;
                foreach (string token in PmxOriginalStyleAdapter.RequestedTextures(pmxRaw!))
                {
                    if (ModelTexturePath.Resolve(modelDir, token) != null)
                        _ = ExternalPmx.Texture(modelDir, token);
                }
            }
        }

        var validActors = doc.Models.Select(m => m.Index).ToHashSet();
        foreach (byte idx in roleOverrides.Keys)
            Require(validActors.Contains(idx), $"unknown actor {idx} in --role");
        foreach (byte idx in modelStyles.Keys)
            Require(validActors.Contains(idx), $"unknown actor {idx} in --model-style");
        foreach (byte idx in modelHeaders.Keys)
            Require(validActors.Contains(idx), $"unknown actor {idx} in --model-header");

        foreach (var (idx, header) in modelHeaders)
            Require(PmaClassifier.VmdHeaderFits20Bytes(header, doc.AnsiCodePage),
                $"--model-header for actor {idx} exceeds 20 bytes or cannot be encoded in CP{doc.AnsiCodePage}");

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

            VmdMotion motion;
            try
            {
                motion = SanitizeLongTrackOriginalNames(PmmMotionAdapter.Convert(m, active));
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException($"actor {m.Index} PMM motion could not be bound to PMX");
            }

            SceneMotionAsset motionAsset;
            try
            {
                motionAsset = SceneMotionAsset.FromActorMotion(active, motion, "actor.vmd", new VmdWriteOptions
                {
                    AnsiCodePage = doc.AnsiCodePage,
                    ModelNameOverride = modelHeaders.GetValueOrDefault(m.Index)
                });
            }
            catch (ArgumentException ex) when (ex.ParamName == "header.modelName")
            {
                throw new InvalidDataException(
                    $"actor {m.Index} model name exceeds 20 bytes or cannot be encoded in CP{doc.AnsiCodePage}; pass --model-header {m.Index}=<shortName>");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
            {
                throw new InvalidDataException($"actor {m.Index} motion could not be encoded as VMD");
            }

            actors.Add(new SceneActorMotion(item.Id, active, motionAsset.Motion, PhysicsEnabled: effectivePhysics.Enabled, Asset: motionAsset));
            sources.Add(new ScenePmmActorSource(item.Id, m.Index, active));
            actorIdByIndex[m.Index] = item.Id;
            objectIdToActorIndex[item.Id] = m.Index;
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

        // Stage, inspect, optionally verify, and atomically publish.
        cli?.At("save", outputIndex);
        string workTemp = Path.Combine(Path.GetTempPath(), "ydl-pma-" + Guid.NewGuid().ToString("N"));
        string saveCache = Path.Combine(workTemp, "save");
        string verifyCache = Path.Combine(workTemp, "verify");
        string stagePath = Path.Combine(destDir, ".ydl-stage-" + Guid.NewGuid().ToString("N") + ".pma");

        SkippedTextureEntry[] skippedTextures;
        PmaPackageMetadataSummary meta;
        string sha256;
        long sizeBytes;

        try
        {
            try
            {
                using var snapshot = PmaProjectStore.CaptureSnapshot(session, new PmaSaveOptions
                {
                    ReportSkippedTextures = true,
                    LeaveMissingModelDependenciesEmpty = allowMissingDependencies,
                    CacheDirectory = saveCache
                });
                snapshot.SaveNewCopy(stagePath);
            }
            catch (PmaSaveCommittedException)
            {
                throw new IOException("temporary package cleanup failed before publication");
            }
            catch (IOException ex) when (!allowMissingDependencies && MissingModelDependencyException.Find(ex) is not null)
            {
                throw new InvalidDataException("missing model dependency; pass --allow-missing-dependencies to leave missing textures empty");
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
            if (!allowMissingDependencies && skippedTextures.Length > 0)
                throw new InvalidDataException("missing or outside-model textures detected; pass --allow-missing-dependencies to leave them empty");

            if (verify)
            {
                cli?.At("verify", outputIndex);
                VerifyStagedPackage(
                    stagePath,
                    verifyCache,
                    doc.Models.Count,
                    physicsBackend,
                    defaultStyle,
                    modelStyles,
                    actorIdByIndex,
                    finalPurposes);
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

        var roleSummary = doc.Models.Select(m =>
        {
            var cls = classByIndex[m.Index];
            var purpose = finalPurposes[m.Index];
            return new
            {
                index = (int)m.Index,
                record = ExternalPmx.Record(m),
                role = purpose.Role.ToString(),
                environmentIndoor = purpose.EnvironmentIndoor,
                physicalStage = purpose.PhysicalStage,
                confidence = cls.Confidence,
                overridden = roleOverrides.ContainsKey(m.Index)
            };
        }).ToArray();

        var skippedSummary = skippedTextures.Select(s => new
        {
            model = s.Model,
            slot = s.Slot,
            reason = s.Reason
        }).ToArray();

        var result = new
        {
            inputKind,
            sha256,
            sizeBytes,
            fileCount = meta.FileCount,
            actorCount = doc.Models.Count,
            physics = physicsBackend.ToString(),
            style = defaultStyle.StableId,
            modelStyles = modelStyles
                .OrderBy(kv => kv.Key)
                .ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value.StableId),
            verified = verify,
            allowMissingDependencies,
            skippedTextureCount = skippedTextures.Length,
            skippedTextures = skippedSummary,
            mediaCount = mediaTracks.Count,
            roles = roleSummary
        };

        if (cli == null) Print(result);
        else cli.Success(result);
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

    private static void VerifyStagedPackage(
        string stagePath,
        string verifyCache,
        int expectedActorCount,
        ProjectPhysicsBackend expectedPhysics,
        RenderingPresetReference expectedDefaultStyle,
        IReadOnlyDictionary<byte, RenderingPresetReference> expectedModelStyles,
        IReadOnlyDictionary<byte, Guid> actorIdByIndex,
        IReadOnlyDictionary<byte, ModelPurpose> expectedPurposes)
    {
        try
        {
            using var loaded = PmaProjectStore.Load(stagePath, verifyCache, LoadPackagedModel, new PmaNoOpPhysicsProvider());
            var verifiedSession = loaded.Session;
            foreach (var track in verifiedSession.Media)
            {
                if (track.Kind == SceneMediaKind.Audio)
                    _ = PcmWaveInfo.Read(track.Asset);
            }
            Require(verifiedSession.Objects.Count == expectedActorCount, "verified PMA actor count mismatch");
            Require(verifiedSession.Settings.Physics.EffectiveBackend == expectedPhysics, "verified PMA physics backend mismatch");
            Require(verifiedSession.Settings.Physics.DefaultRigidBackend is null, "verified PMA physics default backend should be null");
            Require(verifiedSession.RenderingStyles.DefaultStyle == expectedDefaultStyle, "verified PMA default style mismatch");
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
