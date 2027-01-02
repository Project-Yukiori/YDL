using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;

record FluidityAuditRequest(
    RigRoleOverrides? Rig = null,
    bool AutoBind = true,
    double? StutterSlopeThreshold = null,
    double? StutterWarningRatio = null,
    int? DeadFreezeFrames = null,
    int? MaxBlinkFrames = null,
    int? EyeLeadWindowFrames = null,
    int? SimultaneousLandingMinTracks = null,
    bool Detail = false);

internal sealed record FluidityAuditSummary(
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("passThroughCount")] int PassThroughCount,
    [property: JsonPropertyName("doubleZeroCount")] int DoubleZeroCount,
    [property: JsonPropertyName("doubleZeroRatio")] double DoubleZeroRatio,
    [property: JsonPropertyName("curveSeparationRatio")] double? CurveSeparationRatio,
    [property: JsonPropertyName("deadFreezeCount")] int DeadFreezeCount,
    [property: JsonPropertyName("slowBlinkCount")] int SlowBlinkCount,
    [property: JsonPropertyName("eyeLagCount")] int EyeLagCount,
    [property: JsonPropertyName("simultaneousLandingCount")] int SimultaneousLandingCount);

internal sealed record FluidityAuditOutcome(object Report, FluidityAuditSummary Summary);

// Pure timeline math audit evaluating human-naturalness fluidity directly on PMM tracks.
internal static class FluidityAudit
{
    const double DefaultStutterSlopeThreshold = 0.55;
    const double DefaultStutterWarningRatio = 0.25;
    const int DefaultDeadFreezeFrames = 24;
    const int DefaultMaxBlinkFrames = 8;
    const int DefaultEyeLeadWindowFrames = 10;
    const int DefaultSimultaneousLandingMinTracks = 5;

    const double PassThroughMinTranslation = 0.05;
    const double PassThroughMinRotationDeg = 2.0;
    const float PassThroughMinAxisDot = 0.25f;
    const int MinPassThroughForWarning = 3;

    const double ActiveTranslationEpsilon = 1e-3;
    const double ActiveRotationDegThreshold = 0.25;
    const int MinMultiActiveSegmentsForWarning = 4;
    const double CurveSeparationWarningThreshold = 0.25;

    const double StaticTranslationEpsilon = 1e-3;
    const double StaticRotationDegThreshold = 0.05;

    const double BlinkLowThreshold = 0.05;
    const double BlinkPeakThreshold = 0.50;
    const double BlinkPlateauThreshold = 0.90;
    const int BlinkHeldHalfMaxFrames = 40;
    const int BlinkHeldPlateauMaxFrames = 20;
    const int BlinkLongPulseDurationThreshold = 30;
    const int BlinkLongPulsePlateauThreshold = 15;

    const double HeadTurnMinDeg = 8.0;
    const double EyeTurnMinDeg = 2.0;

    const double SimultaneousLandingSlopeThreshold = 0.35;

    static readonly string[] CoreDeadFreezeRoles =
        ["center", "groove", "lowerBody", "spine", "upperBody2", "neck", "head"];

    static readonly string[] EyeRigRoles =
        ["eyes", "leftEye", "rightEye"];

    static readonly double[] HumanDoubleZeroRange = [0.04, 0.14];
    static readonly double[] HumanCurveSeparationRange = [0.86, 0.96];
    static readonly int[] HumanBlinkDurationRange = [3, 6];

    private sealed record StutterSample(
        string Code,
        string Track,
        int Frame,
        string Channel,
        double S1In,
        double S0Out);

    private sealed record UniformCurveSample(
        string Track,
        int StartFrame,
        int EndFrame,
        string[] ActiveChannels,
        int[] Curve);

    private sealed record DeadFreezeSpan(
        int Start,
        int End,
        int FrameCount);

    private sealed record BlinkSample(
        string Track,
        int Start,
        int End,
        int DurationFrames,
        int PeakFrame,
        double PeakWeight,
        bool IsSlow);

    private sealed record EyeLeadEvent(
        int HeadFrame,
        int? EyeFrame,
        int? LagFrames,
        double HeadRotationDeg,
        string Status);

    private sealed record SimultaneousLandingEvent(
        int Frame,
        int TrackCount,
        string[] Tracks);

    internal static void ValidateRequest(FluidityAuditRequest request)
    {
        Require(request is not null, "invalid fluidity audit request");
        if (request!.StutterSlopeThreshold is double slope)
            Require(double.IsFinite(slope) && slope > 0.0 && slope < 10.0,
                "stutterSlopeThreshold must be finite and in (0, 10)");
        if (request.StutterWarningRatio is double ratio)
            Require(double.IsFinite(ratio) && ratio > 0.0 && ratio <= 1.0,
                "stutterWarningRatio must be finite and in (0, 1]");
        if (request.DeadFreezeFrames is int freeze)
            Require(freeze >= 2, "deadFreezeFrames must be >= 2");
        if (request.MaxBlinkFrames is int blink)
            Require(blink >= 1, "maxBlinkFrames must be >= 1");
        if (request.EyeLeadWindowFrames is int eyeLead)
            Require(eyeLead >= 1, "eyeLeadWindowFrames must be >= 1");
        if (request.SimultaneousLandingMinTracks is int landing)
            Require(landing >= 2, "simultaneousLandingMinTracks must be >= 2");

        RigRoles.ValidateOverridesSyntax(request.Rig);
    }

