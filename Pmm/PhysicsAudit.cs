using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using static Template;

record PhysicsAuditRequest(
    int? PreRollFrames = null,
    int? Step = null,
    double? FloorY = null,
    double? MaxVertexSpeed = null,
    double? MaxStretchRatio = null,
    double? FloorPenetrationDepth = null,
    double? BodyPenetrationDepth = null,
    bool SharedPhysicsWorld = false,
    bool Detail = false);

internal sealed record PhysicsAuditSummary(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("dynamicBodyCount")] int DynamicBodyCount,
    [property: JsonPropertyName("velocityIntervals")] int VelocityIntervals,
    [property: JsonPropertyName("stretchIntervals")] int StretchIntervals,
    [property: JsonPropertyName("floorPenetrationIntervals")] int FloorPenetrationIntervals,
    [property: JsonPropertyName("bodyPenetrationIntervals")] int BodyPenetrationIntervals,
    [property: JsonPropertyName("exemptFrameCount")] int ExemptFrameCount);

internal sealed record PhysicsAuditOutcome(object Report, PhysicsAuditSummary Summary);

internal sealed record PhysicsAuditInterval(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("start")] int Start,
    [property: JsonPropertyName("end")] int End,
    [property: JsonPropertyName("frameCount")] int FrameCount,
    [property: JsonPropertyName("peakFrame")] int PeakFrame,
    [property: JsonPropertyName("peakValue")] double PeakValue,
    [property: JsonPropertyName("materialIndex")] int MaterialIndex,
    [property: JsonPropertyName("materialName")] string MaterialName,
    [property: JsonPropertyName("rigidBodyGroup")] int RigidBodyGroup);

internal static class PhysicsAudit
{
    const int DefaultPreRollFrames = 15;
    const int MaxPreRollFrames = 240;
    const int DefaultStep = 1;
    const double DefaultFloorY = 0.0;
    const double DefaultMaxVertexSpeed = 3.5;
    const double DefaultMaxStretchRatio = 2.5;
    const double DefaultFloorPenetrationDepth = 0.15;
    const double DefaultBodyPenetrationDepth = 0.18;
    const double RootTeleportThreshold = 5.0;
    const float MinEdgeRestLength = 1e-3f;
    const float ColliderCullEpsilon = 1e-3f;
    const double FrameSeconds = 1.0 / 30.0;

    const string CodeVelocitySpike = "PHYSICS_VELOCITY_SPIKE";
    const string CodeEdgeStretch = "PHYSICS_EDGE_STRETCH";
    const string CodeFloorPenetration = "PHYSICS_FLOOR_PENETRATION";
    const string CodeBodyPenetration = "PHYSICS_BODY_PENETRATION";
    const string SeverityWarning = "warning";

    static readonly byte[] LinearBoneInterpolation =
    [
        20, 20, 107, 107,
        20, 20, 107, 107,
        20, 20, 107, 107,
        20, 20, 107, 107
    ];

    static readonly byte[] LinearCameraInterpolation =
    [
        20, 20, 107, 107,
        20, 20, 107, 107,
        20, 20, 107, 107,
        20, 20, 107, 107,
        20, 20, 107, 107,
        20, 20, 107, 107
    ];

    readonly record struct DynamicBodyInfo(int RigidBodyIndex, byte Group, ushort CollisionMask, int RootDynamicBone);

    readonly record struct DynamicVertex(
        int VertexIndex,
        int MaterialIndex,
        string MaterialName,
        byte RigidBodyGroup,
        ushort CollisionMask,
        int DynamicBoneIndex,
        float RestY);

    readonly record struct DynamicEdge(
        int VertexA,
        int VertexB,
        float RestLength,
        int MaterialIndex,
        string MaterialName,
        byte RigidBodyGroup);

    sealed record KinematicCollider(
        int RigidBodyIndex,
        int BoneIndex,
        int AnchorPmmSlot,
        byte Group,
        ushort CollisionMask,
        PmxRigidBodyShape Shape,
        Vector3 Size,
        Matrix4x4 BodyOffset,
        Matrix4x4 InvRestWorld,
        Vector3 RestCenter,
        float OuterRadiusSq,
        float InnerRadiusSq);

    readonly record struct FindingKey(string Code, int MaterialIndex, int RigidBodyGroup);

    sealed class FrameFinding(string materialName, double peakValue, int worstElementIndex)
    {
        public string MaterialName { get; } = materialName;
        public double PeakValue { get; set; } = peakValue;
        public int ViolatingCount { get; set; } = 1;
        public int WorstElementIndex { get; set; } = worstElementIndex;
    }

    sealed class EvaluatedFrameRecord(int frame)
    {
        public int Frame { get; } = frame;
        public bool Visible { get; set; } = true;
        public double MaxVertexSpeed { get; set; }
        public double MaxStretchRatio { get; set; }
        public double MaxFloorPenetration { get; set; }
        public double MaxBodyPenetration { get; set; }
        public Dictionary<FindingKey, FrameFinding> Findings { get; } = new();
    }

    sealed class OpenInterval(
        string code,
        string severity,
        int start,
        int end,
        int peakFrame,
        double peakValue,
        int materialIndex,
        string materialName,
        int rigidBodyGroup)
    {
        public string Code { get; } = code;
        public string Severity { get; } = severity;
        public int Start { get; } = start;
        public int End { get; set; } = end;
        public int PeakFrame { get; set; } = peakFrame;
        public double PeakValue { get; set; } = peakValue;
        public int MaterialIndex { get; } = materialIndex;
        public string MaterialName { get; } = materialName;
        public int RigidBodyGroup { get; } = rigidBodyGroup;
    }

    internal static void ValidateRequest(PhysicsAuditRequest request)
    {
        Require(request is not null, "invalid physics audit request");
        int preRoll = request!.PreRollFrames ?? DefaultPreRollFrames;
        Require(preRoll is >= 0 and <= MaxPreRollFrames, "invalid physics preRollFrames");
        int step = request.Step ?? DefaultStep;
        Require(step >= 1, "invalid physics step");
        double floorY = request.FloorY ?? DefaultFloorY;
        Require(double.IsFinite(floorY) && float.IsFinite((float)floorY), "invalid physics floorY");
        double maxSpeed = request.MaxVertexSpeed ?? DefaultMaxVertexSpeed;
        Require(double.IsFinite(maxSpeed) && maxSpeed > 0.0, "invalid physics maxVertexSpeed");
        double maxStretch = request.MaxStretchRatio ?? DefaultMaxStretchRatio;
        Require(double.IsFinite(maxStretch) && maxStretch > 1.0, "invalid physics maxStretchRatio");
        double floorPen = request.FloorPenetrationDepth ?? DefaultFloorPenetrationDepth;
        Require(double.IsFinite(floorPen) && floorPen > 0.0, "invalid physics floorPenetrationDepth");
        double bodyPen = request.BodyPenetrationDepth ?? DefaultBodyPenetrationDepth;
        Require(double.IsFinite(bodyPen) && bodyPen > 0.0, "invalid physics bodyPenetrationDepth");
    }

