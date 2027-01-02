using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;
using static Workspace;

var cli = CliReport.Take(ref args, "Ydl.Pmm");
bool external = args is ["--pmx" or "--pmx-map" or "assets" or "bindings" or "legacy-inspect", ..];
try
{
    var selection = ExternalPmx.Read(ref args, cli);
    cli?.Select(args,
        "import-vmd", "export-vmd", "keys", "assets", "inspect", "import", "info",
        "diagnose", "preview", "apply", "compare", "undo", "export",
        "pma-classify", "export-pma", "init-pmm", "render-frames", "render-video", "video-presets", "render-morph-sheet",
        "bindings", "legacy-inspect", "observe", "camera", "blend", "seam", "impact", "retime-expression",
        "vmd-draft", "vmd-preview", "vmd-copy", "retime-preview", "retime-apply", "solve-preview", "solve-apply",
        "pipeline-preview", "pipeline-apply");
    if (args is ["mcp", ..]) return McpServer.Run(args[1..], selection);
    if (args is ["feedback", ..]) return FeedbackCli.Run(args[1..], selection);

    int? InputPage(string page, bool allowAuto = true)
    {
        cli?.At("arguments", 2);
        int? value = allowAuto && page == "auto" ? null : int.Parse(page);
        Require(value is null or 932 or 936, "expected auto, 932 or 936");
        cli?.At("open", 1);
        return value;
    }

    void Inspect(Template template)
    {
        if (cli == null) Print(template.Inspect());
        else if (template.MissingTextureCount > 0)
            cli.Success(new { sha256 = Hash(template.Bytes), actorCount = template.Doc.Models.Count,
                trackCount = template.Tracks.Count, codePage = template.Doc.AnsiCodePage,
                encoding = template.TextEvidence.Summary(), missingDependencies = template.MissingTextureCount });
        else cli.Success(new { sha256 = Hash(template.Bytes), actorCount = template.Doc.Models.Count,
            trackCount = template.Tracks.Count, codePage = template.Doc.AnsiCodePage, encoding = template.TextEvidence.Summary() });
    }

    switch (args)
    {
        case ["vmd-draft", var project, var motion, var draftRequest, var output]:
            MotionReturn.Draft(project, motion, draftRequest, output, selection, cli);
            break;
        case ["vmd-preview", ..]:
        case ["vmd-copy", ..]:
            MotionCopy.Run(args, selection, cli);
            break;
        case ["import-vmd", _, _]:
        case ["import-vmd", _, _, _]:
            Exchange.ImportFile(args[1], args[2], args.Length == 4 ? args[3] : null, cli);
            break;
        case ["export-vmd", _, _]:
        case ["export-vmd", _, _, "--motion-only"]:
            Exchange.ExportFile(args[1], args[2], args.Length == 4, cli);
            break;
        case ["splice-preview", _, _]:
        case ["splice-apply", _, _, _, _]:
            Splice.Run(args, selection);
            break;
        case ["timing-sample", _]:
        case ["timing-sample", _, "baked"]:
            Publish(args[1], TimingFixture.Create(args.Length == 3));
            break;
        case ["layers-preview", _, _]:
        case ["layers-apply", _, _, _, _]:
            Layers.Run(args, selection);
            break;
        case ["clip-extract", _, _, _]:
            MotionLibrary.Extract(args, selection);
            break;
        case ["clip-list", var folder]:
            MotionLibrary.List(folder);
            break;
        case ["clip-preview", _, _, _]:
        case ["clip-apply", _, _, _, _, _]:
            Retarget.Run(args, selection);
            break;
        case ["detach-sample", var destination, var order]:
            Publish(destination,DetachFixture.Create(order));
            break;
        case ["detach-preview", _, _]:
        case ["detach-apply", _, _, _, _]:
            Detach.Run(args, selection);
            break;
        case ["grip-sample", var destination, var mode]:
            Publish(destination,GripFixture.Create(mode));
            break;
        case ["grip-preview", _, _]:
        case ["grip-apply", _, _, _, _]:
            Grip.Run(args, selection);
            break;
        case ["handoff-sample", var destination]:
            Publish(destination,HandoffFixture.Create());
            break;
        case ["handoff-preview", _, _, _]:
        case ["handoff-apply", _, _, _, _, _]:
            Handoff.Run(args, selection);
            break;
        case ["continuity-sample", var destination]:
            Publish(destination, ContinuityFixture.Create());
            break;
        case ["snapshot", _, _]:
        case ["continuity", _, _, _, _, _]:
        case ["shot-preview", _, _, _]:
        case ["shot-apply", _, _, _, _, _]:
            Continuity.Run(args, selection);
            break;
        case ["camera-sample", var destination]:
            Publish(destination, ContactFixture.Create(animatedCamera:true));
            break;
        case ["contact-sample", var destination]:
            Publish(destination, ContactFixture.Create());
            break;
        case ["rhythm-sample", var target, var version]:
            Publish(target, RhythmFixture.Create(version));
            break;
        case ["impact-sample", var output]:
            Publish(output, Fixture.Impact());
            break;
        case ["feedback-sample", var output]:
            Publish(output, Fixture.Create(support:true));
            break;
        case ["sample", var output, "portraits", var layout]:
            Publish(output, Fixture.Portraits(layout));
            break;
        case ["sample", var output]:
            Publish(output, Fixture.Create());
            break;
        case ["legacy-inspect", _, _]:
        case ["legacy-inspect", _, _, _]:
            var legacy = LegacyInspect.Read(args[1], InputPage(args[2], allowAuto: false)!.Value, args.Length == 4 ? args[3] : null, cli);
            if (cli == null) Print(legacy);
            else cli.Success(legacy);
            break;
        case ["keys", _, _]:
        case ["keys", _, _, _]:
            KeyReadback.Run(args, args.Length == 4 ? InputPage(args[2]) : null, selection, cli);
            break;
        case ["bindings", var input, var page]:
            var bindings = BindingAudit.Report(input, InputPage(page), selection, cli);
            if (cli == null) Print(bindings);
            else cli.Success(bindings);
            break;
        case ["assets", var input, var page]:
            var inventory = ExternalPmx.Inventory(input, InputPage(page), selection, cli != null);
            if (cli == null) Print(inventory);
            else cli.Success(inventory);
            break;
        case ["inspect", _, _]:
        case ["inspect", _, _, "--allow-missing-dependencies"]:
            Inspect(new Template(args[1], InputPage(args[2]), selection: selection,
                allowMissingDependencies: args.Length == 4));
            break;
        case ["import", _, _, _, _]:
        case ["import", _, _, _, _, "--allow-missing-dependencies"]:
            string importInput = args[1], importPage = args[2], importPolicy = args[3], importOutput = args[4];
            bool allowMissing = args.Length == 6;
            cli?.At("arguments", 1);
            Require(Path.GetExtension(importInput).Equals(".pmm", StringComparison.OrdinalIgnoreCase), "expected PMM template");
            var source = new Template(importInput, InputPage(importPage), selection: selection,
                allowMissingDependencies: allowMissing);
            cli?.At("scope", 3, jsonInput: true);
            var scope = Load<Scope>(importPolicy);
            cli?.At("scope", 3);
            Plan.Validate(source, scope);
            cli?.At("save", 4);
            Save(importInput, importOutput, new(Format, Path.GetFileName(importInput), source.Doc.AnsiCodePage,
                Hash(source.Bytes), source.Files, scope, [],
                AllowMissingDependencies: allowMissing ? true : (bool?)null));
            Inspect(source);
            break;
        case ["advise", var project, var intent, var destination]:
            var take = Open(project, selection);
            var advice = Director.Advise(take.Current, take.Scope, Load<Intent>(intent));
            Publish(destination, Encode(advice.Proposal));
            Print(advice);
            break;
        case ["camera", var project, var requestPath]:
            var shot = Open(project, selection, cli);
            cli?.At("request", 2, jsonInput: true);
            var camQuery = Load<CameraQuery>(requestPath);
            cli?.At("camera", 2);
            var cam = CameraSafety.ReadDetailed(shot.Current, shot.Scope, shot.Revision, camQuery);
            if (cli == null) Print(cam.Report);
            else cli.Success(cam.Summary);
            break;
        case ["blend", var project, var requestPath]:
            BlendCommand.Run(project, requestPath, selection, cli);
            break;
        case ["observe", var project, var requestPath]:
            var observed = Open(project, selection, cli);
            cli?.At("request", 2, jsonInput: true);
            var obsRequest = Load<ObservationRequest>(requestPath);
            cli?.At("observe", 2);
            var obs = Observation.ReadDetailed(observed.Current, observed.Scope, observed.Revision, obsRequest);
            if (cli == null) Print(obs.Report);
            else cli.Success(obs.Summary);
            break;
        case ["info", var project]:
            var opened = Open(project, selection, cli);
            if (cli != null)
            {
                cli.Success(new { format = Format, revision = opened.Revision, actor = opened.Scope.Actor,
                    dependencyCount = opened.Book.Files.Count, stepCount = opened.Book.History.Length });
                break;
            }
            Print(new
            {
                opened.Book.Format, mode = "external", opened.Revision,
                usage = selection != null ? ExternalPmx.Notice : "Ydl.Pmm diagnose or preview. Move the sidecar, original PMM and all dependencies together, preserving relative paths.",
                opened.Book.TemplateName, opened.Book.Original, dependencies = opened.Book.Files, opened.Scope,
                clips = opened.Book.History.Where(s=>s.Clip!=null).Select(s=>new { digest=s.Clip!.Clip,s.Clip.Source })
            });
            break;
        case ["seam", var project, var requestPath]:
            var seamSession = Open(project, selection, cli);
            cli?.At("request", 2, jsonInput: true);
            var seamRequest = Load<SeamRequest>(requestPath);
            cli?.At("seam", 2);
            var seam = CurveSeam.ReviewDetailed(seamSession.Current, seamSession.Scope, seamSession.Revision, seamRequest);
            if (cli == null) Print(seam.Report);
            else cli.Success(seam.Summary);
            break;
        case ["diagnose", var project]:
            var session = Open(project, selection, cli);
            if (cli != null)
            {
                cli.At("diagnose");
                cli.Success(new { revision = session.Revision, actor = session.Scope.Actor,
                    keyCount = Plan.Diagnose(session.Current, session.Scope).Count() });
                break;
            }
            Print(new { session.Revision, session.Scope, tracks = Plan.Diagnose(session.Current, session.Scope), info = session.Current.Inspect() });
            break;
        case ["solve-preview", _, _]:
        case ["solve-apply", _, _, _, _]:
            FkSolve.Run(args, selection, cli);
            break;
        case ["retime-expression", _, _, _]:
        case ["retime-preview", _, _]:
        case ["retime-compare", _, _, _, _, _]:
        case ["retime-apply", _, _, _, _]:
            var timing = Open(args[1], selection, cli);
            cli?.At("timing", 2, jsonInput: true);
            var request = Load<RetimeRequest>(args[2]);
            cli?.At("plan", 2);
            var result = Retime.Apply(timing.Current, timing.Scope, request, preview: args[0] is "retime-preview" or "retime-expression");
            var updated = timing.Book with { History = [.. timing.Book.History, new Step(null, request)] };
            string approval = Hash(Encode(updated));
            string pmIn = Hash(timing.Current.Bytes), pmOut = Hash(result.Updated.Bytes);
            string? approvalToken = result.Allowed ? approval : null;
            if (args[0] == "retime-expression")
            {
                cli?.At("query", 3, jsonInput: true);
                var exprQuery = Load<ExpressionQuery>(args[3]);
                cli?.At("expression", 3);
                var expr = ExpressionTiming.ReadDetailed(timing.Current, result, exprQuery);
                if (cli == null)
                    Print(new { timing.Revision, token = approvalToken, pmIn, pmOut, expression = expr.Report });
                else cli.Success(new
                {
                    revision = timing.Revision, allowed = result.Allowed, token = approvalToken, pmIn, pmOut,
                    actor = expr.Actor, basis = expr.Basis, last = result.Last, newLast = result.NewLast,
                    conditionCount = expr.ConditionCount, pairedCount = expr.PairedCount,
                    insertedCount = expr.InsertedCount, reversalCount = expr.ReversalCount,
                    unpairedCount = expr.UnpairedCount,
                    togetherBeforeRuns = expr.TogetherBeforeRuns,
                    togetherAfterRuns = expr.TogetherAfterRuns,
                    togetherGainedSpans = expr.TogetherGainedSpans,
                    togetherLostSpans = expr.TogetherLostSpans,
                    togetherActiveInsertedSpans = expr.TogetherActiveInsertedSpans,
                    togetherOnsetShift = expr.TogetherOnsetShift
                });
                break;
            }
            if (args[0] != "retime-preview")
            {
                cli?.At("approval", 3);
                Require(approval == args[3], "stale preview");
                if (args[0] == "retime-apply")
                {
                    cli?.At("save", 4);
                    Save(args[1], args[4], updated);
                }
                else RetimeReview.Publish(timing.Current, timing.Scope, result, timing.Revision,
                    approval, args[4], Load<ReviewSelection>(args[5]));
            }
            if (cli == null)
                Print(new { timing.Revision, token = approvalToken, pmIn, pmOut, result.Scope, result.Report });
            else cli.Success(new
            {
                revision = timing.Revision, allowed = result.Allowed, token = approvalToken, pmIn, pmOut,
                last = result.Last, newLast = result.NewLast, shift = result.Mapping.Shift,
                changeCount = result.ChangeCount, markerCount = result.MarkerCount,
                protectionPassed = result.ProtectionPassed, surfacePassed = result.SurfacePassed
            });
            break;
        case ["impact", _, _, _]:
        case ["preview", _, _]:
        case ["apply", _, _, _, _]:
        case ["compare", _, _, _, _, _]:
            var loaded = Open(args[1], selection, cli);
            cli?.At("patch", 2, jsonInput: true);
            var edits = Load<Edit[]>(args[2]);
            cli?.At("plan", 2);
            var (data, changes) = Plan.Apply(loaded.Current, loaded.Scope, edits);
            var next = loaded.Book with { History = [.. loaded.Book.History, new Step(edits, null)] };
            string token = Hash(Encode(next));
            if (args[0] == "impact")
            {
                cli?.At("query", 3, jsonInput: true);
                var impactRequest = Load<ImpactRequest>(args[3]);
                cli?.At("impact", 3);
                var impact = PatchImpact.ReadDetailed(loaded.Current, loaded.Scope, data, impactRequest);
                if (cli == null)
                    Print(new { loaded.Revision, loaded.Scope.Actor, token, changes, pmIn = Hash(loaded.Current.Bytes),
                        pmOut = Hash(data), impact = impact.Report });
                else cli.Success(new
                {
                    revision = loaded.Revision, actor = loaded.Scope.Actor, token, editCount = changes.Count,
                    pmIn = Hash(loaded.Current.Bytes), pmOut = Hash(data),
                    start = impact.Start, end = impact.End, trackCount = impact.TrackCount,
                    worldChangedTraces = impact.WorldChangedTraces, localChangedTraces = impact.LocalChangedTraces,
                    worldChangedSamples = impact.WorldChangedSamples, localChangedSamples = impact.LocalChangedSamples,
                    unknownLocalSamples = impact.UnknownLocalSamples, substitutedSavedLight = impact.SubstitutedSavedLight
                });
                break;
            }
            if (args[0] != "preview")
            {
                cli?.At("approval", 3);
                Require(token == args[3], "stale preview");
                if (args[0] == "apply")
                {
                    cli?.At("save", 4);
                    Save(args[1], args[4], next);
                }
                else Compare(loaded.Current, data, args[4], args[5], report: cli);
            }
            if (cli == null)
                Print(new { loaded.Revision, loaded.Book.Original, loaded.Scope.Actor, token, changes, pmIn = Hash(loaded.Current.Bytes), pmOut = Hash(data) });
            else cli.Success(new { revision = loaded.Revision, token, editCount = changes.Count,
                pmIn = Hash(loaded.Current.Bytes), pmOut = Hash(data) });
            break;
        case ["undo", var project, var revision, var output]:
            var checkedBook = Open(project, selection, cli);
            cli?.At("approval", 2);
            Require(checkedBook.Revision == revision && checkedBook.Book.History.Length > 0, "undo mismatch");
            var prior = checkedBook.Book with { History = checkedBook.Book.History[..^1] };
            cli?.At("save", 3);
            Save(project, output, prior);
            cli?.Success(new { revision = Hash(Encode(prior)) });
            break;
        case ["export", var project, var output]:
            var saved = Open(project, selection, cli);
            cli?.At("save", 2);
            SameFolder(project, output, ".pmm");
            cli?.At("encode");
            var bytes = PmmWriter.ToBytes(saved.Current.Doc);
            Require(bytes.AsSpan().SequenceEqual(saved.Current.Bytes), "writer changed template");
            Parse(bytes, saved.Book.Page);
            cli?.At("save", 2);
            Publish(output, bytes);
            cli?.At("readback", 2);
            Require(File.ReadAllBytes(output).AsSpan().SequenceEqual(bytes), "saved bytes changed");
            Inspect(new Template(output, saved.Book.Page, selection: selection, expected: saved.Book.Files,
                allowMissingDependencies: saved.Book.AllowMissingDependencies == true));
            break;
        case ["pma-classify", ..]:
            PmaExport.RunClassify(args, selection, cli);
            break;
        case ["export-pma", ..]:
            PmaExport.RunExport(args, selection, cli);
            break;
        case ["init-pmm", ..]:
            Require(selection == null, "external PMX not supported by this command");
            var initPmmResult = InitPmm.Run(args, cli);
            if (cli == null) Print(initPmmResult);
            else cli.Success(initPmmResult);
            break;
        case ["render-frames", ..]:
            var renderFramesResult = YukioriRender.RunFrames(args, selection, cli);
            if (cli == null) Print(renderFramesResult);
            else cli.Success(renderFramesResult);
            break;
        case ["render-video", ..]:
            var renderVideoResult = YukioriRender.RunVideo(args, selection, cli);
            if (cli == null) Print(renderVideoResult);
            else cli.Success(renderVideoResult);
            break;
        case ["video-presets", ..]:
            var videoPresetsResult = YukioriRender.RunVideoPresets(args, selection, cli);
            if (cli == null) Print(videoPresetsResult);
            else cli.Success(videoPresetsResult);
            break;
        case ["render-morph-sheet", ..]:
            var renderMorphSheetResult = MorphSheetRenderer.RunCli(args, selection, cli);
            if (cli == null) Print(renderMorphSheetResult);
            else cli.Success(renderMorphSheetResult);
            break;
        case ["pipeline-preview", _, _]:
        case ["pipeline-apply", _, _, _, _]:
            Pipeline.Run(args, selection, cli);
            break;
        default: throw new ArgumentException("[--pmx actor record absolute-file.pmx ...] [--pmx-map manifest.json ...] keys project query.json | keys pmm auto|932|936 query.json | assets pmm auto|932|936 | bindings pmm page | legacy-inspect pmm page [metadata.json] | vmd-draft project source.vmd request.json new.json | vmd-preview project request.json [--model-header shortName] [--codepage 932|936] [--skip-unencodable-tracks] | vmd-copy project request.json token --accept-loss new.vmd [--model-header shortName] [--codepage 932|936] [--skip-unencodable-tracks] | import-vmd vmd new.ydlp [locks.json] | export-vmd project new.vmd [--motion-only] | solve-preview project request.json | solve-apply project request.json token new.ydlp | splice-preview project request.json | splice-apply project request.json token new.ydlp | pipeline-preview project pipeline.json | pipeline-apply project pipeline.json token new.ydlp | retime-preview project timing.json | retime-expression project timing.json query.json | retime-compare project timing.json token newDir selection.json | retime-apply project timing.json token new.ydlp | inspect pmm page [--allow-missing-dependencies] | import pmm page scope.json new.ydlp [--allow-missing-dependencies] | impact-sample new.pmm | feedback-sample new.pmm | feedback summary|query-range|audit|preview|confirm ... | layers-preview project scene.ydl | layers-apply project scene.ydl token new.ydlp | clip-list folder | clip-extract project request new.ydlm | clip-preview project clip placement | clip-apply project clip placement token new.ydlp | grip-sample new.pmm middle|tail | grip-preview project request.json | grip-apply project request.json token output | detach-sample new.pmm parent-first|child-first | detach-preview project request.json | detach-apply project request.json token output | handoff-sample new.pmm | handoff-preview project snapshot scene.ydl | handoff-apply project snapshot scene.ydl token output | continuity-sample new.pmm | snapshot project shot.json | continuity project snapshot nextProject nextSnapshot seam.json | shot-preview project snapshot patch | shot-apply project snapshot patch token output | camera-sample new.pmm | contact-sample new.pmm | rhythm-sample new.pmm natural|shuffle|slide | camera project request.json | blend project request.json | observe project request.json | info project | seam project request.json | diagnose project | advise project intent.json new.json | preview project edits.json | impact project edits.json selection.json | compare project edits.json token newDir 20,30,34 | apply project edits.json token new.ydlp | undo project revision new.ydlp | export project new.pmm | pma-classify project | pma-classify pmm page | export-pma project new.pma [--physics Bullet|BepuMmd|Bepu] [--style id] [--model-style actor=id] [--role actor=spec] [--model-header actor=name] [--indoor-lights] [--allow-missing-dependencies] [--verify] | export-pma pmm page new.pma [options...] | init-pmm recipe.json new.pmm [--emit-pmx-map new.json] | render-frames project|pma request.json newDir | render-frames pmm page request.json newDir | render-video project|pma request.json new.mp4|.avi | render-video pmm page request.json new.mp4|.avi | video-presets [project|pma] | video-presets pmm page | render-morph-sheet model.pmx|project.ydlp request.json output | render-morph-sheet pmm page request.json output");
    }
    return 0;
}
catch (PmmText.Failure ex)
{
    if (cli != null)
    {
        cli.At("encoding", 2);
        return cli.Fail(ex);
    }
    Console.Error.WriteLine(System.Text.Encoding.UTF8.GetString(Encode(new { error = ex.Message, encoding = ex.Detail })));
    return 1;
}
catch (Exception ex) when (cli != null)
{
    return cli.Fail(ex);
}
catch (Exception) when (args is ["retime-expression", ..])
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "invalid expression query, timing or project" }));
    return 1;
}
catch (Exception) when (args is ["impact", ..])
{
    // Do not expose file names or model binding details from a failed query.
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "invalid impact request, patch or project" }));
    return 1;
}
catch (MotionCopy.Conflict ex)
{
    Console.Error.WriteLine(System.Text.Encoding.UTF8.GetString(Encode(new
    {
        error = ex.Message, conflicts = ex.Issues, alternative = MotionCopy.Native
    })));
    return 1;
}
catch (SolveFailure ex)
{
    Console.Error.WriteLine(System.Text.Encoding.UTF8.GetString(Encode(new { error = ex.Message, ex.Evidence })));
    return 1;
}
catch (BindingFailure ex)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = ex.Message, binding = ex.Detail }));
    return 1;
}
catch (Exception ex)
{
    string error = external ? ex switch
    {
        InvalidDataException => ex.Message,
        JsonException j => SafeExternalJsonError(j, "invalid project or request JSON"),
        _ => "external binding or command failed"
    } : args is ["pma-classify" or "export-pma", ..] ? ex switch
    {
        IOException or UnauthorizedAccessException => "input or output file not found or inaccessible",
        JsonException j when IsUnmappedPropertyException(j) || TryGetSafeUnmappedMessage(j, out _) => SafeExternalJsonError(j, "invalid JSON input"),
        _ => ex.Message
    } : args is ["init-pmm" or "render-frames" or "render-video" or "video-presets" or "render-morph-sheet", ..] ? ex switch
    {
        IOException or UnauthorizedAccessException => "input or output file not found or inaccessible",
        JsonException j => SafeExternalJsonError(j, "invalid JSON input"),
        BackendUnavailable => "modern-v2 required: " + ex.Message,
        InvalidDataException or ArgumentException => ex.Message,
        _ => "command failed"
    } : args is ["pipeline-preview" or "pipeline-apply", ..] ? ex switch
    {
        IOException or UnauthorizedAccessException => "input or output file not found or inaccessible",
        JsonException j => SafeExternalJsonError(j, "invalid pipeline request JSON"),
        InvalidDataException or ArgumentException => ex.Message,
        _ => "pipeline failed"
    } : ex is JsonException jsonEx && (IsUnmappedPropertyException(jsonEx) || TryGetSafeUnmappedMessage(jsonEx, out _))
        ? SafeExternalJsonError(jsonEx, "invalid JSON input")
        : ex.Message;
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error }));
    return 1;
}