    internal static FluidityAuditOutcome Analyze(
        Template scene,
        Scope scope,
        int actor,
        int start,
        int end,
        FluidityAuditRequest request)
    {
        Require(scene is not null, "invalid fluidity audit scene");
        Require(scope is not null, "invalid fluidity audit scope");
        ValidateRequest(request);
        Require(scene!.Models.ContainsKey(actor), "unknown actor");
        Require(start >= 0 && end > start, "invalid fluidity audit window");

        double stutterSlopeThreshold = request.StutterSlopeThreshold ?? DefaultStutterSlopeThreshold;
        double stutterWarningRatio = request.StutterWarningRatio ?? DefaultStutterWarningRatio;
        int deadFreezeFrames = request.DeadFreezeFrames ?? DefaultDeadFreezeFrames;
        int maxBlinkFrames = request.MaxBlinkFrames ?? DefaultMaxBlinkFrames;
        int eyeLeadWindowFrames = request.EyeLeadWindowFrames ?? DefaultEyeLeadWindowFrames;
        int simultaneousLandingMinTracks = request.SimultaneousLandingMinTracks ?? DefaultSimultaneousLandingMinTracks;

        RigRoles.ValidateOverrides(request.Rig, actor, scene);
        var rig = RigRoles.Resolve(scene, actor, request.Rig, request.AutoBind);
        var boundRoles = RigRoles.BoundTrackMap(rig);

        var cuts = CollectCuts(scene, scope!);
        // Attribute an incoming segment to its arrival key in [start, end).
        bool InWindow(int frame) => frame >= start && frame < end;
        bool CrossesCut(int fA, int fB)
        {
            foreach (int c in cuts)
                if (c >= fA && c < fB)
                    return true;
            return false;
        }
        bool IsNearCut(int frame) =>
            cuts.Contains(frame) || cuts.Contains(frame - 1) || cuts.Contains(frame + 1);

        string bonePrefix = $"m{actor}/b";
        string morphPrefix = $"m{actor}/f";
        var boneTracks = new List<(string TrackId, PmmKeyframe[] RawKeys, PmmBoneKeyframe[] Keys)>();
        var boneTracksById = new Dictionary<string, (PmmKeyframe[] RawKeys, PmmBoneKeyframe[] Keys)>(StringComparer.Ordinal);
        var morphTracks = new List<(string TrackId, PmmKeyframe[] RawKeys, PmmMorphKeyframe[] Keys)>();

        foreach (var pair in scene.Tracks.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Value.Length == 0) continue;
            if (pair.Key.StartsWith(bonePrefix, StringComparison.Ordinal) && pair.Value[0] is PmmBoneKeyframe)
            {
                var typed = pair.Value.Cast<PmmBoneKeyframe>().ToArray();
                boneTracks.Add((pair.Key, pair.Value, typed));
                boneTracksById[pair.Key] = (pair.Value, typed);
            }
            else if (pair.Key.StartsWith(morphPrefix, StringComparison.Ordinal) && pair.Value[0] is PmmMorphKeyframe)
            {
                var typed = pair.Value.Cast<PmmMorphKeyframe>().ToArray();
                morphTracks.Add((pair.Key, pair.Value, typed));
            }
        }

        var warnings = new List<object>();
        var unknown = new List<string>();

        // 1. Pass-Through Double-Zero Stutter
        int passThroughCount = 0;
        int doubleZeroCount = 0;
        var stutterSamples = new List<StutterSample>();

        foreach (var (trackId, _, keys) in boneTracks)
        {
            for (int i = 1; i + 1 < keys.Length; i++)
            {
                var kPrev = keys[i - 1];
                var kMid = keys[i];
                var kNext = keys[i + 1];

                if (!InWindow(kMid.Frame)) continue;
                if (kMid.Frame - kPrev.Frame < 2 || kNext.Frame - kMid.Frame < 2) continue;
                if (CrossesCut(kPrev.Frame, kNext.Frame)) continue;

                // Translation channels: X (0), Y (4), Z (8)
                CheckTranslationPassThrough(
                    trackId, kMid.Frame, "X", 0,
                    (double)kMid.Translation.X - kPrev.Translation.X,
                    (double)kNext.Translation.X - kMid.Translation.X,
                    kMid.Interpolation, kNext.Interpolation,
                    stutterSlopeThreshold,
                    ref passThroughCount, ref doubleZeroCount, stutterSamples);

                CheckTranslationPassThrough(
                    trackId, kMid.Frame, "Y", 4,
                    (double)kMid.Translation.Y - kPrev.Translation.Y,
                    (double)kNext.Translation.Y - kMid.Translation.Y,
                    kMid.Interpolation, kNext.Interpolation,
                    stutterSlopeThreshold,
                    ref passThroughCount, ref doubleZeroCount, stutterSamples);

                CheckTranslationPassThrough(
                    trackId, kMid.Frame, "Z", 8,
                    (double)kMid.Translation.Z - kPrev.Translation.Z,
                    (double)kNext.Translation.Z - kMid.Translation.Z,
                    kMid.Interpolation, kNext.Interpolation,
                    stutterSlopeThreshold,
                    ref passThroughCount, ref doubleZeroCount, stutterSamples);

                // Rotation channel: R (12)
                var (a1, u1) = RelativeRotation(kPrev.Rotation, kMid.Rotation);
                var (a2, u2) = RelativeRotation(kMid.Rotation, kNext.Rotation);
                if (a1 > PassThroughMinRotationDeg && a2 > PassThroughMinRotationDeg &&
                    Vector3.Dot(u1, u2) > PassThroughMinAxisDot)
                {
                    passThroughCount++;
                    double s1In = IncomingSlope(kMid.Interpolation, 12);
                    double s0Out = OutgoingSlope(kNext.Interpolation, 12);
                    if (double.IsFinite(s1In) && double.IsFinite(s0Out) &&
                        s1In < stutterSlopeThreshold && s0Out < stutterSlopeThreshold)
                    {
                        doubleZeroCount++;
                        stutterSamples.Add(new StutterSample(
                            "PASS_THROUGH_STUTTER",
                            trackId,
                            kMid.Frame,
                            "R",
                            Round6(s1In),
                            Round6(s0Out)));
                    }
                }
            }
        }