    internal static PhysicsAuditOutcome Run(Template scene, Scope scope, int actor, int start, int end, PhysicsAuditRequest request)
    {
        Require(scene is not null && scope is not null, "invalid physics audit arguments");
        ValidateRequest(request);
        Require(scene!.Models.ContainsKey(actor), "unknown actor");
        Require(start >= 0 && end > start, "invalid physics audit window");

        int preRoll = request.PreRollFrames ?? DefaultPreRollFrames;
        int step = request.Step ?? DefaultStep;
        double floorY = request.FloorY ?? DefaultFloorY;
        double maxVertexSpeed = request.MaxVertexSpeed ?? DefaultMaxVertexSpeed;
        double maxStretchRatio = request.MaxStretchRatio ?? DefaultMaxStretchRatio;
        double floorPenDepth = request.FloorPenetrationDepth ?? DefaultFloorPenetrationDepth;
        double bodyPenDepth = request.BodyPenetrationDepth ?? DefaultBodyPenetrationDepth;

        var thresholds = new
        {
            floorY,
            maxVertexSpeed,
            maxStretchRatio,
            floorPenetrationDepth = floorPenDepth,
            bodyPenetrationDepth = bodyPenDepth,
            rootTeleportThreshold = RootTeleportThreshold
        };

        var exemptFrames = new HashSet<int>();
        foreach (int cut in CameraSafety.Cuts(scene, scope!))
            AddExemptAround(exemptFrames, cut, start, end);

        PmxModel model = scene.Models[actor].Model;
        var boneToDynamic = BuildBoneDynamicMap(model, out int dynamicBodyCount, out var dynamicBones);
        if (dynamicBodyCount == 0)
        {
            int[] staticExempt = exemptFrames.Order().ToArray();
            var emptySummary = new PhysicsAuditSummary(
                Status: "no_dynamic_bodies",
                WarningCount: 0,
                DynamicBodyCount: 0,
                VelocityIntervals: 0,
                StretchIntervals: 0,
                FloorPenetrationIntervals: 0,
                BodyPenetrationIntervals: 0,
                ExemptFrameCount: staticExempt.Length);
            var emptyReport = new
            {
                status = "no_dynamic_bodies",
                backend = "BepuMmd",
                actor,
                start,
                end,
                preRollFrames = preRoll,
                step,
                sharedPhysicsWorld = request.SharedPhysicsWorld,
                dynamicBodyCount = 0,
                dynamicVertexCount = 0,
                dynamicEdgeCount = 0,
                kinematicColliderCount = 0,
                exemptFrames = staticExempt,
                thresholds,
                note = "Actor PMX model has no dynamic rigid bodies with valid bone bindings; physics simulation skipped.",
                summary = emptySummary,
                intervals = Array.Empty<PhysicsAuditInterval>(),
                samples = request.Detail ? Array.Empty<object>() : null
            };
            return new PhysicsAuditOutcome(emptyReport, emptySummary);
        }

        var pmmModel = scene.Doc.Models.Single(m => m.Index == actor);
        int[] vertexMaterials = BuildVertexMaterials(model);
        var dynamicVertices = BuildDynamicVertices(model, boneToDynamic, vertexMaterials, out int[] dynIndexByVertex);
        var dynamicEdges = BuildDynamicEdges(model, dynamicVertices, dynIndexByVertex);
        var pmxBoneToPmmSlot = BuildPmxBoneToPmmSlot(scene, pmmModel);
        var kinematicColliders = BuildKinematicColliders(model, dynamicBones, pmxBoneToPmmSlot, (float)bodyPenDepth);
        var restPenetrations = BuildRestPenetrations(model, dynamicVertices, kinematicColliders);
        BuildTeleportProbeSlots(model, dynamicBones, pmxBoneToPmmSlot, out int[] allKinematicSlots, out int[] dynamicAnchorSlots);

        var doc = Observation.ForPlayback(scene.Doc);
        bool substitutedSavedLight = !ReferenceEquals(doc, scene.Doc);
        long origDurationFrames = ComputeDocumentDurationFrames(scene, doc);
        Require(end - 1 <= origDurationFrames, "window exceeds playback");

        int pad = preRoll > 0 && start < preRoll ? preRoll - start : 0;
        int simTargetEnd = checked((end - 1) + pad);
        var simDoc = PrepareDocumentForPhysics(doc, pad, simTargetEnd);
        var detectedTeleports = new HashSet<int>();
        var evaluatedFrames = new List<EvaluatedFrameRecord>();

        using (var playback = scene.PlaybackWithPhysics(
            simDoc,
            (gravity, groundY) => CharacterPhysicsProvider.BepuMmd(gravity, groundY).CreateRigid(),
            request.SharedPhysicsWorld))
        {
            Require(simTargetEnd <= playback.DurationFrames, "window exceeds playback");
            playback.SetPhysics(true);

            Vector3? prevKinCenter = null;
            Vector3? prevAnchorCenter = null;
            bool hasPrevKin = false;

            int simTargetStart = start + pad;
            if (preRoll > 0)
            {
                int simPreStart = simTargetStart - preRoll;
                playback.Seek(simPreStart);
                for (int simF = simPreStart + 1; simF <= simTargetStart; simF++)
                {
                    if (simF == simTargetStart && start > 0)
                    {
                        prevKinCenter = SampleAverageBonePosition(playback, actor, allKinematicSlots);
                        prevAnchorCenter = SampleAverageBonePosition(playback, actor, dynamicAnchorSlots);
                        hasPrevKin = true;
                    }
                    playback.Advance(simF, FrameSeconds);
                }
            }
            else
            {
                playback.Seek(simTargetStart);
            }

            int dynCount = dynamicVertices.Length;
            var currDynPos = dynCount > 0 ? new Vector3[dynCount] : Array.Empty<Vector3>();
            var prevDynPos = dynCount > 0 ? new Vector3[dynCount] : Array.Empty<Vector3>();
            int prevDynPosFrame = -1;

            int colliderCount = kinematicColliders.Length;
            var colliderWorldCenters = colliderCount > 0 ? new Vector3[colliderCount] : Array.Empty<Vector3>();
            var colliderInvWorlds = colliderCount > 0 ? new Matrix4x4[colliderCount] : Array.Empty<Matrix4x4>();
            var colliderValid = colliderCount > 0 ? new bool[colliderCount] : Array.Empty<bool>();

            for (int f = start; f < end; f++)
            {
                if (f > start)
                    playback.Advance(f + pad, FrameSeconds);

                Vector3? currKinCenter = SampleAverageBonePosition(playback, actor, allKinematicSlots);
                Vector3? currAnchorCenter = SampleAverageBonePosition(playback, actor, dynamicAnchorSlots);
                if (hasPrevKin)
                {
                    bool teleported = false;
                    if (currKinCenter is Vector3 ck && prevKinCenter is Vector3 pk &&
                        Vector3.Distance(ck, pk) > RootTeleportThreshold)
                    {
                        teleported = true;
                    }
                    if (!teleported && currAnchorCenter is Vector3 ca && prevAnchorCenter is Vector3 pa &&
                        Vector3.Distance(ca, pa) > RootTeleportThreshold)
                    {
                        teleported = true;
                    }
                    if (teleported)
                    {
                        detectedTeleports.Add(f);
                        AddExemptAround(exemptFrames, f, start, end);
                    }
                }
                prevKinCenter = currKinCenter;
                prevAnchorCenter = currAnchorCenter;
                hasPrevKin = true;

                bool evalNow = ((f - start) % step == 0) || (f == end - 1);
                bool needForNextVel = (f + 1 < end) && ((((f + 1) - start) % step == 0) || (f + 1 == end - 1));
                if (!evalNow && !needForNextVel)
                    continue;

                var slice = ContactGeometry.Slice(playback, actor);
                if (slice is not { } actorSlice)
                {
                    prevDynPosFrame = -1;
                    if (evalNow)
                    {
                        var hiddenRec = new EvaluatedFrameRecord(f) { Visible = false };
                        evaluatedFrames.Add(hiddenRec);
                    }
                    continue;
                }

                var surface = playback.Frame.Surface.Snapshot;
                var surfaceWorld = surface.World;
                bool identityWorld = surfaceWorld == Matrix4x4.Identity;
                var verts = surface.Vertices;
                int vBase = actorSlice.Vertex;

                for (int i = 0; i < dynCount; i++)
                {
                    Vector3 raw = verts[vBase + dynamicVertices[i].VertexIndex].Position;
                    currDynPos[i] = identityWorld ? raw : Vector3.Transform(raw, surfaceWorld);
                }

                if (evalNow)
                {
                    var rec = new EvaluatedFrameRecord(f);
                    if (!exemptFrames.Contains(f))
                    {
                        // 1. Velocity spike (start frame has no prior frame in [start, end))
                        if (f > start && prevDynPosFrame == f - 1)
                        {
                            for (int i = 0; i < dynCount; i++)
                            {
                                Vector3 curr = currDynPos[i];
                                Vector3 prev = prevDynPos[i];
                                if (!IsFiniteVector(curr) || !IsFiniteVector(prev)) continue;
                                double speed = Vector3.Distance(curr, prev);
                                if (speed > rec.MaxVertexSpeed) rec.MaxVertexSpeed = speed;
                                if (speed > maxVertexSpeed)
                                {
                                    ref readonly var dv = ref dynamicVertices[i];
                                    RecordFinding(rec.Findings, CodeVelocitySpike, dv.MaterialIndex, dv.MaterialName,
                                        dv.RigidBodyGroup, speed, dv.VertexIndex);
                                }
                            }
                        }

                        // 2. Dynamic edge stretch ratio
                        for (int ei = 0; ei < dynamicEdges.Length; ei++)
                        {
                            ref readonly var edge = ref dynamicEdges[ei];
                            Vector3 rawA = verts[vBase + edge.VertexA].Position;
                            Vector3 rawB = verts[vBase + edge.VertexB].Position;
                            Vector3 posA = identityWorld ? rawA : Vector3.Transform(rawA, surfaceWorld);
                            Vector3 posB = identityWorld ? rawB : Vector3.Transform(rawB, surfaceWorld);
                            if (!IsFiniteVector(posA) || !IsFiniteVector(posB)) continue;
                            double currLen = Vector3.Distance(posA, posB);
                            double ratio = currLen / edge.RestLength;
                            if (!double.IsFinite(ratio)) continue;
                            if (ratio > rec.MaxStretchRatio) rec.MaxStretchRatio = ratio;
                            if (ratio > maxStretchRatio)
                            {
                                RecordFinding(rec.Findings, CodeEdgeStretch, edge.MaterialIndex, edge.MaterialName,
                                    edge.RigidBodyGroup, ratio, edge.VertexA);
                            }
                        }

                        // 3. Floor penetration
                        for (int i = 0; i < dynCount; i++)
                        {
                            Vector3 curr = currDynPos[i];
                            if (!IsFiniteVector(curr)) continue;
                            ref readonly var dv = ref dynamicVertices[i];
                            double depth = floorY - curr.Y;
                            double restBelowOrigin = Math.Max(0.0, -dv.RestY);
                            double effectiveDepth = depth - restBelowOrigin;
                            if (effectiveDepth > rec.MaxFloorPenetration) rec.MaxFloorPenetration = effectiveDepth;
                            if (effectiveDepth > floorPenDepth)
                            {
                                RecordFinding(rec.Findings, CodeFloorPenetration, dv.MaterialIndex, dv.MaterialName,
                                    dv.RigidBodyGroup, effectiveDepth, dv.VertexIndex);
                            }
                        }

                        // 4. Kinematic body penetration (with rest-pose penetration guard)
                        if (colliderCount > 0 && dynCount > 0)
                        {
                            for (int ci = 0; ci < colliderCount; ci++)
                            {
                                var col = kinematicColliders[ci];
                                Matrix4x4 boneWorld = playback.GetBoneWorldTransform(actor, col.AnchorPmmSlot);
                                Matrix4x4 bodyWorld = col.BodyOffset * boneWorld;
                                if (!identityWorld) bodyWorld *= surfaceWorld;
                                if (!Matrix4x4.Invert(bodyWorld, out var invBodyWorld))
                                {
                                    colliderValid[ci] = false;
                                    continue;
                                }
                                colliderValid[ci] = true;
                                colliderWorldCenters[ci] = bodyWorld.Translation;
                                colliderInvWorlds[ci] = invBodyWorld;
                            }

                            float bodyPenDepthF = (float)bodyPenDepth;
                            for (int ci = 0; ci < colliderCount; ci++)
                            {
                                if (!colliderValid[ci]) continue;
                                var col = kinematicColliders[ci];
                                Vector3 center = colliderWorldCenters[ci];
                                Matrix4x4 invWorld = colliderInvWorlds[ci];
                                float innerRadiusSq = col.InnerRadiusSq;

                                for (int i = 0; i < dynCount; i++)
                                {
                                    ref readonly var dv = ref dynamicVertices[i];
                                    if (!ShouldCollide(dv.RigidBodyGroup, dv.CollisionMask, col.Group, col.CollisionMask))
                                        continue;
                                    Vector3 pos = currDynPos[i];
                                    if (!IsFiniteVector(pos)) continue;
                                    if (Vector3.DistanceSquared(pos, center) >= innerRadiusSq) continue;

                                    Vector3 localPos = Vector3.Transform(pos, invWorld);
                                    float evalDepth = SignedPenetrationDepth(col.Shape, col.Size, localPos);
                                    if (!float.IsFinite(evalDepth) || evalDepth <= bodyPenDepthF) continue;

                                    float restDepth = restPenetrations.GetValueOrDefault((i, ci), 0f);
                                    double threshold = Math.Max(bodyPenDepth, restDepth + bodyPenDepth);
                                    double excessDepth = evalDepth - restDepth;
                                    if (excessDepth > rec.MaxBodyPenetration) rec.MaxBodyPenetration = excessDepth;
                                    if (evalDepth > threshold)
                                    {
                                        RecordFinding(rec.Findings, CodeBodyPenetration, dv.MaterialIndex, dv.MaterialName,
                                            dv.RigidBodyGroup, evalDepth, dv.VertexIndex);
                                    }
                                }
                            }
                        }
                    }

                    evaluatedFrames.Add(rec);
                }

                if (needForNextVel)
                {
                    (prevDynPos, currDynPos) = (currDynPos, prevDynPos);
                    prevDynPosFrame = f;
                }
                else
                {
                    prevDynPosFrame = -1;
                }
            }
        }

        int[] sortedExempt = exemptFrames.Order().ToArray();
        var intervals = MergeIntervals(evaluatedFrames, exemptFrames);

        int velocityIntervals = intervals.Count(iv => iv.Code == CodeVelocitySpike);
        int stretchIntervals = intervals.Count(iv => iv.Code == CodeEdgeStretch);
        int floorIntervals = intervals.Count(iv => iv.Code == CodeFloorPenetration);
        int bodyIntervals = intervals.Count(iv => iv.Code == CodeBodyPenetration);

        var summary = new PhysicsAuditSummary(
            Status: "simulated",
            WarningCount: intervals.Length,
            DynamicBodyCount: dynamicBodyCount,
            VelocityIntervals: velocityIntervals,
            StretchIntervals: stretchIntervals,
            FloorPenetrationIntervals: floorIntervals,
            BodyPenetrationIntervals: bodyIntervals,
            ExemptFrameCount: sortedExempt.Length);

        object[]? samples = null;
        if (request.Detail)
        {
            samples = evaluatedFrames.Select(rec =>
            {
                bool isExempt = exemptFrames.Contains(rec.Frame);
                object[] frameFindings = isExempt || !rec.Visible || rec.Findings.Count == 0
                    ? Array.Empty<object>()
                    : rec.Findings
                        .OrderBy(p => p.Key.Code, StringComparer.Ordinal)
                        .ThenBy(p => p.Key.MaterialIndex)
                        .ThenBy(p => p.Key.RigidBodyGroup)
                        .Select(p => (object)new
                        {
                            code = p.Key.Code,
                            severity = SeverityWarning,
                            materialIndex = p.Key.MaterialIndex,
                            materialName = p.Value.MaterialName,
                            rigidBodyGroup = p.Key.RigidBodyGroup,
                            peakValue = Round6(p.Value.PeakValue),
                            violatingCount = p.Value.ViolatingCount,
                            worstElementIndex = p.Value.WorstElementIndex
                        })
                        .ToArray();

                return (object)new
                {
                    frame = rec.Frame,
                    exempt = isExempt,
                    visible = rec.Visible,
                    maxVertexSpeed = isExempt ? 0.0 : Round6(rec.MaxVertexSpeed),
                    maxStretchRatio = isExempt ? 0.0 : Round6(rec.MaxStretchRatio),
                    maxFloorPenetration = isExempt ? 0.0 : Round6(rec.MaxFloorPenetration),
                    maxBodyPenetration = isExempt ? 0.0 : Round6(rec.MaxBodyPenetration),
                    findingCount = frameFindings.Length,
                    findings = frameFindings
                };
            }).ToArray();
        }

        var report = new
        {
            status = "simulated",
            backend = "BepuMmd",
            actor,
            start,
            end,
            preRollFrames = preRoll,
            step,
            sharedPhysicsWorld = request.SharedPhysicsWorld,
            dynamicBodyCount,
            dynamicVertexCount = dynamicVertices.Length,
            dynamicEdgeCount = dynamicEdges.Length,
            kinematicColliderCount = kinematicColliders.Length,
            evaluatedFrameCount = evaluatedFrames.Count,
            exemptFrames = sortedExempt,
            detectedTeleports = detectedTeleports.Order().ToArray(),
            substitutedSavedLight,
            warning = substitutedSavedLight ? Observation.StartupLightWarning : null,
            thresholds,
            summary,
            intervals,
            samples
        };

        return new PhysicsAuditOutcome(report, summary);
    }

