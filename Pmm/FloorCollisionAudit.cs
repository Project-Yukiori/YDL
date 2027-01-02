using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

record FloorAuditRequest(
    double? FloorY = null,
    int? FloorActor = null,
    RigRoleOverrides? Rig = null,
    bool AutoBind = true,
    double? PenetrationThreshold = null,
    double? FloatThreshold = null,
    int? MinFloatFrames = null,
    double? SlideThreshold = null,
    int? Step = null,
    bool Detail = false);

internal sealed record FloorAuditSummary(
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("penetrationIntervals")] int PenetrationIntervals,
    [property: JsonPropertyName("floatIntervals")] int FloatIntervals,
    [property: JsonPropertyName("slideIntervals")] int SlideIntervals,
    [property: JsonPropertyName("minFootY")] double? MinFootY);

internal sealed record FloorAuditOutcome(object Report, FloorAuditSummary Summary);

internal sealed record FloorAuditInterval(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("side")] string Side,
    [property: JsonPropertyName("start")] int Start,
    [property: JsonPropertyName("end")] int End,
    [property: JsonPropertyName("frameCount")] int FrameCount,
    [property: JsonPropertyName("peakFrame")] int PeakFrame,
    [property: JsonPropertyName("peakValue")] double PeakValue);

record SelfCollisionAuditRequest(
    RigRoleOverrides? Rig = null,
    bool AutoBind = true,
    int? Step = null,
    double? PenetrationDepth = null,
    int[]? TargetProps = null,
    int? MaxTriangles = null,
    bool Detail = false);

internal sealed record SelfCollisionAuditSummary(
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("selfIntervals")] int SelfIntervals,
    [property: JsonPropertyName("propIntervals")] int PropIntervals,
    [property: JsonPropertyName("peakDepth")] double PeakDepth);

internal sealed record SelfCollisionAuditOutcome(object Report, SelfCollisionAuditSummary Summary);

internal sealed record SelfCollisionInterval(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("part")] string Part,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("start")] int Start,
    [property: JsonPropertyName("end")] int End,
    [property: JsonPropertyName("frameCount")] int FrameCount,
    [property: JsonPropertyName("peakFrame")] int PeakFrame,
    [property: JsonPropertyName("peakDepth")] double PeakDepth);

file static class FloorCollisionHelpers
{
    public static bool TryGetRole(ResolvedRig rig, string role, [NotNullWhen(true)] out ResolvedBoneRole? entry)
    {
        if (rig.TryGet(role, out var found) && found is not null)
        {
            entry = found;
            return true;
        }
        entry = null;
        return false;
    }

    public static bool TryGetFirstRole(
        ResolvedRig rig,
        [NotNullWhen(true)] out ResolvedBoneRole? entry,
        params string[] roles)
    {
        foreach (string role in roles)
        {
            if (TryGetRole(rig, role, out entry))
                return true;
        }
        entry = null;
        return false;
    }

    public static void AddBoneWithDeformCluster(HashSet<int> target, IReadOnlyList<PmxBone> bones, ResolvedBoneRole? role)
    {
        if (role is null || (uint)role.PmxIndex >= (uint)bones.Count) return;
        target.Add(role.PmxIndex);
        foreach (int idx in RigRoles.CollectDeformBoneCluster(bones, role.PmxIndex))
        {
            if ((uint)idx < (uint)bones.Count)
                target.Add(idx);
        }
    }

    public static void ExpandDirectAppendFollowers(HashSet<int> target, IReadOnlyList<PmxBone> bones)
    {
        if (target.Count == 0 || bones.Count == 0) return;
        const PmxBoneFlags appendMask = PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate;
        int count = bones.Count;
        List<int>?[] followers = new List<int>?[count];
        for (int i = 0; i < count; i++)
        {
            var bone = bones[i];
            if ((bone.Flags & appendMask) != 0 &&
                float.IsFinite(bone.AppendWeight) &&
                MathF.Abs(bone.AppendWeight) > 1e-6f)
            {
                int src = bone.AppendBoneIndex;
                if ((uint)src < (uint)count && src != i)
                {
                    followers[src] ??= [];
                    followers[src]!.Add(i);
                }
            }
        }

        var queue = new Queue<int>(target);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if ((uint)cur >= (uint)count) continue;
            if (followers[cur] is { } list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    int next = list[i];
                    if (target.Add(next))
                        queue.Enqueue(next);
                }
            }
        }
    }

    // Matches ContactGeometry.VertexUsesExcludedBone slot and weight semantics exactly.
    public static bool VertexUsesBoneSet(PmxVertex vtx, int boneCount, IReadOnlySet<int> boneSet)
    {
        if (boneSet.Count == 0 || boneCount <= 0) return false;
        if (vtx.BoneIndices is null || vtx.BoneWeights is null) return false;
        int slots = vtx.WeightType switch
        {
            PmxVertexWeightType.Bdef1 => 1,
            PmxVertexWeightType.Bdef2 or PmxVertexWeightType.Sdef => 2,
            _ => 4
        };
        int count = Math.Min(slots, Math.Min(vtx.BoneIndices.Count, vtx.BoneWeights.Count));
        int firstValidBone = -1;
        bool anyNonZero = false;
        for (int s = 0; s < count; s++)
        {
            int bi = vtx.BoneIndices[s];
            if ((uint)bi < (uint)boneCount)
            {
                if (firstValidBone < 0) firstValidBone = bi;
                float bw = vtx.BoneWeights[s];
                if (!float.IsFinite(bw) || bw > 0f)
                {
                    anyNonZero = true;
                    if (boneSet.Contains(bi))
                        return true;
                }
            }
        }
        if (!anyNonZero && boneCount > 0)
            return boneSet.Contains(firstValidBone >= 0 ? firstValidBone : 0);
        return false;
    }

    public static bool IsFiniteVector(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static int[] CollectWeightedVertices(PmxModel model, IReadOnlySet<int> boneSet)
    {
        if (boneSet.Count == 0 || model.Vertices.Count == 0) return [];
        int boneCount = model.Bones.Count;
        var list = new List<int>();
        for (int v = 0; v < model.Vertices.Count; v++)
        {
            if (VertexUsesBoneSet(model.Vertices[v], boneCount, boneSet))
                list.Add(v);
        }
        return list.ToArray();
    }

    public static int[] SelectExtremalVertices(PmxModel model, IReadOnlySet<int> boneSet, int maxCount)
    {
        if (boneSet.Count == 0 || model.Vertices.Count == 0 || maxCount <= 0) return [];
        int boneCount = model.Bones.Count;
        var candidates = new List<int>();
        for (int v = 0; v < model.Vertices.Count; v++)
        {
            var vtx = model.Vertices[v];
            if (IsFiniteVector(vtx.Position) && VertexUsesBoneSet(vtx, boneCount, boneSet))
                candidates.Add(v);
        }
        if (candidates.Count <= maxCount)
            return candidates.ToArray();

        int minX = candidates[0], maxX = candidates[0];
        int minY = candidates[0], maxY = candidates[0];
        int minZ = candidates[0], maxZ = candidates[0];
        var p0 = model.Vertices[candidates[0]].Position;
        float minXv = p0.X, maxXv = p0.X;
        float minYv = p0.Y, maxYv = p0.Y;
        float minZv = p0.Z, maxZv = p0.Z;

        for (int i = 1; i < candidates.Count; i++)
        {
            int vi = candidates[i];
            var p = model.Vertices[vi].Position;
            if (p.X < minXv) { minXv = p.X; minX = vi; }
            if (p.X > maxXv) { maxXv = p.X; maxX = vi; }
            if (p.Y < minYv) { minYv = p.Y; minY = vi; }
            if (p.Y > maxYv) { maxYv = p.Y; maxY = vi; }
            if (p.Z < minZv) { minZv = p.Z; minZ = vi; }
            if (p.Z > maxZv) { maxZv = p.Z; maxZ = vi; }
        }

        var selected = new List<int>(maxCount);
        var chosen = new HashSet<int>();
        void TryAdd(int vi)
        {
            if (selected.Count < maxCount && chosen.Add(vi))
                selected.Add(vi);
        }

        TryAdd(minX);
        TryAdd(maxX);
        TryAdd(minY);
        TryAdd(maxY);
        TryAdd(minZ);
        TryAdd(maxZ);

        // Fill remaining slots up to maxCount with farthest-point sampling in rest pose.
        while (selected.Count < maxCount && selected.Count < candidates.Count)
        {
            int bestVertex = -1;
            double bestMinDistSq = -1.0;
            for (int i = 0; i < candidates.Count; i++)
            {
                int vi = candidates[i];
                if (chosen.Contains(vi)) continue;
                var p = model.Vertices[vi].Position;
                double minDistSq = double.PositiveInfinity;
                for (int j = 0; j < selected.Count; j++)
                {
                    var q = model.Vertices[selected[j]].Position;
                    double dx = (double)p.X - q.X;
                    double dy = (double)p.Y - q.Y;
                    double dz = (double)p.Z - q.Z;
                    double d2 = dx * dx + dy * dy + dz * dz;
                    if (d2 < minDistSq) minDistSq = d2;
                }
                if (minDistSq > bestMinDistSq)
                {
                    bestMinDistSq = minDistSq;
                    bestVertex = vi;
                }
            }
            if (bestVertex < 0) break;
            chosen.Add(bestVertex);
            selected.Add(bestVertex);
        }

        return selected.ToArray();
    }
}

