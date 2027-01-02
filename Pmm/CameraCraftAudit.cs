using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using static Template;

record CameraCraftRequest(
    int? MinShotFrames = null,
    double? MaxCutsPer1000Frames = null,
    int? MinOutOfFrameFrames = null,
    double? MicroZoomMaxDelta = null,
    double? MicroJitterMaxDeg = null,
    double? MaxContinuousOrbitDeg = null,
    int? ParentedManualKeyWarning = null,
    bool Detail = false);

internal sealed record CameraCraftFrameSample(
    int Frame,
    SceneCamera Camera,
    PmmCameraPose Pose,
    Vector3? ActorAabbMin,
    Vector3? ActorAabbMax);

internal sealed record CameraCraftSummary(
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("shotCount")] int ShotCount,
    [property: JsonPropertyName("cutsPer1000Frames")] double CutsPer1000Frames,
    [property: JsonPropertyName("outOfFrameIntervals")] int OutOfFrameIntervals,
    [property: JsonPropertyName("shortCutCount")] int ShortCutCount,
    [property: JsonPropertyName("excessiveOrbitCount")] int ExcessiveOrbitCount,
    [property: JsonPropertyName("parentedManualDrift")] bool ParentedManualDrift);

internal sealed record CameraCraftOutcome(object Report, CameraCraftSummary Summary);

internal static class CameraCraftAudit
{
    const int DefaultMinShotFrames = 60;
    const double DefaultMaxCutsPer1000Frames = 6.0;
    const int DefaultMinOutOfFrameFrames = 5;
    const double DefaultMicroZoomMaxDelta = 4.0;
    const double DefaultMicroJitterMaxDeg = 2.5;
    const double DefaultMaxContinuousOrbitDeg = 180.0;
    const int DefaultParentedManualKeyWarning = 3;

    const double TinyCoverageThreshold = 0.005;
    const double MicroZoomMinDelta = 0.25;
    const double MicroZoomMaxLookAtDelta = 0.5;
    const double MicroZoomMaxAngleDeg = 2.0;
    const int MicroZoomWobbleMaxSpanFrames = 90;
    const double MicroJitterMinAngleDeg = 0.15;
    const double MicroJitterMinLookAtDelta = 0.02;
    const double MicroJitterMaxLookAtDelta = 0.5;
    const int MicroJitterLookAtMaxLegFrames = 45;
    const double OrbitReversalToleranceDeg = 2.0;

    static readonly (int A, int B)[] BoxEdges =
    [
        (0, 1), (2, 3), (4, 5), (6, 7),
        (0, 2), (1, 3), (4, 6), (5, 7),
        (0, 4), (1, 5), (2, 6), (3, 7)
    ];

    readonly record struct ShotSpan(int Index, int Start, int End)
    {
        public int FrameCount => End - Start;
    }

    enum CoverageState : byte
    {
        Unknown = 0,
        Normal = 1,
        Tiny = 2,
        OutOfFrame = 3
    }

    public static void ValidateRequest(CameraCraftRequest request)
    {
        Require(request is not null, "invalid camera craft request");
        if (request!.MinShotFrames is int minShot)
            Require(minShot >= 1, "invalid camera craft minShotFrames");
        if (request.MaxCutsPer1000Frames is double maxCuts)
            Require(double.IsFinite(maxCuts) && maxCuts > 0.0, "invalid camera craft maxCutsPer1000Frames");
        if (request.MinOutOfFrameFrames is int minOof)
            Require(minOof >= 1, "invalid camera craft minOutOfFrameFrames");
        if (request.MicroZoomMaxDelta is double microZoom)
            Require(double.IsFinite(microZoom) && microZoom > 0.0, "invalid camera craft microZoomMaxDelta");
        if (request.MicroJitterMaxDeg is double microJitter)
            Require(double.IsFinite(microJitter) && microJitter > 0.0, "invalid camera craft microJitterMaxDeg");
        if (request.MaxContinuousOrbitDeg is double maxOrbit)
            Require(double.IsFinite(maxOrbit) && maxOrbit > 0.0, "invalid camera craft maxContinuousOrbitDeg");
        if (request.ParentedManualKeyWarning is int parentedWarn)
            Require(parentedWarn >= 1, "invalid camera craft parentedManualKeyWarning");
    }