    static DynamicBodyInfo?[] BuildBoneDynamicMap(PmxModel model, out int dynamicBodyCount, out HashSet<int> dynamicBones)
    {
        int boneCount = model.Bones.Count;
        var direct = new DynamicBodyInfo?[boneCount];
        dynamicBodyCount = 0;

        for (int i = 0; i < model.RigidBodies.Count; i++)
        {
            var rb = model.RigidBodies[i];
            if (rb.Operation is not (PmxRigidBodyOperation.Dynamic or PmxRigidBodyOperation.DynamicAndBoneMerge))
                continue;
            if ((uint)rb.BoneIndex >= (uint)boneCount)
                continue;
            dynamicBodyCount++;
            direct[rb.BoneIndex] = new DynamicBodyInfo(i, rb.Group, rb.CollisionGroup, rb.BoneIndex);
        }

        var resolved = new DynamicBodyInfo?[boneCount];
        dynamicBones = new HashSet<int>();
        if (dynamicBodyCount == 0)
            return resolved;

        for (int b = 0; b < boneCount; b++)
        {
            if (direct[b] is { } own)
            {
                resolved[b] = own;
                dynamicBones.Add(b);
                continue;
            }

            int cur = model.Bones[b].ParentIndex;
            int guard = 0;
            while ((uint)cur < (uint)boneCount && guard++ < boneCount)
            {
                if (direct[cur] is { } anc)
                {
                    resolved[b] = anc;
                    dynamicBones.Add(b);
                    break;
                }
                cur = model.Bones[cur].ParentIndex;
            }
        }

        return resolved;
    }