internal static class FloorAudit
{
    internal const double DefaultPenetrationThreshold = 0.08;
    internal const double DefaultFloatThreshold = 0.35;
    internal const int DefaultMinFloatFrames = 12;
    internal const double DefaultSlideThreshold = 0.15;
    internal const int DefaultStep = 1;

    internal static void ValidateRequest(FloorAuditRequest request)
    {
        Require(request is not null, "invalid floor audit request");
        if (request!.FloorY is double floorY)
            Require(double.IsFinite(floorY), "invalid floorY");
        if (request.FloorActor is int floorActor)
            Require(floorActor >= 0, "invalid floorActor");
        if (request.PenetrationThreshold is double penThresh)
            Require(double.IsFinite(penThresh) && penThresh >= 0.0, "invalid penetrationThreshold");
        if (request.FloatThreshold is double floatThresh)
            Require(double.IsFinite(floatThresh) && floatThresh > 0.0, "invalid floatThreshold");
        if (request.MinFloatFrames is int minFloat)
            Require(minFloat >= 1, "invalid minFloatFrames");
        if (request.SlideThreshold is double slideThresh)
            Require(double.IsFinite(slideThresh) && slideThresh > 0.0, "invalid slideThreshold");
        if (request.Step is int step)
            Require(step >= 1, "invalid step");
        RigRoles.ValidateOverridesSyntax(request.Rig);
    }

    internal static FloorAuditSession Create(Template scene, int actor, int start, int end, FloorAuditRequest request)
    {
        Require(scene is not null, "invalid scene");
        Require(scene!.Models.ContainsKey(actor), "unknown actor");
        Require(start >= 0 && end > start, "invalid floor audit window");
        ValidateRequest(request);
        RigRoles.ValidateOverrides(request.Rig, actor, scene);
        if (request.FloorActor is int fa)
            Require(scene.Models.ContainsKey(fa) && fa != actor, "invalid floor actor");

        var rig = RigRoles.Resolve(scene, actor, request.Rig, request.AutoBind);
        var boundRoles = RigRoles.BoundTrackMap(rig);
        var model = scene.Models[actor].Model;
        var bones = model.Bones;

        var leftFootBones = new HashSet<int>();
        bool hasLeftAnkle = FloorCollisionHelpers.TryGetRole(rig, "leftAnkle", out var leftAnkle);
        if (hasLeftAnkle)
            FloorCollisionHelpers.AddBoneWithDeformCluster(leftFootBones, bones, leftAnkle);
        if (FloorCollisionHelpers.TryGetRole(rig, "leftToe", out var leftToe))
            FloorCollisionHelpers.AddBoneWithDeformCluster(leftFootBones, bones, leftToe);

        var rightFootBones = new HashSet<int>();
        bool hasRightAnkle = FloorCollisionHelpers.TryGetRole(rig, "rightAnkle", out var rightAnkle);
        if (hasRightAnkle)
            FloorCollisionHelpers.AddBoneWithDeformCluster(rightFootBones, bones, rightAnkle);
        if (FloorCollisionHelpers.TryGetRole(rig, "rightToe", out var rightToe))
            FloorCollisionHelpers.AddBoneWithDeformCluster(rightFootBones, bones, rightToe);

        int[] leftFootVertices = FloorCollisionHelpers.CollectWeightedVertices(model, leftFootBones);
        int[] rightFootVertices = FloorCollisionHelpers.CollectWeightedVertices(model, rightFootBones);
        bool footRolesBound = hasLeftAnkle && hasRightAnkle;
        bool useWholeModelFallback = leftFootVertices.Length == 0 || rightFootVertices.Length == 0;

        return new FloorAuditSession(
            actor: actor,
            start: start,
            end: end,
            defaultFloorY: request.FloorY ?? 0.0,
            floorActor: request.FloorActor,
            boundRoles: boundRoles,
            penetrationThreshold: request.PenetrationThreshold ?? DefaultPenetrationThreshold,
            floatThreshold: request.FloatThreshold ?? DefaultFloatThreshold,
            minFloatFrames: request.MinFloatFrames ?? DefaultMinFloatFrames,
            slideThreshold: request.SlideThreshold ?? DefaultSlideThreshold,
            step: request.Step ?? DefaultStep,
            detail: request.Detail,
            leftFootVertices: useWholeModelFallback ? [] : leftFootVertices,
            rightFootVertices: useWholeModelFallback ? [] : rightFootVertices,
            footRolesBound: footRolesBound,
            useWholeModelFallback: useWholeModelFallback);
    }
}

internal sealed class FloorAuditSession
{
    const string CodePenetration = "FOOT_FLOOR_PENETRATION";
    const string CodeSustainedFloat = "SUSTAINED_FLOAT";
    const string CodeFootSlide = "GROUNDED_FOOT_SLIDE";

    const double ContactBand = 0.15;
    const double FloorSearchRadius = 3.0;
    const double FloorSearchRadiusSq = FloorSearchRadius * FloorSearchRadius;
    const double MinFloorSearchAboveFoot = 0.8;
    const double MinFloorNormalYRatioSq = 0.25 * 0.25;
    const double BaryEpsilon = 1e-6;

    readonly record struct IntervalKey(string Code, string Side);

    readonly record struct FootMeasurement(double MinY, double ContactX, double ContactZ);

    readonly record struct FootState(double ContactX, double ContactZ, bool Grounded);

    sealed class OpenInterval(string code, string side, int start, int end, int peakFrame, double peakValue)
    {
        public string Code { get; } = code;
        public string Side { get; } = side;
        public int Start { get; } = start;
        public int End { get; set; } = end;
        public int PeakFrame { get; set; } = peakFrame;
        public double PeakValue { get; set; } = peakValue;
    }

