using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

// Only the launching person chooses paths and authority. No director tool accepts a file name.
internal sealed class McpDirector : IMcpBridge
{
    record EmptyArgs();
    sealed record VideoPresetsMcpArgs(int? StartFrame = null, int? EndFrame = null);
    record ActorValueEntry(int Actor, string Value);
    record MorphWeightEntry(string Name, float Weight);
    record RenderFramesMcpArgs(
        string OutputName,
        int[]? Frames = null,
        int? StartFrame = null,
        int? EndFrame = null,
        int? Count = null,
        int? Width = null,
        int? Height = null,
        string? PhysicsMode = null,
        int? PreRollFrames = null,
        string? Antialiasing = null,
        int? ShadowResolution = null,
        string? Style = null,
        ActorValueEntry[]? ModelStyles = null,
        ActorValueEntry[]? Roles = null,
        ActorValueEntry[]? ModelHeaders = null,
        bool? IndoorLights = null,
        bool? AllowMissingDependencies = null,
        bool? ContactSheet = null);
    sealed record RenderMorphSheetMcpArgs(
        string OutputName,
        int? Actor = null,
        int? TileSize = null,
        int? MaxCols = null,
        int? MaxTilesPerPage = null,
        string? Style = null,
        string? Antialiasing = null,
        int? ShadowResolution = null,
        bool? IncludeOtherPanel = null,
        bool? AllowMissingDependencies = null,
        int[]? MorphIndices = null);
    record InitPmmMcpActor(
        string File,
        string? Name = null,
        string? EnglishName = null,
        float[]? Position = null,
        float[]? RotationDeg = null,
        float[]? RotationQuat = null,
        bool? Visible = null,
        bool? IkEnabled = null,
        MorphWeightEntry[]? InitialMorphs = null,
        float? EdgeWidth = null,
        bool? SelfShadow = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement[]? OutsideParentSubjects = null);
    record InitPmmMcpArgs(
        string Token,
        InitPmmMcpActor[] Actors,
        int? Codepage = null,
        int? Width = null,
        int? Height = null,
        int? EndFrame = null,
        int? PhysicsMode = null,
        float? Fps = null,
        InitPmmCamera? Camera = null,
        InitPmmLight? Light = null,
        InitPmmGravity? Gravity = null,
        InitPmmSelfShadow? SelfShadow = null,
        string? Revision = null);
    record ImpactArgs(Edit[] Edits, ImpactRequest Request, string? Revision = null);
    record SnapshotArgs(
        string? Revision = null,
        string? Scene = null,
        string? Name = null,
        string? Summary = null,
        int? Start = null,
        int? End = null,
        int? PrerollStart = null,
        CastMember[]? Cast = null,
        string[]? Pending = null,
        Plant[]? Plants = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ShotAuditRequest? Audit = null);
    record PatchPreviewArgs(Edit[] Edits, string? Revision = null);
    record RetimePreviewArgs(RetimeRequest Request);
    record SolvePreviewArgs(SolveRequest Request);
    record PatchApplyArgs(Edit[] Edits, string Token, string? Revision = null);
    record RetimeApplyArgs(RetimeRequest Request, string Token);
    record SolveApplyArgs(SolveRequest Request, string Token);

    readonly ExternalPmx? selection;
    readonly string project;
    readonly string revision;
    readonly string? approved;
    readonly string? destination;
    readonly bool destinationIsPmm;
    readonly Dictionary<string, object> tools = new();
    bool saved;

    public string ServerName => "ydl-director";
    public IReadOnlyDictionary<string, object> Tools => tools;

    void Add<T>(string name, string description, bool readOnly = true)
    {
        tools.Add(name, new
        {
            name,
            description,
            inputSchema = Schema<T>(),
            annotations = new { readOnlyHint = readOnly, destructiveHint = false, openWorldHint = false }
        });
    }

    static string DirectorToken(string op, string revision, object payload, string nextRevision) =>
        Hash(Encode(new { mode = "director", op, revision, payload, nextRevision }));

    static string AccessoryHash(Template scene, PmmAccessory accessory)
    {
        string folder = Path.GetDirectoryName(scene.FileName)!;
        string full = ModelTexturePath.Resolve(folder, accessory.Path.Value)
            ?? throw new InvalidDataException("missing accessory");
        return scene.Files[Path.GetRelativePath(folder, full)];
    }

    public McpDirector(string[] args, ExternalPmx? selection = null)
    {
        Require(args is [_, "--director"] or [_, "--director", "--draft"] or [_, "--director", "--approve", _, _], "invalid launch");
        this.selection = selection;
        project = McpBridge.Local(args[0]);
        AssetPathSafety.RejectReparsePoints(project);
        revision = Open(project, selection).Revision;

        Add<EmptyArgs>("info", "Read path-free project overview, scope, actors, accessories, clips and revision.");
        Add<EmptyArgs>("diagnose", "Inspect path-free timeline diagnostics, track slopes and key inventory.");
        Add<ObservationRequest>("observe", "Observe evaluated world/local bone poses, morphs, morph safety, rhythm, contact, pose intent, anatomy, floor/prop grounding, self-collision, physics simulation audit and fluidity.");
        Add<CameraQuery>("camera", "Evaluate stage geometry, keypoint framing, ray visibility, camera orbit safety and camera craft audit (out-of-frame coverage, cut density, micro-zoom/jitter, orbit spin, parented drift).");
        Add<SeamRequest>("seam", "Review bone X and independent camera distance curve seams and optional proposals.");
        Add<ImpactArgs>("impact", "Preview spatial local and world impact of edits in memory without emitting an approval token.");
        Add<SnapshotArgs>("snapshot", "Capture a shot continuity snapshot with head/tail world poses, holds and replay checks.");
        Add<EmptyArgs>("pma_classify", "Classify scene models into Character, Environment, Prop, or Unspecified with explainable signals and PMA export preflight.");
        Add<VideoPresetsMcpArgs>("video_presets", "Return the 4 video export quality presets (draft, standard, high, master), scene-aware frame/duration estimates, and a structured userPrompt instructing the Agent to ask the User whether to export a video and which quality preset to choose before running CLI render-video.");
        if (args.Length == 2) return;

        Add<PatchPreviewArgs>("patch_preview", "Evaluate native PMM edits in memory and emit a domain-separated director approval token. No file is created.");
        Add<RetimePreviewArgs>("retime_preview", "Evaluate timeline retiming and optional contact/surface protection in memory. No file is created.");
        Add<SolvePreviewArgs>("solve_preview", "Evaluate dependency-scoped FK solving (contact, gaze, targetWorld, self-contact, snapToSurface, optional subordinate IK, asymmetric rampInFrames/rampOutFrames) in memory and emit a domain-separated director approval token. No file is created.");
        Add<RenderFramesMcpArgs>("render_frames", "Render PNG frames (and optional contact sheet) into a confined new subdirectory under ydl-renders/ in the project directory. Output render.videoExportPrompt contains the structured export question and 4 quality presets (draft, standard, high, master) for the Agent to ask the User before invoking CLI render-video.", false);
        Add<RenderMorphSheetMcpArgs>("render_morph_sheet", "Render a single-actor facial morph contact sheet with physicsMode off, auto front-portrait framing, Unicode f<idx> labels, and auto-pagination into a confined new subdirectory under ydl-renders/ in the project directory.", false);
        if (args.Length == 3) return;

        approved = McpBridge.ApprovalToken(args[3]);
        destination = McpBridge.Local(args[4]);
        if (destination.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase))
        {
            SameFolder(project, destination, ".pmm");
            destinationIsPmm = true;
        }
        else
        {
            SameFolder(project, destination, ".ydlp");
            destinationIsPmm = false;
        }
        AssetPathSafety.RejectReparsePoints(destination);