    static int[] BuildVertexMaterials(PmxModel model)
    {
        int vertCount = model.Vertices.Count;
        var vertexMaterial = new int[vertCount];
        Array.Fill(vertexMaterial, -1);

        int faceCursor = 0;
        int totalFaces = model.Faces.Count;
        for (int mi = 0; mi < model.Materials.Count; mi++)
        {
            int matFaceCount = Math.Max(0, model.Materials[mi].FaceVertexCount / 3);
            int faceEnd = Math.Min(totalFaces, faceCursor + matFaceCount);
            for (int fi = faceCursor; fi < faceEnd; fi++)
            {
                var tri = model.Faces[fi];
                if ((uint)tri.A < (uint)vertCount && vertexMaterial[tri.A] < 0) vertexMaterial[tri.A] = mi;
                if ((uint)tri.B < (uint)vertCount && vertexMaterial[tri.B] < 0) vertexMaterial[tri.B] = mi;
                if ((uint)tri.C < (uint)vertCount && vertexMaterial[tri.C] < 0) vertexMaterial[tri.C] = mi;
            }
            faceCursor = faceEnd;
        }

        return vertexMaterial;
    }

    static DynamicVertex[] BuildDynamicVertices(
        PmxModel model,
        DynamicBodyInfo?[] boneToDynamic,
        int[] vertexMaterials,
        out int[] dynIndexByVertex)
    {
        int vertCount = model.Vertices.Count;
        int boneCount = model.Bones.Count;
        dynIndexByVertex = new int[vertCount];
        Array.Fill(dynIndexByVertex, -1);

        var result = new List<DynamicVertex>();
        for (int v = 0; v < vertCount; v++)
        {
            var vtx = model.Vertices[v];
            int slots = vtx.WeightType switch
            {
                PmxVertexWeightType.Bdef1 => 1,
                PmxVertexWeightType.Bdef2 or PmxVertexWeightType.Sdef => 2,
                _ => 4
            };
            int count = Math.Min(slots, Math.Min(vtx.BoneIndices.Count, vtx.BoneWeights.Count));
            int bestBone = -1;
            float bestWeight = 0f;
            DynamicBodyInfo bestBody = default;

            for (int s = 0; s < count; s++)
            {
                int bi = vtx.BoneIndices[s];
                if ((uint)bi >= (uint)boneCount) continue;
                float bw = vtx.BoneWeights[s];
                if (!float.IsFinite(bw) || bw <= 0f) continue;
                if (boneToDynamic[bi] is { } dynInfo && bw > bestWeight)
                {
                    bestWeight = bw;
                    bestBone = bi;
                    bestBody = dynInfo;
                }
            }

            if (bestBone >= 0)
            {
                int matIdx = vertexMaterials[v];
                string matName = (uint)matIdx < (uint)model.Materials.Count ? model.Materials[matIdx].Name : "";
                dynIndexByVertex[v] = result.Count;
                result.Add(new DynamicVertex(
                    VertexIndex: v,
                    MaterialIndex: matIdx,
                    MaterialName: matName,
                    RigidBodyGroup: bestBody.Group,
                    CollisionMask: bestBody.CollisionMask,
                    DynamicBoneIndex: bestBone,
                    RestY: vtx.Position.Y));
            }
        }

        return result.ToArray();
    }

    static DynamicEdge[] BuildDynamicEdges(PmxModel model, DynamicVertex[] dynamicVertices, int[] dynIndexByVertex)
    {
        if (dynamicVertices.Length == 0 || model.Faces.Count == 0)
            return Array.Empty<DynamicEdge>();

        int vertCount = model.Vertices.Count;
        var seenEdges = new HashSet<long>();
        var edges = new List<DynamicEdge>();

        void TryAddEdge(int a, int b)
        {
            if (a == b || (uint)a >= (uint)vertCount || (uint)b >= (uint)vertCount) return;
            int dynA = dynIndexByVertex[a];
            int dynB = dynIndexByVertex[b];
            if (dynA < 0 && dynB < 0) return;

            int lo = a < b ? a : b;
            int hi = a < b ? b : a;
            long key = ((long)lo << 32) | (uint)hi;
            if (!seenEdges.Add(key)) return;

            float restLen = Vector3.Distance(model.Vertices[lo].Position, model.Vertices[hi].Position);
            if (!float.IsFinite(restLen) || restLen <= MinEdgeRestLength) return;

            int dynLo = dynIndexByVertex[lo];
            int dynHi = dynIndexByVertex[hi];
            ref readonly var rep = ref dynamicVertices[dynLo >= 0 ? dynLo : dynHi];
            edges.Add(new DynamicEdge(lo, hi, restLen, rep.MaterialIndex, rep.MaterialName, rep.RigidBodyGroup));
        }

        for (int fi = 0; fi < model.Faces.Count; fi++)
        {
            var tri = model.Faces[fi];
            TryAddEdge(tri.A, tri.B);
            TryAddEdge(tri.B, tri.C);
            TryAddEdge(tri.C, tri.A);
        }

        return edges.ToArray();
    }

    static Dictionary<int, int> BuildPmxBoneToPmmSlot(Template scene, PmmModel pmmModel)
    {
        var map = new Dictionary<int, int>(pmmModel.BoneNames.Count);
        for (int slot = 0; slot < pmmModel.BoneNames.Count; slot++)
        {
            string id = $"m{pmmModel.Index}/b{slot}";
            if (scene.TryBound(id, out var binding) && binding != null)
                map.TryAdd(binding.PmxIndex, slot);
        }
        return map;
    }

    static bool TryFindAnchorBoneSlot(
        PmxModel model,
        int startBone,
        HashSet<int> dynamicBones,
        Dictionary<int, int> pmxBoneToPmmSlot,
        out int anchorBone,
        out int anchorSlot)
    {
        int boneCount = model.Bones.Count;
        int cur = startBone;
        int guard = 0;
        while ((uint)cur < (uint)boneCount && guard++ < boneCount)
        {
            if (!dynamicBones.Contains(cur) && pmxBoneToPmmSlot.TryGetValue(cur, out int slot))
            {
                anchorBone = cur;
                anchorSlot = slot;
                return true;
            }
            cur = model.Bones[cur].ParentIndex;
        }

        anchorBone = -1;
        anchorSlot = -1;
        return false;
    }