    sealed record FrameViolation(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("side")] string Side,
        [property: JsonPropertyName("value")] double Value);

    readonly int actor;
    readonly int start;
    readonly int end;
    readonly double defaultFloorY;
    readonly int? floorActor;
    readonly object boundRoles;
    readonly double penetrationThreshold;
    readonly double floatThreshold;
    readonly int minFloatFrames;
    readonly double slideThreshold;
    readonly int step;
    readonly bool detail;
    readonly int[] leftFootVertices;
    readonly int[] rightFootVertices;
    readonly bool footRolesBound;
    readonly bool useWholeModelFallback;

    readonly Dictionary<IntervalKey, OpenInterval> openIntervals = new();
    readonly List<FloorAuditInterval> closedIntervals = new();
    readonly List<object> samples = new();

    Vector3[] leftWorkBuffer;
    Vector3[] rightWorkBuffer;
    Vector3[] floorWorkBuffer = [];

    bool pendingCutSinceLastSample;
    int? prevSampledFrame;
    FootState? prevLeftState;
    FootState? prevRightState;
    FootState? prevActorState;

    double? overallMinFootY;
    int sampledFrames;
    int visibleFrames;
    bool hadHiddenActor;
    bool hadHiddenFloorActor;
    bool hadEmptyMesh;

    internal FloorAuditSession(
        int actor,
        int start,
        int end,
        double defaultFloorY,
        int? floorActor,
        object boundRoles,
        double penetrationThreshold,
        double floatThreshold,
        int minFloatFrames,
        double slideThreshold,
        int step,
        bool detail,
        int[] leftFootVertices,
        int[] rightFootVertices,
        bool footRolesBound,
        bool useWholeModelFallback)
    {
        this.actor = actor;
        this.start = start;
        this.end = end;
        this.defaultFloorY = defaultFloorY;
        this.floorActor = floorActor;
        this.boundRoles = boundRoles;
        this.penetrationThreshold = penetrationThreshold;
        this.floatThreshold = floatThreshold;
        this.minFloatFrames = minFloatFrames;
        this.slideThreshold = slideThreshold;
        this.step = step;
        this.detail = detail;
        this.leftFootVertices = leftFootVertices;
        this.rightFootVertices = rightFootVertices;
        this.footRolesBound = footRolesBound;
        this.useWholeModelFallback = useWholeModelFallback;
        leftWorkBuffer = leftFootVertices.Length > 0 ? new Vector3[leftFootVertices.Length] : [];
        rightWorkBuffer = rightFootVertices.Length > 0 ? new Vector3[rightFootVertices.Length] : [];
    }

    public void AddFrame(int frame, PmmProjectPlayback playback, bool isCutAfterPrev)
    {
        if (isCutAfterPrev) pendingCutSinceLastSample = true;
        if (frame < start || frame >= end) return;
        if ((frame - start) % step != 0 && frame != end - 1) return;

        bool cutSincePrev = pendingCutSinceLastSample;
        pendingCutSinceLastSample = false;
        sampledFrames++;

        if (ContactGeometry.Slice(playback, actor) is not { } slice)
        {
            hadHiddenActor = true;
            CloseAllOpen();
            ResetPreviousStates();
            if (detail)
            {
                samples.Add(new
                {
                    frame,
                    visible = false,
                    floorY = (double?)null,
                    leftMinY = (double?)null,
                    rightMinY = (double?)null,
                    minFootY = (double?)null,
                    violations = Array.Empty<FrameViolation>()
                });
            }
            return;
        }

        if (slice.Model.Vertices.Count == 0)
        {
            hadEmptyMesh = true;
            CloseAllOpen();
            ResetPreviousStates();
            return;
        }

        if (cutSincePrev)
            CloseAllOpen();

        visibleFrames++;
        var surface = playback.Frame.Surface.Snapshot;
        var world = surface.World;

        (int Vertex, int Index, PmxModel Model)? floorSlice = null;
        int floorVertCount = 0;
        if (floorActor is int fa)
        {
            floorSlice = ContactGeometry.Slice(playback, fa);
            if (floorSlice is { } fs)
            {
                floorVertCount = fs.Model.Vertices.Count;
                if (floorWorkBuffer.Length < floorVertCount)
                    floorWorkBuffer = new Vector3[floorVertCount];
                for (int v = 0; v < floorVertCount; v++)
                    floorWorkBuffer[v] = Vector3.Transform(surface.Vertices[fs.Vertex + v].Position, world);
            }
            else
            {
                hadHiddenFloorActor = true;
            }
        }

        int dt = !cutSincePrev && prevSampledFrame is int pf ? frame - pf : 0;
        bool contiguousPrev = dt >= 1 && dt <= step;
        double groundedTolerance = Math.Max(penetrationThreshold, 0.15);
        double groundedMaxAbove = floatThreshold * 0.5;

        var activeFrameViolations = new Dictionary<IntervalKey, double>();
        List<FrameViolation>? detailViolations = detail ? new List<FrameViolation>() : null;

        void RecordViolation(string code, string side, double value)
        {
            var key = new IntervalKey(code, side);
            if (!activeFrameViolations.TryGetValue(key, out double prior) || value > prior)
                activeFrameViolations[key] = value;
            detailViolations?.Add(new FrameViolation(code, side, value));
        }

        bool IsGrounded(double minY, double effFloorY) =>
            Math.Abs(minY - effFloorY) <= groundedTolerance && minY <= effFloorY + groundedMaxAbove;

        if (useWholeModelFallback)
        {
            var actorMeas = MeasureAllVertices(playback, slice.Vertex, slice.Model.Vertices.Count, world);
            double actorFloorY = ResolveFloorY(
                playback, floorSlice, floorVertCount,
                actorMeas.ContactX, actorMeas.ContactZ, actorMeas.MinY);

            double minFootY = actorMeas.MinY;
            UpdateOverallMinFootY(minFootY);

            if (actorMeas.MinY < actorFloorY - penetrationThreshold)
                RecordViolation(CodePenetration, "actor", actorFloorY - actorMeas.MinY);

            if (actorMeas.MinY > actorFloorY + floatThreshold)
                RecordViolation(CodeSustainedFloat, "actor", actorMeas.MinY - actorFloorY);

            bool grounded = IsGrounded(actorMeas.MinY, actorFloorY);
            double? actorSlide = null;
            if (contiguousPrev && grounded && prevActorState is { Grounded: true } prev)
            {
                double dx = actorMeas.ContactX - prev.ContactX;
                double dz = actorMeas.ContactZ - prev.ContactZ;
                double dxz = Math.Sqrt(dx * dx + dz * dz);
                double speed = dxz / dt;
                actorSlide = speed;
                if (speed > slideThreshold)
                    RecordViolation(CodeFootSlide, "actor", speed);
            }

            UpdateIntervals(frame, activeFrameViolations);
            prevSampledFrame = frame;
            prevActorState = new FootState(actorMeas.ContactX, actorMeas.ContactZ, grounded);
            prevLeftState = null;
            prevRightState = null;

            if (detail)
            {
                samples.Add(new
                {
                    frame,
                    visible = true,
                    floorY = actorFloorY,
                    leftMinY = (double?)null,
                    rightMinY = (double?)null,
                    minFootY,
                    actorContactXZ = new[] { actorMeas.ContactX, actorMeas.ContactZ },
                    actorSlide,
                    violations = detailViolations!.ToArray()
                });
            }
        }
        else
        {
            var leftMeas = MeasureSubsetVertices(playback, slice.Vertex, leftFootVertices, leftWorkBuffer, world);
            var rightMeas = MeasureSubsetVertices(playback, slice.Vertex, rightFootVertices, rightWorkBuffer, world);

            double leftFloorY = ResolveFloorY(
                playback, floorSlice, floorVertCount,
                leftMeas.ContactX, leftMeas.ContactZ, leftMeas.MinY);
            double rightFloorY = ResolveFloorY(
                playback, floorSlice, floorVertCount,
                rightMeas.ContactX, rightMeas.ContactZ, rightMeas.MinY);

            double minFootY = Math.Min(leftMeas.MinY, rightMeas.MinY);
            UpdateOverallMinFootY(minFootY);

            if (leftMeas.MinY < leftFloorY - penetrationThreshold)
                RecordViolation(CodePenetration, "left", leftFloorY - leftMeas.MinY);
            if (rightMeas.MinY < rightFloorY - penetrationThreshold)
                RecordViolation(CodePenetration, "right", rightFloorY - rightMeas.MinY);

            if (leftMeas.MinY > leftFloorY + floatThreshold && rightMeas.MinY > rightFloorY + floatThreshold)
            {
                double floatHeight = Math.Min(leftMeas.MinY - leftFloorY, rightMeas.MinY - rightFloorY);
                RecordViolation(CodeSustainedFloat, "both", floatHeight);
            }

            bool leftGrounded = IsGrounded(leftMeas.MinY, leftFloorY);
            bool rightGrounded = IsGrounded(rightMeas.MinY, rightFloorY);

            double? leftSlide = null;
            if (contiguousPrev && leftGrounded && prevLeftState is { Grounded: true } prevL)
            {
                double dx = leftMeas.ContactX - prevL.ContactX;
                double dz = leftMeas.ContactZ - prevL.ContactZ;
                double dxz = Math.Sqrt(dx * dx + dz * dz);
                double speed = dxz / dt;
                leftSlide = speed;
                if (speed > slideThreshold)
                    RecordViolation(CodeFootSlide, "left", speed);
            }

            double? rightSlide = null;
            if (contiguousPrev && rightGrounded && prevRightState is { Grounded: true } prevR)
            {
                double dx = rightMeas.ContactX - prevR.ContactX;
                double dz = rightMeas.ContactZ - prevR.ContactZ;
                double dxz = Math.Sqrt(dx * dx + dz * dz);
                double speed = dxz / dt;
                rightSlide = speed;
                if (speed > slideThreshold)
                    RecordViolation(CodeFootSlide, "right", speed);
            }

            UpdateIntervals(frame, activeFrameViolations);
            prevSampledFrame = frame;
            prevLeftState = new FootState(leftMeas.ContactX, leftMeas.ContactZ, leftGrounded);
            prevRightState = new FootState(rightMeas.ContactX, rightMeas.ContactZ, rightGrounded);
            prevActorState = null;

            if (detail)
            {
                samples.Add(new
                {
                    frame,
                    visible = true,
                    floorY = Math.Min(leftFloorY, rightFloorY),
                    leftFloorY,
                    rightFloorY,
                    leftMinY = leftMeas.MinY,
                    rightMinY = rightMeas.MinY,
                    minFootY,
                    leftContactXZ = new[] { leftMeas.ContactX, leftMeas.ContactZ },
                    rightContactXZ = new[] { rightMeas.ContactX, rightMeas.ContactZ },
                    leftSlide,
                    rightSlide,
                    violations = detailViolations!.ToArray()
                });
            }
        }
    }

    public FloorAuditOutcome Finish()
    {
        CloseAllOpen();

        var ordered = closedIntervals
            .OrderBy(i => i.Start)
            .ThenBy(i => i.End)
            .ThenBy(i => i.Code, StringComparer.Ordinal)
            .ThenBy(i => i.Side, StringComparer.Ordinal)
            .ToArray();

        int penetrationCount = ordered.Count(i => i.Code == CodePenetration);
        int floatCount = ordered.Count(i => i.Code == CodeSustainedFloat);
        int slideCount = ordered.Count(i => i.Code == CodeFootSlide);
        int warningCount = penetrationCount + floatCount + slideCount;

        var summary = new FloorAuditSummary(
            WarningCount: warningCount,
            PenetrationIntervals: penetrationCount,
            FloatIntervals: floatCount,
            SlideIntervals: slideCount,
            MinFootY: overallMinFootY);

        var unknown = new List<string>();
        if (useWholeModelFallback)
        {
            unknown.Add(footRolesBound
                ? "bound foot bones have no weighted vertices; using whole-model lowest vertex"
                : "foot bone roles unknown; using whole-model lowest vertex");
        }
        if (hadEmptyMesh)
            unknown.Add("actor has no vertices");
        if (sampledFrames > 0 && visibleFrames == 0)
            unknown.Add("actor hidden on all sampled frames");
        else if (hadHiddenActor)
            unknown.Add("actor hidden on some sampled frames");
        if (hadHiddenFloorActor)
            unknown.Add("floor actor hidden on some sampled frames; fell back to floorY");
        if (step > 1)
            unknown.Add("frames between step samples");

        var report = new
        {
            floorY = defaultFloorY,
            floorActor,
            boundRoles,
            thresholds = new
            {
                penetrationThreshold,
                floatThreshold,
                minFloatFrames,
                slideThreshold,
                step
            },
            summary,
            intervals = ordered,
            samples = detail ? samples.ToArray() : null,
            unknown = unknown.ToArray()
        };

        return new FloorAuditOutcome(report, summary);
    }

    void UpdateOverallMinFootY(double value)
    {
        if (!overallMinFootY.HasValue || value < overallMinFootY.Value)
            overallMinFootY = value;
    }

    void ResetPreviousStates()
    {
        prevSampledFrame = null;
        prevLeftState = null;
        prevRightState = null;
        prevActorState = null;
    }

    void UpdateIntervals(int frame, Dictionary<IntervalKey, double> active)
    {
        if (openIntervals.Count > 0)
        {
            List<IntervalKey>? toClose = null;
            foreach (var key in openIntervals.Keys)
            {
                if (!active.ContainsKey(key))
                {
                    toClose ??= new List<IntervalKey>();
                    toClose.Add(key);
                }
            }
            if (toClose is not null)
            {
                foreach (var key in toClose)
                    CloseInterval(key);
            }
        }

        foreach (var (key, value) in active)
        {
            if (openIntervals.TryGetValue(key, out var open))
            {
                open.End = frame + 1;
                if (value > open.PeakValue)
                {
                    open.PeakValue = value;
                    open.PeakFrame = frame;
                }
            }
            else
            {
                openIntervals[key] = new OpenInterval(key.Code, key.Side, frame, frame + 1, frame, value);
            }
        }
    }

    void CloseAllOpen()
    {
        if (openIntervals.Count == 0) return;
        foreach (var key in openIntervals.Keys.ToArray())
            CloseInterval(key);
    }

    void CloseInterval(IntervalKey key)
    {
        if (!openIntervals.Remove(key, out var open)) return;
        int span = open.End - open.Start;
        if (open.Code == CodeSustainedFloat && span < minFloatFrames)
            return;
        closedIntervals.Add(new FloorAuditInterval(
            Code: open.Code,
            Side: open.Side,
            Start: open.Start,
            End: open.End,
            FrameCount: span,
            PeakFrame: open.PeakFrame,
            PeakValue: open.PeakValue));
    }

    static FootMeasurement MeasureSubsetVertices(
        PmmProjectPlayback playback,
        int vertexOffset,
        int[] subset,
        Vector3[] workBuffer,
        Matrix4x4 world)
    {
        var surfaceVerts = playback.Frame.Surface.Snapshot.Vertices;
        double minY = double.PositiveInfinity;
        for (int i = 0; i < subset.Length; i++)
        {
            var wp = Vector3.Transform(surfaceVerts[vertexOffset + subset[i]].Position, world);
            Require(FloorCollisionHelpers.IsFiniteVector(wp), "nonfinite surface vertex");
            workBuffer[i] = wp;
            if (wp.Y < minY) minY = wp.Y;
        }
        double thresholdY = minY + ContactBand;
        double sumX = 0.0, sumZ = 0.0;
        int count = 0;
        for (int i = 0; i < subset.Length; i++)
        {
            var wp = workBuffer[i];
            if (wp.Y <= thresholdY)
            {
                sumX += wp.X;
                sumZ += wp.Z;
                count++;
            }
        }
        double inv = 1.0 / count;
        return new FootMeasurement(minY, sumX * inv, sumZ * inv);
    }

    static FootMeasurement MeasureAllVertices(
        PmmProjectPlayback playback,
        int vertexOffset,
        int vertexCount,
        Matrix4x4 world)
    {
        var surfaceVerts = playback.Frame.Surface.Snapshot.Vertices;
        double minY = double.PositiveInfinity;
        for (int v = 0; v < vertexCount; v++)
        {
            var wp = Vector3.Transform(surfaceVerts[vertexOffset + v].Position, world);
            Require(FloorCollisionHelpers.IsFiniteVector(wp), "nonfinite surface vertex");
            if (wp.Y < minY) minY = wp.Y;
        }
        double thresholdY = minY + ContactBand;
        double sumX = 0.0, sumZ = 0.0;
        int count = 0;
        for (int v = 0; v < vertexCount; v++)
        {
            var wp = Vector3.Transform(surfaceVerts[vertexOffset + v].Position, world);
            if (wp.Y <= thresholdY)
            {
                sumX += wp.X;
                sumZ += wp.Z;
                count++;
            }
        }
        double inv = 1.0 / count;
        return new FootMeasurement(minY, sumX * inv, sumZ * inv);
    }

    double ResolveFloorY(
        PmmProjectPlayback playback,
        (int Vertex, int Index, PmxModel Model)? floorSlice,
        int floorVertCount,
        double footX,
        double footZ,
        double referenceY)
    {
        if (floorSlice is not { } fs || floorVertCount == 0)
            return defaultFloorY;

        var surfaceIndices = playback.Frame.Surface.Snapshot.Indices;
        double maxAllowedY = referenceY + Math.Max(MinFloorSearchAboveFoot, penetrationThreshold * 2.0);
        int indexCount = 3 * fs.Model.Faces.Count;

        // In MMD left-handed PMX (CW front-face winding), n = (B - A) x (C - A) has ny > 0 for
        // upward-facing walkable surfaces and ny < 0 for downward-facing undersides/ceilings.
        bool foundUpwardDirect = false;
        double bestUpwardDirectY = double.NegativeInfinity;
        bool hasUpwardAtXZ = false;
        double maxUpwardYAtXZ = double.NegativeInfinity;
        bool foundDownwardDirect = false;
        double bestDownwardDirectY = double.NegativeInfinity;

        for (int f = 0; f < indexCount; f += 3)
        {
            int ia = checked((int)surfaceIndices[fs.Index + f] - fs.Vertex);
            int ib = checked((int)surfaceIndices[fs.Index + f + 1] - fs.Vertex);
            int ic = checked((int)surfaceIndices[fs.Index + f + 2] - fs.Vertex);
            if ((uint)ia >= (uint)floorVertCount || (uint)ib >= (uint)floorVertCount || (uint)ic >= (uint)floorVertCount)
                continue;

            var a = floorWorkBuffer[ia];
            var b = floorWorkBuffer[ib];
            var c = floorWorkBuffer[ic];
            if (!FloorCollisionHelpers.IsFiniteVector(a) || !FloorCollisionHelpers.IsFiniteVector(b) || !FloorCollisionHelpers.IsFiniteVector(c))
                continue;

            double minTx = Math.Min(a.X, Math.Min(b.X, c.X));
            double maxTx = Math.Max(a.X, Math.Max(b.X, c.X));
            if (footX < minTx - BaryEpsilon || footX > maxTx + BaryEpsilon) continue;
            double minTz = Math.Min(a.Z, Math.Min(b.Z, c.Z));
            double maxTz = Math.Max(a.Z, Math.Max(b.Z, c.Z));
            if (footZ < minTz - BaryEpsilon || footZ > maxTz + BaryEpsilon) continue;

            double ax = a.X, ay = a.Y, az = a.Z;
            double bx = b.X, by = b.Y, bz = b.Z;
            double cx = c.X, cy = c.Y, cz = c.Z;

            double e0x = bx - ax, e0y = by - ay, e0z = bz - az;
            double e1x = cx - ax, e1y = cy - ay, e1z = cz - az;
            double denom = e0x * e1z - e0z * e1x;
            if (Math.Abs(denom) <= 1e-10) continue;

            double nx = e0y * e1z - e0z * e1y;
            double ny = e0z * e1x - e0x * e1z;
            double nz = e0x * e1y - e0y * e1x;
            double nLenSq = nx * nx + ny * ny + nz * nz;
            if (nLenSq <= 1e-20 || ny * ny < MinFloorNormalYRatioSq * nLenSq) continue;

            double v2x = footX - ax, v2z = footZ - az;
            double invDenom = 1.0 / denom;
            double v = (v2x * e1z - v2z * e1x) * invDenom;
            double w = (e0x * v2z - e0z * v2x) * invDenom;
            double u = 1.0 - v - w;
            if (u >= -BaryEpsilon && v >= -BaryEpsilon && w >= -BaryEpsilon)
            {
                double y = u * ay + v * by + w * cy;
                if (ny > 0.0)
                {
                    if (y > maxUpwardYAtXZ)
                    {
                        maxUpwardYAtXZ = y;
                        hasUpwardAtXZ = true;
                    }
                    if (y <= maxAllowedY && y > bestUpwardDirectY)
                    {
                        bestUpwardDirectY = y;
                        foundUpwardDirect = true;
                    }
                }
                else if (y <= maxAllowedY && y > bestDownwardDirectY)
                {
                    bestDownwardDirectY = y;
                    foundDownwardDirect = true;
                }
            }
        }

        if (foundUpwardDirect)
            return bestUpwardDirectY;

        bool hasUpwardFloorFaces = HasAnyUpwardFloorFace(playback, fs, floorVertCount);
        if (foundDownwardDirect && !hasUpwardFloorFaces && !(hasUpwardAtXZ && maxUpwardYAtXZ > bestDownwardDirectY))
            return bestDownwardDirectY;

        // Fallback: highest floor-facing triangle edge (or vertex when model has no upward floor faces)
        // within horizontal radius 3.0 and <= maxAllowedY.
        bool foundNearby = false;
        double bestNearbyY = double.NegativeInfinity;

        for (int f = 0; f < indexCount; f += 3)
        {
            int ia = checked((int)surfaceIndices[fs.Index + f] - fs.Vertex);
            int ib = checked((int)surfaceIndices[fs.Index + f + 1] - fs.Vertex);
            int ic = checked((int)surfaceIndices[fs.Index + f + 2] - fs.Vertex);
            if ((uint)ia >= (uint)floorVertCount || (uint)ib >= (uint)floorVertCount || (uint)ic >= (uint)floorVertCount)
                continue;

            var a = floorWorkBuffer[ia];
            var b = floorWorkBuffer[ib];
            var c = floorWorkBuffer[ic];
            if (!FloorCollisionHelpers.IsFiniteVector(a) || !FloorCollisionHelpers.IsFiniteVector(b) || !FloorCollisionHelpers.IsFiniteVector(c))
                continue;

            double minTx = Math.Min(a.X, Math.Min(b.X, c.X));
            double maxTx = Math.Max(a.X, Math.Max(b.X, c.X));
            if (maxTx < footX - FloorSearchRadius || minTx > footX + FloorSearchRadius) continue;
            double minTz = Math.Min(a.Z, Math.Min(b.Z, c.Z));
            double maxTz = Math.Max(a.Z, Math.Max(b.Z, c.Z));
            if (maxTz < footZ - FloorSearchRadius || minTz > footZ + FloorSearchRadius) continue;
            if (Math.Min(a.Y, Math.Min(b.Y, c.Y)) > maxAllowedY) continue;

            double e0x = (double)b.X - a.X, e0y = (double)b.Y - a.Y, e0z = (double)b.Z - a.Z;
            double e1x = (double)c.X - a.X, e1y = (double)c.Y - a.Y, e1z = (double)c.Z - a.Z;
            double nx = e0y * e1z - e0z * e1y;
            double ny = e0z * e1x - e0x * e1z;
            double nz = e0x * e1y - e0y * e1x;
            double nLenSq = nx * nx + ny * ny + nz * nz;
            if (nLenSq <= 1e-20 || ny * ny < MinFloorNormalYRatioSq * nLenSq) continue;
            if (hasUpwardFloorFaces && ny <= 0.0) continue;

            ConsiderEdgeXZ(a.X, a.Y, a.Z, b.X, b.Y, b.Z, footX, footZ, maxAllowedY, ref foundNearby, ref bestNearbyY);
            ConsiderEdgeXZ(b.X, b.Y, b.Z, c.X, c.Y, c.Z, footX, footZ, maxAllowedY, ref foundNearby, ref bestNearbyY);
            ConsiderEdgeXZ(c.X, c.Y, c.Z, a.X, a.Y, a.Z, footX, footZ, maxAllowedY, ref foundNearby, ref bestNearbyY);
        }

        if (!hasUpwardFloorFaces)
        {
            for (int v = 0; v < floorVertCount; v++)
            {
                var p = floorWorkBuffer[v];
                if (!FloorCollisionHelpers.IsFiniteVector(p) || p.Y > maxAllowedY) continue;
                double dx = p.X - footX;
                double dz = p.Z - footZ;
                if (dx * dx + dz * dz <= FloorSearchRadiusSq && p.Y > bestNearbyY)
                {
                    bestNearbyY = p.Y;
                    foundNearby = true;
                }
            }
        }

        return foundNearby ? bestNearbyY : defaultFloorY;
    }

    bool HasAnyUpwardFloorFace(
        PmmProjectPlayback playback,
        (int Vertex, int Index, PmxModel Model) fs,
        int floorVertCount)
    {
        var surfaceIndices = playback.Frame.Surface.Snapshot.Indices;
        int indexCount = 3 * fs.Model.Faces.Count;
        for (int f = 0; f < indexCount; f += 3)
        {
            int ia = checked((int)surfaceIndices[fs.Index + f] - fs.Vertex);
            int ib = checked((int)surfaceIndices[fs.Index + f + 1] - fs.Vertex);
            int ic = checked((int)surfaceIndices[fs.Index + f + 2] - fs.Vertex);
            if ((uint)ia >= (uint)floorVertCount || (uint)ib >= (uint)floorVertCount || (uint)ic >= (uint)floorVertCount)
                continue;

            var a = floorWorkBuffer[ia];
            var b = floorWorkBuffer[ib];
            var c = floorWorkBuffer[ic];
            if (!FloorCollisionHelpers.IsFiniteVector(a) || !FloorCollisionHelpers.IsFiniteVector(b) || !FloorCollisionHelpers.IsFiniteVector(c))
                continue;

            double e0x = (double)b.X - a.X, e0y = (double)b.Y - a.Y, e0z = (double)b.Z - a.Z;
            double e1x = (double)c.X - a.X, e1y = (double)c.Y - a.Y, e1z = (double)c.Z - a.Z;
            double nx = e0y * e1z - e0z * e1y;
            double ny = e0z * e1x - e0x * e1z;
            double nz = e0x * e1y - e0y * e1x;
            double nLenSq = nx * nx + ny * ny + nz * nz;
            if (ny > 0.0 && nLenSq > 1e-20 && ny * ny >= MinFloorNormalYRatioSq * nLenSq)
                return true;
        }
        return false;
    }

    static void ConsiderEdgeXZ(
        double ax, double ay, double az,
        double bx, double by, double bz,
        double px, double pz,
        double maxAllowedY,
        ref bool found,
        ref double bestY)
    {
        double dx = bx - ax;
        double dz = bz - az;
        double lenSq = dx * dx + dz * dz;
        double t = lenSq > 1e-20
            ? Math.Clamp(((px - ax) * dx + (pz - az) * dz) / lenSq, 0.0, 1.0)
            : 0.0;
        double qx = ax + t * dx;
        double qz = az + t * dz;
        double rx = px - qx;
        double rz = pz - qz;
        if (rx * rx + rz * rz <= FloorSearchRadiusSq)
        {
            double qy = ay + t * (by - ay);
            if (qy <= maxAllowedY && qy > bestY)
            {
                bestY = qy;
                found = true;
            }
        }
    }
}

