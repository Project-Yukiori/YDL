using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Mda.StylePlugin.Endfield;
using Mda.StylePlugin.StarRail;
using Mda.StylePlugin.WutheringWaves;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics.Runtime;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Yukiori.ViewOutput.FFmpeg;
using static Template;
using static Workspace;

internal sealed record RenderFramesRequest(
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
    Dictionary<string, string>? ModelStyles = null,
    Dictionary<string, string>? Roles = null,
    Dictionary<string, string>? ModelHeaders = null,
    bool? IndoorLights = null,
    bool? AllowMissingDependencies = null,
    bool? ContactSheet = null);

internal sealed record RenderVideoRequest(
    int? StartFrame = null,
    int? EndFrame = null,
    string? QualityPreset = null,
    bool? PromptOnly = null,
    int? Fps = null,
    int? Width = null,
    int? Height = null,
    string? FfmpegPath = null,
    string? FfprobePath = null,
    string? Encoder = null,
    int? Quality = null,
    string? Speed = null,
    int? Threads = null,
    string? Antialiasing = null,
    int? ShadowResolution = null,
    string? PhysicsMode = null,
    int? PreRollFrames = null,
    string? Style = null,
    Dictionary<string, string>? ModelStyles = null,
    Dictionary<string, string>? Roles = null,
    Dictionary<string, string>? ModelHeaders = null,
    bool? IndoorLights = null,
    bool? AllowMissingDependencies = null,
    string? ContactSheetPath = null,
    int[]? ContactSheetFrames = null,
    int? ContactSheetCount = null);

internal static class YukioriRender
{
    private static readonly HashSet<string> BuiltInStyles = new(StringComparer.Ordinal)
    {
        "mmd",
        "star-rail",
        "wuthering-waves",
        "endfield",
    };

    internal static D3D12ViewStyleCatalog CreateStyleCatalog() => new([
        StarRailStyleDefinition.Instance,
        new WutheringWavesStyleDefinition(),
        new EndfieldStyleDefinition(),
    ]);

    public static object RunFrames(string[] args, ExternalPmx? selection, CliReport? cli = null)
    {
        var (inputPath, pmmCodePage, requestArgIndex, outputArgIndex) = ParseCliArgs(
            args,
            "expected render-frames <project.pma|project.ydlp> <request.json> <new-out-dir> | render-frames <input.pmm> <page> <request.json> <new-out-dir>",
            cli);

        var req = LoadRequestJson<RenderFramesRequest>(args[requestArgIndex], requestArgIndex, "empty render-frames request", cli);
        return RenderFramesCore(
            inputPath,
            pmmCodePage,
            req,
            args[outputArgIndex],
            selection,
            cli,
            requestArgIndex,
            outputArgIndex,
            skipSameFolderCheck: false);
    }

    internal static object RenderFrames(
        string inputPath,
        int? pmmCodePage,
        RenderFramesRequest req,
        string outDir,
        ExternalPmx? selection,
        CliReport? cli = null,
        bool skipSameFolderCheck = false)
    {
        return RenderFramesCore(
            inputPath,
            pmmCodePage,
            req,
            outDir,
            selection,
            cli,
            requestArgIndex: null,
            outputArgIndex: null,
            skipSameFolderCheck: skipSameFolderCheck);
    }

    internal static void ValidateFramesRequestOnly(RenderFramesRequest req)
    {
        _ = ParseFramesOptions(req);
    }

    public static object RunVideo(string[] args, ExternalPmx? selection, CliReport? cli = null)
    {
        var (inputPath, pmmCodePage, requestArgIndex, outputArgIndex) = ParseCliArgs(
            args,
            "expected render-video <project.pma|project.ydlp> <request.json> <new.mp4|.avi> | render-video <input.pmm> <page> <request.json> <new.mp4|.avi>",
            cli);

        var req = LoadRequestJson<RenderVideoRequest>(args[requestArgIndex], requestArgIndex, "empty render-video request", cli);
        return RenderVideoCore(
            inputPath,
            pmmCodePage,
            req,
            args[outputArgIndex],
            selection,
            cli,
            requestArgIndex,
            outputArgIndex);
    }

    public static object RunVideoPresets(string[] args, ExternalPmx? selection, CliReport? cli = null)
    {
        const string usage = "expected video-presets | video-presets <project.pma|project.ydlp> | video-presets <input.pmm> <page>";

        if (args.Length == 1)
        {
            cli?.At("arguments", 0);
            Require(selection == null, "external PMX bindings require a project input");
            return VideoExportPresets.BuildCatalog();
        }

        if (args.Length > 3)
        {
            cli?.At("arguments", 3);
            throw new ArgumentException(usage);
        }

        string input = args[1];
        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(input, allowParentTraversal: true, out _), "invalid input path");