    static KinematicCollider[] BuildKinematicColliders(
        PmxModel model,
        HashSet<int> dynamicBones,
        Dictionary<int, int> pmxBoneToPmmSlot,
        float bodyPenDepth)
    {
        int boneCount = model.Bones.Count;
        var colliders = new List<KinematicCollider>();

        for (int i = 0; i < model.RigidBodies.Count; i++)
        {
            var rb = model.RigidBodies[i];
            if (rb.Operation != PmxRigidBodyOperation.Static) continue;
            if ((uint)rb.BoneIndex >= (uint)boneCount) continue;
            if (dynamicBones.Contains(rb.BoneIndex)) continue;
            if (rb.Group > 15 || rb.CollisionGroup == 0) continue;
            if (!IsFiniteVector(rb.Translation) || !IsFiniteVector(rb.Rotation) || !IsFiniteVector(rb.ShapeSize)) continue;

            float outerRadius;
            float innerRadius;
            switch (rb.Shape)
            {
                case PmxRigidBodyShape.Sphere:
                    if (rb.ShapeSize.X <= bodyPenDepth) continue;
                    outerRadius = rb.ShapeSize.X;
                    innerRadius = rb.ShapeSize.X - bodyPenDepth;
                    break;
                case PmxRigidBodyShape.Box:
                    if (rb.ShapeSize.X <= bodyPenDepth || rb.ShapeSize.Y <= bodyPenDepth || rb.ShapeSize.Z <= bodyPenDepth)
                        continue;
                    outerRadius = rb.ShapeSize.Length();
                    innerRadius = new Vector3(
                        rb.ShapeSize.X - bodyPenDepth,
                        rb.ShapeSize.Y - bodyPenDepth,
                        rb.ShapeSize.Z - bodyPenDepth).Length();
                    break;
                case PmxRigidBodyShape.Capsule:
                    if (rb.ShapeSize.X <= bodyPenDepth || rb.ShapeSize.Y < 0f) continue;
                    float halfH = 0.5f * rb.ShapeSize.Y;
                    outerRadius = rb.ShapeSize.X + halfH;
                    innerRadius = (rb.ShapeSize.X - bodyPenDepth) + halfH;
                    break;
                default:
                    continue;
            }

            if (!float.IsFinite(outerRadius) || !float.IsFinite(innerRadius)) continue;
            outerRadius += ColliderCullEpsilon;
            innerRadius += ColliderCullEpsilon;
            if (!TryFindAnchorBoneSlot(model, rb.BoneIndex, dynamicBones, pmxBoneToPmmSlot, out int anchorBone, out int anchorSlot))
                continue;

            Matrix4x4 restBody = PhysicsMath.PmxBodyTransform(rb.Translation, rb.Rotation);
            if (!Matrix4x4.Invert(restBody, out var invRestWorld)) continue;

            Matrix4x4 invAnchorRest = Matrix4x4.CreateTranslation(-model.Bones[anchorBone].Position);
            Matrix4x4 bodyOffset = restBody * invAnchorRest;

            colliders.Add(new KinematicCollider(
                RigidBodyIndex: i,
                BoneIndex: rb.BoneIndex,
                AnchorPmmSlot: anchorSlot,
                Group: rb.Group,
                CollisionMask: rb.CollisionGroup,
                Shape: rb.Shape,
                Size: rb.ShapeSize,
                BodyOffset: bodyOffset,
                InvRestWorld: invRestWorld,
                RestCenter: restBody.Translation,
                OuterRadiusSq: outerRadius * outerRadius,
                InnerRadiusSq: innerRadius * innerRadius));
        }

        return colliders.ToArray();
    }

    static Dictionary<(int DynVertIdx, int ColliderIdx), float> BuildRestPenetrations(
        PmxModel model,
        DynamicVertex[] dynamicVertices,
        KinematicCollider[] colliders)
    {
        var map = new Dictionary<(int, int), float>();
        if (dynamicVertices.Length == 0 || colliders.Length == 0)
            return map;

        for (int ci = 0; ci < colliders.Length; ci++)
        {
            var col = colliders[ci];
            Vector3 restCenter = col.RestCenter;
            float outerRadiusSq = col.OuterRadiusSq;
            Matrix4x4 invRest = col.InvRestWorld;

            for (int vi = 0; vi < dynamicVertices.Length; vi++)
            {
                ref readonly var dv = ref dynamicVertices[vi];
                if (!ShouldCollide(dv.RigidBodyGroup, dv.CollisionMask, col.Group, col.CollisionMask))
                    continue;
                Vector3 restPos = model.Vertices[dv.VertexIndex].Position;
                if (!IsFiniteVector(restPos)) continue;
                if (Vector3.DistanceSquared(restPos, restCenter) >= outerRadiusSq) continue;

                Vector3 localPos = Vector3.Transform(restPos, invRest);
                float depth = SignedPenetrationDepth(col.Shape, col.Size, localPos);
                if (float.IsFinite(depth) && depth > 0f)
                    map[(vi, ci)] = depth;
            }
        }

        return map;
    }

    static void BuildTeleportProbeSlots(
        PmxModel model,
        HashSet<int> dynamicBones,
        Dictionary<int, int> pmxBoneToPmmSlot,
        out int[] allKinematicSlots,
        out int[] dynamicAnchorSlots)
    {
        var allKin = new HashSet<int>();
        foreach (var (pmxBone, pmmSlot) in pmxBoneToPmmSlot)
        {
            if (!dynamicBones.Contains(pmxBone))
                allKin.Add(pmmSlot);
        }

        var anchors = new HashSet<int>();
        int boneCount = model.Bones.Count;
        foreach (int dynBone in dynamicBones)
        {
            int parent = model.Bones[dynBone].ParentIndex;
            if ((uint)parent >= (uint)boneCount || dynamicBones.Contains(parent)) continue;
            if (TryFindAnchorBoneSlot(model, parent, dynamicBones, pmxBoneToPmmSlot, out _, out int slot))
                anchors.Add(slot);
        }

        allKinematicSlots = allKin.Order().ToArray();
        dynamicAnchorSlots = anchors.Order().ToArray();
    }

    static Vector3? SampleAverageBonePosition(PmmProjectPlayback playback, int actor, int[] pmmSlots)
    {
        if (pmmSlots.Length == 0) return null;
        double sx = 0.0, sy = 0.0, sz = 0.0;
        int valid = 0;
        for (int i = 0; i < pmmSlots.Length; i++)
        {
            Vector3 p = playback.GetBoneWorldTransform(actor, pmmSlots[i]).Translation;
            if (!IsFiniteVector(p)) continue;
            sx += p.X;
            sy += p.Y;
            sz += p.Z;
            valid++;
        }
        return valid == 0 ? null : new Vector3((float)(sx / valid), (float)(sy / valid), (float)(sz / valid));
    }

    static float SignedPenetrationDepth(PmxRigidBodyShape shape, Vector3 size, Vector3 localPoint)
    {
        switch (shape)
        {
            case PmxRigidBodyShape.Sphere:
                return size.X - localPoint.Length();
            case PmxRigidBodyShape.Box:
            {
                float dx = size.X - MathF.Abs(localPoint.X);
                float dy = size.Y - MathF.Abs(localPoint.Y);
                float dz = size.Z - MathF.Abs(localPoint.Z);
                if (dx > 0f && dy > 0f && dz > 0f)
                    return MathF.Min(dx, MathF.Min(dy, dz));
                float ox = MathF.Max(0f, -dx);
                float oy = MathF.Max(0f, -dy);
                float oz = MathF.Max(0f, -dz);
                return -MathF.Sqrt(ox * ox + oy * oy + oz * oz);
            }
            case PmxRigidBodyShape.Capsule:
            {
                float halfH = 0.5f * MathF.Max(0f, size.Y);
                float cy = Math.Clamp(localPoint.Y, -halfH, halfH);
                float dy = localPoint.Y - cy;
                float dist = MathF.Sqrt(localPoint.X * localPoint.X + dy * dy + localPoint.Z * localPoint.Z);
                return size.X - dist;
            }
            default:
                return float.NegativeInfinity;
        }
    }

    static void RecordFinding(
        Dictionary<FindingKey, FrameFinding> findings,
        string code,
        int materialIndex,
        string materialName,
        int rigidBodyGroup,
        double value,
        int elementIndex)
    {
        var key = new FindingKey(code, materialIndex, rigidBodyGroup);
        if (findings.TryGetValue(key, out var existing))
        {
            existing.ViolatingCount++;
            if (value > existing.PeakValue)
            {
                existing.PeakValue = value;
                existing.WorstElementIndex = elementIndex;
            }
        }
        else
        {
            findings[key] = new FrameFinding(materialName, value, elementIndex);
        }
    }