internal static class SelfCollisionAudit
{
    internal const int DefaultStep = 2;
    internal const double DefaultPenetrationDepth = 0.15;
    internal const int DefaultMaxTriangles = 120000;
    const int MaxHandProbeVertices = 8;

    static readonly string[] TorsoCoreRoles =
        ["pelvis", "lowerBody", "spine", "upperBody", "upperBody2"];

    static readonly string[] AllBodyCoreRoles =
        ["pelvis", "lowerBody", "spine", "upperBody", "upperBody2", "neck", "head", "leftHip", "rightHip", "leftKnee", "rightKnee"];

    internal static void ValidateRequest(SelfCollisionAuditRequest request)
    {
        Require(request is not null, "invalid selfCollision audit request");
        if (request!.Step is int step)
            Require(step >= 1, "invalid step");
        if (request.PenetrationDepth is double depth)
            Require(double.IsFinite(depth) && depth > 0.0, "invalid penetrationDepth");
        if (request.MaxTriangles is int maxTri)
            Require(maxTri >= 1, "invalid maxTriangles");
        if (request.TargetProps is int[] props)
        {
            Require(props.All(p => p >= 0) && props.Distinct().Count() == props.Length,
                "invalid targetProps");
        }
        RigRoles.ValidateOverridesSyntax(request.Rig);
    }