    public static CameraCraftOutcome Evaluate(
        Template scene,
        Scope scope,
        int actor,
        int start,
        int end,
        IReadOnlyList<CameraCraftFrameSample> samples,
        int width,
        int height,
        int[] cuts,
        CameraCraftRequest request)
    {
        _ = scope;
        ValidateRequest(request);
        Require(start >= 0 && end > start, "invalid window or margin");
        Require(width > 0 && height > 0, "invalid camera craft viewport");

        int minShotFrames = request.MinShotFrames ?? DefaultMinShotFrames;
        double maxCutsPer1000 = request.MaxCutsPer1000Frames ?? DefaultMaxCutsPer1000Frames;
        int minOutOfFrameFrames = request.MinOutOfFrameFrames ?? DefaultMinOutOfFrameFrames;
        double microZoomMaxDelta = request.MicroZoomMaxDelta ?? DefaultMicroZoomMaxDelta;
        double microJitterMaxDeg = request.MicroJitterMaxDeg ?? DefaultMicroJitterMaxDeg;
        double maxContinuousOrbitDeg = request.MaxContinuousOrbitDeg ?? DefaultMaxContinuousOrbitDeg;
        int parentedManualKeyWarning = request.ParentedManualKeyWarning ?? DefaultParentedManualKeyWarning;

        // Partition [start, end) into shots using deduplicated in-window cuts.
        int[] inWindowCuts = (cuts ?? [])
            .Where(c => c >= start && c < end - 1)
            .Distinct()
            .Order()
            .ToArray();

        var shots = new List<ShotSpan>(inWindowCuts.Length + 1);
        int shotStart = start;
        for (int i = 0; i < inWindowCuts.Length; i++)
        {
            int shotEnd = inWindowCuts[i] + 1;
            shots.Add(new ShotSpan(shots.Count, shotStart, shotEnd));
            shotStart = shotEnd;
        }
        shots.Add(new ShotSpan(shots.Count, shotStart, end));

        int ShotIndexOf(int frame)
        {
            int lo = 0, hi = shots.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var s = shots[mid];
                if (frame < s.Start) hi = mid - 1;
                else if (frame >= s.End) lo = mid + 1;
                else return mid;
            }
            return -1;
        }

        var warnings = new List<object>();
        var outOfFrameIntervals = new List<object>();

        // Per-shot accumulators for summary-first shot diagnostics.
        int[] shotSampleCounts = new int[shots.Count];
        double[] shotMinCov = new double[shots.Count];
        double[] shotMaxCov = new double[shots.Count];
        double[] shotSumCov = new double[shots.Count];
        double[] shotMaxOrbit = new double[shots.Count];
        bool[] shotShortCut = new bool[shots.Count];
        for (int i = 0; i < shots.Count; i++)
        {
            shotMinCov[i] = double.PositiveInfinity;
            shotMaxCov[i] = double.NegativeInfinity;
        }

        // Order samples inside [start, end).
        var orderedSamples = (samples ?? [])
            .Where(s => s is not null && s.Frame >= start && s.Frame < end)
            .OrderBy(s => s.Frame)
            .ToArray();

        // 1. Actor Out-of-Frame / Empty Shot & Screen Coverage
        var detailSamples = request.Detail ? new List<object>(orderedSamples.Length) : null;
        int outOfFrameSampleCount = 0;
        int tinyInFrameSampleCount = 0;
        int outOfFrameIntervalCount = 0;
        int tinyInFrameIntervalCount = 0;

        CoverageState runState = CoverageState.Unknown;
        int runShotIdx = -1;
        int runStartFrame = -1;
        int runLastFrame = -1;
        int runSampleCount = 0;
        double runMinCov = double.PositiveInfinity;
        double runMaxCov = double.NegativeInfinity;

        void FlushCoverageRun()
        {
            if (runState is not (CoverageState.OutOfFrame or CoverageState.Tiny) || runSampleCount <= 0)
                return;
            int frameSpan = runLastFrame - runStartFrame + 1;
            if (frameSpan < minOutOfFrameFrames)
                return;

            if (runState == CoverageState.OutOfFrame)
            {
                outOfFrameIntervalCount++;
                var interval = new
                {
                    code = "ACTOR_OUT_OF_FRAME",
                    severity = "error",
                    shotIndex = runShotIdx,
                    start = runStartFrame,
                    end = runLastFrame + 1,
                    frameSpan,
                    sampleCount = runSampleCount,
                    minCoverage = runMinCov,
                    maxCoverage = runMaxCov
                };
                outOfFrameIntervals.Add(interval);
                warnings.Add(interval);
            }
            else
            {
                tinyInFrameIntervalCount++;
                warnings.Add(new
                {
                    code = "ACTOR_TINY_IN_FRAME",
                    severity = "warning",
                    shotIndex = runShotIdx,
                    start = runStartFrame,
                    end = runLastFrame + 1,
                    frameSpan,
                    sampleCount = runSampleCount,
                    minCoverage = runMinCov,
                    maxCoverage = runMaxCov
                });
            }
        }