    static PhysicsAuditInterval[] MergeIntervals(List<EvaluatedFrameRecord> evaluatedFrames, HashSet<int> exemptFrames)
    {
        var open = new Dictionary<FindingKey, OpenInterval>();
        var completed = new List<OpenInterval>();
        var seenKeys = new HashSet<FindingKey>();
        var toClose = new List<FindingKey>();
        int? prevNonExemptFrame = null;

        void FlushOpen()
        {
            if (open.Count == 0) return;
            foreach (var iv in open.Values) completed.Add(iv);
            open.Clear();
        }

        foreach (var rec in evaluatedFrames)
        {
            if (exemptFrames.Contains(rec.Frame))
            {
                FlushOpen();
                prevNonExemptFrame = null;
                continue;
            }

            if (prevNonExemptFrame is int prevF && rec.Frame > prevF + 1 && open.Count > 0)
            {
                for (int mid = prevF + 1; mid < rec.Frame; mid++)
                {
                    if (exemptFrames.Contains(mid))
                    {
                        FlushOpen();
                        break;
                    }
                }
            }

            seenKeys.Clear();
            if (rec.Visible && rec.Findings.Count > 0)
            {
                foreach (var (key, finding) in rec.Findings)
                {
                    seenKeys.Add(key);
                    if (open.TryGetValue(key, out var iv))
                    {
                        iv.End = rec.Frame + 1;
                        if (finding.PeakValue > iv.PeakValue + 1e-12)
                        {
                            iv.PeakFrame = rec.Frame;
                            iv.PeakValue = finding.PeakValue;
                        }
                    }
                    else
                    {
                        open[key] = new OpenInterval(
                            key.Code,
                            SeverityWarning,
                            rec.Frame,
                            rec.Frame + 1,
                            rec.Frame,
                            finding.PeakValue,
                            key.MaterialIndex,
                            finding.MaterialName,
                            key.RigidBodyGroup);
                    }
                }
            }

            if (open.Count > seenKeys.Count)
            {
                toClose.Clear();
                foreach (var (key, iv) in open)
                {
                    if (!seenKeys.Contains(key))
                    {
                        completed.Add(iv);
                        toClose.Add(key);
                    }
                }
                foreach (var key in toClose)
                    open.Remove(key);
            }

            prevNonExemptFrame = rec.Frame;
        }

        FlushOpen();

        return completed
            .OrderBy(iv => iv.Start)
            .ThenBy(iv => iv.Code, StringComparer.Ordinal)
            .ThenBy(iv => iv.MaterialIndex)
            .ThenBy(iv => iv.RigidBodyGroup)
            .Select(iv => new PhysicsAuditInterval(
                iv.Code,
                iv.Severity,
                iv.Start,
                iv.End,
                iv.End - iv.Start,
                iv.PeakFrame,
                Round6(iv.PeakValue),
                iv.MaterialIndex,
                iv.MaterialName,
                iv.RigidBodyGroup))
            .ToArray();
    }

    static bool ShouldCollide(byte groupA, ushort maskA, byte groupB, ushort maskB) =>
        groupA <= 15 && groupB <= 15 &&
        (maskA & (1 << groupB)) != 0 &&
        (maskB & (1 << groupA)) != 0;

    static long ComputeDocumentDurationFrames(Template scene, PmmDocument doc)
    {
        long maxFrame = Math.Max(0L, doc.CurrentFrame);
        void Track(PmmKeyframe? key)
        {
            if (key != null && key.Frame > maxFrame) maxFrame = key.Frame;
        }
        void TrackAll<T>(IReadOnlyList<T>? keys) where T : PmmKeyframe
        {
            if (keys == null) return;
            for (int i = 0; i < keys.Count; i++) Track(keys[i]);
        }

        Track(doc.Camera.InitialKeyframe);
        TrackAll(doc.Camera.Keyframes);
        Track(doc.Light.InitialKeyframe);
        TrackAll(doc.Light.Keyframes);
        Track(doc.SelfShadow.InitialKeyframe);
        TrackAll(doc.SelfShadow.Keyframes);
        Track(doc.Gravity.InitialKeyframe);
        TrackAll(doc.Gravity.Keyframes);

        for (int i = 0; i < doc.Models.Count; i++)
        {
            var m = doc.Models[i];
            if (m.LastFrame > maxFrame) maxFrame = m.LastFrame;
            TrackAll(m.InitialBoneKeyframes);
            TrackAll(m.BoneKeyframes);
            Track(m.InitialModelKeyframe);
            TrackAll(m.ModelKeyframes);

            for (int slot = 0; slot < m.MorphNames.Count; slot++)
            {
                string id = $"m{m.Index}/f{slot}";
                if (scene.IsAmbiguousMorph(id)) continue;
                if (scene.Tracks.TryGetValue(id, out var morphKeys) && morphKeys.Length > 0)
                {
                    int lastMorphFrame = morphKeys[^1].Frame;
                    if (lastMorphFrame > maxFrame) maxFrame = lastMorphFrame;
                }
            }
        }

        return maxFrame;
    }

    static int MaxModelKeyFrame(PmmModel m)
    {
        int maxFrame = m.InitialModelKeyframe.Frame;
        for (int i = 0; i < m.ModelKeyframes.Count; i++)
        {
            if (m.ModelKeyframes[i].Frame > maxFrame)
                maxFrame = m.ModelKeyframes[i].Frame;
        }
        return maxFrame;
    }

    static PmmModel CloneModelWithKeyframes(
        PmmModel m,
        int lastFrame,
        IReadOnlyList<PmmBoneKeyframe> initBones,
        IReadOnlyList<PmmBoneKeyframe> extraBones,
        IReadOnlyList<PmmMorphKeyframe> initMorphs,
        IReadOnlyList<PmmMorphKeyframe> extraMorphs,
        PmmModelKeyframe initModel,
        IReadOnlyList<PmmModelKeyframe> extraModel) => new()
    {
        Offset = m.Offset,
        Index = m.Index,
        Name = m.Name,
        EnglishName = m.EnglishName,
        Path = m.Path,
        FixedTrackCount = m.FixedTrackCount,
        BoneNames = m.BoneNames,
        MorphNames = m.MorphNames,
        ConstraintBoneIndices = m.ConstraintBoneIndices,
        OutsideParentSubjectBoneIndices = m.OutsideParentSubjectBoneIndices,
        DrawOrderIndex = m.DrawOrderIndex,
        Visible = m.Visible,
        SelectedBoneIndex = m.SelectedBoneIndex,
        SelectedMorphIndices = m.SelectedMorphIndices,
        ExpansionStates = m.ExpansionStates,
        VerticalScroll = m.VerticalScroll,
        LastFrame = lastFrame,
        InitialBoneKeyframes = initBones,
        BoneKeyframes = extraBones,
        InitialMorphKeyframes = initMorphs,
        MorphKeyframes = extraMorphs,
        InitialModelKeyframe = initModel,
        ModelKeyframes = extraModel,
        BoneStates = m.BoneStates,
        MorphStates = m.MorphStates,
        ConstraintStates = m.ConstraintStates,
        OutsideParentStates = m.OutsideParentStates,
        BlendEnabled = m.BlendEnabled,
        EdgeWidth = m.EdgeWidth,
        SelfShadowEnabled = m.SelfShadowEnabled,
        TransformOrderIndex = m.TransformOrderIndex
    };