    internal static SelfCollisionAuditSession Create(
        Template scene,
        int actor,
        int start,
        int end,
        SelfCollisionAuditRequest request)
    {
        Require(scene is not null, "invalid scene");
        Require(scene!.Models.ContainsKey(actor), "unknown actor");
        Require(start >= 0 && end > start, "invalid selfCollision audit window");
        ValidateRequest(request);
        RigRoles.ValidateOverrides(request.Rig, actor, scene);

        int[] targetProps = request.TargetProps ?? [];
        foreach (int p in targetProps)
            Require(scene.Models.ContainsKey(p) && p != actor, "invalid target prop actor");

        int step = request.Step ?? DefaultStep;
        double penetrationDepth = request.PenetrationDepth ?? DefaultPenetrationDepth;
        int maxTriangles = request.MaxTriangles ?? DefaultMaxTriangles;

        var rig = RigRoles.Resolve(scene, actor, request.Rig, request.AutoBind);
        var boundRoles = RigRoles.BoundTrackMap(rig);
        var model = scene.Models[actor].Model;
        var bones = model.Bones;
        int pmmBoneCount = scene.Doc.Models.Single(m => m.Index == actor).BoneNames.Count;

        int ValidSlot(ResolvedBoneRole? role) =>
            role is not null && (uint)role.PmmSlot < (uint)pmmBoneCount ? role.PmmSlot : -1;

        FloorCollisionHelpers.TryGetRole(rig, "leftShoulder", out var leftShoulder);
        FloorCollisionHelpers.TryGetFirstRole(rig, out var leftUpperArm, "leftUpperArm", "leftArm");
        FloorCollisionHelpers.TryGetRole(rig, "leftElbow", out var leftElbow);
        FloorCollisionHelpers.TryGetFirstRole(rig, out var leftWrist, "leftWrist", "leftHand");

        FloorCollisionHelpers.TryGetRole(rig, "rightShoulder", out var rightShoulder);
        FloorCollisionHelpers.TryGetFirstRole(rig, out var rightUpperArm, "rightUpperArm", "rightArm");
        FloorCollisionHelpers.TryGetRole(rig, "rightElbow", out var rightElbow);
        FloorCollisionHelpers.TryGetFirstRole(rig, out var rightWrist, "rightWrist", "rightHand");

        FloorCollisionHelpers.TryGetRole(rig, "leftAnkle", out var leftAnkle);
        FloorCollisionHelpers.TryGetRole(rig, "leftToe", out var leftToe);
        FloorCollisionHelpers.TryGetRole(rig, "rightAnkle", out var rightAnkle);
        FloorCollisionHelpers.TryGetRole(rig, "rightToe", out var rightToe);

        // Build body core bone set (including direct AppendRotate/AppendTranslate D-bone followers,
        // used when torso core roles are bound to filter out sleeves/hair).
        bool hasTorsoCore = TorsoCoreRoles.Any(r => FloorCollisionHelpers.TryGetRole(rig, r, out _));
        var bodyCoreBones = new HashSet<int>();
        if (hasTorsoCore)
        {
            foreach (string role in AllBodyCoreRoles)
            {
                if (FloorCollisionHelpers.TryGetRole(rig, role, out var entry) && (uint)entry.PmxIndex < (uint)bones.Count)
                    bodyCoreBones.Add(entry.PmxIndex);
            }
            FloorCollisionHelpers.ExpandDirectAppendFollowers(bodyCoreBones, bones);
        }

        // Left arm probes & body target.
        var leftHandProbe = BuildPartProbe("leftHand", ValidSlot(leftWrist), model, leftWrist, null, MaxHandProbeVertices);
        var leftElbowProbe = BuildBoneOnlyProbe("leftElbow", ValidSlot(leftElbow));
        bool hasLeftArmProbes = leftHandProbe.HasAny || leftElbowProbe.HasAny;
        SelfCollisionMeshTarget? leftBodyTarget = null;
        if (hasLeftArmProbes)
        {
            var leftArmExcluded = CollectArmExcludedBones(bones, leftShoulder, leftUpperArm, leftElbow, leftWrist);
            leftBodyTarget = BuildBodyTarget(model, leftArmExcluded, bodyCoreBones, maxTriangles);
        }

        // Right arm probes & body target.
        var rightHandProbe = BuildPartProbe("rightHand", ValidSlot(rightWrist), model, rightWrist, null, MaxHandProbeVertices);
        var rightElbowProbe = BuildBoneOnlyProbe("rightElbow", ValidSlot(rightElbow));
        bool hasRightArmProbes = rightHandProbe.HasAny || rightElbowProbe.HasAny;
        SelfCollisionMeshTarget? rightBodyTarget = null;
        if (hasRightArmProbes)
        {
            var rightArmExcluded = CollectArmExcludedBones(bones, rightShoulder, rightUpperArm, rightElbow, rightWrist);
            rightBodyTarget = BuildBodyTarget(model, rightArmExcluded, bodyCoreBones, maxTriangles);
        }

        // Ankle probes (used for prop collision only).
        var leftAnkleProbe = BuildPartProbe("leftAnkle", ValidSlot(leftAnkle), model, leftAnkle, leftToe, MaxHandProbeVertices);
        var rightAnkleProbe = BuildPartProbe("rightAnkle", ValidSlot(rightAnkle), model, rightAnkle, rightToe, MaxHandProbeVertices);

        // Precompute prop targets & verify triangle budget.
        var propTargets = new (int PropActor, SelfCollisionMeshTarget Target)[targetProps.Length];
        for (int i = 0; i < targetProps.Length; i++)
        {
            int propActor = targetProps[i];
            var propModel = scene.Models[propActor].Model;
            Require(propModel.Faces.Count <= maxTriangles, "selfCollision triangle budget");
            propTargets[i] = (propActor, BuildFullModelTarget(propModel));
        }

        return new SelfCollisionAuditSession(
            actor: actor,
            start: start,
            end: end,
            step: step,
            penetrationDepth: penetrationDepth,
            maxTriangles: maxTriangles,
            detail: request.Detail,
            targetProps: targetProps,
            boundRoles: boundRoles,
            leftHandProbe: leftHandProbe,
            leftElbowProbe: leftElbowProbe,
            rightHandProbe: rightHandProbe,
            rightElbowProbe: rightElbowProbe,
            leftAnkleProbe: leftAnkleProbe,
            rightAnkleProbe: rightAnkleProbe,
            leftBodyTarget: leftBodyTarget,
            rightBodyTarget: rightBodyTarget,
            propTargets: propTargets);
    }