        for (int i = 0; i < orderedSamples.Length; i++)
        {
            var s = orderedSamples[i];
            int shotIdx = ShotIndexOf(s.Frame);
            if (shotIdx < 0) continue;

            double? coverage = null;
            CoverageState state = CoverageState.Unknown;
            if (s.ActorAabbMin is Vector3 aabbMin && s.ActorAabbMax is Vector3 aabbMax &&
                IsFinite(aabbMin) && IsFinite(aabbMax))
            {
                double cov = ComputeAabbScreenCoverage(s.Camera, width, height, aabbMin, aabbMax);
                coverage = cov;
                shotSampleCounts[shotIdx]++;
                if (cov < shotMinCov[shotIdx]) shotMinCov[shotIdx] = cov;
                if (cov > shotMaxCov[shotIdx]) shotMaxCov[shotIdx] = cov;
                shotSumCov[shotIdx] += cov;

                if (cov == 0.0)
                {
                    state = CoverageState.OutOfFrame;
                    outOfFrameSampleCount++;
                }
                else if (cov < TinyCoverageThreshold)
                {
                    state = CoverageState.Tiny;
                    tinyInFrameSampleCount++;
                }
                else
                {
                    state = CoverageState.Normal;
                }
            }

            if (state != runState || shotIdx != runShotIdx || s.Frame != runLastFrame + 1)
            {
                FlushCoverageRun();
                runState = state;
                runShotIdx = shotIdx;
                runStartFrame = s.Frame;
                runLastFrame = s.Frame;
                runSampleCount = 1;
                runMinCov = coverage ?? double.PositiveInfinity;
                runMaxCov = coverage ?? double.NegativeInfinity;
            }
            else
            {
                runLastFrame = s.Frame;
                runSampleCount++;
                if (coverage is double cov)
                {
                    if (cov < runMinCov) runMinCov = cov;
                    if (cov > runMaxCov) runMaxCov = cov;
                }
            }

            if (detailSamples != null)
            {
                detailSamples.Add(new
                {
                    frame = s.Frame,
                    shotIndex = shotIdx,
                    coverageRatio = coverage,
                    state = state switch
                    {
                        CoverageState.OutOfFrame => "outOfFrame",
                        CoverageState.Tiny => "tiny",
                        CoverageState.Normal => "inFrame",
                        _ => "unknown"
                    },
                    yawDeg = SampleYawDeg(s),
                    parented = s.Pose.ParentModelIndex >= 0
                });
            }
        }
        FlushCoverageRun();

        // 2. Cut Density & Short Cuts
        int windowFrames = end - start;
        double cutsPer1000 = inWindowCuts.Length * 1000.0 / windowFrames;
        if ((inWindowCuts.Length > 0 && windowFrames >= 120 && cutsPer1000 > maxCutsPer1000) ||
            (inWindowCuts.Length >= 3 && cutsPer1000 > maxCutsPer1000))
        {
            warnings.Add(new
            {
                code = "HIGH_CUT_DENSITY",
                severity = "warning",
                cutCount = inWindowCuts.Length,
                windowFrames,
                cutsPer1000Frames = cutsPer1000,
                maxCutsPer1000Frames = maxCutsPer1000
            });
        }

        int shortCutCount = 0;
        if (shots.Count > 1)
        {
            for (int i = 0; i < shots.Count; i++)
            {
                var shot = shots[i];
                if (shot.FrameCount < minShotFrames)
                {
                    shotShortCut[i] = true;
                    shortCutCount++;
                    warnings.Add(new
                    {
                        code = "SHORT_CUT",
                        severity = "warning",
                        shotIndex = shot.Index,
                        start = shot.Start,
                        end = shot.End,
                        frameCount = shot.FrameCount,
                        minShotFrames
                    });
                }
            }
        }

        // 3. Micro-Zoom & Micro-Jitter (inspect camera track keys strictly inside each shot)
        PmmCameraKeyframe[] camKeys = scene.Tracks.TryGetValue("camera", out var rawCamTrack)
            ? rawCamTrack.OfType<PmmCameraKeyframe>().OrderBy(k => k.Frame).ToArray()
            : [];

        int microZoomCount = 0;
        int microJitterCount = 0;

