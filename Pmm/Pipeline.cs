using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;
using static Workspace;

sealed record PipelineStepSpec(string Kind, JsonElement Request);

sealed record PipelineDiagnosticSpec(string Kind, JsonElement Request);

sealed record PipelineRequest(
    string Revision,
    PipelineStepSpec[] Steps,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PipelineDiagnosticSpec[]? Diagnostics = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ModelSha256ByActor = null);

static class Pipeline
{
    const string ApprovalDomain = "YDL-Pipeline/1";
    const int MaxSteps = 32;
    const int MaxDiagnostics = 16;

    static readonly JsonDocumentOptions StrictDocOptions = new() { AllowDuplicateProperties = false };

    sealed record PipelineStepSummary(
        int Index,
        string Kind,
        string NextRevision,
        string PmIn,
        string PmOut,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OpCount = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DeclaredCutsAdded = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Actor = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EditCount = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AddedKeys = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Last = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? NewLast = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ChangeCount = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MarkerCount = null);

    sealed record BlendPairsOutcome(
        object Report,
        long CombinedCrosses,
        long PermittedCrosses,
        long UncertainPairs,
        long CombinationOnlyCrosses);

    sealed record BlendOutcome(object Report, object Summary);

    internal sealed record PipelineOutcome(
        string BaseRevision,
        string NextRevision,
        string ApprovalToken,
        Book FinalBook,
        int StepCount,
        int DiagnosticCount,
        object[] Steps,
        object[] Diagnostics,
        object[] DiagnosticSummaries);

    static JsonObject CloneObject(JsonElement element, string errorMessage)
    {
        Require(element.ValueKind == JsonValueKind.Object, errorMessage);
        var parsed = JsonNode.Parse(element.GetRawText(), nodeOptions: null, documentOptions: StrictDocOptions);
        if (parsed is not JsonObject obj)
            throw new InvalidDataException(errorMessage);
        return obj;
    }