        double doubleZeroRatio = passThroughCount == 0
            ? 0.0
            : (double)doubleZeroCount / passThroughCount;

        if (passThroughCount >= MinPassThroughForWarning && doubleZeroRatio > stutterWarningRatio)
        {
            warnings.Add(new
            {
                code = "HIGH_DOUBLE_ZERO_STUTTER",
                severity = "warning",
                passThroughCount,
                doubleZeroCount,
                doubleZeroRatio,
                threshold = stutterWarningRatio,
                slopeThreshold = stutterSlopeThreshold,
                humanReferenceRange = HumanDoubleZeroRange
            });
        }

        // 2. Multi-Axis Curve Separation Ratio
        int multiActiveSegments = 0;
        int distinctCurveSegments = 0;
        var uniformCurveSamples = new List<UniformCurveSample>();
        int[] activeOffsets = new int[4];

        foreach (var (trackId, _, keys) in boneTracks)
        {
            for (int i = 1; i < keys.Length; i++)
            {
                var kPrev = keys[i - 1];
                var kCur = keys[i];

                if (!InWindow(kCur.Frame)) continue;
                if (kCur.Frame - kPrev.Frame < 2) continue;
                if (CrossesCut(kPrev.Frame, kCur.Frame)) continue;

                var interp = kCur.Interpolation;
                if (interp is null || interp.Count < 16) continue;

                int activeCount = 0;
                if (Math.Abs((double)kCur.Translation.X - kPrev.Translation.X) > ActiveTranslationEpsilon)
                    activeOffsets[activeCount++] = 0;
                if (Math.Abs((double)kCur.Translation.Y - kPrev.Translation.Y) > ActiveTranslationEpsilon)
                    activeOffsets[activeCount++] = 4;
                if (Math.Abs((double)kCur.Translation.Z - kPrev.Translation.Z) > ActiveTranslationEpsilon)
                    activeOffsets[activeCount++] = 8;
                if (RotationAngleDeg(kPrev.Rotation, kCur.Rotation) > ActiveRotationDegThreshold)
                    activeOffsets[activeCount++] = 12;

                if (activeCount < 2) continue;

                multiActiveSegments++;
                int baseOffset = activeOffsets[0];
                byte bx1 = interp[baseOffset];
                byte by1 = interp[baseOffset + 1];
                byte bx2 = interp[baseOffset + 2];
                byte by2 = interp[baseOffset + 3];

                bool allIdentical = true;
                for (int c = 1; c < activeCount; c++)
                {
                    int o = activeOffsets[c];
                    if (interp[o] != bx1 || interp[o + 1] != by1 || interp[o + 2] != bx2 || interp[o + 3] != by2)
                    {
                        allIdentical = false;
                        break;
                    }
                }

                if (!allIdentical)
                {
                    distinctCurveSegments++;
                }
                else if (request.Detail)
                {
                    var channelNames = new string[activeCount];
                    for (int c = 0; c < activeCount; c++)
                        channelNames[c] = ChannelName(activeOffsets[c]);
                    uniformCurveSamples.Add(new UniformCurveSample(
                        trackId,
                        kPrev.Frame,
                        kCur.Frame,
                        channelNames,
                        [bx1, by1, bx2, by2]));
                }
            }
        }

        double? curveSeparationRatio = multiActiveSegments == 0
            ? null
            : (double)distinctCurveSegments / multiActiveSegments;

        if (multiActiveSegments >= MinMultiActiveSegmentsForWarning &&
            curveSeparationRatio is double sepRatio &&
            sepRatio < CurveSeparationWarningThreshold)
        {
            warnings.Add(new
            {
                code = "UNIFORM_CURVE_RIGIDITY",
                severity = "warning",
                multiActiveSegments,
                distinctCurveSegments,
                curveSeparationRatio = sepRatio,
                threshold = CurveSeparationWarningThreshold,
                humanReferenceRange = HumanCurveSeparationRange
            });
        }