        for (int si = 0; si < shots.Count; si++)
        {
            var shot = shots[si];
            var shotKeys = camKeys.Where(k => k.Frame >= shot.Start && k.Frame < shot.End).ToArray();
            if (shotKeys.Length < 2)
                continue;

            // Micro-Zoom: per-pair static-aim small distance delta OR rapid sign-flipping distance wobble.
            int pairCount = shotKeys.Length - 1;
            var zoomFlag = new bool[pairCount];
            var zoomFlip = new bool[pairCount];
            var zoomDelta = new double[pairCount];

            for (int i = 0; i < pairCount; i++)
            {
                var k1 = shotKeys[i];
                var k2 = shotKeys[i + 1];
                if (k2.Frame - k1.Frame < 2) continue;
                if (k1.ParentModelIndex >= 0 || k2.ParentModelIndex >= 0) continue;

                double dDist = Math.Abs((double)k2.Distance - k1.Distance);
                zoomDelta[i] = dDist;
                if (dDist >= MicroZoomMinDelta && dDist <= microZoomMaxDelta)
                {
                    double lookAtDist = Vector3.Distance(k1.LookAt, k2.LookAt);
                    double angDeg = AngleDiffDeg(k1, k2);
                    if (lookAtDist < MicroZoomMaxLookAtDelta && angDeg < MicroZoomMaxAngleDeg)
                        zoomFlag[i] = true;
                }
            }

            for (int i = 0; i + 2 < shotKeys.Length; i++)
            {
                var k0 = shotKeys[i];
                var k1 = shotKeys[i + 1];
                var k2 = shotKeys[i + 2];
                if (k1.Frame - k0.Frame < 2 || k2.Frame - k1.Frame < 2) continue;
                if (k2.Frame - k0.Frame > MicroZoomWobbleMaxSpanFrames) continue;
                if (k0.ParentModelIndex >= 0 || k1.ParentModelIndex >= 0 || k2.ParentModelIndex >= 0) continue;

                double d1 = (double)k1.Distance - k0.Distance;
                double d2 = (double)k2.Distance - k1.Distance;
                double ad1 = Math.Abs(d1);
                double ad2 = Math.Abs(d2);
                if (d1 * d2 < 0.0 &&
                    ad1 >= MicroZoomMinDelta && ad1 <= microZoomMaxDelta &&
                    ad2 >= MicroZoomMinDelta && ad2 <= microZoomMaxDelta)
                {
                    zoomFlag[i] = true;
                    zoomFlag[i + 1] = true;
                    zoomFlip[i] = true;
                }
            }

            // Merge contiguous flagged micro-zoom pairs into spans.
            int idx = 0;
            while (idx < pairCount)
            {
                if (!zoomFlag[idx]) { idx++; continue; }
                int spanFirst = idx;
                double maxDelta = 0.0;
                int flips = 0;
                while (idx < pairCount && zoomFlag[idx])
                {
                    if (zoomDelta[idx] > maxDelta) maxDelta = zoomDelta[idx];
                    if (zoomFlip[idx]) flips++;
                    idx++;
                }
                int spanLast = idx - 1;
                microZoomCount++;
                warnings.Add(new
                {
                    code = "MICRO_ZOOM",
                    severity = "warning",
                    shotIndex = shot.Index,
                    start = shotKeys[spanFirst].Frame,
                    end = shotKeys[spanLast + 1].Frame,
                    pairCount = spanLast - spanFirst + 1,
                    signFlipCount = flips,
                    maxDeltaDistance = maxDelta,
                    microZoomMaxDelta
                });
            }

            // Micro-Jitter: consecutive non-cut camera key triple (k0, k1, k2) reversing angle or LookAt with tiny amplitude.
            if (shotKeys.Length >= 3)
            {
                int tripleCount = shotKeys.Length - 2;
                var jitterFlag = new bool[tripleCount];
                var jitterAngMax = new double[tripleCount];
                var jitterPosMax = new double[tripleCount];

                for (int i = 0; i < tripleCount; i++)
                {
                    var k0 = shotKeys[i];
                    var k1 = shotKeys[i + 1];
                    var k2 = shotKeys[i + 2];
                    if (k1.Frame - k0.Frame < 2 || k2.Frame - k1.Frame < 2) continue;
                    if (!SameCameraParent(k0, k1) || !SameCameraParent(k1, k2)) continue;

                    const double RadToDeg = 180.0 / Math.PI;
                    double ax1 = ((double)k1.Angle.X - k0.Angle.X) * RadToDeg;
                    double ay1 = ((double)k1.Angle.Y - k0.Angle.Y) * RadToDeg;
                    double az1 = ((double)k1.Angle.Z - k0.Angle.Z) * RadToDeg;
                    double ax2 = ((double)k2.Angle.X - k1.Angle.X) * RadToDeg;
                    double ay2 = ((double)k2.Angle.Y - k1.Angle.Y) * RadToDeg;
                    double az2 = ((double)k2.Angle.Z - k1.Angle.Z) * RadToDeg;

                    double step1Deg = Math.Sqrt(ax1 * ax1 + ay1 * ay1 + az1 * az1);
                    double step2Deg = Math.Sqrt(ax2 * ax2 + ay2 * ay2 + az2 * az2);
                    double angDot = ax1 * ax2 + ay1 * ay2 + az1 * az2;
                    bool angleJitter =
                        step1Deg >= MicroJitterMinAngleDeg && step1Deg <= microJitterMaxDeg &&
                        step2Deg >= MicroJitterMinAngleDeg && step2Deg <= microJitterMaxDeg &&
                        angDot < 0.0;

                    var dp1 = k1.LookAt - k0.LookAt;
                    var dp2 = k2.LookAt - k1.LookAt;
                    double len1 = dp1.Length();
                    double len2 = dp2.Length();
                    bool lookAtJitter =
                        (k1.Frame - k0.Frame) <= MicroJitterLookAtMaxLegFrames &&
                        (k2.Frame - k1.Frame) <= MicroJitterLookAtMaxLegFrames &&
                        len1 >= MicroJitterMinLookAtDelta && len1 < MicroJitterMaxLookAtDelta &&
                        len2 >= MicroJitterMinLookAtDelta && len2 < MicroJitterMaxLookAtDelta &&
                        Vector3.Dot(dp1, dp2) < 0f;

                    if (angleJitter || lookAtJitter)
                    {
                        jitterFlag[i] = true;
                        jitterAngMax[i] = angleJitter ? Math.Max(step1Deg, step2Deg) : 0.0;
                        jitterPosMax[i] = lookAtJitter ? Math.Max(len1, len2) : 0.0;
                    }
                }

                int tIdx = 0;
                while (tIdx < tripleCount)
                {
                    if (!jitterFlag[tIdx]) { tIdx++; continue; }
                    int spanFirst = tIdx;
                    double maxDeg = 0.0;
                    double maxPos = 0.0;
                    while (tIdx < tripleCount && jitterFlag[tIdx])
                    {
                        if (jitterAngMax[tIdx] > maxDeg) maxDeg = jitterAngMax[tIdx];
                        if (jitterPosMax[tIdx] > maxPos) maxPos = jitterPosMax[tIdx];
                        tIdx++;
                    }
                    int spanLast = tIdx - 1;
                    microJitterCount++;
                    warnings.Add(new
                    {
                        code = "MICRO_JITTER",
                        severity = "warning",
                        shotIndex = shot.Index,
                        start = shotKeys[spanFirst].Frame,
                        end = shotKeys[spanLast + 2].Frame,
                        tripleCount = spanLast - spanFirst + 1,
                        maxStepDeg = maxDeg,
                        maxLookAtStep = maxPos,
                        microJitterMaxDeg
                    });
                }
            }
        }

