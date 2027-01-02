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
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("nextRevision")] string NextRevision,
        [property: JsonPropertyName("pmIn")] string PmIn,
        [property: JsonPropertyName("pmOut")] string PmOut,
        [property: JsonPropertyName("opCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OpCount = null,
        [property: JsonPropertyName("declaredCutsAdded"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DeclaredCutsAdded = null,
        [property: JsonPropertyName("actor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Actor = null,
        [property: JsonPropertyName("mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
        [property: JsonPropertyName("editCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? EditCount = null,
        [property: JsonPropertyName("addedKeys"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AddedKeys = null,
        [property: JsonPropertyName("peakError"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PeakError = null,
        [property: JsonPropertyName("maxError"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MaxError = null,
        [property: JsonPropertyName("snappedTargetPoint"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float[]? SnappedTargetPoint = null,
        [property: JsonPropertyName("last"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Last = null,
        [property: JsonPropertyName("newLast"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? NewLast = null,
        [property: JsonPropertyName("changeCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ChangeCount = null,
        [property: JsonPropertyName("markerCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MarkerCount = null);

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
        object[] DiagnosticSummaries,
        int FinalDurationFrames);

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

    static void EnsureOrInjectDeferredRevision(JsonObject obj, string placeholderRevision, string mismatchMessage)
    {
        if (!obj.TryGetPropertyValue("revision", out JsonNode? revNode))
        {
            obj["revision"] = placeholderRevision;
            return;
        }
        if (revNode is JsonValue val && val.TryGetValue<string>(out string? explicitRev) &&
            !string.IsNullOrEmpty(explicitRev))
        {
            return;
        }
        throw new InvalidDataException(mismatchMessage);
    }

    static void EnsureOrInjectNestedPoseIntentDeferredRevision(JsonObject obj, string placeholderRevision, string mismatchMessage)
    {
        if (obj.TryGetPropertyValue("poseIntent", out JsonNode? piNode) && piNode is JsonObject piObj)
            EnsureOrInjectDeferredRevision(piObj, placeholderRevision, mismatchMessage);
    }

    static void PreValidateStep(int index, PipelineStepSpec step, string baseRevision)
    {
        switch (step.Kind)
        {
            case "splice":
            {
                var obj = CloneObject(step.Request, "step request must be a JSON object");
                if (index == 0)
                    EnsureOrInjectRevision(obj, baseRevision, "stale step revision");
                else
                    EnsureOrInjectDeferredRevision(obj, baseRevision, "stale step revision");
                if (!obj.ContainsKey("modelSha256") && !obj.ContainsKey("modelSha256ByActor"))
                    obj["modelSha256ByActor"] = new JsonObject();
                var spliceReq = DecodeStrict<SpliceRequest>(obj);
                if (spliceReq.Operations is not { Length: > 0 } ops ||
                    ops.Any(o => o == null || string.IsNullOrEmpty(o.Track) || string.IsNullOrEmpty(o.Action)) ||
                    ops.Select(o => o.Track).Distinct().Count() != ops.Length)
                    throw new InvalidDataException("one splice operation per track");
                Require(spliceReq.SampleBudget > 0, "sample budget");
                foreach (var op in ops)
                {
                    string action = op.Action;
                    Require(action is "insert" or "delete" or "resample" or "append" or "upsert" or "cut" or "envelope",
                        "unknown splice action");
                    bool hasInlineEnvelopeFields = op.HoldUntil != null || op.Onset != null || op.Peak != null ||
                        op.Settle != null || op.SettleWeight != null || op.Release != null || op.ReleaseTo != null;
                    bool hasEnvelopeFields = hasInlineEnvelopeFields || op.Envelopes != null;
                    Require(action == "resample" || (op.End == null && op.Step == null && op.Limit == null), "unexpected sample options");
                    Require(action == "cut" || (op.From == null && op.To == null && op.Cuts == null && op.DeclareCut == null), "unexpected cut options");
                    Require(action == "envelope" || !hasEnvelopeFields, "unexpected envelope options");
                    Require(action is "append" or "upsert" || op.Keys == null, "unexpected keys array");
                    Require(action is "insert" or "append" or "upsert" || op.Value == null, "unexpected value");
                    if (action is "append" or "upsert" && op.Keys != null)
                    {
                        Require(op.Keys.Length > 0 && op.Keys.All(k => k != null), "empty splice keys");
                        for (int k = 1; k < op.Keys.Length; k++)
                            Require(op.Keys[k].Frame > op.Keys[k - 1].Frame, "duplicate or unsorted splice frames");
                    }
                    else if (action == "cut")
                    {
                        if (op.Cuts != null)
                        {
                            Require(op.Cuts.Length > 0 && op.Cuts.All(c => c != null), "invalid camera cuts");
                            var cutFrames = new int[op.Cuts.Length];
                            for (int ci = 0; ci < op.Cuts.Length; ci++)
                            {
                                int cf = op.Cuts[ci].Frame;
                                Require(cf >= 0 && cf < int.MaxValue, "invalid cut frame");
                                cutFrames[ci] = cf;
                            }
                            Array.Sort(cutFrames);
                            for (int ci = 1; ci < cutFrames.Length; ci++)
                            {
                                Require(cutFrames[ci] != cutFrames[ci - 1], "duplicate camera cut frame");
                                Require(cutFrames[ci] - cutFrames[ci - 1] >= 2, "adjacent camera cuts");
                            }
                        }
                        else
                        {
                            Require(op.Frame >= 0 && op.Frame < int.MaxValue, "invalid cut frame");
                        }
                    }
                    else if (action == "envelope")
                    {
                        Require(op.Frame == 0, "unexpected frame for envelope");
                        SpliceEnvelopeSpec[] envelopeItems;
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
                                new SpliceEnvelopeSpec(onset, peak, weight, release,
                                    op.HoldUntil, op.Settle, op.SettleWeight, op.ReleaseTo)
                            ];
                        }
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
                        }
                    }
                }
                break;
            }
            case "solve":
            {
                var obj = CloneObject(step.Request, "step request must be a JSON object");
                if (index == 0)
                {
                    EnsureOrInjectRevision(obj, baseRevision, "stale step revision");
                    EnsureOrInjectNestedPoseIntentRevision(obj, baseRevision, "stale step revision");
                }
                else
                {
                    EnsureOrInjectDeferredRevision(obj, baseRevision, "stale step revision");
                    EnsureOrInjectNestedPoseIntentDeferredRevision(obj, baseRevision, "stale step revision");
                }
                var solveReq = DecodeStrict<SolveRequest>(obj);
                Require(solveReq.Start >= 0 && solveReq.End > solveReq.Start &&
                    (long)solveReq.End - solveReq.Start >= 3, "invalid solve window or actor");
                int rampIn = solveReq.RampInFrames ?? 0;
                int rampOut = solveReq.RampOutFrames ?? 0;
                Require(rampIn >= 0 && rampOut >= 0 && (long)rampIn + rampOut < (long)solveReq.End - solveReq.Start - 2,
                    "invalid ramp frames");
                Require(solveReq.Mode is "contact" or "gaze" && solveReq.Iterations > 0 &&
                    double.IsFinite(solveReq.MaxError) && solveReq.MaxError >= 0 &&
                    double.IsFinite(solveReq.MaxStep) && solveReq.MaxStep >= 0 &&
                    double.IsFinite(solveReq.MaxAcceleration) && solveReq.MaxAcceleration >= 0,
                    "invalid solve budget");
                if (solveReq.Goal == null || string.IsNullOrEmpty(solveReq.Goal.Source) ||
                    solveReq.Joints is not { Length: > 0 } ||
                    solveReq.Joints.Any(j => j == null || string.IsNullOrEmpty(j.Track)))
                    throw new InvalidDataException("invalid distal chain");
                Require(solveReq.Joints.Length is >= 1 and <= 6 &&
                    solveReq.Joints.Select(j => j.Track).Distinct().Count() is >= 1 and <= 4,
                    "invalid distal chain");
                if (solveReq.Goal.SnapToSurface == true)
                    Require(solveReq.Mode == "contact" && solveReq.Goal.TargetWorld == null,
                        "snapToSurface requires a contact mesh target");
                if (solveReq.Goal.TargetPoint != null)
                    Require(solveReq.Goal.TargetPoint.Length == 3 && solveReq.Goal.TargetPoint.All(float.IsFinite),
                        "invalid contact vector");
                if (solveReq.Mode == "gaze")
                {
                    Require(solveReq.Joints.All(j => j.Track == solveReq.Goal.Source) && solveReq.Joints.Length <= 3 &&
                        solveReq.Goal.Point != null && solveReq.Goal.Point.All(v => v == 0) && solveReq.Goal.Vertex == null &&
                        solveReq.MaxError < 180, "gaze requires a single pivot at its origin");
                    if (solveReq.Goal.Tolerance is double tol)
                        Require(tol >= 0 && double.IsFinite(tol), "invalid contact tolerance");
                }
                else
                {
                    if (solveReq.Goal.TargetWorld == null && solveReq.Goal.SnapToSurface != true)
                        Require(solveReq.Goal.TargetPoint != null, "invalid contact vector");
                    if (solveReq.Goal.Tolerance is not double tol)
                        throw new InvalidDataException("missing contact tolerance");
                    Require(tol >= 0 && double.IsFinite(tol), "invalid contact tolerance");
                    Require(solveReq.MaxError <= tol, "contact error exceeds contact band");
                }
                int targetKinds = (solveReq.Goal.TargetBone != null ? 1 : 0) +
                    (solveReq.Goal.Accessory != null ? 1 : 0) +
                    (solveReq.Goal.TargetWorld != null ? 1 : 0);
                Require(targetKinds == 1, "select one contact target");
                if (solveReq.Goal.TargetWorld is { } tw)
                {
                    Require(solveReq.Goal.TargetBone == null && solveReq.Goal.Accessory == null, "select one contact target");
                    Require(tw.Length == 3 && tw.All(v => double.IsFinite(v) && float.IsFinite((float)v)),
                        "invalid contact vector");
                }
                if (solveReq.Goal.Point == null || solveReq.Goal.Point.Length != 3 || !solveReq.Goal.Point.All(float.IsFinite))
                    throw new InvalidDataException("invalid contact vector");
                if (solveReq.Goal.Axis == null || solveReq.Goal.Axis.Length != 3 || !solveReq.Goal.Axis.All(float.IsFinite))
                    throw new InvalidDataException("invalid contact vector");
                var goalAxis = new Vector3(solveReq.Goal.Axis);
                Require(goalAxis != Vector3.Zero && float.IsFinite(goalAxis.LengthSquared()) && goalAxis.LengthSquared() > 0,
                    "invalid gaze axis");
                foreach (var p in solveReq.Protect ?? [])
                {
                    if (p == null) throw new InvalidDataException("invalid protected probe");
                    Require(p.TargetWorld == null, "targetWorld is only supported in gaze mode");
                    Require(p.SnapToSurface != true, "snapToSurface requires a contact mesh target");
                }
                var seenJointTracks = new HashSet<string>(StringComparer.Ordinal);
                var usedAxesOnTrack = new HashSet<string>(StringComparer.Ordinal);
                for (int k = 0; k < solveReq.Joints.Length; k++)
                {
                    var limit = solveReq.Joints[k];
                    Require(double.IsFinite(limit.Min) && double.IsFinite(limit.Max) &&
                        limit.Min > -180 && limit.Max < 180 && limit.Min < limit.Max,
                        "invalid limits " + limit.Track);
                    if (k == 0)
                    {
                        seenJointTracks.Add(limit.Track);
                        usedAxesOnTrack.Add(limit.Axis);
                    }
                    else
                    {
                        var prev = solveReq.Joints[k - 1];
                        if (limit.Track == prev.Track)
                        {
                            Require(limit.PmxIndex == prev.PmxIndex && usedAxesOnTrack.Add(limit.Axis),
                                "invalid joint order " + limit.Track);
                        }
                        else
                        {
                            Require(seenJointTracks.Add(limit.Track), "invalid joint order " + limit.Track);
                            usedAxesOnTrack.Clear();
                            usedAxesOnTrack.Add(limit.Axis);
                        }
                    }
                    Require(limit.Axis is "X" or "Y" or "Z", "unknown hinge axis");
                }
                break;
            }
            case "retime":
            {
                // RetimeRequest has no revision property; reject unknown properties strictly.
                var retimeReq = DecodeStrict<RetimeRequest>(step.Request);
                Require(retimeReq.Start.HasValue == retimeReq.End.HasValue, "provide both range endpoints");
                if (retimeReq.Start is int start && retimeReq.End is int end)
                    Require(start >= 0 && start < end, "invalid range");
                Require((retimeReq.Speed is [> 0, > 0] && retimeReq.Length == null) ||
                    (retimeReq.Speed == null && retimeReq.Length is > 0),
                    "choose one positive speed [numerator, denominator] or length");
                if (retimeReq.Protection is { } prot)
                    Require(prot.Windows is { Length: > 0 } && prot.MaxFrames > 0, "empty timing protection");
                if (retimeReq.Surface is { } surf)
                {
                    Require(surf.Start >= 0 && surf.Start < surf.End, "invalid surface window");
                    Require(surf.MaxPairs > 0, "surface pair budget");
                    Require(surf.MaxVertices > 0, "surface vertex budget");
                }
                break;
            }
            default:
                throw new InvalidDataException("unsupported pipeline step kind");
        }
    }

    static void PreValidateDiagnostic(PipelineDiagnosticSpec diag, string baseRevision)
    {
        switch (diag.Kind)
        {
            case "observe":
            {
                // ObservationRequest has no root revision; inject placeholder nested poseIntent.revision only if omitted.
                ObservationRequest obsReq;
                if (diag.Request.TryGetProperty("poseIntent", out var piElem) && piElem.ValueKind == JsonValueKind.Object)
                {
                    var obj = CloneObject(diag.Request, "diagnostic request must be a JSON object");
                    EnsureOrInjectNestedPoseIntentDeferredRevision(obj, baseRevision, "stale diagnostic revision");
                    obsReq = DecodeStrict<ObservationRequest>(obj);
                }
                else
                {
                    obsReq = DecodeStrict<ObservationRequest>(diag.Request);
                }
                var ids = obsReq.Tracks;
                if (ids is null) throw new InvalidDataException("invalid observation tracks");
                Require(ids.Length > 0 && ids.Distinct().Count() == ids.Length &&
                    ids.All(id => !string.IsNullOrEmpty(id)), "invalid observation tracks");
                Require(obsReq.Start >= 0 && obsReq.End > obsReq.Start, "invalid observation window");
                if (obsReq.VerifyFrames is { } checks)
                    Require(checks.Distinct().Count() == checks.Length &&
                        checks.All(f => f >= obsReq.Start && f < obsReq.End), "invalid verification frame");
                if (obsReq.RapidDegreesPerFrame is double rate)
                    Require(double.IsFinite(rate) && rate > 0, "invalid rapid threshold");
                if (obsReq.Regions is { } regions)
                {
                    var labels = new HashSet<string>();
                    foreach (var region in regions)
                    {
                        if (region is null) throw new InvalidDataException("invalid semantic region");
                        region.Validate();
                        Require(labels.Add(region.Label), "invalid semantic region");
                    }
                }
                if (obsReq.MorphSafety != null)
                    MorphSafety.ValidateRequest(obsReq.MorphSafety);
                if (obsReq.Anatomy != null)
                    AnatomyAudit.ValidateRequest(obsReq.Anatomy);
                if (obsReq.Floor != null)
                    FloorAudit.ValidateRequest(obsReq.Floor);
                if (obsReq.SelfCollision != null)
                    SelfCollisionAudit.ValidateRequest(obsReq.SelfCollision);
                if (obsReq.Physics != null)
                    PhysicsAudit.ValidateRequest(obsReq.Physics);
                if (obsReq.Fluidity != null)
                    FluidityAudit.ValidateRequest(obsReq.Fluidity);
                break;
            }
            case "camera":
            {
                // CameraQuery has no revision; reject unknown properties and missing required fields strictly.
                var camQuery = DecodeStrict<CameraQuery>(diag.Request);
                Require(camQuery.Start >= 0 && camQuery.End > camQuery.Start &&
                    double.IsFinite(camQuery.Margin) && camQuery.Margin >= 0 && camQuery.Margin < 0.5,
                    "invalid window or margin");
                if (camQuery.Points is null)
                    throw new InvalidDataException("invalid subject or duplicate points");
                Require(camQuery.Points.Length > 0 &&
                    camQuery.Points.All(p => p is not null) &&
                    camQuery.Points.Select(p => p.Name).Distinct().Count() == camQuery.Points.Length,
                    "invalid subject or duplicate points");
                foreach (var p in camQuery.Points)
                {
                    if (p is null || string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrEmpty(p.Bone) || p.Local is null)
                        throw new InvalidDataException("invalid landmark");
                    Require(p.Local.Length == 3 && p.Local.All(float.IsFinite), "invalid landmark");
                }
                Require(camQuery.Step == null || camQuery.Frames == null, "step and frames are mutually exclusive");
                if (camQuery.Step is int step)
                    Require(step >= 1, "invalid step");
                if (camQuery.Frames is int[] frames)
                    Require(frames.Length > 0 && frames.Distinct().Count() == frames.Length &&
                        frames.All(f => f >= camQuery.Start && f < camQuery.End), "invalid frames");
                if (camQuery.VerifyFrames is { } verify)
                {
                    if (camQuery.Frames != null)
                    {
                        var sampledSet = new HashSet<int>(camQuery.Frames);
                        Require(verify.Distinct().Count() == verify.Length && verify.All(sampledSet.Contains), "invalid verification frame");
                    }
                    else if (camQuery.Step is int stepValue && stepValue > 1)
                    {
                        Require(verify.Distinct().Count() == verify.Length &&
                            verify.All(f => f >= camQuery.Start && f < camQuery.End && ((long)f - camQuery.Start) % stepValue == 0),
                            "invalid verification frame");
                    }
                    else
                    {
                        Require(verify.Distinct().Count() == verify.Length &&
                            verify.All(f => f >= camQuery.Start && f < camQuery.End), "invalid verification frame");
                    }
                }
                if (camQuery.Orbit is { } o)
                    Require(camQuery.Points.Any(p => p.Name == o.Pivot) &&
                        o.From is >= -360 and <= 360 && o.To is >= -360 and <= 360 &&
                        o.From != o.To && o.Segments is >= 2 and <= 3600 &&
                        (o.Radius == null || (o.Radius > 0 && float.IsFinite(o.Radius.Value))),
                        "invalid orbit");
                if (camQuery.Craft != null)
                    CameraCraftAudit.ValidateRequest(camQuery.Craft);
                break;
            }
            case "blend":
            {
                var obj = CloneObject(diag.Request, "diagnostic request must be a JSON object");
                EnsureOrInjectDeferredRevision(obj, baseRevision, "stale diagnostic revision");
                if (!obj.ContainsKey("modelSha256"))
                    obj["modelSha256"] = baseRevision;
                var blendReq = DecodeStrict<BlendRequest>(obj);
                Require(!string.IsNullOrEmpty(blendReq.ModelSha256), "stale blend binding");
                Require(blendReq.Start >= 0 && blendReq.End > blendReq.Start, "invalid blend window");
                var weights = blendReq.Weights;
                if (weights is null) throw new InvalidDataException("need distinct morph tracks");
                Require(weights.Length >= 2 && weights.All(w => w is not null) &&
                    weights.Select(w => w.Track).Distinct().Count() == weights.Length, "need distinct morph tracks");
                foreach (var w in weights)
                {
                    if (string.IsNullOrEmpty(w.Track))
                        throw new InvalidDataException("invalid blend weight, type or track binding");
                    Require(w.Weight is > 0 and <= 1, "invalid blend weight, type or track binding");
                }
                Require((blendReq.Faces == null) != (blendReq.Region == null), "select faces or one rest region");
                if (blendReq.Region is { } region)
                {
                    region.Validate();
                }
                else
                {
                    var list = blendReq.Faces!;
                    Require(list.Distinct().Count() == list.Length && list.All(f => f >= 0), "invalid blend faces");
                    Require(list.Length >= 2, "need at least two selected faces");
                }
                if (blendReq.Allow != null)
                {
                    foreach (var p in blendReq.Allow)
                        Require(p != null && p.A < p.B, "invalid allowed pair");
                }
                Require(blendReq.MaxVertices > 0, $"blend vertex budget (max {blendReq.MaxVertices})");
                long evaluations = checked(((long)blendReq.End - blendReq.Start) * (weights.Length + 2));
                if (blendReq.MaxFaces is long maxFaces)
                    Require(maxFaces > 0, $"blend face budget (max {maxFaces})");
                if (blendReq.Faces is { } faceList)
                {
                    long faceWork = checked(evaluations * faceList.Length);
                    long effectiveMaxFaces = blendReq.MaxFaces ?? blendReq.MaxVertices;
                    Require(faceWork <= effectiveMaxFaces, $"blend face budget (required {faceWork}, max {effectiveMaxFaces})");
                }
                Require(blendReq.MaxPairs > 0 && blendReq.MaxPairs / evaluations > 0, "blend pair budget");
                break;
            }
            default:
                throw new InvalidDataException("unsupported pipeline diagnostic kind");
        }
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

        // Pass 0: Upfront static pre-validation of all steps and diagnostics before executing Step 0.
        for (int i = 0; i < request.Steps.Length; i++)
        {
            var step = request.Steps[i];
            string phasePrefix = $"pipeline step {i} ({step.Kind}) failed";
            try
            {
                PreValidateStep(i, step, baseRevision);
            }
            catch (Exception ex)
            {
                throw WrapPhaseFailure(phasePrefix, ex);
            }
        }

        for (int j = 0; j < diagnostics.Length; j++)
        {
            var diag = diagnostics[j];
            string phasePrefix = $"pipeline diagnostic {j} ({diag.Kind}) failed";
            try
            {
                PreValidateDiagnostic(diag, baseRevision);
            }
            catch (Exception ex)
            {
                throw WrapPhaseFailure(phasePrefix, ex);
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
                            AddedKeys: addedKeys > 0 ? addedKeys : null,
                            PeakError: outcome.PeakError,
                            MaxError: solveReq.MaxError,
                            SnappedTargetPoint: outcome.SnappedTargetPoint));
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

        int finalDurationFrames = VideoExportPresets.ComputePmmDurationFrames(currentScene.Doc);

        return new PipelineOutcome(
            BaseRevision: baseRevision,
            NextRevision: finalNextRevision,
            ApprovalToken: approvalToken,
            FinalBook: finalBook,
            StepCount: request.Steps.Length,
            DiagnosticCount: diagnostics.Length,
            Steps: stepSummaries.ToArray(),
            Diagnostics: diagReports.ToArray(),
            DiagnosticSummaries: diagSummaries.ToArray(),
            FinalDurationFrames: finalDurationFrames);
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

            var videoExportPrompt = VideoExportPresets.BuildUserPrompt(
                outcome.FinalDurationFrames,
                0,
                outcome.FinalDurationFrames);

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
                    diagnostics = outcome.Diagnostics,
                    videoExportPrompt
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
                    diagnostics = outcome.DiagnosticSummaries,
                    videoExportPrompt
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