    static PmmDocument PrepareDocumentForPhysics(PmmDocument doc, int pad, int simTargetEnd)
    {
        if (pad == 0)
        {
            bool anyNeedsTailHold = false;
            for (int i = 0; i < doc.Models.Count; i++)
            {
                var m = doc.Models[i];
                if (MaxModelKeyFrame(m) < simTargetEnd || m.LastFrame < simTargetEnd)
                {
                    anyNeedsTailHold = true;
                    break;
                }
            }
            if (!anyNeedsTailHold)
                return doc;

            var extendedModels = new PmmModel[doc.Models.Count];
            for (int i = 0; i < doc.Models.Count; i++)
            {
                var m = doc.Models[i];
                if (MaxModelKeyFrame(m) >= simTargetEnd && m.LastFrame >= simTargetEnd)
                {
                    extendedModels[i] = m;
                    continue;
                }
                var (initModel, extraModel) = ShiftTrackChains(
                    [m.InitialModelKeyframe],
                    m.ModelKeyframes,
                    pad: 0,
                    alwaysInsertHold: false,
                    CloneModelKeyframe,
                    tailHoldFrame: simTargetEnd);
                extendedModels[i] = CloneModelWithKeyframes(
                    m,
                    Math.Max(m.LastFrame, simTargetEnd),
                    m.InitialBoneKeyframes,
                    m.BoneKeyframes,
                    m.InitialMorphKeyframes,
                    m.MorphKeyframes,
                    initModel[0],
                    extraModel);
            }

            return new PmmDocument
            {
                Version = doc.Version,
                AnsiCodePage = doc.AnsiCodePage,
                HeaderBytes = doc.HeaderBytes,
                OutputWidth = doc.OutputWidth,
                OutputHeight = doc.OutputHeight,
                TimelineWidth = doc.TimelineWidth,
                CameraFov = doc.CameraFov,
                PanelStates = doc.PanelStates,
                SelectedModelIndex = doc.SelectedModelIndex,
                Models = extendedModels,
                V1ModelNames = doc.V1ModelNames,
                Camera = doc.Camera,
                Light = doc.Light,
                SelectedAccessoryIndex = doc.SelectedAccessoryIndex,
                AccessoryHorizontalScroll = doc.AccessoryHorizontalScroll,
                AccessoryNames = doc.AccessoryNames,
                Accessories = doc.Accessories,
                CurrentFrame = doc.CurrentFrame,
                Settings = doc.Settings,
                Gravity = doc.Gravity,
                SelfShadow = doc.SelfShadow,
                ParsedLength = doc.ParsedLength,
                BytesConsumed = doc.BytesConsumed,
                UnknownTail = doc.UnknownTail,
                Diagnostics = doc.Diagnostics
            };
        }

        var models = new PmmModel[doc.Models.Count];
        for (int i = 0; i < doc.Models.Count; i++)
        {
            var m = doc.Models[i];
            var (initBones, extraBones) = ShiftTrackChains(
                m.InitialBoneKeyframes,
                m.BoneKeyframes,
                pad,
                alwaysInsertHold: false,
                CloneBoneKeyframe);
            var (initMorphs, extraMorphs) = ShiftTrackChains(
                m.InitialMorphKeyframes,
                m.MorphKeyframes,
                pad,
                alwaysInsertHold: false,
                CloneMorphKeyframe);
            var (initModel, extraModel) = ShiftTrackChains(
                [m.InitialModelKeyframe],
                m.ModelKeyframes,
                pad,
                alwaysInsertHold: true,
                CloneModelKeyframe,
                tailHoldFrame: simTargetEnd);

            models[i] = CloneModelWithKeyframes(
                m,
                Math.Max(checked(m.LastFrame + pad), simTargetEnd),
                initBones,
                extraBones,
                initMorphs,
                extraMorphs,
                initModel[0],
                extraModel);
        }

        var (initCam, extraCam) = ShiftSingleTrack(
            doc.Camera.InitialKeyframe,
            doc.Camera.Keyframes,
            pad,
            CloneCameraKeyframe);
        var camera = new PmmCamera
        {
            Offset = doc.Camera.Offset,
            InitialKeyframe = initCam,
            Keyframes = extraCam,
            LookAt = doc.Camera.LookAt,
            Position = doc.Camera.Position,
            Angle = doc.Camera.Angle,
            Perspective = doc.Camera.Perspective
        };

        var (initLight, extraLight) = ShiftSingleTrack(
            doc.Light.InitialKeyframe,
            doc.Light.Keyframes,
            pad,
            CloneLightKeyframe);
        var light = new PmmLight
        {
            Offset = doc.Light.Offset,
            InitialKeyframe = initLight,
            Keyframes = extraLight,
            Color = doc.Light.Color,
            Direction = doc.Light.Direction
        };

        var (initGravity, extraGravity) = ShiftSingleTrack(
            doc.Gravity.InitialKeyframe,
            doc.Gravity.Keyframes,
            pad,
            CloneGravityKeyframe);
        var gravity = new PmmGravity
        {
            Offset = doc.Gravity.Offset,
            Acceleration = doc.Gravity.Acceleration,
            Noise = doc.Gravity.Noise,
            Direction = doc.Gravity.Direction,
            NoiseEnabled = doc.Gravity.NoiseEnabled,
            InitialKeyframe = initGravity,
            Keyframes = extraGravity
        };

        var (initShadow, extraShadow) = ShiftSingleTrack(
            doc.SelfShadow.InitialKeyframe,
            doc.SelfShadow.Keyframes,
            pad,
            CloneSelfShadowKeyframe);
        var selfShadow = new PmmSelfShadow
        {
            Offset = doc.SelfShadow.Offset,
            Enabled = doc.SelfShadow.Enabled,
            Distance = doc.SelfShadow.Distance,
            InitialKeyframe = initShadow,
            Keyframes = extraShadow
        };

        var accessories = new PmmAccessory[doc.Accessories.Count];
        for (int i = 0; i < doc.Accessories.Count; i++)
        {
            var a = doc.Accessories[i];
            var (initAcc, extraAcc) = ShiftSingleTrack(
                a.InitialKeyframe,
                a.Keyframes,
                pad,
                CloneAccessoryKeyframe);
            accessories[i] = new PmmAccessory
            {
                Offset = a.Offset,
                Index = a.Index,
                Name = a.Name,
                Path = a.Path,
                DrawOrderIndex = a.DrawOrderIndex,
                InitialKeyframe = initAcc,
                Keyframes = extraAcc,
                OpacityAndVisibility = a.OpacityAndVisibility,
                ParentModelIndex = a.ParentModelIndex,
                ParentBoneIndex = a.ParentBoneIndex,
                Translation = a.Translation,
                Scale = a.Scale,
                Rotation = a.Rotation,
                ShadowEnabled = a.ShadowEnabled,
                AddBlendEnabled = a.AddBlendEnabled
            };
        }

        return new PmmDocument
        {
            Version = doc.Version,
            AnsiCodePage = doc.AnsiCodePage,
            HeaderBytes = doc.HeaderBytes,
            OutputWidth = doc.OutputWidth,
            OutputHeight = doc.OutputHeight,
            TimelineWidth = doc.TimelineWidth,
            CameraFov = doc.CameraFov,
            PanelStates = doc.PanelStates,
            SelectedModelIndex = doc.SelectedModelIndex,
            Models = models,
            V1ModelNames = doc.V1ModelNames,
            Camera = camera,
            Light = light,
            SelectedAccessoryIndex = doc.SelectedAccessoryIndex,
            AccessoryHorizontalScroll = doc.AccessoryHorizontalScroll,
            AccessoryNames = doc.AccessoryNames,
            Accessories = accessories,
            CurrentFrame = checked(Math.Max(0, doc.CurrentFrame) + pad),
            Settings = doc.Settings,
            Gravity = gravity,
            SelfShadow = selfShadow,
            ParsedLength = doc.ParsedLength,
            BytesConsumed = doc.BytesConsumed,
            UnknownTail = doc.UnknownTail,
            Diagnostics = doc.Diagnostics
        };
    }