partial class Program
{
    // Dictionary / map properties whose child JSON keys are arbitrary user input (paths, bone/morph names, etc.).
    static readonly HashSet<string> UserKeyedMapProperties = new(StringComparer.Ordinal)
    {
        "files",
        "initialMorphs",
        "initialBonePoses",
        "ik",
        "outsideParents",
        "modelStyles",
        "roles",
        "modelHeaders",
        "modelSha256ByActor",
        "overrides",
        "fields",
    };

    static bool IsIdentStart(char c) => char.IsAsciiLetter(c) || c == '_';
    static bool IsIdentPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    static List<string> ExtractSingleQuotedIdentifiers(string text, int maxCount)
    {
        var result = new List<string>();
        for (int i = 0; i < text.Length && result.Count < maxCount; i++)
        {
            if (text[i] != '\'') continue;
            int start = i + 1;
            if (start >= text.Length || !IsIdentStart(text[start])) continue;
            int end = start + 1;
            while (end < text.Length && IsIdentPart(text[end])) end++;
            if (end < text.Length && text[end] == '\'' && end - start <= 64)
            {
                result.Add(text[start..end]);
                i = end;
            }
        }
        return result;
    }

    internal static string? SafeSchemaPath(string? path, bool dropLastProperty = false)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '$') return null;
        var segments = new List<(string Text, bool IsProperty)>();
        int i = 1;
        bool truncatedAtMap = false;
        bool hasUnparsedTail = false;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                int start = i + 1;
                if (start >= path.Length || !IsIdentStart(path[start]))
                {
                    hasUnparsedTail = true;
                    break;
                }
                int end = start + 1;
                while (end < path.Length && IsIdentPart(path[end])) end++;
                if (end - start > 32 || (end < path.Length && path[end] != '.' && path[end] != '['))
                {
                    hasUnparsedTail = true;
                    break;
                }
                string name = path[start..end];
                segments.Add(("." + name, true));
                i = end;
                if (UserKeyedMapProperties.Contains(name))
                {
                    if (i < path.Length) truncatedAtMap = true;
                    break;
                }
            }
            else if (path[i] == '[')
            {
                int start = i + 1;
                int end = start;
                while (end < path.Length && char.IsAsciiDigit(path[end])) end++;
                if (end == start || end - start > 9 || end >= path.Length || path[end] != ']')
                {
                    hasUnparsedTail = true;
                    break;
                }
                segments.Add((path[i..(end + 1)], false));
                i = end + 1;
            }
            else
            {
                hasUnparsedTail = true;
                break;
            }
        }

        if (hasUnparsedTail)
        {
            if (!dropLastProperty || (path[i] != '[' && path[i] != '.')) return null;
        }
        else if (dropLastProperty && !truncatedAtMap)
        {
            if (segments.Count > 0 && segments[^1].IsProperty)
                segments.RemoveAt(segments.Count - 1);
        }

        return segments.Count == 0 ? "$" : "$" + string.Concat(segments.Select(s => s.Text));
    }

    internal const string SafeUnmappedMessageKey = "YdlSafeUnmappedMessage";

    // Used ONLY with hardcoded compile-time constant schema diagnostics — never user input.
    internal static JsonException SafeUnmappedProperty(string message)
    {
        var ex = new JsonException(message);
        ex.Data[SafeUnmappedMessageKey] = message;
        return ex;
    }

    internal static bool TryGetSafeUnmappedMessage(JsonException j, out string message)
    {
        if (j.Data.Contains(SafeUnmappedMessageKey)
            && j.Data[SafeUnmappedMessageKey] is string safeMsg
            && !string.IsNullOrWhiteSpace(safeMsg))
        {
            message = safeMsg;
            return true;
        }
        message = "";
        return false;
    }

    internal static bool IsUnmappedPropertyException(JsonException j)
    {
        string msg = j.Message ?? "";
        return msg.Contains("could not be mapped", StringComparison.Ordinal) ||
               msg.Contains("Unmapped", StringComparison.Ordinal);
    }

    static Type UnwrapNullable(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    static bool IsDictionaryType(Type type)
    {
        if (typeof(IDictionary).IsAssignableFrom(type)) return true;
        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            if (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
                return true;
        }
        foreach (var iface in type.GetInterfaces())
        {
            if (!iface.IsGenericType) continue;
            var def = iface.GetGenericTypeDefinition();
            if (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
                return true;
        }
        return false;
    }

    static Type? TryGetSequenceElementType(Type type)
    {
        if (type == typeof(string) || IsDictionaryType(type) || typeof(JsonNode).IsAssignableFrom(type))
            return null;
        if (type.IsArray)
            return type.GetArrayRank() == 1 ? type.GetElementType() : null;
        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            if (def == typeof(IReadOnlyList<>) || def == typeof(IList<>) || def == typeof(IEnumerable<>))
                return type.GetGenericArguments()[0];
        }
        Type? enumerableElement = null;
        foreach (var iface in type.GetInterfaces())
        {
            if (!iface.IsGenericType) continue;
            var def = iface.GetGenericTypeDefinition();
            if (def == typeof(IReadOnlyList<>) || def == typeof(IList<>))
                return iface.GetGenericArguments()[0];
            if (def == typeof(IEnumerable<>))
                enumerableElement ??= iface.GetGenericArguments()[0];
        }
        return enumerableElement;
    }

    static bool IsNonDtoType(Type type)
    {
        if (type.IsPrimitive || type.IsEnum || type.IsArray) return true;
        if (type == typeof(object) || type == typeof(string) || type == typeof(decimal)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset)
            || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan)
            || type == typeof(Guid) || type == typeof(Uri) || type == typeof(Version)
            || type == typeof(Half) || type == typeof(Int128) || type == typeof(UInt128)
            || type == typeof(JsonElement) || type == typeof(JsonDocument)
            || typeof(JsonNode).IsAssignableFrom(type))
            return true;
        if (IsDictionaryType(type) || typeof(IEnumerable).IsAssignableFrom(type)) return true;
        if (type.IsDefined(typeof(JsonConverterAttribute), inherit: true)) return true;
        return false;
    }

    static bool IsSerializableDtoProperty(PropertyInfo prop)
    {
        if (prop.GetIndexParameters().Length > 0) return false;
        if (prop.SetMethod is not { IsPublic: true }) return false;
        var ignore = prop.GetCustomAttribute<JsonIgnoreAttribute>();
        if (ignore is { Condition: JsonIgnoreCondition.Always }) return false;
        return true;
    }

    static string GetJsonPropertyName(PropertyInfo prop) =>
        prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
        ?? JsonNamingPolicy.CamelCase.ConvertName(prop.Name);

    static bool HasSerializableDtoProperties(Type type)
    {
        if (IsNonDtoType(type)) return false;
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (IsSerializableDtoProperty(prop)) return true;
        }
        return false;
    }

    internal static Type? ResolveSchemaType(Type? rootType, string? safeParentPath)
    {
        if (rootType is null) return null;
        Type current = UnwrapNullable(rootType);
        if (string.IsNullOrEmpty(safeParentPath) || safeParentPath == "$")
            return HasSerializableDtoProperties(current) ? current : null;
        if (safeParentPath[0] != '$') return null;

        int i = 1;
        while (i < safeParentPath.Length)
        {
            if (safeParentPath[i] == '.')
            {
                if (IsNonDtoType(current)) return null;
                int start = i + 1;
                int end = start;
                while (end < safeParentPath.Length && safeParentPath[end] != '.' && safeParentPath[end] != '[')
                    end++;
                if (end == start) return null;
                string propName = safeParentPath[start..end];
                PropertyInfo? match = null;
                foreach (var prop in current.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!IsSerializableDtoProperty(prop)) continue;
                    if (string.Equals(GetJsonPropertyName(prop), propName, StringComparison.Ordinal))
                    {
                        match = prop;
                        break;
                    }
                }
                if (match is null) return null;
                current = UnwrapNullable(match.PropertyType);
                i = end;
            }
            else if (safeParentPath[i] == '[')
            {
                int start = i + 1;
                int end = start;
                while (end < safeParentPath.Length && char.IsAsciiDigit(safeParentPath[end])) end++;
                if (end == start || end >= safeParentPath.Length || safeParentPath[end] != ']') return null;
                Type? elem = TryGetSequenceElementType(current);
                if (elem is null) return null;
                current = UnwrapNullable(elem);
                i = end + 1;
            }
            else
            {
                return null;
            }
        }

        return HasSerializableDtoProperties(current) ? current : null;
    }

    internal static string? AllowedJsonProperties(Type? dtoType, int maxCount = 24)
    {
        if (dtoType is null || maxCount <= 0) return null;
        Type type = UnwrapNullable(dtoType);
        if (IsNonDtoType(type)) return null;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        bool truncated = false;
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!IsSerializableDtoProperty(prop)) continue;
            string jsonName = GetJsonPropertyName(prop);
            if (!seen.Add(jsonName)) continue;
            if (names.Count >= maxCount)
            {
                truncated = true;
                break;
            }
            names.Add(jsonName);
        }
        if (names.Count == 0) return null;
        string joined = string.Join(", ", names);
        return truncated ? joined + ", ..." : joined;
    }

    static string? ExtractExpectedSimpleTypeName(string msg)
    {
        const string marker = "contained in type '";
        int start = msg.LastIndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += marker.Length;
        int end = msg.IndexOf('\'', start);
        if (end <= start) return null;
        string fullName = msg[start..end];
        int bracket = fullName.IndexOf('[');
        if (bracket >= 0) fullName = fullName[..bracket];
        int lastSep = fullName.LastIndexOfAny(['.', '+']);
        string simple = lastSep >= 0 ? fullName[(lastSep + 1)..] : fullName;
        return simple.Length > 0 ? simple : null;
    }

    internal static string SafeExternalJsonError(JsonException j, string prefix)
    {
        // Case B0 (checked first): Custom-converter unmapped property with hardcoded compile-time message
        // (never echoes any unknown user key).
        if (TryGetSafeUnmappedMessage(j, out string safeUnmapped))
            return $"{prefix}: {safeUnmapped}";

        string msg = j.Message ?? "";

        // Case B: STJ built-in unmapped / unexpected JSON property (never echo the unknown property name,
        // even if the unknown key itself mimics other STJ error phrases).
        if (IsUnmappedPropertyException(j))
        {
            string? parentPath = SafeSchemaPath(j.Path, dropLastProperty: true);
            Type? rootType = j.Data.Contains("YdlDtoType") ? j.Data["YdlDtoType"] as Type : null;
            Type? targetType = parentPath != null ? ResolveSchemaType(rootType, parentPath) : null;
            string? expectedTypeName = ExtractExpectedSimpleTypeName(msg);
            if (expectedTypeName != null && (targetType == null || !string.Equals(targetType.Name, expectedTypeName, StringComparison.Ordinal)))
                targetType = null;
            string? allowed = AllowedJsonProperties(targetType);
            if (parentPath != null && parentPath != "$")
            {
                return allowed != null
                    ? $"{prefix}: unexpected property at {parentPath} (allowed: {allowed})"
                    : $"{prefix}: unexpected property at {parentPath}";
            }
            return allowed != null
                ? $"{prefix}: unexpected property (allowed: {allowed})"
                : $"{prefix}: unexpected property";
        }

        // Case A: Missing required properties (single-quoted names originate from C# DTO definitions).
        const string missingMarker = "' was missing required properties";
        if (msg.StartsWith("JSON deserialization for type '", StringComparison.Ordinal))
        {
            int missingIdx = msg.IndexOf(missingMarker, StringComparison.Ordinal);
            if (missingIdx >= 0)
            {
                string tail = msg[(missingIdx + missingMarker.Length)..];
                var names = ExtractSingleQuotedIdentifiers(tail, maxCount: 8);
                if (names.Count > 0)
                {
                    string? path = SafeSchemaPath(j.Path);
                    string list = string.Join(", ", names);
                    return path != null && path != "$"
                        ? $"{prefix}: missing required properties ({list}) at {path}"
                        : $"{prefix}: missing required properties ({list})";
                }
            }
        }

        // Case C: Invalid value or conversion error at a known mapped schema path.
        string? safePath = SafeSchemaPath(j.Path);
        if (safePath != null && safePath != "$")
            return $"{prefix}: invalid value at {safePath}";

        // Case D: Syntax or root-level JSON error with line/byte location.
        if (j.LineNumber is >= 0 and long line && j.BytePositionInLine is >= 0 and long col)
            return $"{prefix} (line {line + 1}, byte {col})";

        return prefix;
    }
}