        // 4. Excessive Continuous Orbit Spin
        int excessiveOrbitCount = 0;
        double overallMaxOrbitDeg = 0.0;

        for (int si = 0; si < shots.Count; si++)
        {
            var shot = shots[si];
            var shotSamples = orderedSamples.Where(s => s.Frame >= shot.Start && s.Frame < shot.End).ToArray();
            if (shotSamples.Length < 2)
                continue;

            int sweepDir = 0;
            double currentSweep = 0.0;
            double peakSweep = 0.0;
            int sweepStartFrame = shotSamples[0].Frame;
            int peakSweepEndFrame = shotSamples[0].Frame;
            double reverseAccum = 0.0;
            int reverseStartFrame = shotSamples[0].Frame;

            void FinalizeSweep()
            {
                double mag = Math.Abs(peakSweep);
                if (mag > shotMaxOrbit[si]) shotMaxOrbit[si] = mag;
                if (mag > overallMaxOrbitDeg) overallMaxOrbitDeg = mag;
                if (mag > maxContinuousOrbitDeg)
                {
                    excessiveOrbitCount++;
                    warnings.Add(new
                    {
                        code = "EXCESSIVE_ORBIT_SPIN",
                        severity = "warning",
                        shotIndex = shot.Index,
                        start = sweepStartFrame,
                        end = peakSweepEndFrame + 1,
                        totalDegrees = mag,
                        signedDegrees = peakSweep,
                        maxContinuousOrbitDeg
                    });
                }
            }

            for (int i = 1; i < shotSamples.Length; i++)
            {
                var prev = shotSamples[i - 1];
                var curr = shotSamples[i];
                double deltaDeg = YawDeltaDeg(prev, curr);
                if (!double.IsFinite(deltaDeg) || Math.Abs(deltaDeg) < 1e-6)
                    continue;

                int dir = deltaDeg > 0.0 ? 1 : -1;
                if (sweepDir == 0)
                {
                    sweepDir = dir;
                    currentSweep = deltaDeg;
                    peakSweep = deltaDeg;
                    sweepStartFrame = prev.Frame;
                    peakSweepEndFrame = curr.Frame;
                    reverseAccum = 0.0;
                }
                else if (dir == sweepDir)
                {
                    currentSweep += deltaDeg;
                    reverseAccum = 0.0;
                    if (Math.Abs(currentSweep) >= Math.Abs(peakSweep))
                    {
                        peakSweep = currentSweep;
                        peakSweepEndFrame = curr.Frame;
                    }
                }
                else
                {
                    if (reverseAccum == 0.0)
                        reverseStartFrame = prev.Frame;
                    double nextReverse = reverseAccum + Math.Abs(deltaDeg);
                    if (nextReverse <= OrbitReversalToleranceDeg)
                    {
                        reverseAccum = nextReverse;
                        currentSweep += deltaDeg;
                    }
                    else
                    {
                        FinalizeSweep();
                        sweepDir = dir;
                        currentSweep = dir * nextReverse;
                        peakSweep = currentSweep;
                        sweepStartFrame = reverseStartFrame;
                        peakSweepEndFrame = curr.Frame;
                        reverseAccum = 0.0;
                    }
                }
            }
            if (sweepDir != 0)
                FinalizeSweep();
        }