    static HashSet<int> CollectArmExcludedBones(
        IReadOnlyList<PmxBone> bones,
        ResolvedBoneRole? shoulder,
        ResolvedBoneRole? upperArm,
        ResolvedBoneRole? elbow,
        ResolvedBoneRole? wrist)
    {
        var excluded = new HashSet<int>();
        var root = shoulder ?? upperArm;
        if (root is not null)
            FloorCollisionHelpers.AddBoneWithDeformCluster(excluded, bones, root);
        FloorCollisionHelpers.AddBoneWithDeformCluster(excluded, bones, upperArm);
        FloorCollisionHelpers.AddBoneWithDeformCluster(excluded, bones, elbow);
        FloorCollisionHelpers.AddBoneWithDeformCluster(excluded, bones, wrist);
        return excluded;
    }

    static SelfCollisionProbeSpec BuildBoneOnlyProbe(string part, int boneSlot) =>
        new(part, boneSlot, []);

    static SelfCollisionProbeSpec BuildPartProbe(
        string part,
        int boneSlot,
        PmxModel model,
        ResolvedBoneRole? primaryRole,
        ResolvedBoneRole? secondaryRole,
        int maxVertices)
    {
        var boneSet = new HashSet<int>();
        FloorCollisionHelpers.AddBoneWithDeformCluster(boneSet, model.Bones, primaryRole);
        FloorCollisionHelpers.AddBoneWithDeformCluster(boneSet, model.Bones, secondaryRole);
        int[] vertices = FloorCollisionHelpers.SelectExtremalVertices(model, boneSet, maxVertices);
        return new SelfCollisionProbeSpec(part, boneSlot, vertices);
    }

    static SelfCollisionMeshTarget BuildBodyTarget(
        PmxModel model,
        IReadOnlySet<int> excludedArmBones,
        IReadOnlySet<int> bodyCoreBones,
        int maxTriangles)
    {
        int vertCount = model.Vertices.Count;
        int boneCount = model.Bones.Count;
        var isExcluded = new bool[vertCount];
        for (int v = 0; v < vertCount; v++)
            isExcluded[v] = FloorCollisionHelpers.VertexUsesBoneSet(model.Vertices[v], boneCount, excludedArmBones);

        bool useCoreFilter = bodyCoreBones.Count > 0;
        bool[]? isCore = null;
        if (useCoreFilter)
        {
            isCore = new bool[vertCount];
            for (int v = 0; v < vertCount; v++)
                isCore[v] = FloorCollisionHelpers.VertexUsesBoneSet(model.Vertices[v], boneCount, bodyCoreBones);
        }

        var keptFaces = new List<int>();
        if (isCore is not null)
        {
            for (int f = 0; f < model.Faces.Count; f++)
            {
                var tri = model.Faces[f];
                int a = tri.A, b = tri.B, c = tri.C;
                if ((uint)a >= (uint)vertCount || (uint)b >= (uint)vertCount || (uint)c >= (uint)vertCount)
                    continue;
                if (isExcluded[a] || isExcluded[b] || isExcluded[c])
                    continue;
                if (!isCore[a] && !isCore[b] && !isCore[c])
                    continue;
                keptFaces.Add(f);
            }
        }

        // Fall back to all non-arm triangles if core roles are unbound or match zero triangles.
        if (keptFaces.Count == 0)
        {
            for (int f = 0; f < model.Faces.Count; f++)
            {
                var tri = model.Faces[f];
                int a = tri.A, b = tri.B, c = tri.C;
                if ((uint)a >= (uint)vertCount || (uint)b >= (uint)vertCount || (uint)c >= (uint)vertCount)
                    continue;
                if (isExcluded[a] || isExcluded[b] || isExcluded[c])
                    continue;
                keptFaces.Add(f);
            }
        }

        Require(keptFaces.Count <= maxTriangles, "selfCollision triangle budget");
        return BuildComponentsTarget(model, keptFaces);
    }

    static SelfCollisionMeshTarget BuildFullModelTarget(PmxModel model)
    {
        int vertCount = model.Vertices.Count;
        var allFaces = new List<int>(model.Faces.Count);
        for (int f = 0; f < model.Faces.Count; f++)
        {
            var tri = model.Faces[f];
            if ((uint)tri.A < (uint)vertCount && (uint)tri.B < (uint)vertCount && (uint)tri.C < (uint)vertCount)
                allFaces.Add(f);
        }
        return BuildComponentsTarget(model, allFaces);
    }

    // Split kept triangles into connected components by shared vertex index or exact rest-pose position
    // so disjoint closed convex parts (e.g., torso vs head vs legs) are each provable by ContactMesh.
    static SelfCollisionMeshTarget BuildComponentsTarget(PmxModel model, List<int> keptFaces)
    {
        if (keptFaces.Count == 0)
            return new SelfCollisionMeshTarget([]);

        int faceCount = keptFaces.Count;
        var parent = new int[faceCount];
        var rank = new byte[faceCount];
        for (int i = 0; i < faceCount; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra == rb) return;
            if (rank[ra] < rank[rb]) (ra, rb) = (rb, ra);
            parent[rb] = ra;
            if (rank[ra] == rank[rb]) rank[ra]++;
        }