    static (T[] Initial, T[] Additional) ShiftTrackChains<T>(
        IReadOnlyList<T> initial,
        IReadOnlyList<T> additional,
        int pad,
        bool alwaysInsertHold,
        Func<T, int, int, int, int, int, bool, T> clone,
        int? tailHoldFrame = null)
        where T : PmmKeyframe
    {
        int trackCount = initial.Count;
        if (trackCount == 0)
            return (Array.Empty<T>(), Array.Empty<T>());

        int total = trackCount + additional.Count;
        var byId = new Dictionary<int, int>(total);
        for (int i = 0; i < trackCount; i++)
            byId.TryAdd(initial[i].ObjectIndex, i);
        for (int i = 0; i < additional.Count; i++)
            byId.TryAdd(additional[i].ObjectIndex, trackCount + i);

        T KeyAt(int combinedIndex) => combinedIndex < trackCount
            ? initial[combinedIndex]
            : additional[combinedIndex - trackCount];

        var newInitial = new T[trackCount];
        var newAdditional = new List<T>(additional.Count + (alwaysInsertHold ? trackCount : 0) + (tailHoldFrame.HasValue ? trackCount : 0));
        var chain = new List<T>();
        var visited = new HashSet<int>();

        for (int t = 0; t < trackCount; t++)
        {
            chain.Clear();
            visited.Clear();
            int cur = t;
            while (visited.Add(cur))
            {
                T key = KeyAt(cur);
                chain.Add(key);
                if (key.NextIndex == 0) break;
                if (!byId.TryGetValue(key.NextIndex, out int next) || next < trackCount)
                    break;
                cur = next;
            }

            if (pad == 0)
            {
                T unshiftedInit = clone(chain[0], t, t, chain[0].Frame, 0, 0, false);
                newInitial[t] = unshiftedInit;
                T unshiftedPrev = unshiftedInit;
                for (int i = 1; i < chain.Count; i++)
                {
                    T src = chain[i];
                    int idx = trackCount + newAdditional.Count;
                    T copy = clone(src, idx, idx, src.Frame, unshiftedPrev.ObjectIndex, 0, false);
                    unshiftedPrev.NextIndex = idx;
                    newAdditional.Add(copy);
                    unshiftedPrev = copy;
                }
                if (tailHoldFrame is int unshiftedEnd && unshiftedPrev.Frame < unshiftedEnd)
                {
                    int tailIdx = trackCount + newAdditional.Count;
                    T tailCopy = clone(unshiftedPrev, tailIdx, tailIdx, unshiftedEnd, unshiftedPrev.ObjectIndex, 0, false);
                    unshiftedPrev.NextIndex = tailIdx;
                    newAdditional.Add(tailCopy);
                }
                continue;
            }

            T effective0 = chain[0];
            bool hasAdditionalAtFrame0 = false;
            for (int i = 1; i < chain.Count; i++)
            {
                if (chain[i].Frame == 0)
                {
                    effective0 = chain[i];
                    hasAdditionalAtFrame0 = true;
                }
            }

            T initCopy = clone(effective0, t, t, 0, 0, 0, false);
            newInitial[t] = initCopy;
            T prev = initCopy;

            bool needHold = !hasAdditionalAtFrame0 && (alwaysInsertHold || chain.Count > 1);
            if (needHold)
            {
                int holdIdx = trackCount + newAdditional.Count;
                int holdFrame = checked(chain[0].Frame + pad);
                T holdCopy = clone(effective0, holdIdx, holdIdx, holdFrame, prev.ObjectIndex, 0, true);
                prev.NextIndex = holdIdx;
                newAdditional.Add(holdCopy);
                prev = holdCopy;
            }

            for (int i = 1; i < chain.Count; i++)
            {
                T src = chain[i];
                int idx = trackCount + newAdditional.Count;
                int shiftedFrame = checked(src.Frame + pad);
                T copy = clone(src, idx, idx, shiftedFrame, prev.ObjectIndex, 0, src.Frame == 0);
                prev.NextIndex = idx;
                newAdditional.Add(copy);
                prev = copy;
            }

            if (tailHoldFrame is int targetEnd && prev.Frame < targetEnd)
            {
                int tailIdx = trackCount + newAdditional.Count;
                T tailCopy = clone(prev, tailIdx, tailIdx, targetEnd, prev.ObjectIndex, 0, false);
                prev.NextIndex = tailIdx;
                newAdditional.Add(tailCopy);
            }
        }

        return (newInitial, newAdditional.ToArray());
    }

    static (T Initial, T[] Additional) ShiftSingleTrack<T>(
        T initial,
        IReadOnlyList<T> additional,
        int pad,
        Func<T, int, int, int, int, int, bool, T> clone)
        where T : PmmKeyframe
    {
        T effective0 = initial;
        bool hasAdditionalAtFrame0 = false;
        for (int i = 0; i < additional.Count; i++)
        {
            if (additional[i].Frame == 0)
            {
                effective0 = additional[i];
                hasAdditionalAtFrame0 = true;
            }
        }

        T initCopy = clone(effective0, 0, 0, 0, 0, 0, false);
        if (additional.Count == 0)
            return (initCopy, Array.Empty<T>());

        var ordered = additional
            .Select((k, idx) => (Key: k, Order: idx))
            .OrderBy(p => p.Key.Frame)
            .ThenBy(p => p.Order)
            .ToArray();

        var newAdditional = new List<T>(ordered.Length + (hasAdditionalAtFrame0 ? 0 : 1));
        T prev = initCopy;
        if (!hasAdditionalAtFrame0)
        {
            int holdIdx = 1 + newAdditional.Count;
            int holdFrame = checked(initial.Frame + pad);
            T holdCopy = clone(effective0, holdIdx, holdIdx, holdFrame, prev.ObjectIndex, 0, true);
            prev.NextIndex = holdIdx;
            newAdditional.Add(holdCopy);
            prev = holdCopy;
        }

        for (int i = 0; i < ordered.Length; i++)
        {
            T src = ordered[i].Key;
            int idx = 1 + newAdditional.Count;
            int shiftedFrame = checked(src.Frame + pad);
            T copy = clone(src, idx, idx, shiftedFrame, prev.ObjectIndex, 0, src.Frame == 0);
            prev.NextIndex = idx;
            newAdditional.Add(copy);
            prev = copy;
        }

        return (initCopy, newAdditional.ToArray());
    }

    static PmmBoneKeyframe CloneBoneKeyframe(PmmBoneKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool linearHold) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        Interpolation = linearHold || src.Interpolation.Count != 16 ? LinearBoneInterpolation : src.Interpolation,
        Translation = src.Translation,
        Rotation = src.Rotation,
        PhysicsDisabled = src.PhysicsDisabled
    };

    static PmmMorphKeyframe CloneMorphKeyframe(PmmMorphKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool _) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        Weight = src.Weight
    };

    static PmmModelKeyframe CloneModelKeyframe(PmmModelKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool _) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        Visible = src.Visible,
        ConstraintEnabled = src.ConstraintEnabled,
        OutsideParents = src.OutsideParents
    };

    static PmmCameraKeyframe CloneCameraKeyframe(PmmCameraKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool linearHold) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        Distance = src.Distance,
        LookAt = src.LookAt,
        Angle = src.Angle,
        ParentModelIndex = src.ParentModelIndex,
        ParentBoneIndex = src.ParentBoneIndex,
        Interpolation = linearHold || src.Interpolation.Count != 24 ? LinearCameraInterpolation : src.Interpolation,
        Perspective = src.Perspective,
        Fov = src.Fov
    };

    static PmmLightKeyframe CloneLightKeyframe(PmmLightKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool _) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        Color = src.Color,
        Direction = src.Direction
    };

    static PmmGravityKeyframe CloneGravityKeyframe(PmmGravityKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool _) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        NoiseEnabled = src.NoiseEnabled,
        Noise = src.Noise,
        Acceleration = src.Acceleration,
        Direction = src.Direction
    };

    static PmmSelfShadowKeyframe CloneSelfShadowKeyframe(PmmSelfShadowKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool _) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        Mode = src.Mode,
        Distance = src.Distance
    };

    static PmmAccessoryKeyframe CloneAccessoryKeyframe(PmmAccessoryKeyframe src, int recIdx, int objIdx, int frame, int prevIdx, int nextIdx, bool _) => new()
    {
        Offset = src.Offset,
        RecordIndex = recIdx,
        ObjectIndex = objIdx,
        Frame = frame,
        PreviousIndex = prevIdx,
        NextIndex = nextIdx,
        Selected = src.Selected,
        OpacityAndVisibility = src.OpacityAndVisibility,
        ParentModelIndex = src.ParentModelIndex,
        ParentBoneIndex = src.ParentBoneIndex,
        Translation = src.Translation,
        Rotation = src.Rotation,
        Scale = src.Scale,
        ShadowEnabled = src.ShadowEnabled
    };

    static void AddExemptAround(HashSet<int> exempt, int centerFrame, int start, int end)
    {
        for (int d = -1; d <= 1; d++)
        {
            long f = (long)centerFrame + d;
            if (f >= start && f < end)
                exempt.Add((int)f);
        }
    }

    static bool IsFiniteVector(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    static double Round6(double value) => double.IsFinite(value) ? Math.Round(value, 6, MidpointRounding.AwayFromZero) : value;
}