        // 5. Outside-Parent Camera Manual Key Drift (evaluated per shot & per contiguous same-parent run)
        int totalParentedKeyCount = 0;
        int changedParentedKeys = 0;
        int minChangedThreshold = Math.Max(1, Math.Min(2, parentedManualKeyWarning - 1));
        bool parentedManualDrift = false;

        for (int si = 0; si < shots.Count; si++)
        {
            var shot = shots[si];
            var shotKeys = camKeys.Where(k => k.Frame >= shot.Start && k.Frame < shot.End).ToArray();
            var runKeys = new List<PmmCameraKeyframe>();
            int runModelIndex = -1;
            int runBoneIndex = -1;

            void FlushParentedRun()
            {
                if (runKeys.Count == 0)
                    return;
                totalParentedKeyCount += runKeys.Count;
                int runChanged = 0;
                for (int r = 1; r < runKeys.Count; r++)
                {
                    if (ParentedPoseChanged(runKeys[r - 1], runKeys[r]))
                        runChanged++;
                }
                changedParentedKeys += runChanged;
                if (runKeys.Count >= parentedManualKeyWarning && runChanged >= minChangedThreshold)
                {
                    parentedManualDrift = true;
                    warnings.Add(new
                    {
                        code = "PARENTED_CAMERA_MANUAL_DRIFT",
                        severity = "warning",
                        shotIndex = shot.Index,
                        parentModelIndex = runModelIndex,
                        parentBoneIndex = runBoneIndex,
                        parentedKeyCount = runKeys.Count,
                        changedKeyCount = runChanged,
                        firstFrame = runKeys[0].Frame,
                        lastFrame = runKeys[^1].Frame,
                        parentedManualKeyWarning
                    });
                }
                runKeys.Clear();
                runModelIndex = -1;
                runBoneIndex = -1;
            }

            for (int k = 0; k < shotKeys.Length; k++)
            {
                var key = shotKeys[k];
                if (key.ParentModelIndex < 0)
                {
                    FlushParentedRun();
                    continue;
                }
                if (runKeys.Count > 0 &&
                    (key.ParentModelIndex != runModelIndex || key.ParentBoneIndex != runBoneIndex))
                {
                    FlushParentedRun();
                }
                if (runKeys.Count == 0)
                {
                    runModelIndex = key.ParentModelIndex;
                    runBoneIndex = key.ParentBoneIndex;
                }
                runKeys.Add(key);
            }
            FlushParentedRun();
        }

        var summary = new CameraCraftSummary(
            WarningCount: warnings.Count,
            ShotCount: shots.Count,
            CutsPer1000Frames: cutsPer1000,
            OutOfFrameIntervals: outOfFrameIntervalCount,
            ShortCutCount: shortCutCount,
            ExcessiveOrbitCount: excessiveOrbitCount,
            ParentedManualDrift: parentedManualDrift);

        var shotReports = new object[shots.Count];
        for (int i = 0; i < shots.Count; i++)
        {
            var shot = shots[i];
            int count = shotSampleCounts[i];
            shotReports[i] = new
            {
                index = shot.Index,
                start = shot.Start,
                end = shot.End,
                frameCount = shot.FrameCount,
                sampleCount = count,
                minCoverage = count > 0 ? shotMinCov[i] : (double?)null,
                maxCoverage = count > 0 ? shotMaxCov[i] : (double?)null,
                meanCoverage = count > 0 ? shotSumCov[i] / count : (double?)null,
                maxContinuousOrbitDeg = shotMaxOrbit[i],
                shortCut = shotShortCut[i]
            };
        }