        Add<PatchApplyArgs>("patch_apply", "Recheck the exact externally authorized edit batch and token. Save once to the preselected new file.", false);
        Add<RetimeApplyArgs>("retime_apply", "Recheck the exact externally authorized retime request and token. Save once to the preselected new file.", false);
        Add<SolveApplyArgs>("solve_apply", "Recheck the exact externally authorized FK solve request and token. Save once to the preselected new file.", false);
        Add<InitPmmMcpArgs>("init_pmm", "Build a new PMM 0002 project from local PMX actors and save once to the preselected .pmm file.", false);
    }

    static void Arg([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok) => Require(ok, "invalid arguments");

    static void ValidateEdits(Edit[]? edits)
    {
        Arg(edits != null);
        foreach (var e in edits!)
            Arg(e != null && e.Track != null && e.Action != null && e.Values != null);
    }

    static void ValidateContact(ContactRequest? c, bool allowSnapToSurface = false) =>
        Arg(c != null && c.Source != null && c.Point != null && c.Axis != null &&
            (c.TargetPoint != null || c.TargetWorld != null || (allowSnapToSurface && c.SnapToSurface == true)));

    static void ValidatePoseReference(PoseReference? r) =>
        Arg(r != null && r.Frame != null && r.Point != null);

    static void ValidatePoseIntent(PoseIntentRequest? pi)
    {
        if (pi == null) return;
        Arg(pi.Revision != null && pi.ModelSha256 != null && pi.Source != null && pi.Point != null);
        ValidatePoseReference(pi.Target);
        ValidatePoseReference(pi.Facing);
    }

    static void ValidateObservation(ObservationRequest? req)
    {
        Arg(req != null && req.Tracks != null && req.Tracks.All(t => t != null));
        if (req!.Regions != null)
            foreach (var r in req.Regions)
                Arg(r != null && r.Label != null && r.Min != null && r.Max != null);
        if (req.Corrections != null)
            foreach (var c in req.Corrections)
                Arg(c != null && c.Track != null && c.ModelSha256 != null && c.Label != null);
        if (req.Contact != null) ValidateContact(req.Contact);
        if (req.PoseIntent != null) ValidatePoseIntent(req.PoseIntent);
        if (req.MorphSafety != null)
        {
            try { MorphSafety.ValidateRequest(req.MorphSafety); }
            catch (InvalidDataException) { Arg(false); }
        }
        if (req.Anatomy != null)
            AnatomyAudit.ValidateRequest(req.Anatomy);
        if (req.Floor != null)
            FloorAudit.ValidateRequest(req.Floor);
        if (req.SelfCollision != null)
            SelfCollisionAudit.ValidateRequest(req.SelfCollision);
        if (req.Physics != null)
            PhysicsAudit.ValidateRequest(req.Physics);
        if (req.Fluidity != null)
            FluidityAudit.ValidateRequest(req.Fluidity);
        if (req.Rhythm != null)
        {
            if (req.Rhythm.Gait is { } g)
            {
                Arg(g.Pelvis != null && g.Left != null && g.Right != null && g.Supports != null);
                Arg(g.Left!.Hip != null && g.Left.Knee != null && g.Left.Foot != null);
                Arg(g.Right!.Hip != null && g.Right.Knee != null && g.Right.Foot != null);
                foreach (var s in g.Supports!)
                    Arg(s != null && s.Side != null);
            }
            if (req.Rhythm.Efforts != null)
            {
                foreach (var e in req.Rhythm.Efforts)
                {
                    Arg(e != null && e.Label != null && e.Signals != null);
                    foreach (var s in e!.Signals)
                        Arg(s != null && s.Role != null && s.Track != null && s.Component != null);
                    if (e.Pauses != null)
                        foreach (var p in e.Pauses)
                            Arg(p != null && p.Role != null);
                }
            }
        }
    }

    static void ValidateCamera(CameraQuery? req)
    {
        Arg(req != null && req.Points != null);
        foreach (var p in req!.Points)
            Arg(p != null && p.Name != null && p.Bone != null && p.Local != null);
        if (req.Orbit != null) Arg(req.Orbit.Pivot != null);
        if (req.Craft != null)
            CameraCraftAudit.ValidateRequest(req.Craft);
    }

    static void ValidateSeam(SeamRequest? req) =>
        Arg(req != null && req.Revision != null && req.Track != null);

    static void ValidateImpact(ImpactRequest? req) =>
        Arg(req != null && req.Tracks != null && req.Tracks.All(t => t != null));

    static void ValidateSnapshot(SnapshotArgs? req)
    {
        Arg(req != null);
        if (req!.Cast != null)
        {
            foreach (var c in req.Cast)
            {
                Arg(c != null && c.Id != null && c.ModelSha256 != null);
                if (c!.EyeTracks != null) Arg(c.EyeTracks.All(e => e != null));
                if (c.Contacts != null)
                    foreach (var q in c.Contacts)
                        ValidateContact(q);
            }
        }
        if (req.Pending != null) Arg(req.Pending.All(s => s != null));
        if (req.Plants != null)
            foreach (var p in req.Plants)
                Arg(p != null && p.Track != null);
        if (req.Audit?.BlinkCandidates != null)
            foreach (var b in req.Audit.BlinkCandidates)
                Arg(b != null && b.Track != null);
    }

    static void ValidateRetime(RetimeRequest? req)
    {
        Arg(req != null);
        if (req!.Protection is { } p)
        {
            Arg(p.Windows != null);
            foreach (var w in p.Windows!)
            {
                Arg(w != null);
                if (w!.Contact != null) ValidateContact(w.Contact);
            }
        }
        if (req.Surface is { } s)
            Arg(s.Left != null && s.Right != null && s.Left.Sha256 != null && s.Left.Faces != null &&
                s.Right.Sha256 != null && s.Right.Faces != null);
    }

    static void ValidateSolve(SolveRequest? req)
    {
        Arg(req != null && req.Revision != null && req.Mode != null && req.Joints != null);
        ValidateContact(req!.Goal, allowSnapToSurface: true);
        foreach (var j in req.Joints)
            Arg(j != null && j.Track != null && j.Axis != null);
        if (req.Protect != null)
            foreach (var p in req.Protect)
                ValidateContact(p, allowSnapToSurface: false);
        if (req.PoseIntent != null) ValidatePoseIntent(req.PoseIntent);
        if (req.AllowAppendFollowers != null)
            Arg(req.AllowAppendFollowers.All(t => t != null));
    }

    static bool IsSafeRenderSlug(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 48) return false;
        if (!char.IsAsciiLetterOrDigit(name[0])) return false;
        if (name.EndsWith('.')) return false;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
                return false;
        }
        return AssetPathSafety.TryValidatePath(name, allowParentTraversal: false, out _);
    }

    static Dictionary<string, string>? MapActorValues(ActorValueEntry[]? entries)
    {
        if (entries == null) return null;
        var dict = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            Arg(entry != null && entry.Actor is >= 0 and <= 255 && !string.IsNullOrWhiteSpace(entry.Value));
            string key = entry!.Actor.ToString(CultureInfo.InvariantCulture);
            Arg(dict.TryAdd(key, entry.Value));
        }
        return dict;
    }

    static RenderFramesRequest ValidateAndMapRenderFrames(RenderFramesMcpArgs? req, bool bookAllowMissing = false)
    {
        Arg(req != null && IsSafeRenderSlug(req.OutputName));
        var modelStyles = MapActorValues(req!.ModelStyles);
        var roles = MapActorValues(req.Roles);
        var modelHeaders = MapActorValues(req.ModelHeaders);
        return new RenderFramesRequest(
            Frames: req.Frames,
            StartFrame: req.StartFrame,
            EndFrame: req.EndFrame,
            Count: req.Count,
            Width: req.Width,
            Height: req.Height,
            PhysicsMode: req.PhysicsMode,
            PreRollFrames: req.PreRollFrames,
            Antialiasing: req.Antialiasing,
            ShadowResolution: req.ShadowResolution,
            Style: req.Style,
            ModelStyles: modelStyles,
            Roles: roles,
            ModelHeaders: modelHeaders,
            IndoorLights: req.IndoorLights,
            AllowMissingDependencies: req.AllowMissingDependencies ?? (bookAllowMissing ? true : (bool?)null),
            ContactSheet: req.ContactSheet);
    }

    static RenderMorphSheetRequest ValidateAndMapRenderMorphSheet(RenderMorphSheetMcpArgs? req, bool bookAllowMissing = false)
    {
        Arg(req != null && IsSafeRenderSlug(req.OutputName));
        return new RenderMorphSheetRequest(
            Actor: req!.Actor,
            TileSize: req.TileSize,
            MaxCols: req.MaxCols,
            MaxTilesPerPage: req.MaxTilesPerPage,
            Style: req.Style,
            Antialiasing: req.Antialiasing,
            ShadowResolution: req.ShadowResolution,
            IncludeOtherPanel: req.IncludeOtherPanel,
            AllowMissingDependencies: req.AllowMissingDependencies ?? (bookAllowMissing ? true : (bool?)null),
            MorphIndices: req.MorphIndices);
    }

    (string ProjectDir, string RendersRoot, string TargetDir, bool ExistedRoot) PrepareConfinedRenderDir(
        string outputName, Action<string> locate)
    {
        string projectDir = Path.GetDirectoryName(project)!;
        string rendersRoot = Path.Combine(projectDir, "ydl-renders");
        string targetDir = Path.Combine(rendersRoot, outputName);
        locate("destination");
        AssetPathSafety.RejectReparsePoints(projectDir);
        bool existedRoot = Path.Exists(rendersRoot);
        if (existedRoot)
        {
            Require(Directory.Exists(rendersRoot), "invalid destination");
            AssetPathSafety.RejectReparsePoints(rendersRoot);
        }
        Require(AssetPathSafety.IsPathWithinDirectory(targetDir, rendersRoot), "invalid destination");
        AssetPathSafety.RejectReparsePoints(targetDir);
        Require(!Path.Exists(targetDir), "destination exists");
        return (projectDir, rendersRoot, targetDir, existedRoot);
    }

    static void CleanupEmptyCreatedRoot(bool createdRoot, string rendersRoot)
    {
        if (createdRoot && Directory.Exists(rendersRoot))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(rendersRoot).Any())
                    Directory.Delete(rendersRoot);
            }
            catch { }
        }
    }

    static JsonNode? SanitizeMorphSheetRender(object render, string outputName, string targetDir, string projectDir)
    {
        var node = JsonSerializer.SerializeToNode(render, McpServer.Wire);
        if (node is null) return null;

        string relDir = $"ydl-renders/{outputName}";
        string fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir));
        string fullProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir));
        string targetSlash = fullTarget.Replace('\\', '/').TrimEnd('/');
        string projectSlash = fullProject.Replace('\\', '/');
        string targetPrefix = targetSlash + "/";

        string ScrubString(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string norm = s.Replace('\\', '/').TrimEnd('/');
            if (string.Equals(norm, targetSlash, StringComparison.OrdinalIgnoreCase))
                return relDir;
            if (norm.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                return norm[targetPrefix.Length..];
            if (norm.Contains(projectSlash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("request rejected");
            return s;
        }

        void Scrub(JsonNode? current)
        {
            if (current is JsonObject obj)
            {
                var keys = obj.Select(kv => kv.Key).ToArray();
                foreach (string key in keys)
                {
                    if (key is "projectPath" or "inputPath" or "pmxPath" or "templatePath" or "sourcePath")
                    {
                        obj.Remove(key);
                        continue;
                    }
                    if (key is "outputDir" or "outDir")
                    {
                        obj[key] = relDir;
                        continue;
                    }
                    var child = obj[key];
                    if (child is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        string cleaned = ScrubString(s);
                        if (!ReferenceEquals(cleaned, s))
                            obj[key] = cleaned;
                    }
                    else
                    {
                        Scrub(child);
                    }
                }
            }
            else if (current is JsonArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    var child = arr[i];
                    if (child is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        string cleaned = ScrubString(s);
                        if (!ReferenceEquals(cleaned, s))
                            arr[i] = cleaned;
                    }
                    else
                    {
                        Scrub(child);
                    }
                }
            }
        }

        if (node is JsonValue topVal && topVal.TryGetValue<string>(out var topStr))
            return JsonValue.Create(ScrubString(topStr));
        Scrub(node);
        return node;
    }

    static InitPmmRecipe ValidateAndMapInitPmm(InitPmmMcpArgs? req)
    {
        Arg(req != null && !string.IsNullOrEmpty(req.Token) && req.Actors != null && req.Actors.Length is >= 1 and <= 255);
        var actors = new InitPmmActor[req!.Actors.Length];
        for (int i = 0; i < req.Actors.Length; i++)
        {
            var a = req.Actors[i];
            Arg(a != null && !string.IsNullOrWhiteSpace(a.File));
            Dictionary<string, float>? morphs = null;
            if (a!.InitialMorphs != null)
            {
                morphs = new Dictionary<string, float>(a.InitialMorphs.Length, StringComparer.Ordinal);
                foreach (var m in a.InitialMorphs)
                {
                    Arg(m != null && m.Name != null && float.IsFinite(m.Weight));
                    Arg(morphs.TryAdd(m!.Name, m.Weight));
                }
            }
            actors[i] = new InitPmmActor(
                Path: a.File,
                Name: a.Name,
                EnglishName: a.EnglishName,
                Position: a.Position,
                RotationDeg: a.RotationDeg,
                RotationQuat: a.RotationQuat,
                Visible: a.Visible,
                IkEnabled: a.IkEnabled,
                InitialMorphs: morphs,
                EdgeWidth: a.EdgeWidth,
                SelfShadow: a.SelfShadow,
                OutsideParentSubjects: a.OutsideParentSubjects);
        }
        return new InitPmmRecipe(
            Codepage: req.Codepage,
            Width: req.Width,
            Height: req.Height,
            EndFrame: req.EndFrame,
            PhysicsMode: req.PhysicsMode,
            Fps: req.Fps,
            Actors: actors,
            Camera: req.Camera,
            Light: req.Light,
            Gravity: req.Gravity,
            SelfShadow: req.SelfShadow);
    }

    object InspectSafe(Template scene) => new
    {
        scene.Doc.Version,
        externalNotice = selection == null ? null : ExternalPmx.Notice,
        scene.Doc.AnsiCodePage,
        sha256 = Hash(scene.Bytes),
        dependencyCount = scene.Files.Count,
        actors = scene.Doc.Models.Select(m => new
        {
            m.Index,
            name = PmmText.Display(m.Name),
            pmxName = scene.Models[m.Index].Model.Name,
            modelSha256 = ModelProfile.ModelHash(scene, m.Index),
            bones = m.BoneNames.Select((_, i) => scene.Bound($"m{m.Index}/b{i}")).ToArray(),
            morphs = m.MorphNames.Select((_, i) => scene.InspectMorphRow(m.Index, i)).ToArray(),
            ikKeys = m.ModelKeyframes.Count + 1,
            physicsOff = m.BoneKeyframes.Count(k => k.PhysicsDisabled)
        }).ToArray(),
        cameraKeys = scene.Tracks["camera"].Select(k => k.Frame).ToArray(),
        accessories = scene.Doc.Accessories.Select(a => new
        {
            a.Index,
            name = PmmText.Display(a.Name),
            sha256 = AccessoryHash(scene, a),
            visible = a.Visible || a.InitialKeyframe.Visible || a.Keyframes.Any(k => k.Visible)
        }).ToArray(),
        scene.Doc.Settings.PhysicsSimulationMode,
        unknownTail = scene.Doc.UnknownTail.Count,
        timeline = scene.Tracks.Select(pair => new
        {
            track = pair.Key,
            keys = pair.Value.Select(k => new { k.Frame, k.ObjectIndex }).ToArray()
        }).ToArray(),
        visibleAccessory = scene.Doc.Accessories.Any(a => a.Visible || a.InitialKeyframe.Visible || a.Keyframes.Any(k => k.Visible)),
        audio = scene.Doc.Settings.AudioEnabled,
        background = scene.Doc.Settings.ImageEnabled,
        video = scene.Doc.Settings.VideoEnabledRaw,
        savedFrame = scene.Doc.CurrentFrame,
        timing = Clock.Inventory(scene),
        scene.Doc.Diagnostics
    };

    void ConfirmAndSave(string normalizedToken, string computedToken, Book nextBook, Action<string> locate)
    {
        locate("approval");
        Require(!saved && !destinationIsPmm && approved == computedToken && normalizedToken == approved, "stale approval");
        locate("project");
        Require(Open(project, selection).Revision == revision, "stale project");
        locate("destination");
        Save(project, destination!, nextBook);
        saved = true;
    }

    object Execute(string name, JsonElement args, Action<string> locate)
    {
        locate("project");
        var (book, scene, scope, current) = Open(project, selection);
        Require(current == revision, "stale project");
        locate("arguments");

        switch (name)
        {
            case "info":
                Decode<EmptyArgs>(args);
                return new
                {
                    format = "YDL-Project/1",
                    mode = "director",
                    revision,
                    original = book.Original,
                    scope,
                    historyCount = book.History.Length,
                    dependencyCount = book.Files.Count,
                    external = selection != null,
                    actors = scene.Doc.Models.Select(m => new
                    {
                        index = m.Index,
                        name = PmmText.Display(m.Name),
                        pmxName = scene.Models[m.Index].Model.Name,
                        modelSha256 = ModelProfile.ModelHash(scene, m.Index),
                        boneCount = m.BoneNames.Count,
                        morphCount = m.MorphNames.Count
                    }).ToArray(),
                    accessories = scene.Doc.Accessories.Select(a => new
                    {
                        index = a.Index,
                        name = PmmText.Display(a.Name),
                        sha256 = AccessoryHash(scene, a)
                    }).ToArray(),
                    clips = book.History.Where(s => s.Clip != null)
                        .Select(s => new { digest = s.Clip!.Clip, s.Clip.Source }).ToArray()
                };

            case "diagnose":
                Decode<EmptyArgs>(args);
                locate("diagnose");
                return new
                {
                    revision,
                    scope,
                    tracks = Plan.Diagnose(scene, scope).ToArray(),
                    info = InspectSafe(scene)
                };

            case "observe":
            {
                var req = Decode<ObservationRequest>(args);
                ValidateObservation(req);
                locate("observe");
                return Observation.Read(scene, scope, revision, req);
            }

            case "camera":
            {
                var req = Decode<CameraQuery>(args);
                ValidateCamera(req);
                locate("camera");
                return CameraSafety.Read(scene, scope, revision, req);
            }

            case "seam":
            {
                var req = Decode<SeamRequest>(args);
                ValidateSeam(req);
                locate("seam");
                return CurveSeam.Review(scene, scope, revision, req);
            }

            case "impact":
            {
                var req = Decode<ImpactArgs>(args);
                ValidateEdits(req.Edits);
                ValidateImpact(req.Request);
                locate("patch");
                if (req.Revision != null) Require(req.Revision == revision, "stale revision");
                var (data, changes) = Plan.Apply(scene, scope, req.Edits);
                locate("impact");
                var impact = PatchImpact.Read(scene, scope, data, req.Request);
                var next = book with { History = [.. book.History, new Step(req.Edits, null)] };
                string nextRevision = Hash(Encode(next));
                return new
                {
                    revision,
                    nextRevision,
                    actor = scope.Actor,
                    changes,
                    pmIn = Hash(scene.Bytes),
                    pmOut = Hash(data),
                    impact
                };
            }

            case "snapshot":
            {
                var req = Decode<SnapshotArgs>(args);
                ValidateSnapshot(req);
                locate("snapshot");
                if (req.Revision != null) Require(req.Revision == revision, "stale shot revision");
                int start = req.Start ?? scope.Start;
                int end;
                if (req.End is int explicitEnd)
                {
                    end = explicitEnd;
                }
                else
                {
                    var playbackBase = scene.Doc.Settings.PhysicsSimulationMode != 0 &&
                        req.Audit?.AllowKinematicWithoutPhysics == true
                        ? ShotState.KinematicCopy(scene.Doc)
                        : scene.Doc;
                    using var play = scene.Playback(Observation.ForPlayback(playbackBase), bonesOnly: true);
                    int maxEnd = play.DurationFrames >= int.MaxValue ? int.MaxValue : checked((int)play.DurationFrames + 1);
                    end = Math.Min(scope.End, maxEnd);
                    if (req.Start is null && start >= end)
                        throw new InvalidDataException("shot exceeds playback");
                }
                int prerollStart = req.PrerollStart ?? start;
                var cast = req.Cast ?? scene.Doc.Models
                    .Select(m => new CastMember($"actor{m.Index}", m.Index, ModelProfile.ModelHash(scene, m.Index)))
                    .ToArray();
                var shot = new Shot(
                    req.Revision ?? revision,
                    req.Scene ?? "scene",
                    req.Name ?? "shot",
                    req.Summary ?? "snapshot",
                    start,
                    end,
                    prerollStart,
                    cast,
                    req.Pending ?? [],
                    req.Plants ?? [],
                    req.Audit);
                return ShotSnapshot.Capture(scene, scope, revision, shot).Summary();
            }

            case "pma_classify":
                _ = Decode<EmptyArgs>(args);
                locate("classify");
                return PmaExport.ClassifyTemplate(scene, revision);

            case "video_presets":
            {
                var req = Decode<VideoPresetsMcpArgs>(args);
                Arg(req != null);
                locate("video_presets");
                int duration = VideoExportPresets.ComputePmmDurationFrames(scene.Doc);
                int start = req.StartFrame ?? 0;
                int end = req.EndFrame ?? duration;
                Require(start >= 0 && end >= start && end <= duration, "invalid frame range");
                return VideoExportPresets.BuildCatalog(duration, start, end);
            }

            case "patch_preview":
            {
                var req = Decode<PatchPreviewArgs>(args);
                ValidateEdits(req.Edits);
                locate("patch");
                if (req.Revision != null) Require(req.Revision == revision, "stale revision");
                var (data, changes) = Plan.Apply(scene, scope, req.Edits);
                var next = book with { History = [.. book.History, new Step(req.Edits, null)] };
                string nextRevision = Hash(Encode(next));
                string token = DirectorToken("patch", revision, req.Edits, nextRevision);
                return new
                {
                    revision,
                    nextRevision,
                    actor = scope.Actor,
                    token,
                    confirmed = false,
                    changes,
                    pmIn = Hash(scene.Bytes),
                    pmOut = Hash(data)
                };
            }

            case "retime_preview":
            {
                var req = Decode<RetimePreviewArgs>(args);
                ValidateRetime(req.Request);
                locate("retime");
                var result = Retime.Apply(scene, scope, req.Request, preview: true);
                var updated = book with { History = [.. book.History, new Step(null, req.Request)] };
                string nextRevision = Hash(Encode(updated));
                string? token = result.Allowed ? DirectorToken("retime", revision, req.Request, nextRevision) : null;
                return new
                {
                    revision,
                    nextRevision = result.Allowed ? nextRevision : null,
                    allowed = result.Allowed,
                    token,
                    confirmed = false,
                    pmIn = Hash(scene.Bytes),
                    pmOut = Hash(result.Updated.Bytes),
                    report = result.Report
                };
            }

            case "solve_preview":
            {
                var req = Decode<SolvePreviewArgs>(args);
                ValidateSolve(req.Request);
                locate("solve");
                var outcome = FkSolve.Evaluate(book, scene, scope, revision, req.Request);
                string token = DirectorToken("solve", revision, req.Request, outcome.NextRevision);
                return new
                {
                    revision,
                    nextRevision = outcome.NextRevision,
                    token,
                    confirmed = false,
                    report = outcome.Report
                };
            }

            case "render_frames":
            {
                var req = Decode<RenderFramesMcpArgs>(args);
                var mapped = ValidateAndMapRenderFrames(req, book.AllowMissingDependencies == true);
                locate("render");
                YukioriRender.ValidateFramesRequestOnly(mapped);
                var (_, rendersRoot, targetDir, existedRoot) = PrepareConfinedRenderDir(req.OutputName, locate);

                locate("render");
                bool createdRoot = false;
                try
                {
                    if (!existedRoot)
                    {
                        Directory.CreateDirectory(rendersRoot);
                        createdRoot = true;
                    }
                    var render = YukioriRender.RenderFrames(
                        project,
                        null,
                        mapped,
                        targetDir,
                        selection,
                        cli: null,
                        skipSameFolderCheck: true);
                    return new
                    {
                        revision,
                        outputName = req.OutputName,
                        render
                    };
                }
                catch
                {
                    CleanupEmptyCreatedRoot(createdRoot, rendersRoot);
                    throw;
                }
            }

            case "render_morph_sheet":
            {
                var req = Decode<RenderMorphSheetMcpArgs>(args);
                var mapped = ValidateAndMapRenderMorphSheet(req, book.AllowMissingDependencies == true);
                locate("render");
                MorphSheetRenderer.ValidateRequestOnly(mapped);
                var (projectDir, rendersRoot, targetDir, existedRoot) = PrepareConfinedRenderDir(req.OutputName, locate);

                locate("render");
                bool createdRoot = false;
                try
                {
                    if (!existedRoot)
                    {
                        Directory.CreateDirectory(rendersRoot);
                        createdRoot = true;
                    }
                    var render = MorphSheetRenderer.RenderFromProject(
                        project,
                        mapped,
                        targetDir,
                        selection,
                        skipSameFolderCheck: true);
                    return new
                    {
                        revision,
                        outputName = req.OutputName,
                        outputDir = $"ydl-renders/{req.OutputName}",
                        render = SanitizeMorphSheetRender(render, req.OutputName, targetDir, projectDir)
                    };
                }
                catch
                {
                    CleanupEmptyCreatedRoot(createdRoot, rendersRoot);
                    throw;
                }
            }

            case "patch_apply":
            {
                var req = Decode<PatchApplyArgs>(args);
                ValidateEdits(req.Edits);
                locate("approval");
                string normalized = McpBridge.ApprovalToken(req.Token);
                Require(!saved && !destinationIsPmm, "stale approval");
                locate("patch");
                if (req.Revision != null) Require(req.Revision == revision, "stale revision");
                var (data, changes) = Plan.Apply(scene, scope, req.Edits);
                var next = book with { History = [.. book.History, new Step(req.Edits, null)] };
                string nextRevision = Hash(Encode(next));
                string computedToken = DirectorToken("patch", revision, req.Edits, nextRevision);
                ConfirmAndSave(normalized, computedToken, next, locate);
                return new
                {
                    revision,
                    nextRevision,
                    actor = scope.Actor,
                    token = computedToken,
                    confirmed = true,
                    changes,
                    pmIn = Hash(scene.Bytes),
                    pmOut = Hash(data)
                };
            }

            case "retime_apply":
            {
                var req = Decode<RetimeApplyArgs>(args);
                ValidateRetime(req.Request);
                locate("approval");
                string normalized = McpBridge.ApprovalToken(req.Token);
                Require(!saved && !destinationIsPmm, "stale approval");
                locate("retime");
                var result = Retime.Apply(scene, scope, req.Request, preview: false);
                var updated = book with { History = [.. book.History, new Step(null, req.Request)] };
                string nextRevision = Hash(Encode(updated));
                string computedToken = DirectorToken("retime", revision, req.Request, nextRevision);
                ConfirmAndSave(normalized, computedToken, updated, locate);
                return new
                {
                    revision,
                    nextRevision,
                    allowed = result.Allowed,
                    token = computedToken,
                    confirmed = true,
                    pmIn = Hash(scene.Bytes),
                    pmOut = Hash(result.Updated.Bytes),
                    report = result.Report
                };
            }

            case "solve_apply":
            {
                var req = Decode<SolveApplyArgs>(args);
                ValidateSolve(req.Request);
                locate("approval");
                string normalized = McpBridge.ApprovalToken(req.Token);
                Require(!saved && !destinationIsPmm, "stale approval");
                locate("solve");
                var outcome = FkSolve.Evaluate(book, scene, scope, revision, req.Request);
                string computedToken = DirectorToken("solve", revision, req.Request, outcome.NextRevision);
                ConfirmAndSave(normalized, computedToken, outcome.NextBook, locate);
                return new
                {
                    revision,
                    nextRevision = outcome.NextRevision,
                    token = computedToken,
                    confirmed = true,
                    report = outcome.Report
                };
            }

            case "init_pmm":
            {
                var req = Decode<InitPmmMcpArgs>(args);
                var recipe = ValidateAndMapInitPmm(req);
                locate("approval");
                string normalized = McpBridge.ApprovalToken(req.Token);
                Require(!saved && destinationIsPmm && normalized == approved, "stale approval");
                locate("project");
                Require(Open(project, selection).Revision == revision, "stale project");
                locate("init_pmm");
                if (req.Revision != null) Require(req.Revision == revision, "stale revision");
                locate("destination");
                AssetPathSafety.RejectReparsePoints(destination!);
                Require(!Path.Exists(destination!), "destination exists");
                locate("init_pmm");
                var pmm = InitPmm.BuildAndWrite(
                    recipe,
                    Path.GetDirectoryName(project)!,
                    destination!,
                    emitPmxMapPath: null,
                    restrictActorsToBaseDir: true);
                saved = true;
                return new
                {
                    revision,
                    confirmed = true,
                    pmm
                };
            }

            default:
                throw new InvalidDataException("request rejected");
        }
    }

    static readonly Regex SafeIndependentFkRigRegex = new(
        @"\Arequires independent FK rig \((?:unsupported bone flags|append cycle or feedback|coupled intermediate append|ik coupled(?:: (?:m[0-9]{1,10}/b[0-9]{1,10}|pmx#[0-9]{1,10})(?:, (?:m[0-9]{1,10}/b[0-9]{1,10}|pmx#[0-9]{1,10}))*(?:(?:, | )?\.\.\.)?)?|bone morph coupled|external append dependent: (?:m[0-9]{1,10}/b[0-9]{1,10}|pmx#[0-9]{1,10})(?:, (?:m[0-9]{1,10}/b[0-9]{1,10}|pmx#[0-9]{1,10}))*(?:(?:, | )?\.\.\.)?)\)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    internal static string? TrySanitizeIndependentFkRigError(string message)
    {
        if (message == "requires independent FK rig")
            return "requires independent FK rig";
        if (!message.StartsWith("requires independent FK rig (", StringComparison.Ordinal))
            return null;
        if (message.Length > 512)
            return "requires independent FK rig";
        try
        {
            return SafeIndependentFkRigRegex.IsMatch(message)
                ? message
                : "requires independent FK rig";
        }
        catch (RegexMatchTimeoutException)
        {
            return "requires independent FK rig";
        }
    }

    // Strict compile-time constant allowlist (plus regex-validated safe FK rig diagnostics). Never forward raw ex.Message, evidence, paths or caller input.
    static string Sanitize(string where, Exception ex)
    {
        if (where == "project")
            return ex is InvalidDataException && ex.Message == "stale project"
                ? "stale project"
                : "request rejected";
        if (where == "approval")
            return ex is InvalidDataException ? ex.Message switch
            {
                "invalid approval" => "invalid approval",
                "stale approval" => "stale approval",
                _ => "request rejected"
            } : "request rejected";
        if (where == "destination")
            return ex is InvalidDataException && ex.Message == "destination exists"
                ? "destination already exists"
                : "request rejected";
        if (where == "render")
            return ex is InvalidDataException ? ex.Message switch
            {
                "destination exists" => "destination already exists",
                "unknown rendering style" => "unknown rendering style",
                "CPU renderer cannot simulate physics; set physicsMode to off or use hardware modern-v2" => "CPU renderer cannot simulate physics",
                "unknown YDL_RENDERER" => "unknown renderer mode",
                "frames is mutually exclusive with startFrame/endFrame/count" => "invalid frame selection",
                "provide frames or startFrame/endFrame/count" => "invalid frame selection",
                "invalid frame selection" => "invalid frame selection",
                "invalid frame range" => "invalid frame range",
                "frame range exceeds offline export budget" => "frame range exceeds offline export budget",
                "qualityPreset must be draft, standard, high, master or ask" => "qualityPreset must be draft, standard, high, master or ask",
                "qualityPreset ask cannot be combined with promptOnly false" => "qualityPreset ask cannot be combined with promptOnly false",
                "requested frame exceeds scene duration" => "frame exceeds scene duration",
                "frame range exceeds scene duration" => "frame exceeds scene duration",
                "invalid dimensions" => "invalid arguments",
                "invalid physics mode" => "invalid arguments",
                "preRollFrames requires physicsMode bepu" => "invalid arguments",
                "invalid preRollFrames" => "invalid arguments",
                "invalid antialiasing mode" => "invalid arguments",
                "invalid shadowResolution" => "invalid arguments",
                "invalid model role specification" => "invalid arguments",
                "invalid actor index" => "invalid actor index",
                "actor is required when project scope has multiple actors" => "actor is required when project scope has multiple actors",
                "tileSize must be an even integer in 64..512" => "invalid arguments",
                "maxCols must be in 1..16" => "invalid arguments",
                "maxTilesPerPage must be in 1..128" => "invalid arguments",
                "morphIndices must contain between 1 and 512 indices" => "invalid arguments",
                "morphIndices must be non-negative" => "invalid arguments",
                "morphIndices must be distinct" => "invalid arguments",
                "missing model texture" => "missing model texture",
                "nonlocal texture" => "nonlocal texture",
                "invalid or unreadable texture" => "invalid scene asset",
                "PMX model geometry or material layout is invalid" => "invalid scene asset",
                "PMX skeleton or morph animation binding is invalid" => "invalid scene asset",
                "unknown actor" => "unknown actor",
                string s when s.StartsWith("modern-v2 required:", StringComparison.Ordinal) => "modern-v2 backend unavailable",
                string s when s.StartsWith("unknown actor ", StringComparison.Ordinal) => "unknown actor",
                string s when s.StartsWith("morph index ", StringComparison.Ordinal) && s.EndsWith(" out of range", StringComparison.Ordinal) => "morph index out of range",
                string s when s.StartsWith("morph index ", StringComparison.Ordinal) && s.EndsWith(" not found in catalog", StringComparison.Ordinal) => "invalid morph index",
                _ => "request rejected"
            } : "request rejected";
        if (where == "init_pmm")
            return ex is InvalidDataException ? ex.Message switch
            {
                "stale revision" => "stale revision",
                "destination exists" => "destination already exists",
                "invalid arguments" => "invalid arguments",
                "codepage must be 932 or 936" => "invalid arguments",
                "width must be in 64..4096" => "invalid arguments",
                "height must be in 64..4096" => "invalid arguments",
                "endFrame must be in 0..1000000" => "invalid arguments",
                "physicsMode must be in 0..3" => "invalid arguments",
                "fps must be finite and in (0, 240]" => "invalid arguments",
                "actors must contain 1..255 entries" => "invalid arguments",
                "invalid camera configuration" => "invalid arguments",
                "camera.angleDeg and camera.angleRad are mutually exclusive" => "invalid arguments",
                "camera.distance must be finite" => "invalid arguments",
                "camera.fov must be in 1..120" => "invalid arguments",
                "light.color must be non-negative" => "invalid arguments",
                "gravity.acceleration must be finite" => "invalid arguments",
                "gravity.noise must be non-negative" => "invalid arguments",
                "selfShadow.mode must be in 0..2" => "invalid arguments",
                "selfShadow.distance must be finite" => "invalid arguments",
                string s when s.EndsWith(" path is outside base directory", StringComparison.Ordinal) => "actor outside project directory",
                string s when s.EndsWith(" PMX file not found", StringComparison.Ordinal) => "actor PMX not found",
                string s when s.EndsWith(" unknown initial morph", StringComparison.Ordinal) => "unknown morph",
                string s when s.EndsWith(" ambiguous initial morph name", StringComparison.Ordinal) => "ambiguous morph",
                string s when s.EndsWith(" must be an integer bone index or bone name", StringComparison.Ordinal) => "invalid outside-parent subject",
                string s when s.EndsWith(" bone index out of range", StringComparison.Ordinal) => "bone index out of range",
                string s when s.Contains(".outsideParentSubjects[", StringComparison.Ordinal) && s.EndsWith(" must not be empty", StringComparison.Ordinal) => "invalid outside-parent subject",
                string s when s.EndsWith(" unknown bone", StringComparison.Ordinal) => "unknown bone",
                string s when s.EndsWith(" ambiguous bone name", StringComparison.Ordinal) => "ambiguous bone",
                string s when s.EndsWith(".outsideParentSubjects duplicate subject", StringComparison.Ordinal) => "duplicate outside-parent subject",
                string s when s.EndsWith(".outsideParents slot out of range", StringComparison.Ordinal) => "outside-parent slot out of range",
                string s when s.EndsWith(".outsideParents bone is not an outside-parent subject bone", StringComparison.Ordinal) => "bone is not an outside-parent subject",
                string s when s.EndsWith(".outsideParents duplicate subject bone", StringComparison.Ordinal) => "duplicate outside-parent subject",
                string s when s.EndsWith(".outsideParents target model index out of range", StringComparison.Ordinal) => "invalid outside-parent target",
                string s when s.EndsWith(".outsideParents target bone index out of range", StringComparison.Ordinal) => "invalid outside-parent target",
                _ => "request rejected"
            } : "request rejected";
        if (ex is JsonException)
            return where == "arguments" ? "invalid arguments" : "request rejected";
        if (ex is not (InvalidDataException or SolveFailure))
            return "request rejected";
        return ex.Message switch
        {
            "invalid arguments" => "invalid arguments",
            "invalid edit" => "invalid arguments",
            "stale revision" => "stale revision",
            "empty plan" => "empty plan",
            "duplicate edit" => "duplicate edit",
            "duplicate move" => "duplicate move",
            "integer frame" => "integer frame",
            "crossing or duplicate key" => "crossing or duplicate key",
            "requires existing interior key" => "requires existing interior key",
            "initial key" => "initial key",
            "interpolation outside selection" => "interpolation outside selection",
            "outside selection" => "outside selection",
            "invalid arity" => "invalid arity",
            "invalid angle" => "invalid angle",
            "invalid curve" => "invalid curve",
            "invalid fov" => "invalid fov",
            "invalid perspective" => "invalid perspective",
            "weight range" => "weight range",
            "float32 loss" => "float32 loss",
            "unchanged edit" => "unchanged edit",
            "unsupported action or track type" => "unsupported action or track type",
            "ambiguous half turn" => "ambiguous half turn",
            "ambiguous rotation arc" => "ambiguous rotation arc",
            "timing protection failed" => "timing protection failed",
            "timing surface protection failed" => "timing surface protection failed",
            "no timing changes" => "no timing changes",
            "provide both range endpoints" => "provide both range endpoints",
            "choose one positive speed [numerator, denominator] or length" => "invalid timing speed or length",
            "empty timing protection" => "empty timing protection",
            "invalid protection window" => "invalid protection window",
            "collapsed protection window" => "collapsed protection window",
            "timing protection frame budget exceeded" => "timing protection frame budget exceeded",
            "surface outside selected actor" => "surface outside selected actor",
            "invalid surface window" => "invalid surface window",
            "surface pair budget" => "surface pair budget",
            "surface vertex budget" => "surface vertex budget",
            "stale solve revision" => "stale solve revision",
            "invalid solve window or actor" => "invalid solve window or actor",
            "invalid ramp frames" => "invalid ramp frames",
            "invalid solve budget" => "invalid solve budget",
            "invalid distal chain" => "invalid distal chain",
            "gaze requires a single pivot at its origin" => "gaze requires a single pivot at its origin",
            "missing contact tolerance" => "missing contact tolerance",
            "invalid contact tolerance" => "invalid contact tolerance",
            "invalid contact vector" => "invalid contact vector",
            "targetWorld is only supported in gaze mode" => "targetWorld is only supported in gaze mode",
            "snapToSurface requires a contact mesh target" => "snapToSurface requires a contact mesh target",
            "self-contact target moves with solved chain" => "self-contact target moves with solved chain",
            "singular contact target" => "singular contact target",
            "select a different target actor" => "select a different target actor",
            "unknown target bone" => "unknown target bone",
            "unknown target accessory" => "unknown target accessory",
            "select one contact target" => "select one contact target",
            "degenerate PMX axis" => "degenerate PMX axis",
            "requires normalized single-axis FK keys" => "requires normalized single-axis FK keys",
            "requires normalized single-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)" => "requires normalized single-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)",
            "requires normalized multi-axis FK keys" => "requires normalized multi-axis FK keys",
            "requires normalized multi-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)" => "requires normalized multi-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)",
            "gimbal singularity" => "gimbal singularity",
            "contact error exceeds contact band" => "contact error exceeds contact band",
            "invalid append follower" => "invalid append follower",
            "requires independent FK rig" => "requires independent FK rig",
            "unsupported outside parents or physics" => "unsupported outside parents or physics",
            "solve exceeds playback" => "solve exceeds playback",
            "goal depends on solving actor" => "goal depends on solving actor",
            "missing or degenerate target geometry" => "missing or degenerate target geometry",
            "target not reached" => "target not reached",
            "no FK change" => "no FK change",
            "FK range or continuity budget" => "FK range or continuity budget",
            "protected point regression" => "protected point regression",
            "missing protected geometry" => "missing protected geometry",
            "bake sparse would alter outside curve" => "bake sparse would alter outside curve",
            "manual lock in splice neighborhood" => "manual lock",
            "unknown actor" => "unknown actor",
            "invalid observation tracks" => "invalid observation tracks",
            "invalid observation window" => "invalid observation window",
            "window exceeds playback" => "window exceeds playback",
            "invalid window or margin" => "invalid window or margin",
            "invalid subject or duplicate points" => "invalid subject or duplicate points",
            "invalid landmark" => "invalid landmark",
            "invalid ignored actor" => "invalid ignored actor",
            "step and frames are mutually exclusive" => "step and frames are mutually exclusive",
            "invalid step" => "invalid step",
            "invalid frames" => "invalid frames",
            "invalid verification frame" => "invalid verification frame",
            "invalid orbit" => "invalid orbit",
            "subject hidden" => "subject hidden",
            "stale seam revision" => "stale seam revision",
            "outside seam selection" => "outside seam selection",
            "outside seam window" => "outside seam window",
            "invalid seam goal" => "invalid seam goal",
            "seam segments outside window" => "seam segments outside window",
            "seam sample budget" => "seam sample budget",
            "missing interior seam" => "missing interior seam",
            "impact selection" => "impact selection",
            "impact window exceeds playback" => "impact window exceeds playback",
            "stale shot revision" => "stale shot revision",
            "missing context" => "missing context",
            "invalid shot window" => "invalid shot window",
            "shot exceeds playback" => "shot exceeds playback",
            "incomplete or duplicate cast" => "incomplete or duplicate cast",
            "invalid role" => "invalid role",
            "stale role model" => "stale role model",
            "invalid proxy" => "invalid proxy",
            "invalid eye tracks" => "invalid eye tracks",
            "invalid planting window" => "invalid planting window",
            "undeclared blink" => "undeclared blink",
            "invalid blink candidate" => "invalid blink candidate",
            "declare seam intent" => "declare seam intent",
            "invalid budgets" => "invalid budgets",
            "preview does not simulate physics" => "preview does not simulate physics",
            "conflicting camera cut fields" => "conflicting camera cut fields",
            "invalid camera cuts" => "invalid camera cuts",
            "duplicate camera cut frame" => "duplicate camera cut frame",
            "adjacent camera cuts" => "adjacent camera cuts",
            "invalid rig override bone" => "invalid rig override bone",
            "invalid rig override track" => "invalid rig override bone",
            "invalid anatomy audit request" => "invalid anatomy audit request",
            "invalid anatomy audit window" => "invalid anatomy audit window",
            "invalid pelvisDropRatio" => "invalid pelvisDropRatio",
            "invalid pelvisOffsetRatio" => "invalid pelvisOffsetRatio",
            "invalid spineFlexMaxDeg" => "invalid spineFlexMaxDeg",
            "invalid neckPitchMaxDeg" => "invalid neckPitchMaxDeg",
            "invalid elbowNonHingeMaxDeg" => "invalid elbowNonHingeMaxDeg",
            "invalid kneeNonHingeMaxDeg" => "invalid kneeNonHingeMaxDeg",
            "invalid upperArmRestDeltaMaxDeg" => "invalid upperArmRestDeltaMaxDeg",
            "invalid gimbalFlipMinDeg" => "invalid gimbalFlipMinDeg",
            "invalid floor audit request" => "invalid floor audit request",
            "invalid floor audit window" => "invalid floor audit window",
            "invalid floorY" => "invalid floorY",
            "invalid floorActor" => "invalid floorActor",
            "invalid floor actor" => "invalid floor actor",
            "invalid penetrationThreshold" => "invalid penetrationThreshold",
            "invalid floatThreshold" => "invalid floatThreshold",
            "invalid minFloatFrames" => "invalid minFloatFrames",
            "invalid slideThreshold" => "invalid slideThreshold",
            "nonfinite surface vertex" => "nonfinite surface vertex",
            "invalid selfCollision audit request" => "invalid selfCollision audit request",
            "invalid selfCollision audit window" => "invalid selfCollision audit window",
            "invalid penetrationDepth" => "invalid penetrationDepth",
            "invalid maxTriangles" => "invalid maxTriangles",
            "invalid targetProps" => "invalid targetProps",
            "invalid target prop actor" => "invalid target prop actor",
            "selfCollision triangle budget" => "selfCollision triangle budget",
            "invalid physics audit request" => "invalid physics audit request",
            "invalid physics audit arguments" => "invalid physics audit arguments",
            "invalid physics audit window" => "invalid physics audit window",
            "invalid physics preRollFrames" => "invalid physics preRollFrames",
            "invalid physics step" => "invalid physics step",
            "invalid physics floorY" => "invalid physics floorY",
            "invalid physics maxVertexSpeed" => "invalid physics maxVertexSpeed",
            "invalid physics maxStretchRatio" => "invalid physics maxStretchRatio",
            "invalid physics floorPenetrationDepth" => "invalid physics floorPenetrationDepth",
            "invalid physics bodyPenetrationDepth" => "invalid physics bodyPenetrationDepth",
            "invalid fluidity audit request" => "invalid fluidity audit request",
            "invalid fluidity audit scene" => "invalid fluidity audit scene",
            "invalid fluidity audit scope" => "invalid fluidity audit scope",
            "invalid fluidity audit window" => "invalid fluidity audit window",
            "stutterSlopeThreshold must be finite and in (0, 10)" => "stutterSlopeThreshold must be finite and in (0, 10)",
            "stutterWarningRatio must be finite and in (0, 1]" => "stutterWarningRatio must be finite and in (0, 1]",
            "deadFreezeFrames must be >= 2" => "deadFreezeFrames must be >= 2",
            "maxBlinkFrames must be >= 1" => "maxBlinkFrames must be >= 1",
            "eyeLeadWindowFrames must be >= 1" => "eyeLeadWindowFrames must be >= 1",
            "simultaneousLandingMinTracks must be >= 2" => "simultaneousLandingMinTracks must be >= 2",
            "invalid camera craft request" => "invalid camera craft request",
            "invalid camera craft viewport" => "invalid camera craft viewport",
            "invalid camera craft minShotFrames" => "invalid camera craft minShotFrames",
            "invalid camera craft maxCutsPer1000Frames" => "invalid camera craft maxCutsPer1000Frames",
            "invalid camera craft minOutOfFrameFrames" => "invalid camera craft minOutOfFrameFrames",
            "invalid camera craft microZoomMaxDelta" => "invalid camera craft microZoomMaxDelta",
            "invalid camera craft microJitterMaxDeg" => "invalid camera craft microJitterMaxDeg",
            "invalid camera craft maxContinuousOrbitDeg" => "invalid camera craft maxContinuousOrbitDeg",
            "invalid camera craft parentedManualKeyWarning" => "invalid camera craft parentedManualKeyWarning",
            "invalid frame range" => "invalid frame range",
            "frame range exceeds offline export budget" => "frame range exceeds offline export budget",
            "qualityPreset must be draft, standard, high, master or ask" => "qualityPreset must be draft, standard, high, master or ask",
            "qualityPreset ask cannot be combined with promptOnly false" => "qualityPreset ask cannot be combined with promptOnly false",
            string s when s.StartsWith("invalid rig override track id ", StringComparison.Ordinal) => "invalid rig override bone",
            string s when s.StartsWith("invalid anatomy ", StringComparison.Ordinal) => "invalid arguments",
            string s when s.StartsWith("manual lock ", StringComparison.Ordinal) => "manual lock",
            string s when s.StartsWith("outside selection ", StringComparison.Ordinal) => "outside selection",
            string s when s.StartsWith("ambiguous half turn ", StringComparison.Ordinal) => "ambiguous half turn",
            string s when s.StartsWith("nonorthogonal PMX axes ", StringComparison.Ordinal) => "nonorthogonal PMX axes",
            string s when TrySanitizeIndependentFkRigError(s) is string fkMsg => fkMsg,
            _ => "request rejected"
        };
    }

    public object Call(string name, JsonElement args, bool structured)
    {
        string where = "arguments";
        object Result(bool isError, object body)
        {
            var content = new[] { new { type = "text", text = JsonSerializer.Serialize(body, McpServer.Wire) } };
            return structured ? new { isError, content, structuredContent = body } : new { isError, content };
        }
        try
        {
            var data = Execute(name, args, s => where = s);
            return Result(false, data);
        }
        catch (Exception ex)
        {
            return Result(true, new { where, message = Sanitize(where, ex) });
        }
    }
}