        var firstFaceByVertex = new Dictionary<int, int>();
        var firstFaceByPos = new Dictionary<(float X, float Y, float Z), int>();

        void LinkVertex(int faceSlot, int vertexIndex)
        {
            if (firstFaceByVertex.TryGetValue(vertexIndex, out int otherByIdx))
                Union(faceSlot, otherByIdx);
            else
                firstFaceByVertex[vertexIndex] = faceSlot;

            var pos = model.Vertices[vertexIndex].Position;
            if (FloorCollisionHelpers.IsFiniteVector(pos))
            {
                var key = (pos.X == 0f ? 0f : pos.X, pos.Y == 0f ? 0f : pos.Y, pos.Z == 0f ? 0f : pos.Z);
                if (firstFaceByPos.TryGetValue(key, out int otherByPos))
                    Union(faceSlot, otherByPos);
                else
                    firstFaceByPos[key] = faceSlot;
            }
        }

        for (int i = 0; i < faceCount; i++)
        {
            var tri = model.Faces[keptFaces[i]];
            LinkVertex(i, tri.A);
            LinkVertex(i, tri.B);
            LinkVertex(i, tri.C);
        }

        var groups = new Dictionary<int, List<int>>();
        for (int i = 0; i < faceCount; i++)
        {
            int root = Find(i);
            if (!groups.TryGetValue(root, out var list))
                groups[root] = list = new List<int>();
            list.Add(keptFaces[i]);
        }

        var components = new List<SelfCollisionMeshComponent>(groups.Count);
        foreach (var faceList in groups.Values)
        {
            var localVertMap = new Dictionary<int, int>();
            var originalVertices = new List<int>();
            var localIndices = new int[faceList.Count * 3];

            int LocalIndex(int origVertex)
            {
                if (!localVertMap.TryGetValue(origVertex, out int localIdx))
                {
                    localIdx = originalVertices.Count;
                    localVertMap[origVertex] = localIdx;
                    originalVertices.Add(origVertex);
                }
                return localIdx;
            }

            for (int i = 0; i < faceList.Count; i++)
            {
                var tri = model.Faces[faceList[i]];
                localIndices[i * 3] = LocalIndex(tri.A);
                localIndices[i * 3 + 1] = LocalIndex(tri.B);
                localIndices[i * 3 + 2] = LocalIndex(tri.C);
            }

            components.Add(new SelfCollisionMeshComponent(originalVertices.ToArray(), localIndices));
        }

        return new SelfCollisionMeshTarget(components.ToArray());
    }
}

internal sealed record SelfCollisionProbeSpec(string Part, int BoneSlot, int[] VertexIndices)
{
    public bool HasAny => BoneSlot >= 0 || VertexIndices.Length > 0;
}

internal sealed class SelfCollisionMeshComponent(int[] originalVertices, int[] localIndices)
{
    public int[] OriginalVertices { get; } = originalVertices;
    public int[] LocalIndices { get; } = localIndices;
    public ContactPoint[] WorkVertices { get; } = new ContactPoint[originalVertices.Length];
}

internal sealed class SelfCollisionMeshTarget(SelfCollisionMeshComponent[] components)
{
    public SelfCollisionMeshComponent[] Components { get; } = components;
}

internal sealed class SelfCollisionAuditSession
{
    const string CodeSelfCollision = "SELF_COLLISION_PENETRATION";
    const string CodePropPenetration = "PROP_PENETRATION";

    readonly record struct IntervalKey(string Code, string Part, string Target);

    readonly record struct ProbePoint(string Part, ContactPoint Point);

    sealed class OpenInterval(string code, string part, string target, int start, int end, int peakFrame, double peakDepth)
    {
        public string Code { get; } = code;
        public string Part { get; } = part;
        public string Target { get; } = target;
        public int Start { get; } = start;
        public int End { get; set; } = end;
        public int PeakFrame { get; set; } = peakFrame;
        public double PeakDepth { get; set; } = peakDepth;
    }