        var metrics = new
        {
            windowFrames,
            cutCount = inWindowCuts.Length,
            shotCount = shots.Count,
            cutsPer1000Frames = cutsPer1000,
            sampledFrameCount = orderedSamples.Length,
            outOfFrameSampleCount,
            tinyInFrameSampleCount,
            outOfFrameIntervalCount,
            tinyInFrameIntervalCount,
            shortCutCount,
            microZoomCount,
            microJitterCount,
            excessiveOrbitCount,
            maxContinuousOrbitDeg = overallMaxOrbitDeg,
            parentedKeyCount = totalParentedKeyCount,
            changedParentedKeyCount = changedParentedKeys,
            parentedManualDrift,
            thresholds = new
            {
                minShotFrames,
                maxCutsPer1000Frames = maxCutsPer1000,
                minOutOfFrameFrames,
                microZoomMaxDelta,
                microJitterMaxDeg,
                maxContinuousOrbitDeg,
                parentedManualKeyWarning
            }
        };

        var report = new
        {
            summary,
            actor,
            start,
            end,
            width,
            height,
            shots = shotReports,
            metrics,
            warnings = warnings.ToArray(),
            outOfFrameIntervals = outOfFrameIntervals.ToArray(),
            samples = request.Detail ? detailSamples!.ToArray() : null
        };