        // 3. Dead-Freeze Detection
        var coreTrackEntries = new List<(string TrackId, PmmKeyframe[] RawKeys)>();
        var coreSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string role in CoreDeadFreezeRoles)
        {
            if (rig.TryGet(role, out var roleEntry) &&
                roleEntry is not null &&
                roleEntry.TrackId is string tid &&
                coreSeen.Add(tid) &&
                boneTracksById.TryGetValue(tid, out var trackData))
            {
                coreTrackEntries.Add((tid, trackData.RawKeys));
            }
        }

        bool coreTrackFallback = false;
        if (coreTrackEntries.Count == 0)
        {
            coreTrackFallback = true;
            foreach (var (tid, rawKeys, _) in boneTracks)
            {
                if (rawKeys.Length >= 2)
                    coreTrackEntries.Add((tid, rawKeys));
            }
            if (coreTrackEntries.Count == 0)
            {
                foreach (var (tid, rawKeys, _) in boneTracks)
                    coreTrackEntries.Add((tid, rawKeys));
            }

            unknown.Add(coreTrackEntries.Count > 0
                ? "core torso/head rig roles unbound; dead-freeze fallback used actor bone tracks"
                : "core torso/head rig roles unbound and no bone tracks available for dead-freeze analysis");
        }

        var deadFreezeSpans = new List<DeadFreezeSpan>();
        int longestStaticSpanFrames = 0;

        if (coreTrackEntries.Count > 0 && end - start >= 2)
        {
            int coreCount = coreTrackEntries.Count;
            var curves = new SpliceCurve[coreCount];
            var prevSamples = new LocalValue[coreCount];
            var curSamples = new LocalValue[coreCount];

            for (int c = 0; c < coreCount; c++)
            {
                curves[c] = new SpliceCurve(coreTrackEntries[c].TrackId, coreTrackEntries[c].RawKeys);
                prevSamples[c] = curves[c].Read(start);
            }

            bool inStaticSpan = false;
            int spanFirstStaticFrame = 0;
            int spanLastStaticFrame = 0;

            void FlushStaticSpan()
            {
                if (!inStaticSpan) return;
                int length = spanLastStaticFrame - spanFirstStaticFrame + 1;
                if (length > longestStaticSpanFrames)
                    longestStaticSpanFrames = length;
                if (length > deadFreezeFrames)
                {
                    var span = new DeadFreezeSpan(spanFirstStaticFrame - 1, spanLastStaticFrame, length);
                    deadFreezeSpans.Add(span);
                    warnings.Add(new
                    {
                        code = "DEAD_FREEZE",
                        severity = "warning",
                        start = span.Start,
                        end = span.End,
                        frameCount = span.FrameCount
                    });
                }
                inStaticSpan = false;
            }

            for (int f = start + 1; f < end; f++)
            {
                for (int c = 0; c < coreCount; c++)
                    curSamples[c] = curves[c].Read(f);

                bool isStatic = !cuts.Contains(f - 1);
                if (isStatic)
                {
                    for (int c = 0; c < coreCount; c++)
                    {
                        if (DistanceDouble(curSamples[c].Position, prevSamples[c].Position) >= StaticTranslationEpsilon ||
                            RotationAngleDeg(curSamples[c].Rotation, prevSamples[c].Rotation) >= StaticRotationDegThreshold)
                        {
                            isStatic = false;
                            break;
                        }
                    }
                }

                if (isStatic)
                {
                    if (!inStaticSpan)
                    {
                        inStaticSpan = true;
                        spanFirstStaticFrame = f;
                    }
                    spanLastStaticFrame = f;
                }
                else
                {
                    FlushStaticSpan();
                }

                var swap = prevSamples;
                prevSamples = curSamples;
                curSamples = swap;
            }

            FlushStaticSpan();
        }

        int deadFreezeCount = deadFreezeSpans.Count;

        // 4. Slow Blink Detection (geometry/cluster/panel-driven via MorphSafety, zero hardcoded morph names)
        var morphAnalysis = MorphSafety.AnalyzeModel(scene.Models[actor].Model);
        var eyelidPmxIndices = new HashSet<int>();
        foreach (var entry in morphAnalysis.Morphs)
        {
            if (IsBlinkCandidateMorph(entry))
                eyelidPmxIndices.Add(entry.PmxIndex);
        }

        var eyelidTrackIds = new List<string>();
        var blinkSamples = new List<BlinkSample>();
        int blinkCount = 0;
        int slowBlinkCount = 0;
        int heldClosedEyeCount = 0;

        if (eyelidPmxIndices.Count == 0)
        {
            unknown.Add("no eyelid/blink morphs identified via geometry analysis; slow-blink check skipped");
        }
        else
        {
            foreach (var (trackId, rawKeys, typedKeys) in morphTracks)
            {
                if (!scene.TryBound(trackId, out var binding) || binding is null) continue;
                if (!eyelidPmxIndices.Contains(binding.PmxIndex)) continue;
                eyelidTrackIds.Add(trackId);

                // Linear morph interpolation never exceeds the maximum keyframe weight.
                bool canReachPeak = false;
                for (int k = 0; k < typedKeys.Length; k++)
                {
                    if (typedKeys[k].Weight >= BlinkPeakThreshold)
                    {
                        canReachPeak = true;
                        break;
                    }
                }
                if (!canReachPeak) continue;

                var evaluator = MorphTiming.Evaluator(trackId, rawKeys);
                bool seenLow = false;
                int lastLowFrame = start;
                bool inPulse = false;
                int pulseStart = start;
                double peakWeight = 0.0;
                int peakFrame = start;
                int aboveHalfFrames = 0;
                int plateau90Frames = 0;

                for (int f = start; f < end; f++)
                {
                    if (f > start && cuts.Contains(f - 1))
                    {
                        inPulse = false;
                        seenLow = false;
                    }

                    float rawWeight = evaluator.Evaluate(f)[0];
                    if (!float.IsFinite(rawWeight))
                    {
                        inPulse = false;
                        seenLow = false;
                        continue;
                    }

                    double w = rawWeight;
                    if (!inPulse)
                    {
                        if (w <= BlinkLowThreshold)
                        {
                            seenLow = true;
                            lastLowFrame = f;
                        }
                        else if (seenLow)
                        {
                            inPulse = true;
                            pulseStart = lastLowFrame;
                            peakWeight = w;
                            peakFrame = f;
                            aboveHalfFrames = w >= BlinkPeakThreshold ? 1 : 0;
                            plateau90Frames = w >= BlinkPlateauThreshold ? 1 : 0;
                        }
                    }
                    else
                    {
                        if (w <= BlinkLowThreshold)
                        {
                            int pulseEnd = f;
                            int durationFrames = pulseEnd - pulseStart;
                            if (peakWeight >= BlinkPeakThreshold)
                            {
                                bool isHeldClosedEyes =
                                    aboveHalfFrames >= BlinkHeldHalfMaxFrames ||
                                    plateau90Frames > BlinkHeldPlateauMaxFrames ||
                                    (durationFrames > BlinkLongPulseDurationThreshold &&
                                     plateau90Frames >= BlinkLongPulsePlateauThreshold);

                                if (isHeldClosedEyes)
                                {
                                    heldClosedEyeCount++;
                                }
                                else
                                {
                                    blinkCount++;
                                    bool isSlow = durationFrames > maxBlinkFrames;
                                    double roundedPeak = Round6(peakWeight);
                                    if (request.Detail)
                                        blinkSamples.Add(new BlinkSample(
                                            trackId, pulseStart, pulseEnd, durationFrames, peakFrame, roundedPeak, isSlow));

                                    if (isSlow)
                                    {
                                        slowBlinkCount++;
                                        warnings.Add(new
                                        {
                                            code = "SLOW_BLINK",
                                            severity = "warning",
                                            track = trackId,
                                            start = pulseStart,
                                            end = pulseEnd,
                                            durationFrames,
                                            peakFrame,
                                            peakWeight = roundedPeak,
                                            humanReferenceRange = HumanBlinkDurationRange
                                        });
                                    }
                                }
                            }

                            inPulse = false;
                            seenLow = true;
                            lastLowFrame = f;
                        }
                        else
                        {
                            if (w > peakWeight)
                            {
                                peakWeight = w;
                                peakFrame = f;
                            }
                            if (w >= BlinkPeakThreshold) aboveHalfFrames++;
                            if (w >= BlinkPlateauThreshold) plateau90Frames++;
                        }
                    }
                }
            }
        }

        // 5. Eye-Lead Lag
        int headTurnCount = 0;
        int eyeLeadCount = 0;
        int eyeLagCount = 0;
        int eyeUnmatchedCount = 0;
        bool eyeTracksAnimated = false;
        var eyeLeadEvents = new List<EyeLeadEvent>();

        PmmBoneKeyframe[]? headKeys = null;
        if (rig.TryGet("head", out var headRole) &&
            headRole is not null &&
            headRole.TrackId is string headTrackId &&
            boneTracksById.TryGetValue(headTrackId, out var headTrackData))
        {
            headKeys = headTrackData.Keys;
        }

        var eyeTrackList = new List<PmmBoneKeyframe[]>();
        var eyeTrackSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string eyeRoleName in EyeRigRoles)
        {
            if (rig.TryGet(eyeRoleName, out var eyeRole) &&
                eyeRole is not null &&
                eyeRole.TrackId is string eyeTrackId &&
                eyeTrackSeen.Add(eyeTrackId) &&
                boneTracksById.TryGetValue(eyeTrackId, out var eyeTrackData))
            {
                eyeTrackList.Add(eyeTrackData.Keys);
            }
        }

        if (headKeys is null || eyeTrackList.Count == 0)
        {
            if (headKeys is null)
                unknown.Add("head rig role unbound; eye-lead check skipped");
            if (eyeTrackList.Count == 0)
                unknown.Add("eye rig roles (eyes/leftEye/rightEye) unbound; eye-lead check skipped");
        }
        else
        {
            var eyeOnsetSet = new SortedSet<int>();
            foreach (var eyeKeys in eyeTrackList)
            {
                for (int i = 1; i < eyeKeys.Length; i++)
                {
                    var kPrev = eyeKeys[i - 1];
                    var kNext = eyeKeys[i];
                    if (CrossesCut(kPrev.Frame, kNext.Frame)) continue;
                    if (RotationAngleDeg(kPrev.Rotation, kNext.Rotation) >= EyeTurnMinDeg)
                        eyeOnsetSet.Add(kPrev.Frame);
                }
            }

            int[] eyeOnsets = eyeOnsetSet.ToArray();
            eyeTracksAnimated = eyeOnsets.Length > 0;

            for (int i = 1; i < headKeys.Length; i++)
            {
                var kPrev = headKeys[i - 1];
                var kNext = headKeys[i];
                int tHead = kPrev.Frame;
                if (!InWindow(tHead)) continue;
                if (CrossesCut(kPrev.Frame, kNext.Frame)) continue;

                double headRotDeg = RotationAngleDeg(kPrev.Rotation, kNext.Rotation);
                if (headRotDeg < HeadTurnMinDeg) continue;

                headTurnCount++;
                int minEyeFrame = tHead - eyeLeadWindowFrames;
                int maxEyeFrame = tHead + eyeLeadWindowFrames;
                int? earliestEye = null;

                for (int e = 0; e < eyeOnsets.Length; e++)
                {
                    int tEye = eyeOnsets[e];
                    if (tEye < minEyeFrame) continue;
                    if (tEye > maxEyeFrame) break;
                    int lo = Math.Min(tEye, tHead);
                    int hi = Math.Max(tEye, tHead);
                    if (CrossesCut(lo, hi)) continue;
                    earliestEye = tEye;
                    break;
                }

                if (earliestEye is int matchedEye)
                {
                    int lag = matchedEye - tHead;
                    if (matchedEye <= tHead)
                    {
                        eyeLeadCount++;
                        if (request.Detail)
                            eyeLeadEvents.Add(new EyeLeadEvent(tHead, matchedEye, lag, Round6(headRotDeg), "lead"));
                    }
                    else
                    {
                        eyeLagCount++;
                        if (request.Detail)
                            eyeLeadEvents.Add(new EyeLeadEvent(tHead, matchedEye, lag, Round6(headRotDeg), "lag"));
                        warnings.Add(new
                        {
                            code = "EYE_LEAD_LAG",
                            severity = "warning",
                            headFrame = tHead,
                            eyeFrame = matchedEye,
                            lagFrames = lag
                        });
                    }
                }
                else
                {
                    eyeUnmatchedCount++;
                    if (request.Detail)
                        eyeLeadEvents.Add(new EyeLeadEvent(tHead, null, null, Round6(headRotDeg), "unmatched"));
                }
            }
        }

        // 6. Simultaneous-Landing Stiffness
        var landingsByFrame = new SortedDictionary<int, List<string>>();
        foreach (var (trackId, _, keys) in boneTracks)
        {
            for (int i = 1; i < keys.Length; i++)
            {
                var kPrev = keys[i - 1];
                var kCur = keys[i];
                int f = kCur.Frame;

                if (!InWindow(f)) continue;
                if (IsNearCut(f)) continue;
                if (f - kPrev.Frame < 2 || CrossesCut(kPrev.Frame, f)) continue;

                var interp = kCur.Interpolation;
                if (interp is null || interp.Count < 16) continue;

                bool landed =
                    (Math.Abs((double)kCur.Translation.X - kPrev.Translation.X) > ActiveTranslationEpsilon &&
                     IsLandingSlope(interp, 0)) ||
                    (Math.Abs((double)kCur.Translation.Y - kPrev.Translation.Y) > ActiveTranslationEpsilon &&
                     IsLandingSlope(interp, 4)) ||
                    (Math.Abs((double)kCur.Translation.Z - kPrev.Translation.Z) > ActiveTranslationEpsilon &&
                     IsLandingSlope(interp, 8)) ||
                    (RotationAngleDeg(kPrev.Rotation, kCur.Rotation) > ActiveRotationDegThreshold &&
                     IsLandingSlope(interp, 12));

                if (!landed) continue;

                if (!landingsByFrame.TryGetValue(f, out var frameTracks))
                {
                    frameTracks = new List<string>();
                    landingsByFrame[f] = frameTracks;
                }
                frameTracks.Add(trackId);
            }
        }

        var simultaneousLandings = new List<SimultaneousLandingEvent>();
        int maxSimultaneousLandingTracks = 0;

        foreach (var (frame, frameTracks) in landingsByFrame)
        {
            if (frameTracks.Count > maxSimultaneousLandingTracks)
                maxSimultaneousLandingTracks = frameTracks.Count;

            if (frameTracks.Count >= simultaneousLandingMinTracks)
            {
                var trackArray = frameTracks.ToArray();
                simultaneousLandings.Add(new SimultaneousLandingEvent(frame, trackArray.Length, trackArray));
                warnings.Add(new
                {
                    code = "SIMULTANEOUS_LANDING",
                    severity = "warning",
                    frame,
                    trackCount = trackArray.Length,
                    tracks = trackArray
                });
            }
        }

        int simultaneousLandingCount = simultaneousLandings.Count;

        var summary = new FluidityAuditSummary(
            WarningCount: warnings.Count,
            PassThroughCount: passThroughCount,
            DoubleZeroCount: doubleZeroCount,
            DoubleZeroRatio: doubleZeroRatio,
            CurveSeparationRatio: curveSeparationRatio,
            DeadFreezeCount: deadFreezeCount,
            SlowBlinkCount: slowBlinkCount,
            EyeLagCount: eyeLagCount,
            SimultaneousLandingCount: simultaneousLandingCount);

        var report = new
        {
            actor,
            start,
            end,
            summary,
            metrics = new
            {
                boneTrackCount = boneTracks.Count,
                morphTrackCount = morphTracks.Count,
                eyelidMorphCount = eyelidPmxIndices.Count,
                coreTrackCount = coreTrackEntries.Count,
                coreTrackFallback,
                passThroughCount,
                doubleZeroCount,
                doubleZeroRatio,
                multiActiveSegments,
                distinctCurveSegments,
                curveSeparationRatio,
                deadFreezeCount,
                longestStaticSpanFrames,
                blinkCount,
                slowBlinkCount,
                heldClosedEyeCount,
                headTurnCount,
                eyeLeadCount,
                eyeLagCount,
                eyeUnmatchedCount,
                eyeTracksAnimated,
                simultaneousLandingCount,
                maxSimultaneousLandingTracks
            },
            warnings = warnings.ToArray(),
            humanReferences = new
            {
                doubleZeroRatioRange = HumanDoubleZeroRange,
                curveSeparationRatioRange = HumanCurveSeparationRange,
                blinkDurationFramesRange = HumanBlinkDurationRange,
                maxNaturalFreezeFrames = deadFreezeFrames,
                eyeLeadWindowFrames
            },
            thresholds = new
            {
                stutterSlopeThreshold,
                stutterWarningRatio,
                deadFreezeFrames,
                maxBlinkFrames,
                eyeLeadWindowFrames,
                simultaneousLandingMinTracks
            },
            boundRoles,
            unknown = unknown.ToArray(),
            samples = request.Detail
                ? new
                {
                    passThroughStutters = stutterSamples.ToArray(),
                    uniformCurveSegments = uniformCurveSamples.ToArray(),
                    deadFreezeSpans = deadFreezeSpans.ToArray(),
                    blinks = blinkSamples.ToArray(),
                    eyeLeadEvents = eyeLeadEvents.ToArray(),
                    simultaneousLandings = simultaneousLandings.ToArray(),
                    coreTracks = coreTrackEntries.Select(e => e.TrackId).ToArray(),
                    eyelidTracks = eyelidTrackIds.ToArray()
                }
                : null
        };

        return new FluidityAuditOutcome(report, summary);
    }

    static HashSet<int> CollectCuts(Template scene, Scope scope)
    {
        var result = new HashSet<int>();
        if (scope.Cuts is { Length: > 0 } scopeCuts)
        {
            foreach (int c in scopeCuts)
                result.Add(c);
        }
        if (scene.Tracks.ContainsKey("camera"))
        {
            foreach (int c in CameraSafety.Cuts(scene, scope))
                result.Add(c);
        }
        return result;
    }

    static void CheckTranslationPassThrough(
        string trackId,
        int frame,
        string channel,
        int channelOffset,
        double d1,
        double d2,
        IReadOnlyList<byte> midInterp,
        IReadOnlyList<byte> nextInterp,
        double stutterSlopeThreshold,
        ref int passThroughCount,
        ref int doubleZeroCount,
        List<StutterSample> stutterSamples)
    {
        if (!double.IsFinite(d1) || !double.IsFinite(d2)) return;
        if (Math.Abs(d1) <= PassThroughMinTranslation || Math.Abs(d2) <= PassThroughMinTranslation) return;
        if (Math.Sign(d1) != Math.Sign(d2)) return;

        passThroughCount++;
        double s1In = IncomingSlope(midInterp, channelOffset);
        double s0Out = OutgoingSlope(nextInterp, channelOffset);
        if (double.IsFinite(s1In) && double.IsFinite(s0Out) &&
            s1In < stutterSlopeThreshold && s0Out < stutterSlopeThreshold)
        {
            doubleZeroCount++;
            stutterSamples.Add(new StutterSample(
                "PASS_THROUGH_STUTTER",
                trackId,
                frame,
                channel,
                Round6(s1In),
                Round6(s0Out)));
        }
    }

    static bool IsLandingSlope(IReadOnlyList<byte> interp, int channelOffset)
    {
        double s1In = IncomingSlope(interp, channelOffset);
        return double.IsFinite(s1In) && s1In < SimultaneousLandingSlopeThreshold;
    }

    internal static double IncomingSlope(IReadOnlyList<byte> interp, int channelOffset)
    {
        if (interp is null || interp.Count < channelOffset + 4) return 1.0;
        int x1 = interp[channelOffset];
        int y1 = interp[channelOffset + 1];
        int x2 = interp[channelOffset + 2];
        int y2 = interp[channelOffset + 3];
        int dx = 127 - x2;
        int dy = 127 - y2;
        if (dx == 0 && dy == 0)
        {
            dx = 127 - x1;
            dy = 127 - y1;
        }
        return dx == 0 ? (dy == 0 ? 1.0 : double.PositiveInfinity) : (double)dy / dx;
    }

    internal static double OutgoingSlope(IReadOnlyList<byte> interp, int channelOffset)
    {
        if (interp is null || interp.Count < channelOffset + 4) return 1.0;
        int x1 = interp[channelOffset];
        int y1 = interp[channelOffset + 1];
        int x2 = interp[channelOffset + 2];
        int y2 = interp[channelOffset + 3];
        int dx = x1;
        int dy = y1;
        if (dx == 0 && dy == 0)
        {
            dx = x2;
            dy = y2;
        }
        return dx == 0 ? (dy == 0 ? 1.0 : double.PositiveInfinity) : (double)dy / dx;
    }

    static bool IsBlinkCandidateMorph(MorphCatalogEntry entry)
    {
        if (entry.Cluster.StartsWith("eyelid", StringComparison.Ordinal))
            return true;

        if (entry.PanelName == "eye" &&
            entry.VertexCount > 0 &&
            !entry.IsSparseOverlay &&
            !HasRiskFlag(entry.RiskFlags, "PUPIL_SCALE_RISK") &&
            !HasRiskFlag(entry.RiskFlags, "EYE_WIDEN_RISK") &&
            !HasRiskFlag(entry.RiskFlags, "EYE_OVERLAY_OR_SWAP"))
        {
            return true;
        }

        return false;
    }

    static bool HasRiskFlag(string[] riskFlags, string flag)
    {
        for (int i = 0; i < riskFlags.Length; i++)
            if (string.Equals(riskFlags[i], flag, StringComparison.Ordinal))
                return true;
        return false;
    }

    static string ChannelName(int offset) => offset switch
    {
        0 => "X",
        4 => "Y",
        8 => "Z",
        12 => "R",
        _ => "?"
    };

    static double DistanceDouble(Vector3 a, Vector3 b)
    {
        double dx = (double)a.X - b.X;
        double dy = (double)a.Y - b.Y;
        double dz = (double)a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    static double RotationAngleDeg(Quaternion a, Quaternion b)
    {
        double normA = Math.Sqrt((double)a.X * a.X + (double)a.Y * a.Y + (double)a.Z * a.Z + (double)a.W * a.W);
        double normB = Math.Sqrt((double)b.X * b.X + (double)b.Y * b.Y + (double)b.Z * b.Z + (double)b.W * b.W);
        if (!double.IsFinite(normA) || !double.IsFinite(normB) || normA < 1e-12 || normB < 1e-12)
            return 0.0;

        double dot = ((double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z + (double)a.W * b.W) / (normA * normB);
        if (dot < 0.0) normB = -normB;

        double dx = a.X / normA - b.X / normB;
        double dy = a.Y / normA - b.Y / normB;
        double dz = a.Z / normA - b.Z / normB;
        double dw = a.W / normA - b.W / normB;
        double chord = Math.Sqrt(dx * dx + dy * dy + dz * dz + dw * dw);
        return 4.0 * Math.Asin(Math.Min(1.0, chord * 0.5)) * (180.0 / Math.PI);
    }

    static (double AngleDeg, Vector3 Axis) RelativeRotation(Quaternion from, Quaternion to)
    {
        double nf = Math.Sqrt((double)from.X * from.X + (double)from.Y * from.Y + (double)from.Z * from.Z + (double)from.W * from.W);
        double nt = Math.Sqrt((double)to.X * to.X + (double)to.Y * to.Y + (double)to.Z * to.Z + (double)to.W * to.W);
        if (!double.IsFinite(nf) || !double.IsFinite(nt) || nf < 1e-12 || nt < 1e-12)
            return (0.0, Vector3.Zero);

        double fx = -from.X / nf;
        double fy = -from.Y / nf;
        double fz = -from.Z / nf;
        double fw = from.W / nf;

        double tx = to.X / nt;
        double ty = to.Y / nt;
        double tz = to.Z / nt;
        double tw = to.W / nt;

        double qx = fw * tx + fx * tw + fy * tz - fz * ty;
        double qy = fw * ty - fx * tz + fy * tw + fz * tx;
        double qz = fw * tz + fx * ty - fy * tx + fz * tw;
        double qw = fw * tw - fx * tx - fy * ty - fz * tz;

        if (qw < 0.0)
        {
            qx = -qx;
            qy = -qy;
            qz = -qz;
            qw = -qw;
        }

        double sinHalf = Math.Sqrt(qx * qx + qy * qy + qz * qz);
        double angleDeg = 2.0 * Math.Atan2(sinHalf, qw) * (180.0 / Math.PI);
        if (sinHalf < 1e-12) return (0.0, Vector3.Zero);

        return (angleDeg, new Vector3((float)(qx / sinHalf), (float)(qy / sinHalf), (float)(qz / sinHalf)));
    }

    static double Round6(double value)
    {
        double rounded = Math.Round(value, 6);
        return rounded == 0.0 ? 0.0 : rounded;
    }
}