        bool isPma = input.EndsWith(".pma", StringComparison.OrdinalIgnoreCase);
        bool isYdlp = input.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = input.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);

        if (isPma || isYdlp)
        {
            if (args.Length != 2)
            {
                cli?.At("arguments", 2);
                throw new ArgumentException(usage);
            }
            if (isPma)
                Require(selection == null, "external PMX bindings cannot be used with .pma input");

            int duration = ResolveSceneDurationFrames(input, pmmCodePage: null, isPma, isYdlp, isPmm: false, selection, cli);
            return VideoExportPresets.BuildCatalog(duration, 0, duration);
        }

        if (isPmm)
        {
            if (args.Length != 3)
            {
                cli?.At("arguments", 2);
                throw new ArgumentException(usage);
            }
            cli?.At("arguments", 2);
            Require(int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int page) && page is 932 or 936,
                "expected 932 or 936");

            int duration = ResolveSceneDurationFrames(input, pmmCodePage: page, isPma: false, isYdlp: false, isPmm: true, selection, cli);
            return VideoExportPresets.BuildCatalog(duration, 0, duration);
        }

        cli?.At("arguments", 1);
        throw new ArgumentException("expected .pma, .ydlp or .pmm input");
    }

    private static (string InputPath, int? PmmCodePage, int RequestArgIndex, int OutputArgIndex) ParseCliArgs(
        string[] args, string usage, CliReport? cli)
    {
        if (args.Length < 4)
        {
            cli?.At("arguments", args.Length);
            throw new ArgumentException(usage);
        }

        string input = args[1];
        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(input, allowParentTraversal: true, out _), "invalid input path");

        bool isPma = input.EndsWith(".pma", StringComparison.OrdinalIgnoreCase);
        bool isYdlp = input.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = input.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);

        if (isPma || isYdlp)
        {
            if (args.Length != 4)
            {
                cli?.At("arguments", 4);
                throw new ArgumentException(usage);
            }
            return (input, null, 2, 3);
        }

        if (isPmm)
        {
            if (args.Length != 5)
            {
                cli?.At("arguments", args.Length < 5 ? args.Length : 5);
                throw new ArgumentException(usage);
            }
            cli?.At("arguments", 2);
            Require(int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int page) && page is 932 or 936,
                "expected 932 or 936");
            return (input, page, 3, 4);
        }

        cli?.At("arguments", 1);
        throw new ArgumentException("expected .pma, .ydlp or .pmm input");
    }

    internal static T LoadRequestJson<T>(string path, int argIndex, string emptyMessage, CliReport? cli)
    {
        cli?.At("arguments", argIndex);
        Require(AssetPathSafety.TryValidatePath(path, allowParentTraversal: true, out _), "invalid request path");
        string fullPath = GetFullPathSafe(path, "invalid request path");
        RejectReparsePointsSafe(fullPath);
        Require(File.Exists(fullPath), "request file not found");
        Require(new FileInfo(fullPath).Length <= Package.MetadataLimit, "request exceeds 4 MiB");

        cli?.At("request", argIndex, jsonInput: true);
        var req = Load<T>(fullPath, emptyMessage);
        cli?.At("request", argIndex);
        return req;
    }

    private sealed record ParsedFramesOptions(
        int[]? ExplicitFrames,
        int? StartFrame,
        int? EndFrame,
        int? Count,
        int Width,
        int Height,
        string PhysicsMode,
        int PreRollFrames,
        string Antialiasing,
        int ShadowResolution,
        string? Style,
        Dictionary<int, string> ModelStyles,
        Dictionary<int, string> RolesRaw,
        Dictionary<int, ModelPurpose> Roles,
        Dictionary<int, string> ModelHeaders,
        bool IndoorLights,
        bool? AllowMissingDependencies,
        bool ContactSheet);

    private static ParsedFramesOptions ParseFramesOptions(RenderFramesRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);

        int[]? explicitFrames = null;
        if (req.Frames != null)
        {
            Require(req.StartFrame == null && req.EndFrame == null && req.Count == null,
                "frames is mutually exclusive with startFrame/endFrame/count");
            Require(req.Frames.Length is >= 1 and <= 64, "invalid frame selection");
            foreach (int f in req.Frames)
                Require(f >= 0, "invalid frame selection");
            explicitFrames = req.Frames.Distinct().OrderBy(f => f).ToArray();
        }
        else
        {
            Require(req.StartFrame != null || req.EndFrame != null || req.Count != null,
                "provide frames or startFrame/endFrame/count");
            if (req.StartFrame is int sf) Require(sf >= 0, "invalid frame selection");
            if (req.EndFrame is int ef) Require(ef >= 0, "invalid frame selection");
            if (req.StartFrame is int sf2 && req.EndFrame is int ef2) Require(sf2 <= ef2, "invalid frame selection");
            if (req.Count is int c) Require(c is >= 1 and <= 64, "invalid frame selection");
        }

        int width = req.Width ?? 1280;
        int height = req.Height ?? 720;
        Require(width is >= 64 and <= 3840 && (width & 1) == 0 && height is >= 64 and <= 3840 && (height & 1) == 0,
            "invalid dimensions");

        string physicsMode = req.PhysicsMode ?? "bepu";
        Require(physicsMode is "bepu" or "off", "invalid physics mode");

        int preRollFrames = req.PreRollFrames ?? 0;
        Require(preRollFrames is >= 0 and <= 300, "invalid preRollFrames");
        Require(!(preRollFrames > 0 && physicsMode == "off"), "preRollFrames requires physicsMode bepu");

        string antialiasing = req.Antialiasing ?? "smaa";
        Require(antialiasing is "smaa" or "msaa4x" or "taa" or "fxaa" or "off", "invalid antialiasing mode");

        int shadowResolution = req.ShadowResolution ?? 2048;
        Require(shadowResolution is 0 or 1024 or 2048 or 4096, "invalid shadowResolution");

        if (req.Style != null)
            ValidateBuiltInStyle(req.Style);

        var modelStyles = ParseActorStyleMap(req.ModelStyles);
        var (rolesRaw, roles) = ParseActorRoleMap(req.Roles);
        var modelHeaders = ParseActorHeaderMap(req.ModelHeaders);

        return new ParsedFramesOptions(
            explicitFrames,
            req.StartFrame,
            req.EndFrame,
            req.Count,
            width,
            height,
            physicsMode,
            preRollFrames,
            antialiasing,
            shadowResolution,
            req.Style,
            modelStyles,
            rolesRaw,
            roles,
            modelHeaders,
            req.IndoorLights ?? false,
            req.AllowMissingDependencies,
            req.ContactSheet ?? false);
    }

    private static object RenderFramesCore(
        string inputPath,
        int? pmmCodePage,
        RenderFramesRequest req,
        string outDir,
        ExternalPmx? selection,
        CliReport? cli,
        int? requestArgIndex,
        int? outputArgIndex,
        bool skipSameFolderCheck)
    {
        var sw = Stopwatch.StartNew();

        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(inputPath, allowParentTraversal: true, out _), "invalid input path");
        bool isPma = inputPath.EndsWith(".pma", StringComparison.OrdinalIgnoreCase);
        bool isYdlp = inputPath.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = inputPath.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);
        Require(isPma || isYdlp || isPmm, "expected .pma, .ydlp or .pmm input");
        if (isPma)
        {
            Require(selection == null, "external PMX bindings cannot be used with .pma input");
            Require(pmmCodePage == null, "pmmCodePage must be null for .pma input");
        }

        cli?.At("request", requestArgIndex);
        var opts = ParseFramesOptions(req);
        if (isPma)
            Require(opts.ModelHeaders.Count == 0, "modelHeaders cannot be used with .pma input");

        // Validate output directory early before loading heavy assets or GPU.
        cli?.At("save", outputArgIndex);
        Require(AssetPathSafety.TryValidatePath(outDir, allowParentTraversal: false, out _), "invalid output directory");
        string fullOut = Path.TrimEndingDirectorySeparator(GetFullPathSafe(outDir, "invalid output directory"));
        string? parentDir = Path.GetDirectoryName(fullOut);
        Require(!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir), "output parent directory does not exist");
        RejectReparsePointsSafe(parentDir!);
        RejectReparsePointsSafe(fullOut);
        Require(!Path.Exists(fullOut), "destination exists");
        if (selection != null && !skipSameFolderCheck)
        {
            string inputDir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(GetFullPathSafe(inputPath, "invalid input path"))!);
            Require(AssetPathSafety.PathComparer.Equals(Path.TrimEndingDirectorySeparator(parentDir!), inputDir),
                "save render in template directory");
        }

        cli?.At("render");
        string rendererMode = Environment.GetEnvironmentVariable("YDL_RENDERER") ?? "auto";
        Require(rendererMode is "auto" or "modern-v2" or "cpu", "unknown YDL_RENDERER");
        bool isCpu = rendererMode == "cpu";
        if (isCpu && opts.PhysicsMode != "off")
            throw new InvalidDataException("CPU renderer cannot simulate physics; set physicsMode to off or use hardware modern-v2");

        string workTemp = Path.Combine(Path.GetTempPath(), "ydl-render-" + Guid.NewGuid().ToString("N"));
        string? stageDir = null;

        try
        {
            Directory.CreateDirectory(workTemp);
            cli?.At("open", 1);
            using var prepared = PrepareAndLoadProject(
                inputPath,
                pmmCodePage,
                isPma,
                selection,
                workTemp,
                useBepuPhysics: !isCpu && opts.PhysicsMode == "bepu",
                opts.Style,
                opts.ModelStyles,
                opts.RolesRaw,
                opts.Roles,
                opts.ModelHeaders,
                opts.IndoorLights,
                opts.AllowMissingDependencies);

            var session = prepared.Loaded.Session;
            int sceneDur = checked((int)Math.Min(session.DurationFrames, int.MaxValue));
            cli?.At("request", requestArgIndex);
            int[] resolvedFrames = ResolveTargetFrames(opts, session.DurationFrames);
            string effectiveStyle = session.RenderingStyles.DefaultStyle.StableId;

            cli?.At("render");
            if (isCpu)
            {
                stageDir = Path.Combine(parentDir!, ".ydl-stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);

                var frameOutputs = new List<object>(resolvedFrames.Length);
                var tiles = opts.ContactSheet
                    ? new List<(int Frame, double Seconds, int Width, int Height, byte[] Rgba)>(resolvedFrames.Length)
                    : null;

                foreach (int f in resolvedFrames)
                {
                    session.Seek((uint)f);
                    var snapshot = session.CaptureRenderSnapshot();
                    SceneCamera camera = ResolveFallbackCamera(snapshot);
                    byte[] rgba = Raster.DrawRgba(snapshot.Scene, camera, opts.Width, opts.Height, 1);

                    string fileName = $"frame-{f:D8}.png";
                    string framePath = Path.Combine(stageDir, fileName);
                    Raster.SaveRgbaPngAtomic(framePath, opts.Width, opts.Height, rgba);
                    var (sha256, sizeBytes) = HashAndSize(framePath);
                    double seconds = Math.Round(f / 30.0, 4);
                    frameOutputs.Add(new { frame = f, seconds, file = fileName, sha256, sizeBytes });
                    tiles?.Add((f, f / 30.0, opts.Width, opts.Height, rgba));
                }

                object? contactSheetSummary = WriteContactSheetIfRequested(tiles, stageDir);

                cli?.At("save", outputArgIndex);
                PublishDirectoryAtomic(stageDir, parentDir!, fullOut);
                stageDir = null;

                return new
                {
                    backend = "cpu",
                    adapter = (string?)null,
                    modernV2 = false,
                    physicsBackend = "off",
                    style = effectiveStyle,
                    width = opts.Width,
                    height = opts.Height,
                    indoorLightsAdded = prepared.IndoorLightsAdded,
                    sceneDrawCalls = 0,
                    elapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 3),
                    frames = frameOutputs,
                    contactSheet = contactSheetSummary,
                    videoExportPrompt = VideoExportPresets.BuildUserPrompt(sceneDur, 0, sceneDur)
                };
            }
            else
            {
                bool hasPaletteReceiver = HasPaletteReceiver(session);
                var boneIndicesByObject = BuildBoneIndicesByObject(session);
                var quality = BuildQuality(opts.Antialiasing, opts.ShadowResolution, hasPaletteReceiver);
                var renderReq = new ViewRenderRequest(opts.Width, opts.Height, quality);

                using var rendererHolder = CreateHardwareRenderer(renderReq, boneIndicesByObject);
                var renderer = rendererHolder.Renderer;
                string adapterName = renderer.AdapterName;

                renderer.Capabilities.Validate(renderReq, capture: true);
                var sceneInputRequests = ViewSceneInputRequests.Capture(renderer);
                PreflightRenderer(renderer, session, opts.Width, opts.Height, sceneInputRequests);

                stageDir = Path.Combine(parentDir!, ".ydl-stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);

                var frameOutputs = new List<object>(resolvedFrames.Length);
                var tiles = opts.ContactSheet
                    ? new List<(int Frame, double Seconds, int Width, int Height, byte[] Rgba)>(resolvedFrames.Length)
                    : null;
                int lastDrawCalls = 0;

                void SaveCapturedFrame(int f, FrameBufferLease lease)
                {
                    if (renderer.ModernV2Statistics is not { Active: true, FallbackReason: null } stats)
                        throw new BackendUnavailable("Modern V2 inactive or pipeline fallback");
                    lastDrawCalls = stats.SceneDrawCalls;

                    byte[] rgba = CopyTightRgba(lease, opts.Width, opts.Height);
                    string fileName = $"frame-{f:D8}.png";
                    string framePath = Path.Combine(stageDir!, fileName);
                    Raster.SaveRgbaPngAtomic(framePath, opts.Width, opts.Height, rgba);
                    var (sha256, sizeBytes) = HashAndSize(framePath);
                    double seconds = Math.Round(f / 30.0, 4);
                    frameOutputs.Add(new { frame = f, seconds, file = fileName, sha256, sizeBytes });
                    tiles?.Add((f, f / 30.0, opts.Width, opts.Height, rgba));
                }

                if (opts.PhysicsMode == "bepu" && opts.PreRollFrames > 0)
                {
                    foreach (int f in resolvedFrames)
                    {
                        uint effectivePreRoll = (uint)Math.Min(opts.PreRollFrames, f);
                        var plan = new OfflineFramePlan(
                            opts.Width,
                            opts.Height,
                            new OfflineFrameRate(30),
                            (uint)f,
                            (uint)f,
                            effectivePreRoll,
                            includeEndFrame: true);

                        OfflineFrameRunner.RunProjectAsync(
                            session,
                            plan,
                            async (offlineFrame, token) =>
                            {
                                using var lease = await CaptureCheckedAsync(renderer, offlineFrame, token).ConfigureAwait(false);
                                SaveCapturedFrame(f, lease);
                            },
                            sceneInputRequests: sceneInputRequests,
                            overlapCapture: false).GetAwaiter().GetResult();
                    }
                }
                else if (opts.PhysicsMode == "bepu")
                {
                    session.Seek(0);
                    long currentTick = 0;
                    foreach (int f in resolvedFrames)
                    {
                        long targetTick = (long)f * 4;
                        while (currentTick < targetTick)
                        {
                            session.Advance(1.0 / OfflineFramePlan.SimulationTicksPerSecond);
                            currentTick++;
                        }
                        var snapshot = session.CaptureRenderSnapshot(sceneInputRequests);
                        var offlineFrame = BuildOfflineFrame(snapshot, f, f, opts.Width, opts.Height);
                        using var lease = CaptureCheckedAsync(renderer, offlineFrame, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                        SaveCapturedFrame(f, lease);
                    }
                }
                else
                {
                    foreach (int f in resolvedFrames)
                    {
                        session.Seek((uint)f);
                        var snapshot = session.CaptureRenderSnapshot(sceneInputRequests);
                        var offlineFrame = BuildOfflineFrame(snapshot, f, f, opts.Width, opts.Height);
                        using var lease = CaptureCheckedAsync(renderer, offlineFrame, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                        SaveCapturedFrame(f, lease);
                    }
                }

                object? contactSheetSummary = WriteContactSheetIfRequested(tiles, stageDir);

                cli?.At("save", outputArgIndex);
                PublishDirectoryAtomic(stageDir, parentDir!, fullOut);
                stageDir = null;

                return new
                {
                    backend = "d3d12",
                    adapter = adapterName,
                    modernV2 = true,
                    physicsBackend = opts.PhysicsMode == "bepu" ? "BepuMmd" : "off",
                    style = effectiveStyle,
                    width = opts.Width,
                    height = opts.Height,
                    indoorLightsAdded = prepared.IndoorLightsAdded,
                    sceneDrawCalls = lastDrawCalls,
                    elapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 3),
                    frames = frameOutputs,
                    contactSheet = contactSheetSummary,
                    videoExportPrompt = VideoExportPresets.BuildUserPrompt(sceneDur, 0, sceneDur)
                };
            }
        }
        catch (BackendUnavailable ex)
        {
            throw new InvalidDataException("modern-v2 required: " + ex.Message);
        }
        finally
        {
            if (stageDir != null) TryDeleteDirectory(stageDir);
            TryDeleteDirectory(workTemp);
        }
    }

    private static object RenderVideoCore(
        string inputPath,
        int? pmmCodePage,
        RenderVideoRequest req,
        string outputVideoPath,
        ExternalPmx? selection,
        CliReport? cli,
        int requestArgIndex,
        int outputArgIndex)
    {
        var sw = Stopwatch.StartNew();

        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(inputPath, allowParentTraversal: true, out _), "invalid input path");
        bool isPma = inputPath.EndsWith(".pma", StringComparison.OrdinalIgnoreCase);
        bool isYdlp = inputPath.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = inputPath.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);
        Require(isPma || isYdlp || isPmm, "expected .pma, .ydlp or .pmm input");
        if (isPma)
        {
            Require(selection == null, "external PMX bindings cannot be used with .pma input");
            Require(pmmCodePage == null, "pmmCodePage must be null for .pma input");
        }
        if (isPmm)
            Require(pmmCodePage is 932 or 936, "expected 932 or 936");

        // Validate request fields before touching filesystem or GPU.
        cli?.At("request", requestArgIndex);
        var resolved = VideoExportPresets.Resolve(req);

        int startFrame = req.StartFrame ?? 0;
        Require(startFrame >= 0, "startFrame must be non-negative");
        if (req.EndFrame is int explicitEnd)
            Require(explicitEnd >= startFrame, "endFrame must be >= startFrame");

        int fps = resolved.Fps;
        Require(fps is >= 1 and <= 120, "fps must be in 1..120");

        int width = resolved.Width;
        int height = resolved.Height;
        Require(width is >= 64 and <= 3840 && (width & 1) == 0 && height is >= 64 and <= 3840 && (height & 1) == 0,
            "invalid dimensions");

        string encoderName = resolved.Encoder;
        (VideoEncoder videoEncoder, string expectedExt) = encoderName switch
        {
            "h264" => (VideoEncoder.H264Software, ".mp4"),
            "hevc" => (VideoEncoder.HevcSoftware, ".mp4"),
            "raw" => (VideoEncoder.RawVideo, ".avi"),
            _ => throw new InvalidDataException("encoder must be h264, hevc or raw")
        };

        int qualityVal = resolved.Quality;
        Require(qualityVal is >= 0 and <= 51, "quality must be in 0..51");

        string speedName = resolved.Speed;
        VideoSpeed videoSpeed = speedName switch
        {
            "fast" => VideoSpeed.Fast,
            "balanced" => VideoSpeed.Balanced,
            "slow" => VideoSpeed.Slow,
            _ => throw new InvalidDataException("speed must be fast, balanced or slow")
        };

        int threads = req.Threads ?? 8;
        Require(threads is >= 1 and <= 64, "threads must be in 1..64");

        string antialiasing = resolved.Antialiasing;
        Require(antialiasing is "smaa" or "msaa4x" or "taa" or "fxaa" or "off", "invalid antialiasing mode");

        int shadowResolution = resolved.ShadowResolution;
        Require(shadowResolution is 0 or 1024 or 2048 or 4096, "invalid shadowResolution");

        string physicsMode = req.PhysicsMode ?? "bepu";
        Require(physicsMode is "bepu" or "off", "invalid physics mode");

        int preRollFrames = req.PreRollFrames ?? 0;
        Require(preRollFrames is >= 0 and <= 300, "invalid preRollFrames");
        Require(!(preRollFrames > 0 && physicsMode == "off"), "preRollFrames requires physicsMode bepu");

        if (req.Style != null)
            ValidateBuiltInStyle(req.Style);
        var modelStyles = ParseActorStyleMap(req.ModelStyles);
        var (rolesRaw, roles) = ParseActorRoleMap(req.Roles);
        var modelHeaders = ParseActorHeaderMap(req.ModelHeaders);
        if (isPma)
            Require(modelHeaders.Count == 0, "modelHeaders cannot be used with .pma input");

        if (req.ContactSheetFrames != null && req.ContactSheetCount != null)
            throw new InvalidDataException("contactSheetFrames and contactSheetCount are mutually exclusive");
        if (req.ContactSheetPath == null && (req.ContactSheetFrames != null || req.ContactSheetCount != null))
            throw new InvalidDataException("contactSheetFrames and contactSheetCount require contactSheetPath");
        if (req.ContactSheetFrames != null)
        {
            Require(req.ContactSheetFrames.Length is >= 1 and <= 64, "invalid contactSheetFrames");
            foreach (int f in req.ContactSheetFrames)
                Require(f >= startFrame, "contactSheetFrames out of range");
        }
        int contactSheetCount = req.ContactSheetCount ?? 16;
        Require(contactSheetCount is >= 1 and <= 64, "contactSheetCount must be in 1..64");

        string? fullContactSheet = null;
        string? sheetDir = null;
        if (req.ContactSheetPath != null)
        {
            Require(AssetPathSafety.TryValidatePath(req.ContactSheetPath, allowParentTraversal: false, out _)
                && Path.GetExtension(req.ContactSheetPath).Equals(".png", StringComparison.OrdinalIgnoreCase),
                "contactSheetPath must be a .png file");
            fullContactSheet = GetFullPathSafe(req.ContactSheetPath, "invalid contactSheetPath");
            sheetDir = Path.GetDirectoryName(fullContactSheet)!;
        }

        bool promptOnly = resolved.IsAskMode || req.PromptOnly == true;
        if (promptOnly)
        {
            cli?.At("save", outputArgIndex);
            Require(AssetPathSafety.TryValidatePath(outputVideoPath, allowParentTraversal: false, out _),
                "invalid output path");
            string outExt = Path.GetExtension(outputVideoPath);
            if (resolved.IsAskMode && req.Encoder == null)
            {
                Require(outExt.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                    || outExt.Equals(".avi", StringComparison.OrdinalIgnoreCase),
                    "output must be a .mp4 or .avi file");
            }
            else
            {
                Require(outExt.Equals(expectedExt, StringComparison.OrdinalIgnoreCase),
                    $"output must be a {expectedExt} file for encoder {encoderName}");
            }
            string promptFullOut = GetFullPathSafe(outputVideoPath, "invalid output path");
            RejectReparsePointsSafe(promptFullOut);
            if (selection != null)
                SameFolderSafe(inputPath, promptFullOut, (resolved.IsAskMode && req.Encoder == null) ? outExt.ToLowerInvariant() : expectedExt);
            if (fullContactSheet != null)
            {
                Require(!AssetPathSafety.PathComparer.Equals(promptFullOut, fullContactSheet),
                    "contactSheetPath must differ from video output path");
                RejectReparsePointsSafe(fullContactSheet);
                if (selection != null)
                    SameFolderSafe(inputPath, fullContactSheet, ".png");
            }

            int sceneDurationFrames = ResolveSceneDurationFrames(inputPath, pmmCodePage, isPma, isYdlp, isPmm, selection, cli);
            cli?.At("request", requestArgIndex);
            int effectiveEnd = req.EndFrame ?? sceneDurationFrames;
            Require(effectiveEnd >= startFrame && effectiveEnd <= sceneDurationFrames,
                "frame range exceeds scene duration");
            if (req.ContactSheetFrames != null)
            {
                foreach (int f in req.ContactSheetFrames)
                    Require(f >= startFrame && f <= effectiveEnd, "contactSheetFrames out of range");
            }

            return new RenderVideoPromptOnlyResult(
                Exported: false,
                ActionRequired: "ask_user",
                RequestedPreset: resolved.IsAskMode ? "ask" : resolved.PresetId,
                StartFrame: startFrame,
                EndFrame: effectiveEnd,
                SceneDurationFrames: sceneDurationFrames,
                Presets: VideoExportPresets.BuildPresetSpecs(startFrame, effectiveEnd),
                UserPrompt: VideoExportPresets.BuildUserPrompt(sceneDurationFrames, startFrame, effectiveEnd));
        }

        // Validate output video path & optional contact sheet destination early (stage = "save").
        cli?.At("save", outputArgIndex);
        Require(AssetPathSafety.TryValidatePath(outputVideoPath, allowParentTraversal: false, out _)
            && Path.GetExtension(outputVideoPath).Equals(expectedExt, StringComparison.OrdinalIgnoreCase),
            $"output must be a {expectedExt} file for encoder {encoderName}");
        string fullOut = GetFullPathSafe(outputVideoPath, "invalid output path");
        string destDir = Path.GetDirectoryName(fullOut)!;
        Require(Directory.Exists(destDir), "output directory does not exist");
        RejectReparsePointsSafe(destDir);
        RejectReparsePointsSafe(fullOut);
        Require(!Path.Exists(fullOut), "destination exists");
        if (selection != null)
            SameFolderSafe(inputPath, fullOut, expectedExt);

        if (fullContactSheet != null)
        {
            Require(!AssetPathSafety.PathComparer.Equals(fullOut, fullContactSheet),
                "contactSheetPath must differ from video output path");
            Require(Directory.Exists(sheetDir!), "contact sheet output directory does not exist");
            RejectReparsePointsSafe(sheetDir!);
            RejectReparsePointsSafe(fullContactSheet);
            Require(!Path.Exists(fullContactSheet), "destination exists");
            if (selection != null)
                SameFolderSafe(inputPath, fullContactSheet, ".png");
        }

        // Validate explicit renderer mode & FFmpeg/FFprobe toolchain paths BEFORE launching GPU/export.
        cli?.At("render");
        string rendererMode = Environment.GetEnvironmentVariable("YDL_RENDERER") ?? "auto";
        if (rendererMode == "cpu")
            throw new InvalidDataException("render-video requires hardware D3D12 modern-v2; CPU fallback is not supported");
        Require(rendererMode is "auto" or "modern-v2", "unknown YDL_RENDERER");

        cli?.At("request", requestArgIndex);
        string ffmpegPath = ValidateExplicitExecutable(
            req.FfmpegPath ?? Environment.GetEnvironmentVariable("YDL_FFMPEG"),
            "ffmpeg");
        string ffprobePath = ValidateExplicitExecutable(
            req.FfprobePath ?? Environment.GetEnvironmentVariable("YDL_FFPROBE"),
            "ffprobe");

        cli?.At("render");
        try
        {
            ReviewRenderer.ConfigureCompiler();
        }
        catch (BackendUnavailable ex)
        {
            throw new InvalidDataException("modern-v2 required: " + ex.Message);
        }

        string workTemp = Path.Combine(Path.GetTempPath(), "ydl-render-" + Guid.NewGuid().ToString("N"));
        string stageVideo = Path.Combine(destDir, ".ydl-stage-" + Guid.NewGuid().ToString("N") + expectedExt);
        PreparedRenderProject? prepared = null;
        bool sessionClaimed = false;

        try
        {
            Directory.CreateDirectory(workTemp);
            cli?.At("open", 1);
            prepared = PrepareAndLoadProject(
                inputPath,
                pmmCodePage,
                isPma,
                selection,
                workTemp,
                useBepuPhysics: physicsMode == "bepu",
                req.Style,
                modelStyles,
                rolesRaw,
                roles,
                modelHeaders,
                req.IndoorLights ?? false,
                req.AllowMissingDependencies);

            var session = prepared.Loaded.Session;
            cli?.At("request", requestArgIndex);
            uint duration = session.DurationFrames;
            int endFrame = req.EndFrame ?? checked((int)Math.Min(duration, int.MaxValue));
            Require((uint)startFrame <= duration && endFrame >= startFrame && (uint)endFrame <= duration,
                "frame range exceeds scene duration");

            if (req.ContactSheetFrames != null)
            {
                foreach (int f in req.ContactSheetFrames)
                    Require(f >= startFrame && f <= endFrame, "contactSheetFrames out of range");
            }

            string effectiveStyle = session.RenderingStyles.DefaultStyle.StableId;
            int indoorLightsAdded = prepared.IndoorLightsAdded;
            byte bgR = (byte)Math.Clamp((int)MathF.Round(session.Settings.BackgroundRed * 255f), 0, 255);
            byte bgG = (byte)Math.Clamp((int)MathF.Round(session.Settings.BackgroundGreen * 255f), 0, 255);
            byte bgB = (byte)Math.Clamp((int)MathF.Round(session.Settings.BackgroundBlue * 255f), 0, 255);

            uint effectivePreRoll = (uint)Math.Min(preRollFrames, startFrame);
            var plan = new OfflineFramePlan(
                width,
                height,
                new OfflineFrameRate(fps),
                (uint)startFrame,
                (uint)endFrame,
                effectivePreRoll,
                includeEndFrame: true);

            bool hasPaletteReceiver = HasPaletteReceiver(session);
            var boneIndicesByObject = BuildBoneIndicesByObject(session);
            var quality = BuildQuality(antialiasing, shadowResolution, hasPaletteReceiver);
            var exportRequest = new ExportRequest(plan, quality);

            ContactSheetCaptureProcessor? sheetProcessor = null;
            ExportRunHooks? hooks = null;
            if (fullContactSheet != null)
            {
                var targetIndices = ComputeContactSheetOutputIndices(plan, startFrame, fps, req.ContactSheetFrames, contactSheetCount);
                sheetProcessor = new ContactSheetCaptureProcessor(targetIndices);
                hooks = new ExportRunHooks([sheetProcessor], sheetDir!);
            }

            var toolchain = new FfmpegToolchain(ffmpegPath, ffprobePath);
            var ffmpegOptions = new FfmpegOutputOptions(stageVideo, videoEncoder)
            {
                BackgroundRed = bgR,
                BackgroundGreen = bgG,
                BackgroundBlue = bgB,
                Quality = qualityVal,
                Speed = videoSpeed,
                Threads = threads,
                Timeout = TimeSpan.FromMinutes(30)
            };

            cli?.At("render");
            string? adapterName = null;
            var sink = new FfmpegFrameSink(toolchain, ffmpegOptions);
            var loadedProject = prepared.Loaded;

            var coordinator = ExportCoordinator.ForPma(
                _ =>
                {
                    sessionClaimed = true;
                    return ValueTask.FromResult(loadedProject);
                },
                (renderReq, _) =>
                {
                    D3D12ViewRenderer? created = null;
                    try
                    {
                        created = new D3D12ViewRenderer(
                            renderReq,
                            styleCatalog: CreateStyleCatalog(),
                            boneIndicesByObject: boneIndicesByObject,
                            enableStylizedPolish: true);
                        if (created.IsWarp)
                            throw new BackendUnavailable("WARP adapter");
                        var caps = created.QueryModernV2Capabilities();
                        if (!caps.Supported)
                            throw new BackendUnavailable(caps.DxcAvailable
                                ? $"unsupported D3D12 capabilities (SM {caps.ShaderModelNumber}, {caps.ResourceBindingTier}, {caps.HighestRootSignatureVersion})"
                                : "DXC unavailable");
                        adapterName = created.AdapterName;
                        return ValueTask.FromResult<IViewRenderer>(new CheckedModernV2Renderer(created));
                    }
                    catch (Exception ex)
                    {
                        if (created != null)
                            try { created.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                        if (ReviewRenderer.DeviceError(ex) || ex is InvalidOperationException { Message: "D3D12 WARP device unavailable." })
                            throw new BackendUnavailable("D3D12 device unavailable");
                        throw;
                    }
                });

            ExportResult exportResult;
            try
            {
                exportResult = coordinator.RunAsync(exportRequest, sink, hooks).GetAwaiter().GetResult();
            }
            catch (BackendUnavailable ex)
            {
                throw new InvalidDataException("modern-v2 required: " + ex.Message);
            }
            catch (FfmpegException)
            {
                throw new InvalidDataException("FFmpeg encoding or validation failed");
            }
            catch (TimeoutException)
            {
                throw new InvalidDataException("FFmpeg encoding timed out");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("video export I/O failed");
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
            {
                throw new InvalidDataException("video export failed");
            }

            if (sink.Validation is not { Decoded: true } validation)
                throw new InvalidDataException("FFmpeg output validation failed");

            // Prepare optional contact sheet in memory BEFORE publishing video so any error aborts cleanly.
            (int SheetW, int SheetH, byte[] SheetRgba)? builtSheet = null;
            if (fullContactSheet != null)
            {
                Require(sheetProcessor != null && sheetProcessor.Tiles.Count > 0, "contact sheet captured no frames");
                builtSheet = ContactSheetBuilder.Build(sheetProcessor!.Tiles);
            }

            cli?.At("save", outputArgIndex);
            var (sha256, sizeBytes) = HashAndSize(stageVideo);

            RejectReparsePointsSafe(destDir);
            RejectReparsePointsSafe(fullOut);
            Require(!Path.Exists(fullOut), "destination exists");

            if (fullContactSheet != null)
            {
                RejectReparsePointsSafe(sheetDir!);
                RejectReparsePointsSafe(fullContactSheet);
                Require(!Path.Exists(fullContactSheet), "destination exists");
            }

            try
            {
                File.Move(stageVideo, fullOut, overwrite: false);
            }
            catch (IOException) when (Path.Exists(fullOut))
            {
                throw new InvalidDataException("destination exists");
            }

            RenderVideoContactSheetResult? contactSheetSummary = null;
            if (fullContactSheet != null && builtSheet is { } sheet)
            {
                try
                {
                    Raster.SaveRgbaPngAtomic(fullContactSheet, sheet.SheetW, sheet.SheetH, sheet.SheetRgba);
                    var (sheetSha256, sheetBytes) = HashAndSize(fullContactSheet);
                    contactSheetSummary = new RenderVideoContactSheetResult(
                        Width: sheet.SheetW,
                        Height: sheet.SheetH,
                        FrameCount: sheetProcessor!.Tiles.Count,
                        Sha256: sheetSha256,
                        SizeBytes: sheetBytes);
                }
                catch
                {
                    TryDeleteFile(fullOut);
                    throw;
                }
            }

            return new RenderVideoResult(
                Backend: "d3d12",
                Adapter: adapterName,
                ModernV2: true,
                PhysicsBackend: physicsMode == "bepu" ? "BepuMmd" : "off",
                Style: effectiveStyle,
                Encoder: encoderName,
                Width: width,
                Height: height,
                Fps: fps,
                Quality: qualityVal,
                Speed: speedName,
                Antialiasing: antialiasing,
                ShadowResolution: shadowResolution,
                StartFrame: startFrame,
                EndFrame: endFrame,
                CompletedFrames: exportResult.CompletedFrames,
                SimulationTicks: exportResult.SimulationTicks,
                IndoorLightsAdded: indoorLightsAdded,
                ElapsedSeconds: Math.Round(sw.Elapsed.TotalSeconds, 3),
                Sha256: sha256,
                SizeBytes: sizeBytes,
                Validation: new RenderVideoValidationResult(
                    Codec: validation.Codec,
                    PixelFormat: validation.PixelFormat,
                    Width: validation.Width,
                    Height: validation.Height,
                    Frames: validation.Frames,
                    FrameRate: validation.FrameRate,
                    DurationSeconds: validation.DurationSeconds,
                    Decoded: validation.Decoded),
                ContactSheet: contactSheetSummary,
                QualityPreset: resolved.PresetId,
                PresetOverrides: resolved.PresetOverrides);
        }
        finally
        {
            if (!sessionClaimed)
                prepared?.Dispose();
            TryDeleteFile(stageVideo);
            TryDeleteDirectory(workTemp);
        }
    }

    private static int ResolveSceneDurationFrames(
        string inputPath,
        int? pmmCodePage,
        bool isPma,
        bool isYdlp,
        bool isPmm,
        ExternalPmx? selection,
        CliReport? cli)
    {
        cli?.At("open", 1);

        if (isYdlp)
        {
            try
            {
                var opened = Workspace.Open(inputPath, selection, cli);
                return VideoExportPresets.ComputePmmDurationFrames(opened.Current.Doc);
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
            catch (PmmFormatException)
            {
                throw new InvalidDataException("invalid or unreadable PMM file");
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

        if (isPmm)
        {
            Require(pmmCodePage is 932 or 936, "expected 932 or 936");
            string fullPmm = GetFullPathSafe(inputPath, "invalid input path");
            RejectReparsePointsSafe(fullPmm);
            Require(File.Exists(fullPmm), "PMM input file not found");

            PmmDocument doc;
            try
            {
                using var stream = File.OpenRead(fullPmm);
                Span<byte> header = stackalloc byte[24];
                int read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                if (read == header.Length && header.SequenceEqual("Polygon Movie maker 0001"u8))
                    throw new InvalidDataException("requires PMM 0002, v1 needs external track metadata");
                stream.Position = 0;
                doc = PmmReader.Read(stream, new PmmReadOptions { AnsiCodePage = pmmCodePage!.Value });
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (PmmFormatException)
            {
                throw new InvalidDataException("invalid or unreadable PMM file");
            }
            catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
            {
                throw new InvalidDataException("path must not traverse reparse points");
            }
            catch (EndOfStreamException)
            {
                throw new InvalidDataException("truncated or invalid input file");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("input file not found or inaccessible");
            }

            Require(doc.Version == 2, "requires PMM 0002, v1 needs external track metadata");
            selection?.Validate(doc, Path.GetDirectoryName(fullPmm)!);
            return VideoExportPresets.ComputePmmDurationFrames(doc);
        }

        if (isPma)
        {
            string pmaToLoad = GetFullPathSafe(inputPath, "invalid input path");
            RejectReparsePointsSafe(pmaToLoad);
            Require(File.Exists(pmaToLoad), "PMA input file not found");

            string workTemp = Path.Combine(Path.GetTempPath(), "ydl-presets-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(workTemp);
                string extractCache = Path.Combine(workTemp, "extract");
                PmaLoadedProject loaded;
                try
                {
                    loaded = PmaProjectStore.Load(
                        pmaToLoad,
                        extractCache,
                        LoadPackagedModelMetadataOnly,
                        new PmaNoOpPhysicsProvider());
                }
                catch (InvalidDataException)
                {
                    throw new InvalidDataException("invalid or corrupt PMA project");
                }
                catch (SceneProjectAssetException ex)
                {
                    for (Exception? cur = ex.InnerException; cur != null; cur = cur.InnerException)
                    {
                        if (cur is IOException ioEx && AssetPathSafety.IsReparsePointError(ioEx))
                            throw new InvalidDataException("path must not traverse reparse points");
                        if (cur is InvalidDataException or NotSupportedException or FormatException or PmxFormatException or EndOfStreamException)
                            throw new InvalidDataException("invalid scene asset or texture");
                    }
                    throw new IOException("failed to load PMA package");
                }
                catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
                {
                    throw new InvalidDataException("path must not traverse reparse points");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("failed to load PMA package");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw new InvalidDataException("failed to load PMA project");
                }

                using (loaded)
                {
                    return checked((int)Math.Min(loaded.Session.DurationFrames, int.MaxValue));
                }
            }
            finally
            {
                TryDeleteDirectory(workTemp);
            }
        }

        throw new InvalidDataException("expected .pma, .ydlp or .pmm input");
    }

    private static SceneAnimationModelAsset LoadPackagedModelMetadataOnly(string pmxPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string fullPmx = Path.GetFullPath(pmxPath);
        AssetPathSafety.RejectReparsePoints(fullPmx);
        string modelDir = Path.GetDirectoryName(fullPmx)!;

        PmxModel model;
        using (var input = File.OpenRead(fullPmx))
        {
            model = Path.GetExtension(fullPmx).Equals(".pmd", StringComparison.OrdinalIgnoreCase)
                ? PmdPmxAdapter.Convert(PmdReader.Read(input), modelDir)
                : PmxReader.Read(input);
        }

        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model, loadTexture: _ => null);
        var rest = new OriginalFrameScene(
            surface,
            outline,
            new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));
        return new SceneAnimationModelAsset(model, rest);
    }

    private sealed class PreparedRenderProject(PmaLoadedProject loaded, int indoorLightsAdded) : IDisposable
    {
        public PmaLoadedProject Loaded { get; } = loaded;
        public int IndoorLightsAdded { get; } = indoorLightsAdded;
        public void Dispose() => Loaded.Dispose();
    }

    private static PreparedRenderProject PrepareAndLoadProject(
        string inputPath,
        int? pmmCodePage,
        bool isPma,
        ExternalPmx? selection,
        string workTemp,
        bool useBepuPhysics,
        string? style,
        Dictionary<int, string> modelStyles,
        Dictionary<int, string> rolesRaw,
        Dictionary<int, ModelPurpose> roles,
        Dictionary<int, string> modelHeaders,
        bool indoorLights,
        bool? allowMissingDependencies)
    {
        string pmaToLoad;
        int indoorLightsAdded = 0;
        bool effectiveAllowMissingDependencies = allowMissingDependencies ?? false;

        if (isPma)
        {
            pmaToLoad = GetFullPathSafe(inputPath, "invalid input path");
            RejectReparsePointsSafe(pmaToLoad);
            Require(File.Exists(pmaToLoad), "PMA input file not found");
        }
        else
        {
            pmaToLoad = Path.Combine(workTemp, "scene.pma");
            var buildResult = PmaExport.BuildTempPmaForRender(
                inputPath,
                pmmCodePage,
                pmaToLoad,
                selection,
                new RenderPmaBuildOptions(
                    Physics: ProjectPhysicsBackend.BepuMmd,
                    Style: style,
                    ModelStyles: modelStyles.Count > 0 ? modelStyles : null,
                    Roles: rolesRaw.Count > 0 ? rolesRaw : null,
                    ModelHeaders: modelHeaders.Count > 0 ? modelHeaders : null,
                    IndoorLights: indoorLights,
                    AllowMissingDependencies: allowMissingDependencies,
                    AutoShortModelHeaders: true,
                    ModelHeaderOptionHint: "modelHeaders"));
            indoorLightsAdded = buildResult.IndoorLightsAdded;
            effectiveAllowMissingDependencies = buildResult.AllowMissingDependencies;
        }

        string extractCache = Path.Combine(workTemp, "extract");
        var loadedModelsInOrder = new List<(string FullPath, PmxModel Model)>();
        IProjectPhysicsBackendProvider physicsProvider = useBepuPhysics
            ? new ProjectSettingsBackendProvider(
                (settings, _) => ResolveBepuMmdProvider(settings).CreateRigid(),
                settings => ResolveBepuMmdProvider(settings).CreateRigid(),
                (settings, _) => ResolveBepuMmdProvider(settings).CreateSoftBody(),
                poseInitializationSubsteps: 120)
            : new PmaNoOpPhysicsProvider();

        PmaLoadedProject loaded;
        try
        {
            loaded = PmaProjectStore.Load(
                pmaToLoad,
                extractCache,
                (pmxPath, token) => LoadPackagedModelWithTextures(pmxPath, token, effectiveAllowMissingDependencies, loadedModelsInOrder),
                physicsProvider);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (SceneProjectAssetException ex)
        {
            for (Exception? cur = ex.InnerException; cur != null; cur = cur.InnerException)
            {
                if (cur is IOException ioEx && AssetPathSafety.IsReparsePointError(ioEx))
                    throw new InvalidDataException("path must not traverse reparse points");
                if (cur is InvalidDataException or NotSupportedException or FormatException or PmxFormatException or EndOfStreamException)
                    throw new InvalidDataException("invalid scene asset or texture");
            }
            throw new IOException("failed to load PMA package");
        }
        catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
        {
            throw new InvalidDataException("path must not traverse reparse points");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("failed to load PMA package");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException("failed to load PMA project");
        }

        try
        {
            if (isPma)
            {
                var session = loaded.Session;
                var pmxByObjectId = MapModelsToObjectIds(session, loadedModelsInOrder);

                foreach (int actorIdx in modelStyles.Keys)
                    Require(actorIdx >= 0 && actorIdx < session.Objects.Count, $"unknown actor {actorIdx}");
                foreach (int actorIdx in roles.Keys)
                    Require(actorIdx >= 0 && actorIdx < session.Objects.Count, $"unknown actor {actorIdx}");

                if (roles.Count > 0)
                {
                    session.Edit(edit =>
                    {
                        foreach (var (actorIdx, purpose) in roles)
                        {
                            var obj = edit.Composition.Objects[actorIdx];
                            edit.Composition.SetObjectMetadata(obj.Id, obj.Name, purpose.Role);
                            edit.Lighting.SetModelRole(obj.Key, purpose.Role, purpose.EnvironmentIndoor, purpose.PhysicalStage);
                        }
                    });
                }

                if (style != null || modelStyles.Count > 0)
                {
                    session.EditRenderingStyles(edit =>
                    {
                        if (style != null)
                            edit.DefaultStyle = new RenderingPresetReference(style);
                        foreach (var (actorIdx, styleId) in modelStyles)
                            edit.ModelOverrides[session.Objects[actorIdx].Id] = new RenderingPresetReference(styleId);
                    });
                }

                if (indoorLights)
                    indoorLightsAdded = PmaExport.ApplyIndoorLights(session, pmxByObjectId);
            }

            if (!useBepuPhysics && loaded.Session.CaptureAuthoredContent().Motions.Any(m => m.PhysicsEnabled))
            {
                loaded.Session.Edit(edit =>
                {
                    for (int i = 0; i < edit.Motions.Count; i++)
                    {
                        if (edit.Motions[i].PhysicsEnabled)
                            edit.Motions[i] = edit.Motions[i] with { PhysicsEnabled = false };
                    }
                });
            }
            else if (useBepuPhysics && loaded.Session.CaptureAuthoredContent().Motions.Any(m => !m.PhysicsEnabled && m.Model.RigidBodies.Count > 0))
            {
                loaded.Session.Edit(edit =>
                {
                    for (int i = 0; i < edit.Motions.Count; i++)
                    {
                        if (!edit.Motions[i].PhysicsEnabled && edit.Motions[i].Model.RigidBodies.Count > 0)
                            edit.Motions[i] = edit.Motions[i] with { PhysicsEnabled = true };
                    }
                });
            }

            return new PreparedRenderProject(loaded, indoorLightsAdded);
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    private static CharacterPhysicsProvider ResolveBepuMmdProvider(ProjectPhysicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return CharacterPhysicsProvider.BepuMmd(
            settings.Gravity,
            settings.GroundEnabled ? 0 : null,
            settings.CoupledSoftBodies);
    }

    private static SceneAnimationModelAsset LoadPackagedModelWithTextures(
        string pmxPath,
        CancellationToken token,
        bool allowMissingDependencies,
        List<(string FullPath, PmxModel Model)> loadedModelsInOrder)
    {
        token.ThrowIfCancellationRequested();
        string fullPmx = Path.GetFullPath(pmxPath);
        AssetPathSafety.RejectReparsePoints(fullPmx);
        string modelDir = Path.GetDirectoryName(fullPmx)!;

        PmxModel model;
        using (var input = File.OpenRead(fullPmx))
        {
            model = Path.GetExtension(fullPmx).Equals(".pmd", StringComparison.OrdinalIgnoreCase)
                ? PmdPmxAdapter.Convert(PmdReader.Read(input), modelDir)
                : PmxReader.Read(input);
        }

        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(
            model,
            loadTexture: rel => LoadTextureSafe(modelDir, rel, allowMissingDependencies));

        var rest = new OriginalFrameScene(
            surface,
            outline,
            new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));

        loadedModelsInOrder.Add((fullPmx, model));
        return new SceneAnimationModelAsset(model, rest);
    }

    internal static SceneTexture? LoadTextureSafe(string modelDir, string rel, bool allowMissingDependencies)
    {
        string? resolved = ModelTexturePath.Resolve(modelDir, rel);
        if (resolved is null)
        {
            if (allowMissingDependencies) return null;
            throw new InvalidDataException("nonlocal texture");
        }
        RejectReparsePointsSafe(resolved);
        if (!File.Exists(resolved))
        {
            if (allowMissingDependencies) return null;
            throw new InvalidDataException("missing model texture");
        }
        try
        {
            return Raster.Texture(modelDir, rel);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
        {
            throw new InvalidDataException("path must not traverse reparse points");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException("invalid or unreadable texture");
        }
    }

    private static Dictionary<Guid, PmxModel> MapModelsToObjectIds(
        SceneProjectSession session,
        List<(string FullPath, PmxModel Model)> loadedModelsInOrder)
    {
        var map = new Dictionary<Guid, PmxModel>(session.Objects.Count);
        if (loadedModelsInOrder.Count == session.Objects.Count)
        {
            for (int i = 0; i < session.Objects.Count; i++)
                map[session.Objects[i].Id] = loadedModelsInOrder[i].Model;
            return map;
        }

        var byPath = new Dictionary<string, PmxModel>(AssetPathSafety.PathComparer);
        foreach (var (fullPath, model) in loadedModelsInOrder)
            byPath.TryAdd(fullPath, model);
        foreach (var obj in session.Objects)
        {
            if (!string.IsNullOrWhiteSpace(obj.SourcePath))
            {
                string candidate = Path.GetFullPath(obj.SourcePath);
                if (byPath.TryGetValue(candidate, out var model))
                    map[obj.Id] = model;
            }
        }
        return map;
    }

    private static int[] ResolveTargetFrames(ParsedFramesOptions opts, uint durationFrames)
    {
        if (opts.ExplicitFrames != null)
        {
            Require((uint)opts.ExplicitFrames[^1] <= durationFrames, "requested frame exceeds scene duration");
            return opts.ExplicitFrames;
        }

        int duration = checked((int)Math.Min(durationFrames, int.MaxValue));
        int start = opts.StartFrame ?? 0;
        int end = opts.EndFrame ?? duration;
        Require(start >= 0 && end >= start && (uint)end <= durationFrames, "frame range exceeds scene duration");

        long span = (long)end - start + 1L;
        int count = opts.Count ?? (int)Math.Min(8L, span);
        Require(count is >= 1 and <= 64, "invalid frame selection");

        int actual = (int)Math.Min((long)count, span);
        var frames = new SortedSet<int>();
        if (actual == 1)
        {
            frames.Add(start);
        }
        else
        {
            for (int i = 0; i < actual; i++)
            {
                int f = start + (int)Math.Round(i * (double)(end - start) / (actual - 1));
                frames.Add(f);
            }
        }
        return frames.ToArray();
    }

    private static HashSet<long> ComputeContactSheetOutputIndices(
        OfflineFramePlan plan,
        int startFrame,
        int fps,
        int[]? explicitSourceFrames,
        int count)
    {
        var indices = new HashSet<long>();
        if (explicitSourceFrames != null)
        {
            foreach (int f in explicitSourceFrames)
            {
                long idx = (long)Math.Round((f - startFrame) * (double)fps / OfflineFramePlan.SourceFramesPerSecond);
                idx = Math.Clamp(idx, 0, plan.FrameCount - 1);
                indices.Add(idx);
            }
            return indices;
        }

        int actual = (int)Math.Min(count, plan.FrameCount);
        if (actual <= 1)
        {
            indices.Add(0);
            return indices;
        }

        for (int i = 0; i < actual; i++)
        {
            long idx = (long)Math.Round(i * (double)(plan.FrameCount - 1) / (actual - 1));
            indices.Add(idx);
        }
        return indices;
    }

    internal static IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? BuildBoneIndicesByObject(SceneProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var motions = session.CaptureAuthoredContent().Motions;
        if (motions.Count == 0)
            return null;

        var result = new Dictionary<Guid, IReadOnlyDictionary<string, int>>(motions.Count);
        foreach (var actor in motions)
        {
            var bones = actor.Model.Bones;
            if (bones.Count == 0)
                continue;
            var map = new Dictionary<string, int>(bones.Count, StringComparer.Ordinal);
            for (int i = 0; i < bones.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(bones[i].Name))
                    map.TryAdd(bones[i].Name, i);
            }
            if (map.Count > 0)
                result[actor.ObjectId] = map;
        }
        return result.Count == 0 ? null : result;
    }

    internal static bool HasPaletteReceiver(SceneProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        foreach (var item in session.Objects)
        {
            var frame = SceneModelShadingPolicy.Apply(item.Source, session.GetModelPurpose(item.Id));
            var surfaceMaterials = frame.Surface.Snapshot.Materials;
            for (int i = 0; i < frame.Materials.Count; i++)
            {
                if (i < surfaceMaterials.Count
                    && surfaceMaterials[i].IndexCount > 0
                    && frame.Materials[i].GiToonResponseOverride == RayGiToonResponse.PreservePaletteBands)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static ViewQualityOptions BuildQuality(string antialiasing, int shadowResolution, bool hasPaletteReceiver)
    {
        FrameAntialiasing aa = antialiasing switch
        {
            "smaa" => FrameAntialiasing.Smaa1X,
            "msaa4x" => FrameAntialiasing.Msaa4X,
            "taa" => FrameAntialiasing.Taa,
            "fxaa" => FrameAntialiasing.Fxaa,
            "off" => FrameAntialiasing.Off,
            _ => throw new InvalidDataException("invalid antialiasing mode")
        };
        SmaaQuality? smaa = antialiasing == "smaa" ? SmaaQuality.Ultra : null;
        var quality = new ViewQualityOptions(
            Antialiasing: aa,
            SmaaQuality: smaa,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            Shadow = new ViewShadowOptions(shadowResolution),
            ModernV2 = ViewModernV2Options.Default
        };
        if (hasPaletteReceiver && quality.Gi is { Enabled: true, Strength: > 0f, Composition: RayGiComposition.Additive } gi)
            quality = quality with { Gi = gi with { Composition = RayGiComposition.ToonPalette, PreviewAcceleration = false } };
        return quality;
    }

    internal sealed class HardwareRendererHolder(D3D12ViewRenderer renderer) : IDisposable
    {
        public D3D12ViewRenderer Renderer { get; } = renderer;
        public void Dispose() => Renderer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal static HardwareRendererHolder CreateHardwareRenderer(
        ViewRenderRequest renderReq,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject)
    {
        ReviewRenderer.ConfigureCompiler();
        D3D12ViewRenderer? renderer = null;
        try
        {
            renderer = new D3D12ViewRenderer(
                renderReq,
                styleCatalog: CreateStyleCatalog(),
                boneIndicesByObject: boneIndicesByObject,
                enableStylizedPolish: true);
            if (renderer.IsWarp)
                throw new BackendUnavailable("WARP adapter");
            var caps = renderer.QueryModernV2Capabilities();
            if (!caps.Supported)
                throw new BackendUnavailable(caps.DxcAvailable
                    ? $"unsupported D3D12 capabilities (SM {caps.ShaderModelNumber}, {caps.ResourceBindingTier}, {caps.HighestRootSignatureVersion})"
                    : "DXC unavailable");
            return new HardwareRendererHolder(renderer);
        }
        catch (Exception ex)
        {
            if (renderer != null)
                try { renderer.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            if (ReviewRenderer.DeviceError(ex) || ex is InvalidOperationException { Message: "D3D12 WARP device unavailable." })
                throw new BackendUnavailable("D3D12 device unavailable");
            throw;
        }
    }

    internal static void PreflightRenderer(
        D3D12ViewRenderer renderer,
        SceneProjectSession session,
        int width,
        int height,
        IReadOnlyList<SceneObjectRenderRequest> sceneInputRequests)
    {
        try
        {
            var initial = session.CaptureRenderSnapshot(sceneInputRequests);
            renderer.ValidateRenderingStyles(initial.Scene, initial.RenderingStyles);
            var preview = new PreviewFrame(
                width,
                height,
                initial.SourceFrame,
                initial.Scene,
                initial.Camera,
                initial.Light,
                initial.SelfShadow)
            {
                ResolvedCamera = initial.ResolvedCamera,
                CameraParentTransform = initial.CameraParentTransform,
                MorphChannels = initial.MorphChannels,
                RenderingStyles = initial.RenderingStyles,
                SceneInputs = initial.SceneInputs,
                ObjectMaterialInputs = initial.ObjectMaterialInputs,
                Accessories = initial.Accessories,
                MixedDrawOrder = initial.MixedDrawOrder,
                AccessoryIndexAfterModels = initial.AccessoryIndexAfterModels,
                UnpreparedAccessoryIndices = initial.UnpreparedAccessoryIndices,
                AccessoryParentBoneWorldMatrices = initial.AccessoryParentBoneWorldMatrices
            };
            renderer.ValidateSceneInputs(preview);
        }
        catch (NotSupportedException)
        {
            throw new InvalidDataException("unknown rendering style");
        }
    }

    internal static async ValueTask<FrameBufferLease> CaptureCheckedAsync(
        D3D12ViewRenderer renderer,
        OfflineFrame frame,
        CancellationToken token)
    {
        try
        {
            return await renderer.CaptureAsync(frame, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ReviewRenderer.DeviceError(ex))
        {
            throw new BackendUnavailable("D3D12 render failed");
        }
    }

    internal static OfflineFrame BuildOfflineFrame(
        SceneProjectRenderSnapshot snapshot,
        long sampleIndex,
        int sourceFrame,
        int width,
        int height)
    {
        var sample = new OfflineFrameSample(
            Index: sampleIndex,
            PresentationTime: new OfflineFrameTime(sourceFrame, OfflineFramePlan.SourceFramesPerSecond),
            RequestedSourceFrame: new OfflineFrameTime(sourceFrame, 1),
            SampledSourceFrame: new OfflineFrameTime(sourceFrame, 1));
        return new OfflineFrame(sample, width, height, snapshot.Scene, snapshot.Camera, snapshot.Light, snapshot.SelfShadow)
        {
            ResolvedCamera = snapshot.ResolvedCamera,
            CameraParentTransform = snapshot.CameraParentTransform,
            MorphChannels = snapshot.MorphChannels,
            RenderingStyles = snapshot.RenderingStyles,
            SceneInputs = snapshot.SceneInputs,
            ObjectMaterialInputs = snapshot.ObjectMaterialInputs,
            Accessories = snapshot.Accessories,
            MixedDrawOrder = snapshot.MixedDrawOrder,
            AccessoryIndexAfterModels = snapshot.AccessoryIndexAfterModels,
            UnpreparedAccessoryIndices = snapshot.UnpreparedAccessoryIndices,
            AccessoryParentBoneWorldMatrices = snapshot.AccessoryParentBoneWorldMatrices,
            ExportModelPoses = snapshot.ExportModelPoses,
            CameraParentObjectId = snapshot.CameraParentObjectId,
            CameraParentBoneIndex = snapshot.CameraParentBoneIndex
        };
    }

    internal static SceneCamera ResolveFallbackCamera(SceneProjectRenderSnapshot snapshot)
    {
        if (snapshot.ResolvedCamera is { } resolved)
            return resolved;
        if (snapshot.Camera is { } camPose)
            return camPose.CreateCamera(snapshot.CameraParentTransform);
        return new PmmCameraPose(new Vector3(0f, 10f, 0f), Vector3.Zero, -45f, 30f, true).CreateCamera();
    }

    internal static byte[] CopyTightRgba(FrameBufferLease lease, int width, int height)
    {
        Require(lease.Width == width && lease.Height == height, "unexpected D3D12 frame dimensions");
        int rowBytes = checked(width * 4);
        var tight = new byte[checked(rowBytes * height)];
        ReadOnlySpan<byte> src = lease.Pixels.Span;
        if (lease.Stride == rowBytes)
        {
            src.Slice(0, tight.Length).CopyTo(tight);
        }
        else
        {
            for (int y = 0; y < height; y++)
                src.Slice(y * lease.Stride, rowBytes).CopyTo(tight.AsSpan(y * rowBytes, rowBytes));
        }
        return tight;
    }

    private static object? WriteContactSheetIfRequested(
        List<(int Frame, double Seconds, int Width, int Height, byte[] Rgba)>? tiles,
        string stageDir)
    {
        if (tiles == null || tiles.Count == 0)
            return null;
        var (sw, sh, sheetRgba) = ContactSheetBuilder.Build(tiles);
        string sheetPath = Path.Combine(stageDir, "contact_sheet.png");
        Raster.SaveRgbaPngAtomic(sheetPath, sw, sh, sheetRgba);
        var (sha256, sizeBytes) = HashAndSize(sheetPath);
        return new
        {
            file = "contact_sheet.png",
            width = sw,
            height = sh,
            frameCount = tiles.Count,
            sha256,
            sizeBytes
        };
    }

    internal static void PublishDirectoryAtomic(string stageDir, string parentDir, string fullOut)
    {
        RejectReparsePointsSafe(parentDir);
        RejectReparsePointsSafe(fullOut);
        Require(!Path.Exists(fullOut), "destination exists");
        try
        {
            Directory.Move(stageDir, fullOut);
        }
        catch (IOException) when (Path.Exists(fullOut))
        {
            throw new InvalidDataException("destination exists");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("failed to publish render directory");
        }
    }

    internal static void ValidateBuiltInStyle(string style)
    {
        Require(!string.IsNullOrEmpty(style) && BuiltInStyles.Contains(style), "unknown rendering style");
    }

    private static Dictionary<int, string> ParseActorStyleMap(Dictionary<string, string>? map)
    {
        var result = new Dictionary<int, string>();
        if (map == null) return result;
        foreach (var (key, value) in map)
        {
            int actor = ParseActorIndex(key, "modelStyles");
            Require(value != null, "unknown rendering style");
            ValidateBuiltInStyle(value!);
            Require(result.TryAdd(actor, value!), "duplicate actor in modelStyles");
        }
        return result;
    }

    private static (Dictionary<int, string> Raw, Dictionary<int, ModelPurpose> Parsed) ParseActorRoleMap(Dictionary<string, string>? map)
    {
        var raw = new Dictionary<int, string>();
        var parsed = new Dictionary<int, ModelPurpose>();
        if (map == null) return (raw, parsed);
        foreach (var (key, value) in map)
        {
            int actor = ParseActorIndex(key, "roles");
            Require(!string.IsNullOrWhiteSpace(value), "invalid model role specification");
            ModelPurpose purpose = ParseRoleSpec(actor, value!);
            Require(raw.TryAdd(actor, value!), "duplicate actor in roles");
            parsed.Add(actor, purpose);
        }
        return (raw, parsed);
    }

    private static Dictionary<int, string> ParseActorHeaderMap(Dictionary<string, string>? map)
    {
        var result = new Dictionary<int, string>();
        if (map == null) return result;
        foreach (var (key, value) in map)
        {
            int actor = ParseActorIndex(key, "modelHeaders");
            Require(!string.IsNullOrWhiteSpace(value), "empty modelHeaders value");
            Require(result.TryAdd(actor, value!), "duplicate actor in modelHeaders");
        }
        return result;
    }

    private static int ParseActorIndex(string key, string field)
    {
        if (string.IsNullOrEmpty(key)
            || !int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int actor)
            || actor is < 0 or > 255)
            throw new InvalidDataException($"invalid actor index in {field}");
        return actor;
    }

    private static ModelPurpose ParseRoleSpec(int actorIndex, string spec)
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

    private static string ValidateExplicitExecutable(string? raw, string label)
    {
        Require(!string.IsNullOrWhiteSpace(raw),
            $"explicit {label} path is required (set {label}Path or YDL_{label.ToUpperInvariant()})");
        Require(AssetPathSafety.TryValidatePath(raw!, allowParentTraversal: false, out _)
            && Path.IsPathFullyQualified(raw!),
            $"invalid {label} path");
        string full = GetFullPathSafe(raw!, $"invalid {label} path");
        RejectReparsePointsSafe(full);
        Require(File.Exists(full), $"{label} executable not found");
        return full;
    }

    internal static (string Sha256, long SizeBytes) HashAndSize(string path)
    {
        using var stream = File.OpenRead(path);
        return (Convert.ToHexString(SHA256.HashData(stream)), stream.Length);
    }

    internal static string GetFullPathSafe(string path, string message)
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

    private static void SameFolderSafe(string source, string output, string ext)
    {
        try
        {
            Workspace.SameFolder(source, output, ext);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new InvalidDataException("invalid output path");
        }
    }

    internal static void RejectReparsePointsSafe(string path)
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
            throw new IOException("path is inaccessible");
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

    internal static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private sealed class CheckedModernV2Renderer(D3D12ViewRenderer inner)
        : IViewRenderer, IViewRenderingStylePreflight, IViewSceneInputRequests, IViewSceneInputPreflight, IViewRendererDeviceInfoProvider
    {
        public ViewRendererCapabilities Capabilities => inner.Capabilities;
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => inner.SceneInputRequests;
        public ViewRendererDeviceInfo DeviceInfo => inner.DeviceInfo;

        public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings)
            => inner.ValidateRenderingStyles(scene, bindings);

        public void ValidateSceneInputs(PreviewFrame frame)
            => inner.ValidateSceneInputs(frame);

        public async ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        {
            FrameBufferLease lease;
            try
            {
                lease = await inner.CaptureAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ReviewRenderer.DeviceError(ex))
            {
                throw new BackendUnavailable("D3D12 render failed");
            }

            if (inner.ModernV2Statistics is not { Active: true, FallbackReason: null })
            {
                lease.Dispose();
                throw new BackendUnavailable("Modern V2 inactive or pipeline fallback");
            }

            return lease;
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ContactSheetCaptureProcessor(HashSet<long> targetIndices) : IExportFrameProcessor
    {
        private readonly List<(int Frame, double Seconds, int Width, int Height, byte[] Rgba)> tiles = [];

        public int Order => 0;
        public IReadOnlyList<(int Frame, double Seconds, int Width, int Height, byte[] Rgba)> Tiles => tiles;

        public ValueTask ProcessFrameAsync(ExportFrameContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (targetIndices.Contains(context.FrameIndex))
            {
                int sourceFrame = (int)Math.Round(context.Sample.RequestedSourceFrame.ToDouble());
                double seconds = context.Sample.PresentationTime.ToDouble();
                tiles.Add((sourceFrame, seconds, context.Width, context.Height, context.RgbaPixels.ToArray()));
            }
            return ValueTask.CompletedTask;
        }
    }

    internal static class ContactSheetBuilder
    {
        // Crisp 5x7 monochrome ASCII bitmap font restricted strictly to time/frame label characters.
        private static readonly Dictionary<char, byte[]> Font5x7 = new()
        {
            ['0'] = [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
            ['1'] = [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
            ['2'] = [0b01110, 0b10001, 0b00001, 0b00010, 0b00100, 0b01000, 0b11111],
            ['3'] = [0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110],
            ['4'] = [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
            ['5'] = [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
            ['6'] = [0b00110, 0b01000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110],
            ['7'] = [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000],
            ['8'] = [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
            ['9'] = [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100],
            ['.'] = [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b01100, 0b01100],
            ['='] = [0b00000, 0b00000, 0b11111, 0b00000, 0b11111, 0b00000, 0b00000],
            ['('] = [0b00010, 0b00100, 0b01000, 0b01000, 0b01000, 0b00100, 0b00010],
            [')'] = [0b01000, 0b00100, 0b00010, 0b00010, 0b00010, 0b00100, 0b01000],
            ['t'] = [0b00100, 0b00100, 0b11110, 0b00100, 0b00100, 0b00101, 0b00010],
            ['s'] = [0b00000, 0b00000, 0b01111, 0b10000, 0b01110, 0b00001, 0b11110],
            ['f'] = [0b00110, 0b01001, 0b01000, 0b11100, 0b01000, 0b01000, 0b01000],
            [' '] = [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000],
            ['-'] = [0b00000, 0b00000, 0b00000, 0b11111, 0b00000, 0b00000, 0b00000],
        };

        internal static (int SheetWidth, int SheetHeight, byte[] SheetRgba) Build(
            IReadOnlyList<(int Frame, double Seconds, int Width, int Height, byte[] Rgba)> tiles)
        {
            Require(tiles != null && tiles.Count is >= 1 and <= 64, "contact sheet requires 1..64 tiles");
            int srcW = tiles![0].Width;
            int srcH = tiles[0].Height;
            Require(srcW > 0 && srcH > 0, "invalid contact sheet tile dimensions");

            int cols = (int)Math.Ceiling(Math.Sqrt(tiles.Count));
            int rows = (int)Math.Ceiling((double)tiles.Count / cols);

            double scale = Math.Min(1.0, Math.Min(320.0 / srcW, 320.0 / srcH));
            int tileW = Math.Max(64, ((int)Math.Round(srcW * scale)) & ~1);
            int tileH = Math.Max(36, ((int)Math.Round(srcH * scale)) & ~1);

            int sheetW = checked(cols * tileW);
            int sheetH = checked(rows * tileH);
            var sheet = new byte[checked(sheetW * sheetH * 4)];

            // Fill empty grid background with neutral dark slate.
            for (int i = 0; i < sheet.Length; i += 4)
            {
                sheet[i] = 24;
                sheet[i + 1] = 26;
                sheet[i + 2] = 30;
                sheet[i + 3] = 255;
            }

            for (int idx = 0; idx < tiles.Count; idx++)
            {
                var tile = tiles[idx];
                int col = idx % cols;
                int row = idx / cols;
                int dstX0 = col * tileW;
                int dstY0 = row * tileH;

                DownsampleBoxInto(tile.Rgba, tile.Width, tile.Height, sheet, sheetW, dstX0, dstY0, tileW, tileH);

                string label = string.Format(CultureInfo.InvariantCulture, "t={0:0.0}s (f{1})", tile.Seconds, tile.Frame);
                DrawLabel(sheet, sheetW, sheetH, dstX0, dstY0, tileW, tileH, label);

                if (cols > 1 && col < cols - 1)
                {
                    int borderX = dstX0 + tileW - 1;
                    for (int y = dstY0; y < dstY0 + tileH; y++)
                    {
                        int p = (y * sheetW + borderX) * 4;
                        sheet[p] = 18; sheet[p + 1] = 20; sheet[p + 2] = 24; sheet[p + 3] = 255;
                    }
                }
                if (rows > 1 && row < rows - 1)
                {
                    int borderY = dstY0 + tileH - 1;
                    for (int x = dstX0; x < dstX0 + tileW; x++)
                    {
                        int p = (borderY * sheetW + x) * 4;
                        sheet[p] = 18; sheet[p + 1] = 20; sheet[p + 2] = 24; sheet[p + 3] = 255;
                    }
                }
            }

            return (sheetW, sheetH, sheet);
        }

        private static void DownsampleBoxInto(
            byte[] src,
            int srcW,
            int srcH,
            byte[] dst,
            int dstStridePixels,
            int dstX0,
            int dstY0,
            int tileW,
            int tileH)
        {
            double scaleX = (double)srcW / tileW;
            double scaleY = (double)srcH / tileH;

            for (int dy = 0; dy < tileH; dy++)
            {
                double sy0 = dy * scaleY;
                double sy1 = (dy + 1) * scaleY;
                int iy0 = Math.Clamp((int)Math.Floor(sy0), 0, srcH - 1);
                int iy1 = Math.Clamp((int)Math.Ceiling(sy1) - 1, iy0, srcH - 1);

                int dstRowBase = (dstY0 + dy) * dstStridePixels + dstX0;

                for (int dx = 0; dx < tileW; dx++)
                {
                    double sx0 = dx * scaleX;
                    double sx1 = (dx + 1) * scaleX;
                    int ix0 = Math.Clamp((int)Math.Floor(sx0), 0, srcW - 1);
                    int ix1 = Math.Clamp((int)Math.Ceiling(sx1) - 1, ix0, srcW - 1);

                    double sumR = 0, sumG = 0, sumB = 0, sumW = 0;
                    for (int sy = iy0; sy <= iy1; sy++)
                    {
                        double wy = Math.Min(sy + 1.0, sy1) - Math.Max(sy, sy0);
                        if (wy <= 0) continue;
                        int srcRow = sy * srcW;
                        for (int sx = ix0; sx <= ix1; sx++)
                        {
                            double wx = Math.Min(sx + 1.0, sx1) - Math.Max(sx, sx0);
                            if (wx <= 0) continue;
                            double w = wx * wy;
                            int sp = (srcRow + sx) * 4;
                            sumR += src[sp] * w;
                            sumG += src[sp + 1] * w;
                            sumB += src[sp + 2] * w;
                            sumW += w;
                        }
                    }

                    int dp = (dstRowBase + dx) * 4;
                    if (sumW > 0)
                    {
                        dst[dp] = (byte)Math.Clamp((int)Math.Round(sumR / sumW), 0, 255);
                        dst[dp + 1] = (byte)Math.Clamp((int)Math.Round(sumG / sumW), 0, 255);
                        dst[dp + 2] = (byte)Math.Clamp((int)Math.Round(sumB / sumW), 0, 255);
                    }
                    dst[dp + 3] = 255;
                }
            }
        }

        private static void DrawLabel(
            byte[] sheet,
            int sheetW,
            int sheetH,
            int tileX,
            int tileY,
            int tileW,
            int tileH,
            string label)
        {
            int glyphScale = (label.Length * 12 + 8 <= tileW && 20 <= tileH) ? 2 : 1;
            int charAdvance = 6 * glyphScale;
            int padX = 3 * glyphScale;
            int padY = 2 * glyphScale;
            int stripW = Math.Min(tileW, padX * 2 + label.Length * charAdvance - glyphScale);
            int stripH = Math.Min(tileH, padY * 2 + 7 * glyphScale);

            // Semi-transparent dark label strip at top-left of tile.
            for (int y = 0; y < stripH; y++)
            {
                int py = tileY + y;
                if ((uint)py >= (uint)sheetH) continue;
                for (int x = 0; x < stripW; x++)
                {
                    int px = tileX + x;
                    if ((uint)px >= (uint)sheetW) continue;
                    int p = (py * sheetW + px) * 4;
                    sheet[p] = (byte)((sheet[p] * 72 + 14 * 183) / 255);
                    sheet[p + 1] = (byte)((sheet[p + 1] * 72 + 16 * 183) / 255);
                    sheet[p + 2] = (byte)((sheet[p + 2] * 72 + 20 * 183) / 255);
                    sheet[p + 3] = 255;
                }
            }

            // Crisp white 5x7 pixel glyphs.
            int cursorX = tileX + padX;
            int originY = tileY + padY;
            foreach (char ch in label)
            {
                if (!Font5x7.TryGetValue(ch, out var rows))
                    rows = Font5x7[' '];
                for (int gy = 0; gy < 7; gy++)
                {
                    byte bits = rows[gy];
                    for (int gx = 0; gx < 5; gx++)
                    {
                        if ((bits & (1 << (4 - gx))) == 0) continue;
                        for (int sy = 0; sy < glyphScale; sy++)
                        {
                            int py = originY + gy * glyphScale + sy;
                            if (py < tileY || py >= tileY + stripH || (uint)py >= (uint)sheetH) continue;
                            for (int sx = 0; sx < glyphScale; sx++)
                            {
                                int px = cursorX + gx * glyphScale + sx;
                                if (px < tileX || px >= tileX + stripW || (uint)px >= (uint)sheetW) continue;
                                int p = (py * sheetW + px) * 4;
                                sheet[p] = 245;
                                sheet[p + 1] = 248;
                                sheet[p + 2] = 252;
                                sheet[p + 3] = 255;
                            }
                        }
                    }
                }
                cursorX += charAdvance;
            }
        }
    }
}