        return new CameraCraftOutcome(report, summary);
    }

    static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    static bool SameCameraParent(PmmCameraKeyframe a, PmmCameraKeyframe b)
    {
        if (a.ParentModelIndex < 0 && b.ParentModelIndex < 0) return true;
        return a.ParentModelIndex == b.ParentModelIndex && a.ParentBoneIndex == b.ParentBoneIndex;
    }

    static bool ParentedPoseChanged(PmmCameraKeyframe a, PmmCameraKeyframe b) =>
        Vector3.DistanceSquared(a.LookAt, b.LookAt) > 1e-6f ||
        Vector3.DistanceSquared(a.Angle, b.Angle) > 1e-8f ||
        MathF.Abs(a.Distance - b.Distance) > 1e-4f;

    static double AngleDiffDeg(PmmCameraKeyframe a, PmmCameraKeyframe b)
    {
        double dx = (double)b.Angle.X - a.Angle.X;
        double dy = (double)b.Angle.Y - a.Angle.Y;
        double dz = (double)b.Angle.Z - a.Angle.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz) * (180.0 / Math.PI);
    }

    static double SampleYawDeg(CameraCraftFrameSample sample)
    {
        if (sample.Pose.ParentModelIndex < 0)
            return sample.Pose.Angle.Y * (180.0 / Math.PI);
        var back = sample.Camera.Eye - sample.Camera.Target;
        double hSq = (double)back.X * back.X + (double)back.Z * back.Z;
        return hSq >= 1e-8
            ? Math.Atan2(back.X, back.Z) * (180.0 / Math.PI)
            : sample.Pose.Angle.Y * (180.0 / Math.PI);
    }

    static double YawDeltaDeg(CameraCraftFrameSample prev, CameraCraftFrameSample curr)
    {
        if (prev.Pose.ParentModelIndex < 0 && curr.Pose.ParentModelIndex < 0)
            return ((double)curr.Pose.Angle.Y - prev.Pose.Angle.Y) * (180.0 / Math.PI);

        var vPrev = prev.Camera.Eye - prev.Camera.Target;
        var vCurr = curr.Camera.Eye - curr.Camera.Target;
        double hPrevSq = (double)vPrev.X * vPrev.X + (double)vPrev.Z * vPrev.Z;
        double hCurrSq = (double)vCurr.X * vCurr.X + (double)vCurr.Z * vCurr.Z;
        if (hPrevSq < 1e-8 || hCurrSq < 1e-8)
            return 0.0;

        double azPrev = Math.Atan2(vPrev.X, vPrev.Z) * (180.0 / Math.PI);
        double azCurr = Math.Atan2(vCurr.X, vCurr.Z) * (180.0 / Math.PI);
        return WrapSigned180(azCurr - azPrev);
    }

    static double WrapSigned180(double deg)
    {
        double wrapped = (deg + 180.0) % 360.0;
        if (wrapped < 0.0) wrapped += 360.0;
        return wrapped - 180.0;
    }

    static double ComputeAabbScreenCoverage(SceneCamera camera, int width, int height, Vector3 rawMin, Vector3 rawMax)
    {
        var min = Vector3.Min(rawMin, rawMax);
        var max = Vector3.Max(rawMin, rawMax);
        var eye = camera.Eye;
        // Camera inside actor AABB -> full coverage, never false-positive out-of-frame.
        if (eye.X >= min.X && eye.X <= max.X &&
            eye.Y >= min.Y && eye.Y <= max.Y &&
            eye.Z >= min.Z && eye.Z <= max.Z)
        {
            return 1.0;
        }

        var forward = Vector3.Normalize(camera.Target - eye);
        float nearPlane = MathF.Max(camera.Near, 1e-4f);
        float farPlane = camera.Far;

        Span<Vector3> corners = stackalloc Vector3[8];
        corners[0] = new Vector3(min.X, min.Y, min.Z);
        corners[1] = new Vector3(max.X, min.Y, min.Z);
        corners[2] = new Vector3(min.X, max.Y, min.Z);
        corners[3] = new Vector3(max.X, max.Y, min.Z);
        corners[4] = new Vector3(min.X, min.Y, max.Z);
        corners[5] = new Vector3(max.X, min.Y, max.Z);
        corners[6] = new Vector3(min.X, max.Y, max.Z);
        corners[7] = new Vector3(max.X, max.Y, max.Z);

        Span<float> depths = stackalloc float[8];
        float minDepth = float.PositiveInfinity;
        float maxDepth = float.NegativeInfinity;
        for (int i = 0; i < 8; i++)
        {
            float d = Vector3.Dot(corners[i] - eye, forward);
            depths[i] = d;
            if (d < minDepth) minDepth = d;
            if (d > maxDepth) maxDepth = d;
        }

        if (maxDepth <= nearPlane || minDepth >= farPlane)
            return 0.0;

        // Collect all vertices of the convex AABB intersected with the [nearPlane, farPlane] depth slab,
        // plus the AABB center when inside the slab, so close-ups straddling the near plane never false-positive.
        Span<Vector3> clipped = stackalloc Vector3[36];
        int pointCount = 0;
        for (int i = 0; i < 8; i++)
        {
            if (depths[i] >= nearPlane && depths[i] <= farPlane)
                clipped[pointCount++] = corners[i];
        }

        var center = 0.5f * (min + max);
        float centerDepth = Vector3.Dot(center - eye, forward);
        if (centerDepth >= nearPlane && centerDepth <= farPlane)
            clipped[pointCount++] = center;

        foreach (var (u, v) in BoxEdges)
        {
            float du = depths[u];
            float dv = depths[v];
            if ((du < nearPlane && dv < nearPlane) || (du > farPlane && dv > farPlane))
                continue;
            float denom = dv - du;
            if (MathF.Abs(denom) < 1e-8f)
                continue;
            if ((du < nearPlane && dv >= nearPlane) || (dv < nearPlane && du >= nearPlane))
            {
                float t = (nearPlane - du) / denom;
                clipped[pointCount++] = Vector3.Lerp(corners[u], corners[v], t);
            }
            if ((du > farPlane && dv <= farPlane) || (dv > farPlane && du <= farPlane))
            {
                float t = (farPlane - du) / denom;
                clipped[pointCount++] = Vector3.Lerp(corners[u], corners[v], t);
            }
        }

        if (pointCount == 0)
            return 0.0;

        Matrix4x4 vp = camera.ViewProjection(width, height);
        double minU = double.PositiveInfinity;
        double maxU = double.NegativeInfinity;
        double minV = double.PositiveInfinity;
        double maxV = double.NegativeInfinity;
        int projected = 0;

        for (int i = 0; i < pointCount; i++)
        {
            var h = Vector4.Transform(new Vector4(clipped[i], 1f), vp);
            if (!float.IsFinite(h.W) || h.W <= 1e-5f)
                continue;
            double u = 0.5 + 0.5 * ((double)h.X / h.W);
            double v = 0.5 - 0.5 * ((double)h.Y / h.W);
            if (!double.IsFinite(u) || !double.IsFinite(v))
                continue;
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
            projected++;
        }

        if (projected == 0)
            return 0.0;

        double clMinU = Math.Clamp(minU, 0.0, 1.0);
        double clMaxU = Math.Clamp(maxU, 0.0, 1.0);
        double clMinV = Math.Clamp(minV, 0.0, 1.0);
        double clMaxV = Math.Clamp(maxV, 0.0, 1.0);
        double overlapW = Math.Max(0.0, clMaxU - clMinU);
        double overlapH = Math.Max(0.0, clMaxV - clMinV);
        return overlapW * overlapH;
    }
}