    static T DecodeStrict<T>(JsonObject obj)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(obj);
        using var doc = JsonDocument.Parse(utf8, StrictDocOptions);
        return Decode<T>(doc.RootElement) ?? throw new InvalidDataException("empty JSON object");
    }

    static T DecodeStrict<T>(JsonElement element)
    {
        using var doc = JsonDocument.Parse(element.GetRawText(), StrictDocOptions);
        return Decode<T>(doc.RootElement) ?? throw new InvalidDataException("empty JSON object");
    }

    static void EnsureOrInjectRevision(JsonObject obj, string expectedRevision, string mismatchMessage)
    {
        if (!obj.TryGetPropertyValue("revision", out JsonNode? revNode))
        {
            obj["revision"] = expectedRevision;
            return;
        }
        if (revNode is JsonValue val && val.TryGetValue<string>(out string? explicitRev) &&
            string.Equals(explicitRev, expectedRevision, StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidDataException(mismatchMessage);
    }

    static void EnsureOrInjectNestedPoseIntentRevision(JsonObject obj, string expectedRevision, string mismatchMessage)
    {
        if (obj.TryGetPropertyValue("poseIntent", out JsonNode? piNode) && piNode is JsonObject piObj)
            EnsureOrInjectRevision(piObj, expectedRevision, mismatchMessage);
    }

    static void InjectSpliceActorHashesIfOmitted(JsonObject obj, Template scene, Scope scope)
    {
        if (obj.ContainsKey("modelSha256") || obj.ContainsKey("modelSha256ByActor"))
            return;

        if (obj.TryGetPropertyValue("actor", out JsonNode? actorNode) &&
            actorNode is JsonValue actorVal &&
            actorVal.TryGetValue<int>(out int reqActor) &&
            scope.AllowsActor(reqActor) &&
            scene.ModelHashes.TryGetValue(reqActor, out string? actorHash))
        {
            obj["modelSha256"] = actorHash;
        }

        var mapObj = new JsonObject();
        foreach (int actorId in scope.EffectiveActors().Order())
        {
            if (scene.ModelHashes.TryGetValue(actorId, out string? hash))
                mapObj[actorId.ToString(CultureInfo.InvariantCulture)] = hash;
        }
        obj["modelSha256ByActor"] = mapObj;
    }

    static void InjectBlendModelHashIfOmitted(JsonObject obj, Template scene, Scope scope)
    {
        if (obj.ContainsKey("modelSha256"))
            return;
        if (obj.TryGetPropertyValue("actor", out JsonNode? actorNode) &&
            actorNode is JsonValue actorVal &&
            actorVal.TryGetValue<int>(out int reqActor) &&
            scope.AllowsActor(reqActor) &&
            scene.ModelHashes.TryGetValue(reqActor, out string? actorHash))
        {
            obj["modelSha256"] = actorHash;
        }
    }

    static int[] SelectBlendFaces(PmxModel model, BlendRequest r)
    {
        Require((r.Faces == null) != (r.Region == null), "select faces or one rest region");
        if (r.Region is not { } region)
        {
            var list = r.Faces!;
            Require(list.Distinct().Count() == list.Length && list.All(i => i >= 0 && i < model.Faces.Count), "invalid blend faces");
            return list.Order().ToArray();
        }
        region.Validate();
        var min = new Vector3(region.Min);
        var max = new Vector3(region.Max);
        return Enumerable.Range(0, model.Faces.Count).Where(i =>
        {
            var f = model.Faces[i];
            var a = model.Vertices[f.A].Position;
            var b = model.Vertices[f.B].Position;
            var c = model.Vertices[f.C].Position;
            var low = Vector3.Min(a, Vector3.Min(b, c));
            var high = Vector3.Max(a, Vector3.Max(b, c));
            return high.X >= min.X && high.Y >= min.Y && high.Z >= min.Z &&
                low.X <= max.X && low.Y <= max.Y && low.Z <= max.Z;
        }).ToArray();
    }

    static string BlendOrigin(BlendHit[] hits)
    {
        if (hits[^1].State == "cross")
        {
            if (hits[0].State == "cross") return "preexisting";
            if (hits.Skip(1).SkipLast(1).Any(h => h.State == "cross")) return "single-also-crosses";
            return hits.All(h => h.Known) ? "combination-only" : "origin-unknown";
        }
        if (!hits[^1].Known) return "unresolved";
        if (hits[0].State == "cross") return "cleared";
        return hits.All(h => h.Known) ? "single-only" : "unresolved";
    }

    static BlendPairsOutcome EvaluateBlendPairs(PmxModel model, int[] faces, BlendSurface[] variants, HashSet<BlendPair> allow, long take)
    {
        var evidence = new List<object>();
        long adjacent = 0, visited = 0, uncertain = 0, combinedCrosses = 0, permitted = 0, combinationOnly = 0;
        for (int i = 0; i < faces.Length && visited < take; i++)
        for (int j = i + 1; j < faces.Length && visited < take; j++)
        {
            visited++;
            int a = faces[i], b = faces[j];
            if (BlendCommand.Adjacent(model.Faces[a], model.Faces[b])) { adjacent++; continue; }
            var hits = variants.Select(v => BlendIntersection.Test(v.Faces[i], v.Faces[j])).ToArray();
            if (hits.All(h => h.State == "apart")) continue;
            bool allowed = allow.Contains(new(a, b));
            if (hits.Any(h => !h.Known)) uncertain++;
            string origin = BlendOrigin(hits);
            if (hits[^1].State == "cross")
            {
                combinedCrosses++;
                if (allowed) permitted++;
                if (origin == "combination-only") combinationOnly++;
            }
            evidence.Add(new { a, b, allowed, origin, baseline = hits[0], singles = hits[1..^1], combined = hits[^1] });
        }
        return new(
            new { visited, adjacent, tested = visited - adjacent, uncertain, combinedCrosses, permitted, evidence },
            combinedCrosses, permitted, uncertain, combinationOnly);
    }

    static BlendOutcome EvaluateBlend(Template scene, Scope scope, string revision, BlendRequest r)
    {
        Require(r.Revision == revision && scope.AllowsActor(r.Actor) && r.ModelSha256 == ModelProfile.ModelHash(scene, r.Actor),
            "stale blend binding");
        Require(r.Start >= scope.Start && r.End <= scope.End && r.End > r.Start &&
            r.End - 1 <= Clock.Last(scene.Doc, Clock.Tracks(scene)), "invalid blend window");
        var actor = scene.Doc.Models.Single(m => m.Index == r.Actor);
        var model = scene.Models[r.Actor].Model;
        var weights = r.Weights;
        if (weights is null) throw new InvalidDataException("need distinct morph tracks");
        Require(weights.Length >= 2 && weights.All(w => w is not null) &&
            weights.Select(w => w.Track).Distinct().Count() == weights.Length, "need distinct morph tracks");
        foreach (var w in weights)
        {
            if (w.Track is null) throw new InvalidDataException("invalid blend weight, type or track binding");
            Require(w.Weight is > 0 and <= 1 && w.Track.StartsWith($"m{r.Actor}/f", StringComparison.Ordinal) &&
                scope.Tracks.Contains(w.Track) &&
                scene.Tracks.TryGetValue(w.Track, out var morphTrack) && morphTrack.Length > 0 &&
                morphTrack[0] is PmmMorphKeyframe && scene.Bound(w.Track).PmxIndex == w.PmxIndex &&
                model.Morphs[w.PmxIndex].Type == PmxMorphType.Position,
                "invalid blend weight, type or track binding");
        }

        var faces = SelectBlendFaces(model, r);
        Require(faces.Length >= 2, "need at least two selected faces");
        var allow = new HashSet<BlendPair>();
        foreach (var p in r.Allow ?? [])
            Require(p != null && p.A < p.B && Array.BinarySearch(faces, p.A) >= 0 && Array.BinarySearch(faces, p.B) >= 0 &&
                !BlendCommand.Adjacent(model.Faces[p.A], model.Faces[p.B]) && allow.Add(p), "invalid allowed pair");
        int variants = weights.Length + 2;
        long evaluations = checked((long)(r.End - r.Start) * variants);
        long vertexWork = checked(evaluations * (long)model.Vertices.Count);
        Require(vertexWork > 0 && vertexWork <= r.MaxVertices, $"blend vertex budget (required {vertexWork}, max {r.MaxVertices})");
        long faceWork = checked(evaluations * faces.Length);
        long maxFaces = r.MaxFaces ?? r.MaxVertices;
        Require(faceWork <= maxFaces, $"blend face budget (required {faceWork}, max {maxFaces})");
        long total = (long)faces.Length * (faces.Length - 1) / 2;
        long take = Math.Min(total, r.MaxPairs / evaluations);
        Require(take > 0, "blend pair budget");
        var vertices = faces.SelectMany(f =>
        {
            var t = model.Faces[f];
            return new[] { t.A, t.B, t.C };
        }).Distinct().Order().ToArray();

        var tracks = weights.Select(w => w.Track).ToArray();
        var profile = ModelProfile.Measure(scene, actor, new(r.Actor, tracks, r.Start, r.End,
            Regions: r.Region == null ? null : [r.Region]));
        var original = tracks.Select(t => MorphTiming.Evaluator(t, scene.Tracks[t])).ToArray();
        var samples = Enumerable.Range(-1, variants).Select(index => BlendSurface.Sample(scene, actor, r, faces, vertices, index)).ToArray();
        var results = new List<object>();
        long combinedCrosses = 0, permittedCrosses = 0, uncertainPairs = 0, combinationOnlyCrosses = 0;
        for (int frame = r.Start; frame < r.End; frame++)
        {
            var states = samples.Select(set => set[frame - r.Start]).ToArray();
            var baseline = states[0];
            var changes = states.Select(s => s.Changes(baseline, vertices)).ToArray();
            var pairs = EvaluateBlendPairs(model, faces, states, allow, take);
            combinedCrosses += pairs.CombinedCrosses;
            permittedCrosses += pairs.PermittedCrosses;
            uncertainPairs += pairs.UncertainPairs;
            combinationOnlyCrosses += pairs.CombinationOnlyCrosses;
            results.Add(new
            {
                frame,
                baseline.Pose,
                sourceWeights = original.Select(m => m.Evaluate(frame)[0]).ToArray(),
                baseline = new { points = baseline.Vertices, quality = changes[0] },
                singles = changes[1..^1],
                combined = changes[^1],
                pairs = pairs.Report
            });
        }
        bool substitutedSavedLight = Observation.ForPlayback(scene.Doc) != scene.Doc;
        var morphSafety = MorphSafety.AuditCombination(model, weights.Select(w => (w.Track, w.PmxIndex, w.Weight)).ToArray());
        var report = new
        {
            revision,
            request = r,
            profile,
            vertices,
            topology = faces.Select(f => new { face = f, model.Faces[f].A, model.Faces[f].B, model.Faces[f].C }),
            coverage = new
            {
                vertexWork,
                faceWork,
                evaluations,
                totalPerFrame = total,
                visitedPerFrame = take,
                omittedPerFrame = total - take,
                fraction = (double)take / total,
                complete = take == total,
                pairWork = checked(take * evaluations)
            },
            substitutedSavedLight,
            units = "published PMX world coordinates, integer frames; singles follow request order",
            unknown = new[]
            {
                "unvisited and adjacent pairs",
                "edge, coplanar or ill-conditioned contact",
                "between samples",
                "physics, visibility in final image and artistic intent"
            },
            morphSafety,
            frames = results
        };
        var summary = new
        {
            revision,
            actor = r.Actor,
            modelSha256 = r.ModelSha256,
            start = r.Start,
            end = r.End,
            frameCount = r.End - r.Start,
            morphCount = weights.Length,
            faceCount = faces.Length,
            vertexCount = vertices.Length,
            complete = take == total,
            visitedPerFrame = take,
            totalPerFrame = total,
            combinedCrosses,
            permittedCrosses,
            uncertainPairs,
            combinationOnlyCrosses,
            substitutedSavedLight
        };
        return new(report, summary);
    }

    static Exception WrapPhaseFailure(string phasePrefix, Exception ex) => ex switch
    {
        JsonException j => new InvalidDataException(Program.SafeExternalJsonError(j, phasePrefix)),
        SolveFailure sf => new SolveFailure($"{phasePrefix}: {sf.Message}", sf.Evidence),
        BindingFailure bf => new BindingFailure($"{phasePrefix}: {bf.Message}", bf.Detail),
        IOException or UnauthorizedAccessException => new InvalidDataException($"{phasePrefix}: input or output inaccessible"),
        OverflowException => new InvalidDataException($"{phasePrefix}: numeric overflow"),
        InvalidDataException ide => new InvalidDataException($"{phasePrefix}: {ide.Message}"),
        _ => new InvalidDataException($"{phasePrefix}: unexpected internal error")
    };

    internal static PipelineOutcome Evaluate(Book baseBook, Template baseScene, Scope baseScope, string baseRevision, PipelineRequest request)
    {
        Require(!string.IsNullOrEmpty(request.Revision) && string.Equals(request.Revision, baseRevision, StringComparison.Ordinal),
            "stale project revision");
        Require(request.Steps is { Length: >= 1 and <= MaxSteps }, "pipeline requires 1 to 32 steps");
        for (int i = 0; i < request.Steps.Length; i++)
        {
            var step = request.Steps[i];
            Require(step != null, "invalid pipeline step");
            Require(step!.Kind is "splice" or "solve" or "retime", "unsupported pipeline step kind");
            Require(step.Request.ValueKind == JsonValueKind.Object, "pipeline step request must be a JSON object");
        }

        var diagnostics = request.Diagnostics ?? [];
        Require(diagnostics.Length <= MaxDiagnostics, "pipeline allows at most 16 diagnostics");
        for (int j = 0; j < diagnostics.Length; j++)
        {
            var diag = diagnostics[j];
            Require(diag != null, "invalid pipeline diagnostic");
            Require(diag!.Kind is "observe" or "camera" or "blend", "unsupported pipeline diagnostic kind");
            Require(diag.Request.ValueKind == JsonValueKind.Object, "pipeline diagnostic request must be a JSON object");
        }

        if (request.ModelSha256ByActor != null)
        {
            foreach (var (k, h) in request.ModelSha256ByActor)
            {
                Require(
                    int.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out int actorId) &&
                    k == actorId.ToString(CultureInfo.InvariantCulture) &&
                    baseScene.ModelHashes.TryGetValue(actorId, out string? actualHash) &&
                    !string.IsNullOrEmpty(h) &&
                    string.Equals(h, actualHash, StringComparison.OrdinalIgnoreCase),
                    "stale actor model sha256");
            }
        }

        // Maintain virtual runningBook keeping Scope unchanged (identical to Workspace.Open PipelineStep replay).
        Book runningBook = baseBook;
        Template currentScene = baseScene;
        Scope currentScope = baseScope;
        string runningRev = baseRevision;

        var recordedSteps = new List<Step>(request.Steps.Length);
        var stepSummaries = new List<object>(request.Steps.Length);

        for (int i = 0; i < request.Steps.Length; i++)
        {
            var step = request.Steps[i];
            string phasePrefix = $"pipeline step {i} ({step.Kind}) failed";
            try
            {
                switch (step.Kind)
                {
                    case "splice":
                    {
                        var obj = CloneObject(step.Request, "step request must be a JSON object");
                        EnsureOrInjectRevision(obj, runningRev, "stale step revision");
                        InjectSpliceActorHashesIfOmitted(obj, currentScene, currentScope);
                        var spliceReq = DecodeStrict<SpliceRequest>(obj);
                        string pmIn = Hash(currentScene.Bytes);
                        int cutsBefore = currentScope.Cuts?.Length ?? 0;
                        var (nextScene, nextScope, _) = Splice.ApplyWithScope(currentScene, currentScope, runningRev, spliceReq);
                        string pmOut = Hash(nextScene.Bytes);
                        int cutsAfter = nextScope.Cuts?.Length ?? 0;
                        int declaredCutsAdded = Math.Max(0, cutsAfter - cutsBefore);
                        var subStep = new Step(null, null, Keys: new SpliceStep(spliceReq, pmOut));
                        runningBook = runningBook with { History = [.. runningBook.History, subStep] };
                        runningRev = Hash(Encode(runningBook));
                        currentScene = nextScene;
                        currentScope = nextScope;
                        recordedSteps.Add(subStep);
                        stepSummaries.Add(new PipelineStepSummary(
                            Index: i,
                            Kind: "splice",
                            NextRevision: runningRev,
                            PmIn: pmIn,
                            PmOut: pmOut,
                            OpCount: spliceReq.Operations?.Length ?? 0,
                            DeclaredCutsAdded: declaredCutsAdded > 0 ? declaredCutsAdded : null));
                        break;
                    }
                    case "solve":
                    {
                        var obj = CloneObject(step.Request, "step request must be a JSON object");
                        EnsureOrInjectRevision(obj, runningRev, "stale step revision");
                        EnsureOrInjectNestedPoseIntentRevision(obj, runningRev, "stale step revision");
                        var solveReq = DecodeStrict<SolveRequest>(obj);
                        string pmIn = Hash(currentScene.Bytes);
                        var outcome = FkSolve.Evaluate(runningBook, currentScene, currentScope, runningRev, solveReq);
                        var nextScene = currentScene.Rebuild(outcome.Bytes);
                        string pmOut = Hash(nextScene.Bytes);
                        var subStep = outcome.NextBook.History[^1];
                        int addedKeys = subStep.Bake != null
                            ? subStep.Bake.Bake.Tracks.Sum(t => t.Frames.Length)
                            : 0;
                        int editCount = subStep.Bake != null
                            ? subStep.Bake.Edits.Length
                            : subStep.Edits?.Length ?? 0;
                        runningBook = outcome.NextBook;
                        runningRev = outcome.NextRevision;
                        currentScene = nextScene;
                        recordedSteps.Add(subStep);
                        stepSummaries.Add(new PipelineStepSummary(
                            Index: i,
                            Kind: "solve",
                            NextRevision: runningRev,
                            PmIn: pmIn,
                            PmOut: pmOut,
                            Actor: solveReq.Actor,
                            Mode: solveReq.Mode,
                            EditCount: editCount,
                            AddedKeys: addedKeys > 0 ? addedKeys : null));
                        break;
                    }
                    case "retime":
                    {
                        // RetimeRequest has no revision property; reject unknown properties strictly.
                        var retimeReq = DecodeStrict<RetimeRequest>(step.Request);
                        string pmIn = Hash(currentScene.Bytes);
                        var retimeRes = Retime.Apply(currentScene, currentScope, retimeReq, preview: false);
                        string pmOut = Hash(retimeRes.Updated.Bytes);
                        var subStep = new Step(null, retimeReq);
                        runningBook = runningBook with { History = [.. runningBook.History, subStep] };
                        runningRev = Hash(Encode(runningBook));
                        currentScene = retimeRes.Updated;
                        currentScope = retimeRes.Scope;
                        recordedSteps.Add(subStep);
                        stepSummaries.Add(new PipelineStepSummary(
                            Index: i,
                            Kind: "retime",
                            NextRevision: runningRev,
                            PmIn: pmIn,
                            PmOut: pmOut,
                            Last: retimeRes.Last,
                            NewLast: retimeRes.NewLast,
                            ChangeCount: retimeRes.ChangeCount,
                            MarkerCount: retimeRes.MarkerCount));
                        break;
                    }
                    default:
                        throw new InvalidDataException("unsupported pipeline step kind");
                }
            }
            catch (Exception ex)
            {
                throw WrapPhaseFailure(phasePrefix, ex);
            }
        }

        var diagReports = new List<object>(diagnostics.Length);
        var diagSummaries = new List<object>(diagnostics.Length);

        for (int j = 0; j < diagnostics.Length; j++)
        {
            var diag = diagnostics[j];
            string phasePrefix = $"pipeline diagnostic {j} ({diag.Kind}) failed";
            try
            {
                switch (diag.Kind)
                {
                    case "observe":
                    {
                        // ObservationRequest has no root revision; auto-thread nested poseIntent.revision if omitted.
                        ObservationRequest obsReq;
                        if (diag.Request.TryGetProperty("poseIntent", out var piElem) && piElem.ValueKind == JsonValueKind.Object)
                        {
                            var obj = CloneObject(diag.Request, "diagnostic request must be a JSON object");
                            EnsureOrInjectNestedPoseIntentRevision(obj, runningRev, "stale diagnostic revision");
                            obsReq = DecodeStrict<ObservationRequest>(obj);
                        }
                        else
                        {
                            obsReq = DecodeStrict<ObservationRequest>(diag.Request);
                        }
                        var obs = Observation.ReadDetailed(currentScene, currentScope, runningRev, obsReq);
                        diagReports.Add(new { index = j, kind = "observe", report = obs.Report });
                        diagSummaries.Add(new { index = j, kind = "observe", report = obs.Summary });
                        break;
                    }
                    case "camera":
                    {
                        var camQuery = DecodeStrict<CameraQuery>(diag.Request);
                        var cam = CameraSafety.ReadDetailed(currentScene, currentScope, runningRev, camQuery);
                        diagReports.Add(new { index = j, kind = "camera", report = cam.Report });
                        diagSummaries.Add(new { index = j, kind = "camera", report = cam.Summary });
                        break;
                    }
                    case "blend":
                    {
                        var obj = CloneObject(diag.Request, "diagnostic request must be a JSON object");
                        EnsureOrInjectRevision(obj, runningRev, "stale diagnostic revision");
                        InjectBlendModelHashIfOmitted(obj, currentScene, currentScope);
                        var blendReq = DecodeStrict<BlendRequest>(obj);
                        var blend = EvaluateBlend(currentScene, currentScope, runningRev, blendReq);
                        diagReports.Add(new { index = j, kind = "blend", report = blend.Report });
                        diagSummaries.Add(new { index = j, kind = "blend", report = blend.Summary });
                        break;
                    }
                    default:
                        throw new InvalidDataException("unsupported pipeline diagnostic kind");
                }
            }
            catch (Exception ex)
            {
                throw WrapPhaseFailure(phasePrefix, ex);
            }
        }

        string finalPmmHash = Hash(currentScene.Bytes);
        var finalStep = new Step(null, null, Pipeline: new PipelineStep(recordedSteps.ToArray(), finalPmmHash));
        // Keep baseBook.Scope unchanged so Workspace.Open validates the base PMM before replaying
        // History and single-step `undo` restores baseBook bit-for-bit.
        var finalBook = baseBook with { History = [.. baseBook.History, finalStep] };
        string finalNextRevision = Hash(Encode(finalBook));
        string requestCanonicalHash = Hash(Encode(request));
        string scopeCanonicalHash = Hash(Encode(currentScope));
        string approvalToken = Hash(Encode(new
        {
            domain = ApprovalDomain,
            baseRevision,
            requestHash = requestCanonicalHash,
            nextRevision = finalNextRevision,
            pmmHash = finalPmmHash,
            scopeHash = scopeCanonicalHash
        }));

        return new PipelineOutcome(
            BaseRevision: baseRevision,
            NextRevision: finalNextRevision,
            ApprovalToken: approvalToken,
            FinalBook: finalBook,
            StepCount: request.Steps.Length,
            DiagnosticCount: diagnostics.Length,
            Steps: stepSummaries.ToArray(),
            Diagnostics: diagReports.ToArray(),
            DiagnosticSummaries: diagSummaries.ToArray());
    }

    public static void Run(string[] args, ExternalPmx? selection = null, CliReport? cli = null)
    {
        bool isApply = args[0] == "pipeline-apply";
        var (book, scene, scope, revision) = Open(args[1], selection, cli);
        cli?.At("request", 2, jsonInput: true);
        var request = Load<PipelineRequest>(args[2]);
        cli?.At("pipeline", 2);
        var outcome = Evaluate(book, scene, scope, revision, request);

        if (isApply)
        {
            cli?.At("approval", 3);
            Require(string.Equals(args[3], outcome.ApprovalToken, StringComparison.Ordinal), "stale pipeline approval token");
            cli?.At("save", 4);
            Save(args[1], args[4], outcome.FinalBook);

            if (cli == null)
            {
                Print(new
                {
                    ok = true,
                    baseRevision = outcome.BaseRevision,
                    nextRevision = outcome.NextRevision,
                    stepCount = outcome.StepCount,
                    diagnosticCount = outcome.DiagnosticCount,
                    steps = outcome.Steps,
                    diagnostics = outcome.Diagnostics
                });
            }
            else
            {
                cli.Success(new
                {
                    ok = true,
                    baseRevision = outcome.BaseRevision,
                    nextRevision = outcome.NextRevision,
                    stepCount = outcome.StepCount,
                    diagnosticCount = outcome.DiagnosticCount,
                    steps = outcome.Steps,
                    diagnostics = outcome.DiagnosticSummaries
                });
            }
            return;
        }

        if (cli == null)
        {
            Print(new
            {
                ok = true,
                baseRevision = outcome.BaseRevision,
                nextRevision = outcome.NextRevision,
                approvalToken = outcome.ApprovalToken,
                stepCount = outcome.StepCount,
                diagnosticCount = outcome.DiagnosticCount,
                steps = outcome.Steps,
                diagnostics = outcome.Diagnostics
            });
        }
        else
        {
            cli.Success(new
            {
                ok = true,
                baseRevision = outcome.BaseRevision,
                nextRevision = outcome.NextRevision,
                approvalToken = outcome.ApprovalToken,
                stepCount = outcome.StepCount,
                diagnosticCount = outcome.DiagnosticCount,
                steps = outcome.Steps,
                diagnostics = outcome.DiagnosticSummaries
            });
        }
    }
}