    sealed record FrameViolation(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("part")] string Part,
        [property: JsonPropertyName("target")] string Target,
        [property: JsonPropertyName("depth")] double Depth);

    readonly int actor;
    readonly string selfTargetId;
    readonly int start;
    readonly int end;
    readonly int step;
    readonly double penetrationDepth;
    readonly int maxTriangles;
    readonly bool detail;
    readonly int[] targetProps;
    readonly object boundRoles;

    readonly SelfCollisionProbeSpec leftHandProbe;
    readonly SelfCollisionProbeSpec leftElbowProbe;
    readonly SelfCollisionProbeSpec rightHandProbe;
    readonly SelfCollisionProbeSpec rightElbowProbe;
    readonly SelfCollisionProbeSpec leftAnkleProbe;
    readonly SelfCollisionProbeSpec rightAnkleProbe;

    readonly SelfCollisionMeshTarget? leftBodyTarget;
    readonly SelfCollisionMeshTarget? rightBodyTarget;
    readonly (int PropActor, SelfCollisionMeshTarget Target)[] propTargets;

    readonly Dictionary<IntervalKey, OpenInterval> openIntervals = new();
    readonly List<SelfCollisionInterval> closedIntervals = new();
    readonly List<object> samples = new();

    readonly List<ProbePoint> leftArmPoints = new(16);
    readonly List<ProbePoint> rightArmPoints = new(16);
    readonly List<ProbePoint> propProbePoints = new(40);
    readonly List<ProbePoint> overlappingPoints = new(40);

    bool pendingCutSinceLastSample;
    int sampledFrames;
    int visibleFrames;
    bool hadHiddenActor;
    bool hadUnprovenBodyInterior;
    readonly HashSet<int> unprovenPropActors = new();
    readonly HashSet<int> hiddenPropActors = new();

    internal SelfCollisionAuditSession(
        int actor,
        int start,
        int end,
        int step,
        double penetrationDepth,
        int maxTriangles,
        bool detail,
        int[] targetProps,
        object boundRoles,
        SelfCollisionProbeSpec leftHandProbe,
        SelfCollisionProbeSpec leftElbowProbe,
        SelfCollisionProbeSpec rightHandProbe,
        SelfCollisionProbeSpec rightElbowProbe,
        SelfCollisionProbeSpec leftAnkleProbe,
        SelfCollisionProbeSpec rightAnkleProbe,
        SelfCollisionMeshTarget? leftBodyTarget,
        SelfCollisionMeshTarget? rightBodyTarget,
        (int PropActor, SelfCollisionMeshTarget Target)[] propTargets)
    {
        this.actor = actor;
        selfTargetId = $"m{actor}";
        this.start = start;
        this.end = end;
        this.step = step;
        this.penetrationDepth = penetrationDepth;
        this.maxTriangles = maxTriangles;
        this.detail = detail;
        this.targetProps = targetProps;
        this.boundRoles = boundRoles;
        this.leftHandProbe = leftHandProbe;
        this.leftElbowProbe = leftElbowProbe;
        this.rightHandProbe = rightHandProbe;
        this.rightElbowProbe = rightElbowProbe;
        this.leftAnkleProbe = leftAnkleProbe;
        this.rightAnkleProbe = rightAnkleProbe;
        this.leftBodyTarget = leftBodyTarget;
        this.rightBodyTarget = rightBodyTarget;
        this.propTargets = propTargets;
    }

    public void AddFrame(int frame, PmmProjectPlayback playback, bool isCutAfterPrev)
    {
        if (isCutAfterPrev) pendingCutSinceLastSample = true;
        if (frame < start || frame >= end) return;
        if ((frame - start) % step != 0 && frame != end - 1) return;

        bool cutSincePrev = pendingCutSinceLastSample;
        pendingCutSinceLastSample = false;
        sampledFrames++;

        if (ContactGeometry.Slice(playback, actor) is not { } actorSlice)
        {
            hadHiddenActor = true;
            CloseAllOpen();
            if (detail)
            {
                samples.Add(new
                {
                    frame,
                    visible = false,
                    violations = Array.Empty<FrameViolation>()
                });
            }
            return;
        }

        if (cutSincePrev)
            CloseAllOpen();

        visibleFrames++;
        var surface = playback.Frame.Surface.Snapshot;
        var world = surface.World;

        leftArmPoints.Clear();
        CollectProbePoints(playback, actorSlice.Vertex, world, leftHandProbe, leftArmPoints);
        CollectProbePoints(playback, actorSlice.Vertex, world, leftElbowProbe, leftArmPoints);

        rightArmPoints.Clear();
        CollectProbePoints(playback, actorSlice.Vertex, world, rightHandProbe, rightArmPoints);
        CollectProbePoints(playback, actorSlice.Vertex, world, rightElbowProbe, rightArmPoints);

        var activeViolations = new Dictionary<IntervalKey, double>();

        if (leftBodyTarget is not null && leftArmPoints.Count > 0)
        {
            bool unproven = false;
            ProbeTargetComponents(
                playback, actorSlice.Vertex, world,
                leftBodyTarget, leftArmPoints,
                CodeSelfCollision, selfTargetId,
                activeViolations, ref unproven);
            if (unproven) hadUnprovenBodyInterior = true;
        }

        if (rightBodyTarget is not null && rightArmPoints.Count > 0)
        {
            bool unproven = false;
            ProbeTargetComponents(
                playback, actorSlice.Vertex, world,
                rightBodyTarget, rightArmPoints,
                CodeSelfCollision, selfTargetId,
                activeViolations, ref unproven);
            if (unproven) hadUnprovenBodyInterior = true;
        }

        if (propTargets.Length > 0)
        {
            propProbePoints.Clear();
            CollectProbePoints(playback, actorSlice.Vertex, world, leftHandProbe, propProbePoints);
            CollectProbePoints(playback, actorSlice.Vertex, world, rightHandProbe, propProbePoints);
            CollectProbePoints(playback, actorSlice.Vertex, world, leftAnkleProbe, propProbePoints);
            CollectProbePoints(playback, actorSlice.Vertex, world, rightAnkleProbe, propProbePoints);

            if (propProbePoints.Count > 0)
            {
                foreach (var (propActor, propTarget) in propTargets)
                {
                    if (ContactGeometry.Slice(playback, propActor) is not { } propSlice)
                    {
                        hiddenPropActors.Add(propActor);
                        continue;
                    }
                    bool unproven = false;
                    ProbeTargetComponents(
                        playback, propSlice.Vertex, world,
                        propTarget, propProbePoints,
                        CodePropPenetration, $"m{propActor}",
                        activeViolations, ref unproven);
                    if (unproven) unprovenPropActors.Add(propActor);
                }
            }
        }

        UpdateIntervals(frame, activeViolations);

        if (detail)
        {
            var violations = activeViolations
                .OrderBy(kv => kv.Key.Code, StringComparer.Ordinal)
                .ThenBy(kv => kv.Key.Part, StringComparer.Ordinal)
                .ThenBy(kv => kv.Key.Target, StringComparer.Ordinal)
                .Select(kv => new FrameViolation(kv.Key.Code, kv.Key.Part, kv.Key.Target, kv.Value))
                .ToArray();

            samples.Add(new
            {
                frame,
                visible = true,
                violations
            });
        }
    }

    public SelfCollisionAuditOutcome Finish()
    {
        CloseAllOpen();

        var ordered = closedIntervals
            .OrderBy(i => i.Start)
            .ThenBy(i => i.End)
            .ThenBy(i => i.Code, StringComparer.Ordinal)
            .ThenBy(i => i.Part, StringComparer.Ordinal)
            .ThenBy(i => i.Target, StringComparer.Ordinal)
            .ToArray();

        int selfCount = ordered.Count(i => i.Code == CodeSelfCollision);
        int propCount = ordered.Count(i => i.Code == CodePropPenetration);
        int warningCount = selfCount + propCount;
        double peakDepth = ordered.Length > 0 ? ordered.Max(i => i.PeakDepth) : 0.0;

        var summary = new SelfCollisionAuditSummary(
            WarningCount: warningCount,
            SelfIntervals: selfCount,
            PropIntervals: propCount,
            PeakDepth: peakDepth);

        var unknown = new List<string>();
        bool hasLeft = leftHandProbe.HasAny || leftElbowProbe.HasAny;
        bool hasRight = rightHandProbe.HasAny || rightElbowProbe.HasAny;
        if (!hasLeft && !hasRight)
            unknown.Add("arm bone roles unknown; self-collision could not be probed");
        else if (!hasLeft)
            unknown.Add("left arm bone roles unknown");
        else if (!hasRight)
            unknown.Add("right arm bone roles unknown");

        if (targetProps.Length > 0 && !leftHandProbe.HasAny && !rightHandProbe.HasAny && !leftAnkleProbe.HasAny && !rightAnkleProbe.HasAny)
            unknown.Add("hand and ankle bone roles unknown; prop collision could not be probed");

        if (hadUnprovenBodyInterior)
            unknown.Add("body mesh interior unproven (open or non-convex); penetration requires closed convex components");

        foreach (int p in unprovenPropActors.Order())
            unknown.Add($"prop m{p} mesh interior unproven (open or non-convex)");

        foreach (int p in hiddenPropActors.Order())
            unknown.Add($"prop m{p} hidden on some sampled frames");

        if (sampledFrames > 0 && visibleFrames == 0)
            unknown.Add("actor hidden on all sampled frames");
        else if (hadHiddenActor)
            unknown.Add("actor hidden on some sampled frames");

        if (step > 1)
            unknown.Add("frames between step samples");

        var report = new
        {
            actor,
            targetProps,
            boundRoles,
            thresholds = new
            {
                step,
                penetrationDepth,
                maxTriangles
            },
            summary,
            intervals = ordered,
            samples = detail ? samples.ToArray() : null,
            unknown = unknown.ToArray()
        };

        return new SelfCollisionAuditOutcome(report, summary);
    }

    void CollectProbePoints(
        PmmProjectPlayback playback,
        int vertexOffset,
        Matrix4x4 world,
        SelfCollisionProbeSpec spec,
        List<ProbePoint> output)
    {
        if (spec.BoneSlot >= 0)
        {
            var boneWorld = playback.GetBoneWorldTransform(actor, spec.BoneSlot);
            output.Add(new ProbePoint(spec.Part, ContactPoint.From(Vector3.Transform(boneWorld.Translation, world))));
        }
        if (spec.VertexIndices.Length > 0)
        {
            var surfaceVerts = playback.Frame.Surface.Snapshot.Vertices;
            for (int i = 0; i < spec.VertexIndices.Length; i++)
            {
                var wp = Vector3.Transform(surfaceVerts[vertexOffset + spec.VertexIndices[i]].Position, world);
                output.Add(new ProbePoint(spec.Part, ContactPoint.From(wp)));
            }
        }
    }

    void ProbeTargetComponents(
        PmmProjectPlayback playback,
        int targetVertexOffset,
        Matrix4x4 world,
        SelfCollisionMeshTarget target,
        List<ProbePoint> probes,
        string code,
        string targetId,
        Dictionary<IntervalKey, double> activeViolations,
        ref bool hadUnproven)
    {
        var surfaceVerts = playback.Frame.Surface.Snapshot.Vertices;
        var components = target.Components;
        for (int c = 0; c < components.Length; c++)
        {
            var comp = components[c];
            int[] origVerts = comp.OriginalVertices;
            ContactPoint[] workVerts = comp.WorkVertices;
            if (origVerts.Length == 0 || comp.LocalIndices.Length == 0) continue;

            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;

            for (int i = 0; i < origVerts.Length; i++)
            {
                var pt = ContactPoint.From(Vector3.Transform(surfaceVerts[targetVertexOffset + origVerts[i]].Position, world));
                workVerts[i] = pt;
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
                if (pt.Z < minZ) minZ = pt.Z;
                if (pt.Z > maxZ) maxZ = pt.Z;
            }

            // Fast AABB rejection: avoid building ContactMesh unless a probe point lies inside.
            overlappingPoints.Clear();
            for (int p = 0; p < probes.Count; p++)
            {
                var pt = probes[p].Point;
                if (pt.X >= minX && pt.X <= maxX &&
                    pt.Y >= minY && pt.Y <= maxY &&
                    pt.Z >= minZ && pt.Z <= maxZ)
                {
                    overlappingPoints.Add(probes[p]);
                }
            }
            if (overlappingPoints.Count == 0) continue;

            var mesh = new ContactMesh(workVerts, comp.LocalIndices, workVerts);
            for (int p = 0; p < overlappingPoints.Count; p++)
            {
                var probe = overlappingPoints[p];
                var hit = mesh.Probe(probe.Point, tolerance: 0.0);
                if (hit is null) continue;
                if (hit.Penetrating == true)
                {
                    if (hit.Distance > penetrationDepth)
                    {
                        var key = new IntervalKey(code, probe.Part, targetId);
                        if (!activeViolations.TryGetValue(key, out double prior) || hit.Distance > prior)
                            activeViolations[key] = hit.Distance;
                    }
                }
                else if (hit.Penetrating is null)
                {
                    hadUnproven = true;
                }
            }
        }
    }

    void UpdateIntervals(int frame, Dictionary<IntervalKey, double> active)
    {
        if (openIntervals.Count > 0)
        {
            List<IntervalKey>? toClose = null;
            foreach (var key in openIntervals.Keys)
            {
                if (!active.ContainsKey(key))
                {
                    toClose ??= new List<IntervalKey>();
                    toClose.Add(key);
                }
            }
            if (toClose is not null)
            {
                foreach (var key in toClose)
                    CloseInterval(key);
            }
        }

        foreach (var (key, depth) in active)
        {
            if (openIntervals.TryGetValue(key, out var open))
            {
                open.End = frame + 1;
                if (depth > open.PeakDepth)
                {
                    open.PeakDepth = depth;
                    open.PeakFrame = frame;
                }
            }
            else
            {
                openIntervals[key] = new OpenInterval(key.Code, key.Part, key.Target, frame, frame + 1, frame, depth);
            }
        }
    }

    void CloseAllOpen()
    {
        if (openIntervals.Count == 0) return;
        foreach (var key in openIntervals.Keys.ToArray())
            CloseInterval(key);
    }

    void CloseInterval(IntervalKey key)
    {
        if (!openIntervals.Remove(key, out var open)) return;
        closedIntervals.Add(new SelfCollisionInterval(
            Code: open.Code,
            Part: open.Part,
            Target: open.Target,
            Start: open.Start,
            End: open.End,
            FrameCount: open.End - open.Start,
            PeakFrame: open.PeakFrame,
            PeakDepth: open.PeakDepth));
    }
}
