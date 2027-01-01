using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using static Template;
using static Workspace;

internal sealed record RenderMorphSheetRequest(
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

internal static class MorphSheetRenderer
{
    private const string Usage =
        "expected render-morph-sheet <model.pmx|project.ydlp> <request.json> <new-out-dir> | render-morph-sheet <input.pmm> <page> <request.json> <new-out-dir>";

    private const float MaxFiniteCoord = 1e6f;
    private const uint PortraitFovDegrees = 28;
    // In RuntimeCameraPoseData (left-handed, Distance < 0), positive Angle.X places the eye slightly
    // below target looking upward (+2 deg) so long anime bangs do not obscure the eyes.
    private const float PortraitPitchRadians = 2f * MathF.PI / 180f;

    private static readonly Vector4 BackdropColor = new(0.14f, 0.16f, 0.20f, 1f);
    private static readonly Vector3 PortraitLightColor = new(0.68f, 0.68f, 0.68f);
    private static readonly Vector3 PortraitLightDirection = Vector3.Normalize(new(-0.30f, -0.45f, 0.84f));

    private sealed record ParsedOptions(
        int? Actor,
        int TileSize,
        int MaxCols,
        int MaxTilesPerPage,
        string Style,
        string Antialiasing,
        int ShadowResolution,
        bool IncludeOtherPanel,
        bool? AllowMissingDependencies,
        int[]? MorphIndices);

    private readonly record struct PortraitCameraSpec(
        string Source,
        Vector3 LookAt,
        Vector3 Rotation,
        float Distance,
        uint ViewAngle,
        Vector3 BoxMin,
        Vector3 BoxMax);

    public static object RunCli(string[] args, ExternalPmx? selection, CliReport? cli = null)
    {
        var (inputPath, pmmCodePage, requestArgIndex, outputArgIndex) = ParseCliArgs(args, cli);
        var req = YukioriRender.LoadRequestJson<RenderMorphSheetRequest>(
            args[requestArgIndex],
            requestArgIndex,
            "empty render-morph-sheet request",
            cli);

        return RenderCore(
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

    internal static void ValidateRequestOnly(RenderMorphSheetRequest req)
    {
        _ = ParseOptions(req);
    }

    internal static object RenderFromProject(
        string projectPath,
        RenderMorphSheetRequest req,
        string outDir,
        ExternalPmx? selection,
        bool skipSameFolderCheck = true)
    {
        Require(!string.IsNullOrWhiteSpace(projectPath)
            && projectPath.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase),
            "expected .ydlp project input");

        return RenderCore(
            projectPath,
            pmmCodePage: null,
            req,
            outDir,
            selection,
            cli: null,
            requestArgIndex: null,
            outputArgIndex: null,
            skipSameFolderCheck: skipSameFolderCheck);
    }

    private static (string InputPath, int? PmmCodePage, int RequestArgIndex, int OutputArgIndex) ParseCliArgs(
        string[] args,
        CliReport? cli)
    {
        if (args.Length < 4)
        {
            cli?.At("arguments", args.Length);
            throw new ArgumentException(Usage);
        }

        string input = args[1];
        cli?.At("arguments", 1);
        Require(AssetPathSafety.TryValidatePath(input, allowParentTraversal: true, out _), "invalid input path");

        bool isPmx = input.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase);
        bool isYdlp = input.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = input.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);

        if (isPmx || isYdlp)
        {
            if (args.Length != 4)
            {
                cli?.At("arguments", 4);
                throw new ArgumentException(Usage);
            }
            return (input, null, 2, 3);
        }

        if (isPmm)
        {
            if (args.Length != 5)
            {
                cli?.At("arguments", args.Length < 5 ? args.Length : 5);
                throw new ArgumentException(Usage);
            }
            cli?.At("arguments", 2);
            Require(int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int page)
                && page is 932 or 936,
                "expected 932 or 936");
            return (input, page, 3, 4);
        }

        cli?.At("arguments", 1);
        throw new ArgumentException("expected .pmx, .ydlp or .pmm input");
    }

    private static ParsedOptions ParseOptions(RenderMorphSheetRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);

        if (req.Actor is int actor)
            Require(actor is >= 0 and <= 255, "invalid actor index");

        int tileSize = req.TileSize ?? 256;
        Require(tileSize is >= 64 and <= 512 && (tileSize & 1) == 0,
            "tileSize must be an even integer in 64..512");

        int maxCols = req.MaxCols ?? 8;
        Require(maxCols is >= 1 and <= 16, "maxCols must be in 1..16");

        int maxTilesPerPage = req.MaxTilesPerPage ?? 64;
        Require(maxTilesPerPage is >= 1 and <= 128, "maxTilesPerPage must be in 1..128");

        if (req.Style != null)
            YukioriRender.ValidateBuiltInStyle(req.Style);
        string style = req.Style ?? "mmd";

        string antialiasing = req.Antialiasing ?? "smaa";
        Require(antialiasing is "smaa" or "msaa4x" or "taa" or "fxaa" or "off",
            "invalid antialiasing mode");

        int shadowResolution = req.ShadowResolution ?? 1024;
        Require(shadowResolution is 0 or 1024 or 2048 or 4096, "invalid shadowResolution");

        int[]? morphIndices = null;
        if (req.MorphIndices != null)
        {
            Require(req.MorphIndices.Length is >= 1 and <= 512,
                "morphIndices must contain between 1 and 512 indices");
            var seen = new HashSet<int>(req.MorphIndices.Length);
            morphIndices = new int[req.MorphIndices.Length];
            for (int i = 0; i < req.MorphIndices.Length; i++)
            {
                int idx = req.MorphIndices[i];
                Require(idx >= 0, "morphIndices must be non-negative");
                Require(seen.Add(idx), "morphIndices must be distinct");
                morphIndices[i] = idx;
            }
        }

        return new ParsedOptions(
            Actor: req.Actor,
            TileSize: tileSize,
            MaxCols: maxCols,
            MaxTilesPerPage: maxTilesPerPage,
            Style: style,
            Antialiasing: antialiasing,
            ShadowResolution: shadowResolution,
            IncludeOtherPanel: req.IncludeOtherPanel ?? true,
            AllowMissingDependencies: req.AllowMissingDependencies,
            MorphIndices: morphIndices);
    }

    private static object RenderCore(
        string inputPath,
        int? pmmCodePage,
        RenderMorphSheetRequest req,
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
        bool isPmx = inputPath.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase);
        bool isYdlp = inputPath.EndsWith(".ydlp", StringComparison.OrdinalIgnoreCase);
        bool isPmm = inputPath.EndsWith(".pmm", StringComparison.OrdinalIgnoreCase);
        Require(isPmx || isYdlp || isPmm, "expected .pmx, .ydlp or .pmm input");

        if (isPmx)
        {
            Require(selection == null, "external PMX bindings cannot be used with .pmx input");
            Require(pmmCodePage == null, "pmmCodePage must be null for .pmx input");
        }
        else if (isYdlp)
        {
            Require(pmmCodePage == null, "pmmCodePage must be null for .ydlp input");
        }
        else
        {
            Require(pmmCodePage is 932 or 936, "expected 932 or 936");
        }

        cli?.At("request", requestArgIndex);
        var opts = ParseOptions(req);
        if (isPmx)
            Require(opts.Actor is null or 0, "actor must be 0 or omitted for .pmx input");
        if (isPmm)
            Require(opts.Actor.HasValue, "actor is required for .pmm input");

        // Validate output directory early before loading heavy assets or initializing GPU.
        cli?.At("save", outputArgIndex);
        Require(AssetPathSafety.TryValidatePath(outDir, allowParentTraversal: false, out _), "invalid output directory");
        string fullOut = Path.TrimEndingDirectorySeparator(YukioriRender.GetFullPathSafe(outDir, "invalid output directory"));
        string? parentDir = Path.GetDirectoryName(fullOut);
        Require(!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir), "output parent directory does not exist");
        YukioriRender.RejectReparsePointsSafe(parentDir!);
        YukioriRender.RejectReparsePointsSafe(fullOut);
        Require(!Path.Exists(fullOut), "destination exists");
        if (selection != null && !skipSameFolderCheck)
        {
            string inputDir = Path.TrimEndingDirectorySeparator(
                Path.GetDirectoryName(YukioriRender.GetFullPathSafe(inputPath, "invalid input path"))!);
            Require(AssetPathSafety.PathComparer.Equals(Path.TrimEndingDirectorySeparator(parentDir!), inputDir),
                "save render in template directory");
        }

        cli?.At("render");
        string rendererMode = Environment.GetEnvironmentVariable("YDL_RENDERER") ?? "auto";
        Require(rendererMode is "auto" or "modern-v2" or "cpu", "unknown YDL_RENDERER");
        bool isCpu = rendererMode == "cpu";

        cli?.At("open", 1);
        var (sourcePmx, fullPmxPath, bookAllowMissing, isExternal) = LoadSourcePmx(
            inputPath,
            isPmx,
            isYdlp,
            pmmCodePage,
            opts.Actor,
            selection,
            cli,
            requestArgIndex);

        string modelDir = Path.GetDirectoryName(fullPmxPath)!;
        if (!isYdlp)
        {
            cli?.At("open", 1);
            foreach (string token in PmxOriginalStyleAdapter.RequestedTextures(sourcePmx))
            {
                if (!PmaClassifier.IsBenignLocalOutsideTexture(modelDir, token, isExternal))
                {
                    string resolvedTex = ExternalPmx.ValidateModelTexture(modelDir, token, external: isExternal);
                    YukioriRender.RejectReparsePointsSafe(resolvedTex);
                    Require(!Directory.Exists(resolvedTex), isExternal ? "unsafe external texture" : "unsafe texture path");
                }
            }
        }

        var analysis = MorphSafety.AnalyzeModel(sourcePmx);

        cli?.At("request", requestArgIndex);
        var selected = SelectMorphs(sourcePmx, analysis, opts);

        cli?.At("render");
        var syntheticPmx = CloneWithSyntheticMorphNames(sourcePmx);
        bool effectiveAllowMissing = opts.AllowMissingDependencies ?? bookAllowMissing;
        var restScene = BuildRestScene(syntheticPmx, modelDir, effectiveAllowMissing);
        var portraitCamera = ComputePortraitCamera(sourcePmx);
        var actorVmd = BuildActorVmd(syntheticPmx, selected);
        var sceneMotion = BuildSceneMotion(portraitCamera);

        var layout = new SceneCompositionEditor();
        var subjectItem = layout.Add("Subject", fullPmxPath, ModelRole.Character, restScene);

        var lighting = new SceneLightingEditor();
        lighting.SetModelRole(subjectItem.Key, ModelRole.Character, null, false);

        SceneActorMotion[] actorMotions = (actorVmd.BoneKeyframes.Count > 0 || actorVmd.MorphKeyframes.Count > 0)
            ? [new SceneActorMotion(
                subjectItem.Id,
                syntheticPmx,
                actorVmd,
                IkEnabled: true,
                MorphsEnabled: true,
                PhysicsEnabled: false,
                Asset: null)]
            : [];

        var settings = new ProjectSettings
        {
            Width = opts.TileSize,
            Height = opts.TileSize,
            FpsNumerator = 30,
            FpsDenominator = 1,
            BackgroundRed = BackdropColor.X,
            BackgroundGreen = BackdropColor.Y,
            BackgroundBlue = BackdropColor.Z,
            BackgroundAlpha = BackdropColor.W,
            GroundShadowEnabled = false,
            SelfShadowEnabled = opts.ShadowResolution > 0,
            Physics = new ProjectPhysicsSettings
            {
                Backend = ProjectPhysicsBackend.BepuMmd,
                DefaultRigidBackend = null,
                GroundEnabled = false
            }
        };

        using var session = CreateTransientSession(layout, lighting, actorMotions, settings, sceneMotion);
        session.EditRenderingStyles(edit => edit.DefaultStyle = new RenderingPresetReference(opts.Style));
        string effectiveStyle = session.RenderingStyles.DefaultStyle.StableId;

        int totalTiles = selected.Count + 1;
        byte[][] renderedTiles;
        string backend;
        string? adapterName;
        bool modernV2;

        try
        {
            if (isCpu)
            {
                renderedTiles = RenderTilesCpu(session, totalTiles, opts.TileSize);
                backend = "cpu";
                adapterName = null;
                modernV2 = false;
            }
            else
            {
                (renderedTiles, adapterName) = RenderTilesModernV2(
                    session,
                    totalTiles,
                    opts.TileSize,
                    opts.Antialiasing,
                    opts.ShadowResolution);
                backend = "d3d12";
                modernV2 = true;
            }
        }
        catch (BackendUnavailable ex)
        {
            throw new InvalidDataException("modern-v2 required: " + ex.Message);
        }

        var tileInputs = BuildTileInputs(selected, renderedTiles, opts.TileSize);
        var pages = MorphSheetLabels.ComposePages(tileInputs, opts.TileSize, opts.MaxCols, opts.MaxTilesPerPage);

        var riskCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in selected)
        {
            if (entry.RiskFlags == null) continue;
            foreach (string flag in entry.RiskFlags)
            {
                if (string.IsNullOrEmpty(flag)) continue;
                riskCounts[flag] = riskCounts.GetValueOrDefault(flag) + 1;
            }
        }

        var tileSummaries = BuildTileSummaries(pages, selected, opts.TileSize);
        var catalogSummaries = BuildCatalogSummaries(analysis);
        var cameraSummary = new
        {
            source = portraitCamera.Source,
            lookAt = new[]
            {
                Math.Round(portraitCamera.LookAt.X, 4),
                Math.Round(portraitCamera.LookAt.Y, 4),
                Math.Round(portraitCamera.LookAt.Z, 4)
            },
            angleRad = new[]
            {
                Math.Round(portraitCamera.Rotation.X, 5),
                Math.Round(portraitCamera.Rotation.Y, 5),
                Math.Round(portraitCamera.Rotation.Z, 5)
            },
            distance = Math.Round(portraitCamera.Distance, 4),
            fovDegrees = portraitCamera.ViewAngle,
            boxMin = new[]
            {
                Math.Round(portraitCamera.BoxMin.X, 4),
                Math.Round(portraitCamera.BoxMin.Y, 4),
                Math.Round(portraitCamera.BoxMin.Z, 4)
            },
            boxMax = new[]
            {
                Math.Round(portraitCamera.BoxMax.X, 4),
                Math.Round(portraitCamera.BoxMax.Y, 4),
                Math.Round(portraitCamera.BoxMax.Z, 4)
            }
        };

        string? stageDir = null;
        try
        {
            cli?.At("save", outputArgIndex);
            stageDir = Path.Combine(parentDir!, ".ydl-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageDir);

            var pageSummaries = new object[pages.Length];
            for (int i = 0; i < pages.Length; i++)
            {
                var page = pages[i];
                string pagePath = Path.Combine(stageDir, page.FileName);
                Raster.SaveRgbaPngAtomic(pagePath, page.Width, page.Height, page.Rgba);
                var (sha256, sizeBytes) = YukioriRender.HashAndSize(pagePath);
                pageSummaries[i] = new
                {
                    page = page.PageNumber,
                    file = page.FileName,
                    width = page.Width,
                    height = page.Height,
                    cols = page.Cols,
                    rows = page.Rows,
                    tileCount = page.TileCount,
                    sha256,
                    sizeBytes
                };
            }

            var manifestDocument = new
            {
                schema = "ydl-morph-sheet/1",
                backend,
                adapter = adapterName,
                modernV2,
                physicsBackend = "off",
                style = effectiveStyle,
                tileSize = opts.TileSize,
                maxCols = opts.MaxCols,
                maxTilesPerPage = opts.MaxTilesPerPage,
                includeOtherPanel = opts.IncludeOtherPanel,
                tileCount = tileInputs.Length,
                morphCount = selected.Count,
                totalModelMorphCount = analysis.Morphs.Length,
                pageCount = pages.Length,
                headVertexCount = analysis.HeadVertexCount,
                riskCounts,
                camera = cameraSummary,
                pages = pageSummaries,
                tiles = tileSummaries,
                catalog = catalogSummaries
            };

            string manifestPath = Path.Combine(stageDir, "morph-sheet.json");
            Publish(manifestPath, Encode(manifestDocument));
            var (manifestSha256, manifestSizeBytes) = YukioriRender.HashAndSize(manifestPath);
            var manifestSummary = new
            {
                file = "morph-sheet.json",
                sha256 = manifestSha256,
                sizeBytes = manifestSizeBytes
            };

            YukioriRender.PublishDirectoryAtomic(stageDir, parentDir!, fullOut);
            stageDir = null;

            double elapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 3);
            if (cli != null)
            {
                // Privacy-safe --report-v1 stdout summary: never emit raw morph names or host paths.
                return new
                {
                    backend,
                    adapter = adapterName,
                    modernV2,
                    physicsBackend = "off",
                    style = effectiveStyle,
                    tileSize = opts.TileSize,
                    maxCols = opts.MaxCols,
                    maxTilesPerPage = opts.MaxTilesPerPage,
                    tileCount = tileInputs.Length,
                    morphCount = selected.Count,
                    pageCount = pages.Length,
                    riskCounts,
                    pages = pageSummaries,
                    manifest = manifestSummary,
                    elapsedSeconds
                };
            }

            return new
            {
                backend,
                adapter = adapterName,
                modernV2,
                physicsBackend = "off",
                style = effectiveStyle,
                tileSize = opts.TileSize,
                maxCols = opts.MaxCols,
                maxTilesPerPage = opts.MaxTilesPerPage,
                tileCount = tileInputs.Length,
                morphCount = selected.Count,
                pageCount = pages.Length,
                riskCounts,
                pages = pageSummaries,
                manifest = manifestSummary,
                tiles = tileSummaries,
                elapsedSeconds
            };
        }
        finally
        {
            if (stageDir != null)
                YukioriRender.TryDeleteDirectory(stageDir);
        }
    }

    private static (PmxModel Model, string FullPath, bool BookAllowMissingDependencies, bool IsExternal) LoadSourcePmx(
        string inputPath,
        bool isPmx,
        bool isYdlp,
        int? pmmCodePage,
        int? requestedActor,
        ExternalPmx? selection,
        CliReport? cli,
        int? requestArgIndex)
    {
        if (isPmx)
        {
            string fullPmx = YukioriRender.GetFullPathSafe(inputPath, "invalid input path");
            YukioriRender.RejectReparsePointsSafe(fullPmx);
            Require(File.Exists(fullPmx), "PMX input file not found");
            return (ReadPmxSafe(fullPmx), fullPmx, false, false);
        }

        if (isYdlp)
        {
            var opened = OpenWorkspaceSafe(inputPath, selection, cli);
            cli?.At("request", requestArgIndex);
            int actorIndex;
            if (requestedActor is int explicitActor)
            {
                actorIndex = explicitActor;
            }
            else
            {
                int[] effectiveActors = opened.Scope.EffectiveActors();
                Require(effectiveActors.Length == 1, "actor is required when project scope has multiple actors");
                actorIndex = opened.Scope.Actor;
            }
            Require(opened.Current.Models.TryGetValue(actorIndex, out var pair), $"unknown actor {actorIndex}");
            string fullPmx = YukioriRender.GetFullPathSafe(pair.Path, "invalid model path");
            YukioriRender.RejectReparsePointsSafe(fullPmx);
            return (pair.Model, fullPmx, opened.Book.AllowMissingDependencies == true, false);
        }

        var (doc, folder) = OpenTemplateSafe(inputPath, pmmCodePage!.Value, selection);
        cli?.At("request", requestArgIndex);
        int pmmActorIndex = requestedActor!.Value;
        var pmmModel = doc.Models.SingleOrDefault(m => m.Index == pmmActorIndex);
        Require(pmmModel != null, $"unknown actor {pmmActorIndex}");

        cli?.At("open", 1);
        string? externalPath = selection?.FileFor(pmmModel!);
        bool isExternal = externalPath != null;
        string? resolved = externalPath ?? ModelTexturePath.Resolve(folder, pmmModel!.Path.Value);
        Require(resolved != null, "model path outside project");
        string fullPmmModelPath = YukioriRender.GetFullPathSafe(resolved!, "invalid model path");
        YukioriRender.RejectReparsePointsSafe(fullPmmModelPath);
        Require(File.Exists(fullPmmModelPath), "model PMX file not found");
        Require(Path.GetExtension(fullPmmModelPath).Equals(".pmx", StringComparison.OrdinalIgnoreCase), "requires PMX model");
        return (ReadPmxSafe(fullPmmModelPath), fullPmmModelPath, false, isExternal);
    }

    private static PmxModel ReadPmxSafe(string fullPath)
    {
        try
        {
            using var stream = File.OpenRead(fullPath);
            return PmxReader.Read(stream);
        }
        catch (PmxFormatException)
        {
            throw new InvalidDataException("invalid or unreadable PMX model");
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("truncated or invalid PMX model");
        }
        catch (IOException ex) when (AssetPathSafety.IsReparsePointError(ex))
        {
            throw new InvalidDataException("path must not traverse reparse points");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("input or dependency file not found or inaccessible");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or FormatException)
        {
            throw new InvalidDataException("invalid or unreadable PMX model");
        }
    }

    private static (Book Book, Template Current, Scope Scope, string Revision) OpenWorkspaceSafe(
        string input,
        ExternalPmx? selection,
        CliReport? cli)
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
        string input,
        int page,
        ExternalPmx? selection)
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

    private static List<MorphCatalogEntry> SelectMorphs(
        PmxModel sourcePmx,
        MorphModelAnalysis analysis,
        ParsedOptions opts)
    {
        var byIndex = new Dictionary<int, MorphCatalogEntry>(analysis.Morphs.Length);
        foreach (var entry in analysis.Morphs)
            byIndex[entry.PmxIndex] = entry;

        if (opts.MorphIndices != null)
        {
            var explicitList = new List<MorphCatalogEntry>(opts.MorphIndices.Length);
            foreach (int idx in opts.MorphIndices)
            {
                Require(idx >= 0 && idx < sourcePmx.Morphs.Count, $"morph index {idx} out of range");
                Require(byIndex.TryGetValue(idx, out var entry), $"morph index {idx} not found in catalog");
                explicitList.Add(entry!);
            }
            return explicitList;
        }

        var selected = new List<MorphCatalogEntry>(analysis.Morphs.Length);
        foreach (var entry in analysis.Morphs)
        {
            if (!entry.IsHeadRelevant) continue;
            if (!opts.IncludeOtherPanel && entry.ControlPanel == 4) continue;
            if (!(entry.VertexCount > 0 || entry.HasMaterialEffect || entry.HasUvEffect || entry.HasBoneEffect)) continue;
            selected.Add(entry);
        }
        return selected;
    }

    private static PmxModel CloneWithSyntheticMorphNames(PmxModel sourcePmx)
    {
        var syntheticMorphs = new PmxMorph[sourcePmx.Morphs.Count];
        for (int i = 0; i < sourcePmx.Morphs.Count; i++)
        {
            var src = sourcePmx.Morphs[i];
            syntheticMorphs[i] = new PmxMorph
            {
                Name = "__ydl_m_" + i.ToString(CultureInfo.InvariantCulture),
                EnglishName = src.EnglishName ?? string.Empty,
                ControlPanel = src.ControlPanel,
                Type = src.Type,
                GroupOffsets = src.GroupOffsets,
                PositionOffsets = src.PositionOffsets,
                BoneOffsets = src.BoneOffsets,
                UvOffsets = src.UvOffsets,
                MaterialOffsets = src.MaterialOffsets,
                FlipOffsets = src.FlipOffsets,
                ImpulseOffsets = src.ImpulseOffsets
            };
        }

        return PmxModelCloner.CloneWith(sourcePmx, morphs: syntheticMorphs);
    }

    private static OriginalFrameScene BuildRestScene(
        PmxModel syntheticPmx,
        string modelDir,
        bool allowMissingDependencies)
    {
        try
        {
            var (surface, outline) = PmxCharacterLoader.PrepareRestPose(
                syntheticPmx,
                loadTexture: rel => YukioriRender.LoadTextureSafe(modelDir, rel, allowMissingDependencies));

            var options = new OriginalFrameOptions(
                OriginalAlphaBlendMode.Normal,
                WriteDepth: true,
                Transp: false,
                BackgroundColor: BackdropColor);

            return new OriginalFrameScene(
                surface,
                outline,
                new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
                options: options,
                materials: PmxOriginalFrameAdapter.FromMaterials(syntheticPmx));
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            throw new InvalidDataException("PMX model geometry or material layout is invalid");
        }
    }

    private static VmdMotion BuildActorVmd(PmxModel syntheticPmx, List<MorphCatalogEntry> selected)
    {
        var boneKeys = new List<VmdBoneKeyframe>(1);
        string? anchorBone = null;
        for (int i = 0; i < syntheticPmx.Bones.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(syntheticPmx.Bones[i].Name))
            {
                anchorBone = syntheticPmx.Bones[i].Name;
                break;
            }
        }
        if (anchorBone != null)
        {
            boneKeys.Add(new VmdBoneKeyframe
            {
                BoneName = anchorBone,
                Frame = 0,
                Translation = Vector3.Zero,
                Rotation = Quaternion.Identity,
                Interpolation = MmdBoneMotionAdapter.LinearInterpolation
            });
        }

        var morphKeys = new List<VmdMorphKeyframe>(selected.Count * 3);
        for (int k = 1; k <= selected.Count; k++)
        {
            int mIdx = selected[k - 1].PmxIndex;
            string synthName = "__ydl_m_" + mIdx.ToString(CultureInfo.InvariantCulture);
            morphKeys.Add(new VmdMorphKeyframe { MorphName = synthName, Frame = (uint)(k - 1), Weight = 0f });
            morphKeys.Add(new VmdMorphKeyframe { MorphName = synthName, Frame = (uint)k, Weight = 1f });
            if (k < selected.Count)
                morphKeys.Add(new VmdMorphKeyframe { MorphName = synthName, Frame = (uint)(k + 1), Weight = 0f });
        }

        return new VmdMotion
        {
            ModelName = "Subject",
            BoneKeyframes = boneKeys,
            MorphKeyframes = morphKeys
        };
    }

    private static SceneMotionAsset BuildSceneMotion(PortraitCameraSpec cam)
    {
        var sceneVmd = new VmdMotion
        {
            ModelName = "Camera",
            CameraKeyframes =
            [
                new VmdCameraKeyframe
                {
                    Frame = 0,
                    Distance = cam.Distance,
                    Interest = cam.LookAt,
                    Rotation = cam.Rotation,
                    ViewAngle = cam.ViewAngle,
                    Perspective = true
                }
            ],
            LightKeyframes =
            [
                new VmdLightKeyframe
                {
                    Frame = 0,
                    Color = PortraitLightColor,
                    Direction = PortraitLightDirection
                }
            ]
        };

        return SceneMotionAsset.FromMotion(
            sceneVmd,
            "morph-sheet-scene.vmd",
            new VmdWriteOptions { AnsiCodePage = 932 });
    }

    private static SceneProjectSession CreateTransientSession(
        SceneCompositionEditor layout,
        SceneLightingEditor lighting,
        IReadOnlyList<SceneActorMotion> actors,
        ProjectSettings settings,
        SceneMotionAsset sceneMotion)
    {
        try
        {
            return new SceneProjectSession(
                layout,
                lighting,
                actors,
                new PmaNoOpPhysicsProvider(),
                settings,
                sceneMotion: sceneMotion);
        }
        catch (SceneActorAnimationException)
        {
            throw new InvalidDataException("PMX skeleton or morph animation binding is invalid");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("failed to initialize morph sheet render session");
        }
    }

    private static byte[][] RenderTilesCpu(SceneProjectSession session, int totalTiles, int tileSize)
    {
        var tiles = new byte[totalTiles][];
        for (int f = 0; f < totalTiles; f++)
        {
            session.Seek((uint)f);
            var snapshot = session.CaptureRenderSnapshot();
            SceneCamera camera = YukioriRender.ResolveFallbackCamera(snapshot);
            tiles[f] = Raster.DrawRgba(snapshot.Scene, camera, tileSize, tileSize, 1);
        }
        return tiles;
    }

    private static (byte[][] Tiles, string AdapterName) RenderTilesModernV2(
        SceneProjectSession session,
        int totalTiles,
        int tileSize,
        string antialiasing,
        int shadowResolution)
    {
        bool hasPaletteReceiver = YukioriRender.HasPaletteReceiver(session);
        var boneIndicesByObject = YukioriRender.BuildBoneIndicesByObject(session);
        var quality = YukioriRender.BuildQuality(antialiasing, shadowResolution, hasPaletteReceiver);
        var renderReq = new ViewRenderRequest(tileSize, tileSize, quality);

        using var rendererHolder = YukioriRender.CreateHardwareRenderer(renderReq, boneIndicesByObject);
        var renderer = rendererHolder.Renderer;
        string adapterName = renderer.AdapterName;

        renderer.Capabilities.Validate(renderReq, capture: true);
        var sceneInputRequests = ViewSceneInputRequests.Capture(renderer);
        YukioriRender.PreflightRenderer(renderer, session, tileSize, tileSize, sceneInputRequests);

        var tiles = new byte[totalTiles][];
        for (int f = 0; f < totalTiles; f++)
        {
            session.Seek((uint)f);
            var snapshot = session.CaptureRenderSnapshot(sceneInputRequests);
            var offlineFrame = YukioriRender.BuildOfflineFrame(snapshot, f, f, tileSize, tileSize);
            using var lease = YukioriRender.CaptureCheckedAsync(renderer, offlineFrame, CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();

            if (renderer.ModernV2Statistics is not { Active: true, FallbackReason: null })
                throw new BackendUnavailable("Modern V2 inactive or pipeline fallback");

            tiles[f] = YukioriRender.CopyTightRgba(lease, tileSize, tileSize);
        }

        return (tiles, adapterName);
    }

    private static MorphSheetTileInput[] BuildTileInputs(
        List<MorphCatalogEntry> selected,
        byte[][] renderedTiles,
        int tileSize)
    {
        var inputs = new MorphSheetTileInput[selected.Count + 1];
        inputs[0] = new MorphSheetTileInput(
            TileIndex: 0,
            PmxIndex: null,
            LabelCode: "NEUTRAL",
            DisplayName: "Neutral",
            RiskFlags: Array.Empty<string>(),
            Width: tileSize,
            Height: tileSize,
            Rgba: renderedTiles[0]);

        for (int k = 1; k <= selected.Count; k++)
        {
            var entry = selected[k - 1];
            string displayName = string.IsNullOrWhiteSpace(entry.Name)
                ? $"morph_{entry.PmxIndex}"
                : entry.Name;
            inputs[k] = new MorphSheetTileInput(
                TileIndex: k,
                PmxIndex: entry.PmxIndex,
                LabelCode: $"f{entry.PmxIndex}",
                DisplayName: displayName,
                RiskFlags: entry.RiskFlags ?? Array.Empty<string>(),
                Width: tileSize,
                Height: tileSize,
                Rgba: renderedTiles[k]);
        }

        return inputs;
    }

    private static object[] BuildTileSummaries(
        MorphSheetPageResult[] pages,
        List<MorphCatalogEntry> selected,
        int tileSize)
    {
        var result = new List<object>(selected.Count + 1);
        int globalTileIndex = 0;

        foreach (var page in pages)
        {
            for (int localIndex = 0; localIndex < page.TileCount; localIndex++)
            {
                int col = localIndex % page.Cols;
                int row = localIndex / page.Cols;
                int x = col * tileSize;
                int y = row * tileSize;

                if (globalTileIndex == 0)
                {
                    result.Add(new
                    {
                        tileIndex = 0,
                        pmxIndex = (int?)null,
                        labelCode = "NEUTRAL",
                        name = "Neutral",
                        panel = "neutral",
                        cluster = "neutral",
                        coarseRegion = "neutral",
                        vertexCount = 0,
                        isSparseOverlay = false,
                        riskFlags = Array.Empty<string>(),
                        page = page.PageNumber,
                        col,
                        row,
                        x,
                        y,
                        width = tileSize,
                        height = tileSize
                    });
                }
                else
                {
                    var entry = selected[globalTileIndex - 1];
                    string name = string.IsNullOrWhiteSpace(entry.Name)
                        ? $"morph_{entry.PmxIndex}"
                        : entry.Name;
                    result.Add(new
                    {
                        tileIndex = globalTileIndex,
                        pmxIndex = (int?)entry.PmxIndex,
                        labelCode = $"f{entry.PmxIndex}",
                        name,
                        panel = entry.PanelName,
                        cluster = entry.Cluster,
                        coarseRegion = entry.CoarseRegion,
                        vertexCount = entry.VertexCount,
                        isSparseOverlay = entry.IsSparseOverlay,
                        riskFlags = entry.RiskFlags ?? Array.Empty<string>(),
                        page = page.PageNumber,
                        col,
                        row,
                        x,
                        y,
                        width = tileSize,
                        height = tileSize
                    });
                }

                globalTileIndex++;
            }
        }

        return result.ToArray();
    }

    private static object[] BuildCatalogSummaries(MorphModelAnalysis analysis)
    {
        var result = new object[analysis.Morphs.Length];
        for (int i = 0; i < analysis.Morphs.Length; i++)
        {
            var e = analysis.Morphs[i];
            result[i] = new
            {
                pmxIndex = e.PmxIndex,
                name = e.Name,
                englishName = e.EnglishName,
                controlPanel = (int)e.ControlPanel,
                panel = e.PanelName,
                morphType = e.MorphType,
                cluster = e.Cluster,
                coarseRegion = e.CoarseRegion,
                vertexCount = e.VertexCount,
                isHeadRelevant = e.IsHeadRelevant,
                isSparseOverlay = e.IsSparseOverlay,
                hasMaterialEffect = e.HasMaterialEffect,
                hasUvEffect = e.HasUvEffect,
                hasBoneEffect = e.HasBoneEffect,
                riskFlags = e.RiskFlags ?? Array.Empty<string>()
            };
        }
        return result;
    }

    private static PortraitCameraSpec ComputePortraitCamera(PmxModel model)
    {
        bool hasAllBounds = TryComputeAllVertexBounds(model, out var allMin, out var allMax);
        float totalHeight = hasAllBounds ? MathF.Max(allMax.Y - allMin.Y, 0f) : 0f;
        float totalWidth = hasAllBounds ? MathF.Max(allMax.X - allMin.X, 0f) : 0f;

        Vector3? headBonePos = FindHeadBonePosition(model);
        bool hasStandingHeadFloor = headBonePos is { } hb && float.IsFinite(hb.Y) && hb.Y > 2.0f;
        float headFloorY = hasStandingHeadFloor
            ? headBonePos!.Value.Y - MathF.Max(4.0f, 0.35f * totalHeight)
            : float.NegativeInfinity;

        bool hasFacialBounds = TryComputeFacialMaterialBounds(
            model,
            hasStandingHeadFloor,
            headFloorY,
            out var facialMin,
            out var facialMax,
            out bool hasFaceSurface);

        bool hasHeadBoneBounds = TryComputeHeadBoneVertexBounds(
            model,
            hasStandingHeadFloor,
            headFloorY,
            out var headMin,
            out var headMax,
            out Vector3? resolvedHeadBonePos);
        headBonePos ??= resolvedHeadBonePos;

        string source;
        Vector3 boxMin;
        Vector3 boxMax;

        bool facialSpansWholeBody = hasFacialBounds
            && totalHeight >= 10f
            && (facialMax.Y - facialMin.Y) > totalHeight * 0.50f;

        if (hasFacialBounds && hasFaceSurface && !facialSpansWholeBody)
        {
            source = "facial-materials";
            boxMin = facialMin;
            boxMax = facialMax;
        }
        else if (hasFacialBounds && !facialSpansWholeBody && !hasHeadBoneBounds)
        {
            source = "facial-materials";
            Vector3 c = 0.5f * (facialMin + facialMax);
            Vector3 half = 0.5f * (facialMax - facialMin);
            // Only eyes/brows/mouth matched without the face skin shell: pad modestly around them.
            float pad = MathF.Max(MathF.Max(half.X, half.Y) * 0.45f, 0.35f);
            boxMin = c - half - new Vector3(pad, pad, 0f);
            boxMax = c + half + new Vector3(pad, pad, 0f);
        }
        else if (hasHeadBoneBounds)
        {
            source = "head-bone";
            if (hasFacialBounds && !facialSpansWholeBody)
            {
                boxMin = Vector3.Min(headMin, facialMin);
                boxMax = Vector3.Max(headMax, facialMax);
            }
            else
            {
                boxMin = headMin;
                boxMax = headMax;
            }
        }
        else if (hasFacialBounds && headBonePos is { } hbPos)
        {
            source = "facial-materials";
            boxMin = new Vector3(facialMin.X, MathF.Max(facialMin.Y, hbPos.Y - 1.5f), facialMin.Z);
            boxMax = facialMax;
            if (boxMin.Y >= boxMax.Y)
            {
                boxMin = facialMin;
                boxMax = facialMax;
            }
        }
        else if (hasAllBounds)
        {
            if (totalHeight >= 8f && totalHeight > totalWidth * 1.8f
                && TryComputeUpperBounds(model, allMax.Y - totalHeight * 0.22f, out var upperMin, out var upperMax))
            {
                source = "upper-bounds";
                boxMin = upperMin;
                boxMax = upperMax;
            }
            else
            {
                source = "full-bounds";
                boxMin = allMin;
                boxMax = allMax;
            }
        }
        else
        {
            source = "default";
            boxMin = new Vector3(-1.2f, 13.8f, -1.2f);
            boxMax = new Vector3(1.2f, 16.2f, 1.2f);
        }

        Vector3 center = 0.5f * (boxMin + boxMax);
        Vector3 size = boxMax - boxMin;
        float faceWidth = MathF.Max(size.X, 0f);
        float faceHeight = MathF.Max(size.Y, 0f);
        float faceDepth = MathF.Max(size.Z, 0f);

        float halfFovTan = MathF.Tan((PortraitFovDegrees * 0.5f) * MathF.PI / 180f);
        float idealAbsDist = MathF.Max(MathF.Max(faceHeight, faceWidth), 1.0f) * 0.72f / halfFovTan;
        float minSafeDist = faceDepth * 0.75f + 0.5f;
        float clampedAbsDist = Math.Clamp(MathF.Max(idealAbsDist, minSafeDist), 1.5f, 500f);

        return new PortraitCameraSpec(
            Source: source,
            LookAt: center,
            Rotation: new Vector3(PortraitPitchRadians, 0f, 0f),
            Distance: -clampedAbsDist,
            ViewAngle: PortraitFovDegrees,
            BoxMin: boxMin,
            BoxMax: boxMax);
    }

    private static bool IsCollapsedOrBelowStandingHeadFloor(Vector3 p, bool hasFloor, float floorY) =>
        hasFloor && (p.LengthSquared() < 1e-4f || p.Y < floorY);

    private static Vector3? FindHeadBonePosition(PmxModel model)
    {
        for (int i = 0; i < model.Bones.Count; i++)
        {
            var bone = model.Bones[i];
            if ((IsHeadBoneName(bone.Name) || IsHeadBoneName(bone.EnglishName)) && IsFiniteBounded(bone.Position))
                return bone.Position;
        }
        return null;
    }

    private static bool TryComputeFacialMaterialBounds(
        PmxModel model,
        bool hasStandingHeadFloor,
        float headFloorY,
        out Vector3 min,
        out Vector3 max,
        out bool hasFaceSurface)
    {
        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        hasFaceSurface = false;

        if (model.Materials.Count == 0 || model.Faces.Count == 0 || model.Vertices.Count == 0)
            return false;

        var hints = PmxMaterialRoleHints.From(model);
        var filtMin = new Vector3(float.PositiveInfinity);
        var filtMax = new Vector3(float.NegativeInfinity);
        int filtHits = 0;
        bool filtFaceSurface = false;

        var rawMin = new Vector3(float.PositiveInfinity);
        var rawMax = new Vector3(float.NegativeInfinity);
        int rawHits = 0;
        bool rawFaceSurface = false;

        void AccumulateFacialVertex(int index, bool isFaceShell)
        {
            if ((uint)index >= (uint)model.Vertices.Count) return;
            Vector3 p = model.Vertices[index].Position;
            if (!IsFiniteBounded(p)) return;
            rawMin = Vector3.Min(rawMin, p);
            rawMax = Vector3.Max(rawMax, p);
            rawHits++;
            if (isFaceShell) rawFaceSurface = true;
            if (!IsCollapsedOrBelowStandingHeadFloor(p, hasStandingHeadFloor, headFloorY))
            {
                filtMin = Vector3.Min(filtMin, p);
                filtMax = Vector3.Max(filtMax, p);
                filtHits++;
                if (isFaceShell) filtFaceSurface = true;
            }
        }

        int faceStart = 0;
        for (int m = 0; m < model.Materials.Count; m++)
        {
            var mat = model.Materials[m];
            if (mat.FaceVertexCount < 0 || mat.FaceVertexCount % 3 != 0)
                return false;
            int faceCount = mat.FaceVertexCount / 3;
            if (faceCount > model.Faces.Count - faceStart)
                return false;

            if (faceCount > 0 && mat.Diffuse.W > 0.01f)
            {
                var evidence = hints.For(m, mat);
                if (IsFacialMaterial(mat, evidence, out bool isFaceShell))
                {
                    for (int f = faceStart; f < faceStart + faceCount; f++)
                    {
                        var tri = model.Faces[f];
                        AccumulateFacialVertex(tri.A, isFaceShell);
                        AccumulateFacialVertex(tri.B, isFaceShell);
                        AccumulateFacialVertex(tri.C, isFaceShell);
                    }
                }
            }

            faceStart += faceCount;
        }

        bool useFiltered = hasStandingHeadFloor && filtHits > 0;
        int vertHits = useFiltered ? filtHits : rawHits;
        if (vertHits < 3)
            return false;

        min = useFiltered ? filtMin : rawMin;
        max = useFiltered ? filtMax : rawMax;
        hasFaceSurface = useFiltered ? filtFaceSurface : rawFaceSurface;

        Vector3 span = max - min;
        return IsFinite(min) && IsFinite(max) && MathF.Max(span.X, span.Y) > 1e-4f;
    }

    private static bool IsFacialMaterial(
        PmxMaterial mat,
        PmxCharacterParts.Evidence evidence,
        out bool isFaceShell)
    {
        isFaceShell = false;

        if (evidence.Part is CharacterMaterialPart.Face)
        {
            isFaceShell = true;
            return true;
        }

        if (evidence.Part is CharacterMaterialPart.Eye
            or CharacterMaterialPart.EyeWhite
            or CharacterMaterialPart.EyeDetail
            or CharacterMaterialPart.Eyelid
            or CharacterMaterialPart.Expression
            or CharacterMaterialPart.BrowOrLash
            or CharacterMaterialPart.Mouth)
        {
            return true;
        }

        if (evidence.Role is MaterialSemanticRole.Face)
        {
            isFaceShell = true;
            return true;
        }

        if (evidence.Role is MaterialSemanticRole.Eye
            or MaterialSemanticRole.Eyebrow
            or MaterialSemanticRole.Eyelash)
        {
            return true;
        }

        if (evidence.Part == CharacterMaterialPart.Unknown && evidence.Role is null)
        {
            var byName = MaterialSemanticClassifier.Guess(mat.Name ?? string.Empty);
            var byEng = MaterialSemanticClassifier.Guess(mat.EnglishName ?? string.Empty);
            if (byName == MaterialSemanticRole.Face || byEng == MaterialSemanticRole.Face)
            {
                isFaceShell = true;
                return true;
            }
            if (byName is MaterialSemanticRole.Eye or MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash
                || byEng is MaterialSemanticRole.Eye or MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryComputeHeadBoneVertexBounds(
        PmxModel model,
        bool hasStandingHeadFloor,
        float headFloorY,
        out Vector3 min,
        out Vector3 max,
        out Vector3? headBonePosition)
    {
        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        headBonePosition = null;

        if (model.Bones.Count == 0 || model.Vertices.Count == 0)
            return false;

        var headOrEyeBones = new HashSet<int>();
        for (int i = 0; i < model.Bones.Count; i++)
        {
            var bone = model.Bones[i];
            if (IsHeadBoneName(bone.Name) || IsHeadBoneName(bone.EnglishName))
            {
                headOrEyeBones.Add(i);
                if (headBonePosition == null && IsFiniteBounded(bone.Position))
                    headBonePosition = bone.Position;
            }
            else if (IsEyeBoneName(bone.Name) || IsEyeBoneName(bone.EnglishName))
            {
                headOrEyeBones.Add(i);
            }
        }

        if (headOrEyeBones.Count == 0)
            return false;

        var filtMin = new Vector3(float.PositiveInfinity);
        var filtMax = new Vector3(float.NegativeInfinity);
        int filtHits = 0;
        var rawMin = new Vector3(float.PositiveInfinity);
        var rawMax = new Vector3(float.NegativeInfinity);
        int rawHits = 0;

        for (int v = 0; v < model.Vertices.Count; v++)
        {
            var vertex = model.Vertices[v];
            if (!IsFiniteBounded(vertex.Position)) continue;
            var ids = vertex.BoneIndices;
            var weights = vertex.BoneWeights;
            int n = Math.Min(ids.Count, weights.Count);
            float headWeight = 0f;
            float totalWeight = 0f;
            for (int k = 0; k < n; k++)
            {
                float w = weights[k];
                if (!float.IsFinite(w) || w <= 0f) continue;
                totalWeight += w;
                if (headOrEyeBones.Contains(ids[k]))
                    headWeight += w;
            }
            if (totalWeight > 0f && headWeight >= totalWeight * 0.5f)
            {
                rawMin = Vector3.Min(rawMin, vertex.Position);
                rawMax = Vector3.Max(rawMax, vertex.Position);
                rawHits++;
                if (!IsCollapsedOrBelowStandingHeadFloor(vertex.Position, hasStandingHeadFloor, headFloorY))
                {
                    filtMin = Vector3.Min(filtMin, vertex.Position);
                    filtMax = Vector3.Max(filtMax, vertex.Position);
                    filtHits++;
                }
            }
        }

        bool useFiltered = hasStandingHeadFloor && filtHits > 0;
        int hits = useFiltered ? filtHits : rawHits;
        if (hits < 3)
            return false;

        min = useFiltered ? filtMin : rawMin;
        max = useFiltered ? filtMax : rawMax;

        Vector3 span = max - min;
        return IsFinite(min) && IsFinite(max) && MathF.Max(span.X, span.Y) > 1e-4f;
    }

    private static bool TryComputeAllVertexBounds(PmxModel model, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        int hits = 0;
        for (int i = 0; i < model.Vertices.Count; i++)
        {
            Vector3 p = model.Vertices[i].Position;
            if (!IsFiniteBounded(p)) continue;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
            hits++;
        }
        return hits > 0 && IsFinite(min) && IsFinite(max);
    }

    private static bool TryComputeUpperBounds(PmxModel model, float minY, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        int hits = 0;
        for (int i = 0; i < model.Vertices.Count; i++)
        {
            Vector3 p = model.Vertices[i].Position;
            if (!IsFiniteBounded(p) || p.Y < minY) continue;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
            hits++;
        }
        if (hits < 3) return false;
        Vector3 span = max - min;
        return IsFinite(min) && IsFinite(max) && MathF.Max(span.X, span.Y) > 1e-4f;
    }

    private static bool IsHeadBoneName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        ReadOnlySpan<char> trimmed = name.AsSpan().Trim();
        return trimmed is "頭" or "头" || trimmed.Equals("head", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEyeBoneName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        ReadOnlySpan<char> trimmed = name.AsSpan().Trim();
        return trimmed is "左目" or "右目" or "左眼" or "右眼"
            || trimmed.Equals("Eye_L", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Eye_R", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFiniteBounded(Vector3 v) =>
        IsFinite(v)
        && MathF.Abs(v.X) <= MaxFiniteCoord
        && MathF.Abs(v.Y) <= MaxFiniteCoord
        && MathF.Abs(v.Z) <= MaxFiniteCoord;
}
