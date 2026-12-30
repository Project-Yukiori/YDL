using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static ModelProfile;
using static Template;
using static Workspace;

record StartupPopCheck(
    double PositionBudget,
    double AngleBudget,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? VelocityBudget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SpinBudget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? WeightBudget = null,
    bool IntentionalJump = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

record BlinkCandidate(string Track, int Start, int End);

record ShotAuditRequest(
    bool IncludeStateSummary = true,
    bool IncludePhysicsSummary = true,
    bool IncludePlaybackAudit = true,
    bool IncludeHoldDiagnostics = true,
    bool AllowKinematicWithoutPhysics = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StartupPopCheck? StartupPop = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StartupPopCheck? LoopSeam = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BlinkCandidate[]? BlinkCandidates = null);

internal sealed class HoldDiagnosticTrace(Plant plant)
{
    Vector3 initialPos, previousPos;
    Quaternion initialRot;
    int? firstDrift;
    double peakDrift, peakRotDrift, path;
    int peakDriftFrame = plant.Start;
    int driftFrameCount;

    public void Add(int f, Matrix4x4 world)
    {
        Require(Matrix4x4.Decompose(world, out _, out var q, out _), "invalid shot transform");
        var rot = Quaternion.Normalize(q);
        var pos = world.Translation;
        if (f == plant.Start)
        {
            initialPos = previousPos = pos;
            initialRot = rot;
        }
        double drift = Vector3.Distance(initialPos, pos);
        double rotDrift = ShotAudit.RotationAngleDeg(initialRot, rot);
        if (drift > plant.Tolerance)
        {
            firstDrift ??= f;
            driftFrameCount++;
        }
        if (drift > peakDrift)
        {
            peakDrift = drift;
            peakDriftFrame = f;
        }
        if (rotDrift > peakRotDrift) peakRotDrift = rotDrift;
        path += Vector3.Distance(previousPos, pos);
        previousPos = pos;
    }

    public object Result(Template scene)
    {
        var keys = scene.Tracks[plant.Track].Cast<PmmBoneKeyframe>().ToArray();
        bool hasEndGuardKey = keys.Any(k => k.Frame == plant.End - 1);
        if (firstDrift is not int df)
        {
            return new
            {
                track = plant.Track,
                holdStart = plant.Start,
                holdEnd = plant.End,
                tolerance = plant.Tolerance,
                earlyDrift = false,
                firstDriftFrame = (int?)null,
                peakDrift,
                peakDriftFrame,
                peakRotationDriftDeg = peakRotDrift,
                cumulativePath = path,
                driftFrameCount,
                hasEndGuardKey,
                lastKeyBeforeDrift = (int?)null,
                nextKeyAfterDrift = (int?)null,
                nonLinearBezier = false,
                cause = "none"
            };
        }

        int prevIdx = Array.FindLastIndex(keys, k => k.Frame < df);
        int nextIdx = Array.FindIndex(keys, k => k.Frame >= df);
        var kPrev = prevIdx >= 0 ? keys[prevIdx] : null;
        var kNext = nextIdx >= 0 ? keys[nextIdx] : null;
        int startIdx = Array.FindLastIndex(keys, k => k.Frame <= plant.Start);
        int rangeStart = Math.Max(0, startIdx);
        int rangeEnd = nextIdx >= 0 ? nextIdx : keys.Length - 1;
        var baseKey = keys[rangeStart];
        bool localConstant = true;
        for (int i = rangeStart + 1; i <= rangeEnd; i++)
        {
            if (keys[i].Translation != baseKey.Translation ||
                !ShotAudit.SameQuaternion(keys[i].Rotation, baseKey.Rotation))
            {
                localConstant = false;
                break;
            }
        }
        bool nonLinearBezier = kNext != null && ShotAudit.IsNonLinearBezier(kNext);
        string cause = localConstant
            ? "ancestor-or-constraint-motion"
            : (kNext != null && kPrev != null && kNext.Frame >= plant.End && kPrev.Frame < plant.End - 1)
                ? "missing-pre-hold-key"
                : nonLinearBezier
                    ? "bezier-curve-drift"
                    : "interior-key-change";
        return new
        {
            track = plant.Track,
            holdStart = plant.Start,
            holdEnd = plant.End,
            tolerance = plant.Tolerance,
            earlyDrift = true,
            firstDriftFrame = (int?)df,
            peakDrift,
            peakDriftFrame,
            peakRotationDriftDeg = peakRotDrift,
            cumulativePath = path,
            driftFrameCount,
            hasEndGuardKey,
            lastKeyBeforeDrift = kPrev?.Frame,
            nextKeyAfterDrift = kNext?.Frame,
            nonLinearBezier,
            cause
        };
    }
}

static class ShotAudit
{
    internal const string KinematicPhysicsWarning =
        "PMM physics simulation mode is enabled; read-only snapshot evaluated in kinematic-only mode without rigid-body simulation.";

    internal sealed record PhysicsInfo(
        bool HasPhysicsElements,
        int RecommendedPrerollFrames,
        string[] AffectedActors,
        object Summary);

    internal static void Validate(Shot q)
    {
        if (q.Audit is not { } audit) return;
        ValidatePopCheck(audit.StartupPop);
        ValidatePopCheck(audit.LoopSeam);
        if (audit.BlinkCandidates is { } candidates)
        {
            int tail = q.End - 1;
            var blinkTracks = q.Cast
                .Where(c => c.BlinkTrack != null)
                .Select(c => c.BlinkTrack!)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var c in candidates)
            {
                Require(c != null && !string.IsNullOrWhiteSpace(c.Track), "invalid blink candidate");
                Require(blinkTracks.Contains(c!.Track), "undeclared blink");
                Require(c.Start >= q.Start && c.End > c.Start && c.End <= tail, "invalid blink candidate");
            }
        }
    }

    static void ValidatePopCheck(StartupPopCheck? check)
    {
        if (check == null) return;
        double[] budgets =
        [
            check.PositionBudget,
            check.AngleBudget,
            check.VelocityBudget ?? 0,
            check.SpinBudget ?? 0,
            check.WeightBudget ?? 0
        ];
        Require(budgets.All(v => double.IsFinite(v) && v >= 0), "invalid budgets");
        Require(!check.IntentionalJump || !string.IsNullOrWhiteSpace(check.Reason), "declare seam intent");
    }

    internal static double RotationAngleDeg(Quaternion a, Quaternion b)
    {
        if (a == b || a == -b) return 0.0;
        var q = Quaternion.Normalize(b * Quaternion.Inverse(a));
        if (q.W < 0) q = -q;
        double sinHalf = new Vector3(q.X, q.Y, q.Z).Length();
        return sinHalf == 0 ? 0.0 : (360.0 / Math.PI) * Math.Atan2(sinHalf, q.W);
    }

    internal static bool SameQuaternion(Quaternion a, Quaternion b)
    {
        if (a == b || a == -b) return true;
        var na = Quaternion.Normalize(a);
        var nb = Quaternion.Normalize(b);
        return MathF.Abs(Quaternion.Dot(na, nb)) >= 1f - 1e-6f;
    }

    internal static bool IsNonLinearBezier(PmmBoneKeyframe key)
    {
        var c = key.Interpolation;
        if (c.Count < 16) return false;
        for (int ch = 0; ch < 4; ch++)
            if (c[4 * ch] != c[4 * ch + 1] || c[4 * ch + 2] != c[4 * ch + 3])
                return true;
        return false;
    }

    static bool ExactEqual(object a, object b) => Encode(a).SequenceEqual(Encode(b));

    static bool ExactWorldEqual(WorldPose a, WorldPose b) =>
        a.Position.SequenceEqual(b.Position) && a.Rotation.SequenceEqual(b.Rotation);

    static (double PositionDiff, double RotationDiffDeg) WorldDiff(WorldPose a, WorldPose b)
    {
        double pos = Vector3.Distance(new Vector3(a.Position), new Vector3(b.Position));
        var qa = new Quaternion(a.Rotation[0], a.Rotation[1], a.Rotation[2], a.Rotation[3]);
        var qb = new Quaternion(b.Rotation[0], b.Rotation[1], b.Rotation[2], b.Rotation[3]);
        double rot = RotationAngleDeg(qa, qb);
        return (pos, rot);
    }

    internal static PhysicsInfo InspectPhysics(Template scene, Shot q, bool kinematicFallback)
    {
        var doc = scene.Doc;
        byte simMode = doc.Settings.PhysicsSimulationMode;
        bool pmmPhysicsEnabled = simMode != 0;
        int totalRigidBodies = 0;
        int totalDynamicRigidBodies = 0;
        int totalJoints = 0;
        int totalSoftBodies = 0;
        int totalDeformAfterPhysicsBones = 0;
        int totalPhysicsDisabledKeys = 0;
        var actors = new List<object>();
        var affected = new List<string>();

        foreach (var role in q.Cast.OrderBy(c => c.Actor))
        {
            var pmx = scene.Models[role.Actor].Model;
            var pmm = doc.Models.Single(m => m.Index == role.Actor);
            int rigidBodyCount = pmx.RigidBodies.Count;
            int staticRigidBodyCount = pmx.RigidBodies.Count(rb => rb.Operation == PmxRigidBodyOperation.Static);
            int dynamicRigidBodyCount = pmx.RigidBodies.Count(rb =>
                rb.Operation is PmxRigidBodyOperation.Dynamic or PmxRigidBodyOperation.DynamicAndBoneMerge);
            int jointCount = pmx.Joints.Count;
            int softBodyCount = pmx.SoftBodies.Count;
            int deformAfterPhysicsBoneCount = pmx.Bones.Count(b => (b.Flags & PmxBoneFlags.DeformAfterPhysics) != 0);
            int physicsDrivenBoneCount = pmx.RigidBodies
                .Where(rb => rb.Operation is PmxRigidBodyOperation.Dynamic or PmxRigidBodyOperation.DynamicAndBoneMerge &&
                             rb.BoneIndex >= 0 && rb.BoneIndex < pmx.Bones.Count)
                .Select(rb => rb.BoneIndex)
                .Distinct()
                .Count();
            int physicsDisabledKeyCount = pmm.InitialBoneKeyframes.Count(k => k.PhysicsDisabled) +
                                          pmm.BoneKeyframes.Count(k => k.PhysicsDisabled);
            bool hasPhysics = rigidBodyCount > 0 || jointCount > 0 || softBodyCount > 0 ||
                              deformAfterPhysicsBoneCount > 0 || physicsDisabledKeyCount > 0;
            if (hasPhysics) affected.Add(role.Id);

            totalRigidBodies += rigidBodyCount;
            totalDynamicRigidBodies += dynamicRigidBodyCount;
            totalJoints += jointCount;
            totalSoftBodies += softBodyCount;
            totalDeformAfterPhysicsBones += deformAfterPhysicsBoneCount;
            totalPhysicsDisabledKeys += physicsDisabledKeyCount;

            actors.Add(new
            {
                id = role.Id,
                actor = role.Actor,
                rigidBodyCount,
                staticRigidBodyCount,
                dynamicRigidBodyCount,
                jointCount,
                softBodyCount,
                deformAfterPhysicsBoneCount,
                physicsDrivenBoneCount,
                physicsDisabledKeyCount,
                hasPhysics
            });
        }

        bool hasPhysicsElements = pmmPhysicsEnabled || totalRigidBodies > 0 || totalJoints > 0 ||
                                  totalSoftBodies > 0 || totalDeformAfterPhysicsBones > 0 ||
                                  totalPhysicsDisabledKeys > 0;
        if (hasPhysicsElements && affected.Count == 0)
            affected.AddRange(q.Cast.OrderBy(c => c.Actor).Select(c => c.Id));

        int recommendedPrerollFrames = !hasPhysicsElements
            ? 0
            : (totalDynamicRigidBodies >= 64 || totalJoints >= 64 || totalSoftBodies > 0)
                ? 90
                : (totalDynamicRigidBodies > 0 || totalJoints > 0 || totalRigidBodies > 0)
                    ? 60
                    : 30;
        int requestedPrerollFrames = q.Start - q.PrerollStart;
        var unknown = new List<string>
        {
            "rigid-body, hair, skirt, cloth, and soft-body physics state cannot be restored from a static snapshot without preroll simulation",
            "rigid-body linear/angular velocities, solver contacts, and Bullet constraint impulses are unsimulated"
        };
        if (pmmPhysicsEnabled)
            unknown.Add("PMM PhysicsSimulationMode is enabled in project settings; read-only kinematic snapshot did not execute rigid-body physics");

        var summary = new
        {
            referenceOnly = true,
            recoverableCheckpoint = false,
            physicsSimulated = false,
            pmmPhysicsSimulationMode = simMode,
            pmmPhysicsEnabled,
            kinematicFallbackWithoutPhysics = kinematicFallback,
            physicsGroundEnabled = doc.Settings.PhysicsGroundEnabled,
            gravity = new
            {
                acceleration = doc.Gravity.Acceleration,
                noise = doc.Gravity.Noise,
                direction = V(doc.Gravity.Direction),
                noiseEnabled = doc.Gravity.NoiseEnabled,
                keyframeCount = doc.Gravity.Keyframes.Count + 1
            },
            totalRigidBodies,
            totalDynamicRigidBodies,
            totalJoints,
            totalSoftBodies,
            totalDeformAfterPhysicsBones,
            totalPhysicsDisabledKeys,
            hasPhysicsElements,
            recommendedPrerollFrames,
            recommendedPrerollRange = new
            {
                start = Math.Max(0, q.Start - recommendedPrerollFrames),
                end = q.Start,
                requestedPrerollFrames,
                sufficientForRequestedPreroll = recommendedPrerollFrames == 0 || requestedPrerollFrames >= recommendedPrerollFrames,
                truncatedAtFrameZero = recommendedPrerollFrames > 0 && q.Start < recommendedPrerollFrames
            },
            actors,
            unknown
        };
        return new(hasPhysicsElements, recommendedPrerollFrames, affected.ToArray(), summary);
    }

    internal static object BuildPhysicsSummary(Template scene, Shot q, bool kinematicFallback) =>
        InspectPhysics(scene, q, kinematicFallback).Summary;

    internal static object BuildDeterministicState(
        Template scene,
        Scope scope,
        Shot q,
        ShotFrame head,
        ShotState.FrameExtras headExtras,
        ShotFrame end,
        ShotState.FrameExtras tailExtras,
        Dictionary<string, JointStep>? entryStep,
        Dictionary<string, JointStep>? exitStep,
        PlantResult[] holds)
    {
        var doc = scene.Doc;
        var actors = new List<object>();
        foreach (var role in q.Cast.OrderBy(c => c.Actor))
        {
            var m = doc.Models.Single(model => model.Index == role.Actor);
            string actorPrefix = $"m{role.Actor}/";
            string bonePrefix = $"m{role.Actor}/b";
            string morphPrefix = $"m{role.Actor}/f";
            string defaultRoot = $"m{role.Actor}/b0";
            string? rootTrack = role.Center ?? (head.World.ContainsKey(defaultRoot) ? defaultRoot : null);

            object? peakTailLinearVelocity = null;
            object? peakTailAngularVelocity = null;
            if (exitStep != null)
            {
                string? bestLinTrack = null;
                double bestLinSpeed = -1;
                string? bestAngTrack = null;
                double bestAngDeg = -1;
                foreach (var track in exitStep.Keys
                    .Where(k => k.StartsWith(bonePrefix, StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal))
                {
                    var step = exitStep[track];
                    double speed = new Vector3(step.Velocity).Length();
                    double deg = new Vector3(step.Spin).Length();
                    if (speed > bestLinSpeed) { bestLinSpeed = speed; bestLinTrack = track; }
                    if (deg > bestAngDeg) { bestAngDeg = deg; bestAngTrack = track; }
                }
                if (bestLinTrack != null)
                    peakTailLinearVelocity = new { track = bestLinTrack, speed = bestLinSpeed };
                if (bestAngTrack != null)
                    peakTailAngularVelocity = new { track = bestAngTrack, degreesPerFrame = bestAngDeg };
            }

            var morphs = end.Expressions.Keys
                .Where(k => k.StartsWith(morphPrefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .Select(track =>
                {
                    var hv = head.Expressions[track];
                    var tv = end.Expressions[track];
                    int prev = tv.Previous;
                    int? next = tv.Next;
                    int nearest = next == null
                        ? prev
                        : (end.Frame - prev <= next.Value - end.Frame ? prev : next.Value);
                    return new
                    {
                        track,
                        headWeight = hv.Weight,
                        tailWeight = tv.Weight,
                        nearestKey = nearest,
                        previousKey = prev,
                        nextKey = next,
                        holdStart = tv.HoldFrom,
                        holdEnd = tv.HoldThrough
                    };
                })
                .ToArray();

            object[] ActiveOpMounts(PmmModelKeyframe state)
            {
                int count = Math.Min(m.OutsideParentSubjectBoneIndices.Count, state.OutsideParents.Count);
                var list = new List<object>();
                for (int i = 0; i < count; i++)
                {
                    var p = state.OutsideParents[i];
                    if (p.ModelIndex < 0) continue;
                    int subjectBoneIndex = m.OutsideParentSubjectBoneIndices[i];
                    list.Add(new
                    {
                        slot = i,
                        subjectBoneIndex,
                        subjectTrack = subjectBoneIndex >= 0 ? $"m{role.Actor}/b{subjectBoneIndex}" : null,
                        parentModelIndex = p.ModelIndex,
                        parentBoneIndex = p.BoneIndex,
                        parentTrack = $"m{p.ModelIndex}/b{p.BoneIndex}"
                    });
                }
                return list.ToArray();
            }

            var headOpActive = ActiveOpMounts(headExtras.ModelStates[role.Actor]);
            var tailOpActive = ActiveOpMounts(tailExtras.ModelStates[role.Actor]);

            var attachedAccessories = doc.Accessories
                .OrderBy(a => a.Index)
                .Select(a => (Accessory: a, Head: headExtras.Accessories[a.Index], Tail: tailExtras.Accessories[a.Index]))
                .Where(x => x.Head.ParentModelIndex == role.Actor || x.Tail.ParentModelIndex == role.Actor)
                .Select(x =>
                {
                    bool headAttached = x.Head.ParentModelIndex == role.Actor;
                    bool tailAttached = x.Tail.ParentModelIndex == role.Actor;
                    string accId = $"a{x.Accessory.Index}";
                    return new
                    {
                        accessoryId = accId,
                        headAttached,
                        tailAttached,
                        headParentBoneIndex = headAttached ? (int?)x.Head.ParentBoneIndex : null,
                        tailParentBoneIndex = tailAttached ? (int?)x.Tail.ParentBoneIndex : null,
                        tailWorldPose = end.World[accId],
                        visibleAtTail = x.Tail.Visible
                    };
                })
                .ToArray();

            actors.Add(new
            {
                id = role.Id,
                actor = role.Actor,
                modelSha256 = role.ModelSha256,
                boneCount = m.BoneNames.Count,
                rootTrack,
                headWorldPose = rootTrack == null ? null : head.World[rootTrack],
                tailWorldPose = rootTrack == null ? null : end.World[rootTrack],
                headLinearVelocity = rootTrack == null || entryStep == null ? null : entryStep[rootTrack].Velocity,
                headAngularVelocity = rootTrack == null || entryStep == null ? null : entryStep[rootTrack].Spin,
                tailLinearVelocity = rootTrack == null || exitStep == null ? null : exitStep[rootTrack].Velocity,
                tailAngularVelocity = rootTrack == null || exitStep == null ? null : exitStep[rootTrack].Spin,
                peakTailLinearVelocity,
                peakTailAngularVelocity,
                centerOfMassProxy = new
                {
                    kind = "bone-point-proxy",
                    isTrueMassCenter = false,
                    status = role.Center == null ? "unknown" : "measured",
                    track = role.Center,
                    headPosition = role.Center == null ? null : head.World[role.Center].Position,
                    tailPosition = role.Center == null ? null : end.World[role.Center].Position,
                    tailVelocity = role.Center == null || exitStep == null ? null : exitStep[role.Center].Velocity,
                    note = "authored bone-point proxy; not physical center of mass"
                },
                supportFeet = new
                {
                    activeAtHead = q.Plants
                        .Where(p => p.Track.StartsWith(actorPrefix, StringComparison.Ordinal) && p.Start <= head.Frame && head.Frame < p.End)
                        .Select(p => p.Track)
                        .ToArray(),
                    activeAtTail = q.Plants
                        .Where(p => p.Track.StartsWith(actorPrefix, StringComparison.Ordinal) && p.Start <= end.Frame && end.Frame < p.End)
                        .Select(p => p.Track)
                        .ToArray(),
                    declaredPlants = holds
                        .Where(h => h.Request.Track.StartsWith(actorPrefix, StringComparison.Ordinal))
                        .ToArray(),
                    contactStatus = role.Contacts is { Length: > 0 } ? "measured" : "unknown",
                    headContacts = headExtras.Contacts[role.Actor],
                    tailContacts = tailExtras.Contacts[role.Actor]
                },
                gaze = new
                {
                    track = role.Gaze,
                    status = role.Gaze == null ? "unknown" : "measured",
                    headDirection = headExtras.Gaze[role.Actor],
                    tailDirection = tailExtras.Gaze[role.Actor]
                },
                morphs,
                opMounts = new
                {
                    modelOutsideParents = new
                    {
                        subjectBoneIndices = m.OutsideParentSubjectBoneIndices,
                        headActive = headOpActive,
                        tailActive = tailOpActive,
                        hasActiveMount = headOpActive.Length > 0 || tailOpActive.Length > 0
                    },
                    attachedAccessories
                }
            });
        }

        var cuts = (scope.Cuts ?? []).Distinct().Order().ToArray();
        var cutSet = cuts.ToHashSet();
        var camKeys = scene.Tracks["camera"];
        var cameraCutKeyFrames = new List<int>();
        for (int i = 0; i + 1 < camKeys.Length; i++)
        {
            int f = camKeys[i].Frame;
            if (camKeys[i + 1].Frame == f + 1 && f >= head.Frame && f + 1 <= end.Frame)
                cameraCutKeyFrames.Add(f);
        }

        int? movingTrackCountAtTail = exitStep == null
            ? null
            : exitStep.Values.Count(s => new Vector3(s.Velocity).LengthSquared() > 0 || new Vector3(s.Spin).LengthSquared() > 0);

        return new
        {
            headFrame = head.Frame,
            tailFrame = end.Frame,
            fps = 30,
            units = "PMX units/frame, degrees/frame, quaternion xyzw",
            actors,
            camera = new
            {
                headPose = head.World["camera"],
                tailPose = end.World["camera"],
                headVelocity = entryStep == null ? null : entryStep["camera"].Velocity,
                headAngularVelocity = entryStep == null ? null : entryStep["camera"].Spin,
                tailVelocity = exitStep == null ? null : exitStep["camera"].Velocity,
                tailAngularVelocity = exitStep == null ? null : exitStep["camera"].Spin,
                headLens = head.Camera,
                tailLens = end.Camera,
                headBinding = head.Bindings["camera"],
                tailBinding = end.Bindings["camera"],
                hardCutBoundaries = new
                {
                    headIsHardCut = cutSet.Contains(head.Frame - 1),
                    tailIsHardCut = cutSet.Contains(end.Frame),
                    cutsInShot = cuts.Where(f => f >= head.Frame && f <= end.Frame).ToArray(),
                    adjacentCuts = cuts.Where(f => f == head.Frame - 1 || f == end.Frame).ToArray(),
                    cameraCutKeyFrames
                }
            },
            unfinishedMotionIntent = new
            {
                pending = q.Pending,
                activeLocks = scope.Locks,
                hasBoundaryMotion = movingTrackCountAtTail == null ? (bool?)null : movingTrackCountAtTail.Value > 0,
                movingTrackCountAtTail
            }
        };
    }

    internal static object BuildStartupPop(
        Shot q,
        StartupPopCheck cfg,
        ShotFrame head,
        ShotFrame? nextFrame,
        Dictionary<string, JointStep>? entryStep,
        Dictionary<string, JointStep>? secondStep)
    {
        int tail = q.End - 1;
        bool incomplete = tail == q.Start;
        bool hasAccel = secondStep != null;
        if (incomplete)
        {
            return new
            {
                fromFrame = q.Start,
                toFrame = q.Start,
                isFrameZeroToOne = q.Start == 0,
                hasAccelerationReference = false,
                budgets = new
                {
                    position = cfg.PositionBudget,
                    angle = cfg.AngleBudget,
                    velocity = cfg.VelocityBudget,
                    spin = cfg.SpinBudget,
                    weight = cfg.WeightBudget
                },
                intentionalJump = cfg.IntentionalJump,
                reason = cfg.Reason,
                detected = false,
                incomplete = true,
                result = cfg.IntentionalJump ? "intentional jump" : "unknown",
                violations = Array.Empty<string>(),
                peakPositionJump = (double?)null,
                peakPositionTrack = (string?)null,
                peakAngleJump = (double?)null,
                peakAngleTrack = (string?)null,
                peakVelocityJump = (double?)null,
                peakVelocityTrack = (string?)null,
                peakSpinJump = (double?)null,
                peakSpinTrack = (string?)null,
                peakWeightJump = (double?)null,
                peakWeightTrack = (string?)null,
                offendingTracks = Array.Empty<object>(),
                offendingMorphs = Array.Empty<object>(),
                bindingChanges = Array.Empty<string>(),
                cameraLensChanged = false
            };
        }

        var violations = new List<string>();
        var offendingTracks = new List<object>();
        var offendingMorphs = new List<object>();
        var bindingChanges = new List<string>();

        double peakPos = 0, peakAng = 0, peakWeight = 0;
        double? peakVel = hasAccel ? 0 : null, peakSpin = hasAccel ? 0 : null;
        string? peakPosTrack = null, peakAngTrack = null, peakVelTrack = null, peakSpinTrack = null, peakWeightTrack = null;

        foreach (var track in entryStep!.Keys.Order(StringComparer.Ordinal))
        {
            var s01 = entryStep[track];
            double positionJump = new Vector3(s01.Velocity).Length();
            double angleJump = new Vector3(s01.Spin).Length();
            double? velocityJump = secondStep == null
                ? null
                : Vector3.Distance(new Vector3(s01.Velocity), new Vector3(secondStep[track].Velocity));
            double? spinJump = secondStep == null
                ? null
                : Vector3.Distance(new Vector3(s01.Spin), new Vector3(secondStep[track].Spin));

            if (positionJump > peakPos) { peakPos = positionJump; peakPosTrack = track; }
            if (angleJump > peakAng) { peakAng = angleJump; peakAngTrack = track; }
            if (velocityJump is double vj && vj > peakVel!.Value) { peakVel = vj; peakVelTrack = track; }
            if (spinJump is double sj && sj > peakSpin!.Value) { peakSpin = sj; peakSpinTrack = track; }

            bool violated = positionJump > cfg.PositionBudget
                || angleJump > cfg.AngleBudget
                || (cfg.VelocityBudget is double vb && velocityJump is double v && v > vb)
                || (cfg.SpinBudget is double sb && spinJump is double s && s > sb);
            if (violated)
            {
                violations.Add(track);
                offendingTracks.Add(new { track, positionJump, angleJump, velocityJump, spinJump });
            }
        }

        foreach (var track in head.Expressions.Keys.Order(StringComparer.Ordinal))
        {
            double weightJump = Math.Abs(nextFrame!.Expressions[track].Weight - head.Expressions[track].Weight);
            if (weightJump > peakWeight) { peakWeight = weightJump; peakWeightTrack = track; }
            if (cfg.WeightBudget is double wb && weightJump > wb)
            {
                violations.Add(track);
                offendingMorphs.Add(new { track, weightJump });
            }
        }

        foreach (var id in head.Bindings.Keys.Order(StringComparer.Ordinal))
        {
            if (!ExactEqual(head.Bindings[id], nextFrame!.Bindings[id]))
            {
                violations.Add("binding:" + id);
                bindingChanges.Add(id);
            }
        }

        bool cameraLensChanged = !ExactEqual(head.Camera, nextFrame!.Camera);
        if (cameraLensChanged) violations.Add("camera lens");

        bool missingAccelBudget = !hasAccel && (cfg.VelocityBudget != null || cfg.SpinBudget != null);
        string result = cfg.IntentionalJump
            ? "intentional jump"
            : violations.Count > 0
                ? "pop"
                : missingAccelBudget
                    ? "unknown"
                    : "clean";

        return new
        {
            fromFrame = q.Start,
            toFrame = q.Start + 1,
            isFrameZeroToOne = q.Start == 0,
            hasAccelerationReference = hasAccel,
            budgets = new
            {
                position = cfg.PositionBudget,
                angle = cfg.AngleBudget,
                velocity = cfg.VelocityBudget,
                spin = cfg.SpinBudget,
                weight = cfg.WeightBudget
            },
            intentionalJump = cfg.IntentionalJump,
            reason = cfg.Reason,
            detected = violations.Count > 0,
            incomplete = missingAccelBudget,
            result,
            violations,
            peakPositionJump = (double?)peakPos,
            peakPositionTrack = peakPosTrack,
            peakAngleJump = (double?)peakAng,
            peakAngleTrack = peakAngTrack,
            peakVelocityJump = peakVel,
            peakVelocityTrack = peakVelTrack,
            peakSpinJump = peakSpin,
            peakSpinTrack = peakSpinTrack,
            peakWeightJump = (double?)peakWeight,
            peakWeightTrack = peakWeightTrack,
            offendingTracks,
            offendingMorphs,
            bindingChanges,
            cameraLensChanged
        };
    }

    internal static object BuildLoopSeam(
        Shot q,
        StartupPopCheck cfg,
        ShotFrame head,
        ShotFrame end,
        Dictionary<string, JointStep>? entryStep,
        Dictionary<string, JointStep>? exitStep)
    {
        var bridge = ShotSnapshot.Steps(end, head);
        var violations = new List<string>();
        var offendingTracks = new List<object>();
        var offendingMorphs = new List<object>();
        var bindingChanges = new List<string>();

        bool hasSteps = exitStep != null && entryStep != null;
        double peakPos = 0, peakAng = 0, peakWeight = 0;
        double? peakVel = hasSteps ? 0 : null, peakSpin = hasSteps ? 0 : null;
        string? peakPosTrack = null, peakAngTrack = null, peakVelTrack = null, peakSpinTrack = null, peakWeightTrack = null;

        foreach (var track in bridge.Keys.Order(StringComparer.Ordinal))
        {
            var step = bridge[track];
            double positionJump = new Vector3(step.Velocity).Length();
            double angleJump = new Vector3(step.Spin).Length();
            double? velocityJump = null;
            double? spinJump = null;
            if (hasSteps)
            {
                var seamVel = new Vector3(step.Velocity);
                var seamSpin = new Vector3(step.Spin);
                velocityJump = Math.Max(
                    Vector3.Distance(seamVel, new Vector3(exitStep![track].Velocity)),
                    Vector3.Distance(seamVel, new Vector3(entryStep![track].Velocity)));
                spinJump = Math.Max(
                    Vector3.Distance(seamSpin, new Vector3(exitStep[track].Spin)),
                    Vector3.Distance(seamSpin, new Vector3(entryStep[track].Spin)));
            }

            if (positionJump > peakPos) { peakPos = positionJump; peakPosTrack = track; }
            if (angleJump > peakAng) { peakAng = angleJump; peakAngTrack = track; }
            if (velocityJump is double vj && vj > peakVel!.Value) { peakVel = vj; peakVelTrack = track; }
            if (spinJump is double sj && sj > peakSpin!.Value) { peakSpin = sj; peakSpinTrack = track; }

            bool violated = positionJump > cfg.PositionBudget
                || angleJump > cfg.AngleBudget
                || (cfg.VelocityBudget is double vb && velocityJump is double v && v > vb)
                || (cfg.SpinBudget is double sb && spinJump is double s && s > sb);
            if (violated)
            {
                violations.Add(track);
                offendingTracks.Add(new { track, positionJump, angleJump, velocityJump, spinJump });
            }
        }

        foreach (var track in end.Expressions.Keys.Order(StringComparer.Ordinal))
        {
            double weightJump = Math.Abs(end.Expressions[track].Weight - head.Expressions[track].Weight);
            if (weightJump > peakWeight) { peakWeight = weightJump; peakWeightTrack = track; }
            if (cfg.WeightBudget is double wb && weightJump > wb)
            {
                violations.Add(track);
                offendingMorphs.Add(new { track, weightJump });
            }
        }

        foreach (var id in end.Bindings.Keys.Order(StringComparer.Ordinal))
        {
            if (!ExactEqual(end.Bindings[id], head.Bindings[id]))
            {
                violations.Add("binding:" + id);
                bindingChanges.Add(id);
            }
        }

        bool cameraLensChanged = !ExactEqual(end.Camera, head.Camera);
        if (cameraLensChanged) violations.Add("camera lens");

        string result = cfg.IntentionalJump
            ? "intentional jump"
            : violations.Count > 0
                ? "discontinuous"
                : exitStep == null
                    ? "unknown"
                    : "clean";

        return new
        {
            fromFrame = end.Frame,
            toFrame = head.Frame,
            budgets = new
            {
                position = cfg.PositionBudget,
                angle = cfg.AngleBudget,
                velocity = cfg.VelocityBudget,
                spin = cfg.SpinBudget,
                weight = cfg.WeightBudget
            },
            intentionalJump = cfg.IntentionalJump,
            reason = cfg.Reason,
            detected = violations.Count > 0,
            incomplete = exitStep == null,
            result,
            violations,
            peakPositionJump = peakPos,
            peakPositionTrack = peakPosTrack,
            peakAngleJump = peakAng,
            peakAngleTrack = peakAngTrack,
            peakVelocityJump = peakVel,
            peakVelocityTrack = peakVelTrack,
            peakSpinJump = peakSpin,
            peakSpinTrack = peakSpinTrack,
            peakWeightJump = peakWeight,
            peakWeightTrack = peakWeightTrack,
            offendingTracks,
            offendingMorphs,
            bindingChanges,
            cameraLensChanged
        };
    }

    internal static object[] BuildHoldAudits(Template scene, HoldDiagnosticTrace[] traces) =>
        traces.Select(t => t.Result(scene)).ToArray();

    sealed record EyeSpanRecord(int Actor, int Start, int End, object Payload);

    internal static object BuildBlinkAudit(Template scene, Shot q)
    {
        int startFrame = q.Start;
        int tail = q.End - 1;
        int frameCount = tail - startFrame + 1;

        var busySpanRecords = new List<EyeSpanRecord>();
        var activeFrames = new Dictionary<(int Actor, string Track), Dictionary<int, (float Weight, string Kind)>>();

        foreach (var role in q.Cast.OrderBy(c => c.Actor))
        {
            var eyeTracks = (role.EyeTracks ?? []).Order(StringComparer.Ordinal).ToArray();
            foreach (var track in eyeTracks)
            {
                var evaluator = MorphTiming.Evaluator(track, scene.Tracks[track]);
                var weights = new float[frameCount];
                for (int i = 0; i < frameCount; i++)
                    weights[i] = evaluator.Evaluate(startFrame + i)[0];

                float EvalAt(int f)
                {
                    if (f < 0) return 0f;
                    if (f >= startFrame && f <= tail) return weights[f - startFrame];
                    return evaluator.Evaluate(f)[0];
                }

                var trackActive = new Dictionary<int, (float Weight, string Kind)>();
                int iRun = 0;
                while (iRun < frameCount)
                {
                    if (weights[iRun] == 0f) { iRun++; continue; }
                    int a = startFrame + iRun;
                    while (iRun < frameCount && weights[iRun] != 0f) iRun++;
                    int b = startFrame + iRun - 1;
                    int spanLen = b - a + 1;

                    var isHold = new bool[spanLen];
                    float peakWeight = 0f;
                    for (int k = 0; k < spanLen; k++)
                    {
                        int f = a + k;
                        float cw = weights[f - startFrame];
                        if (Math.Abs(cw) > Math.Abs(peakWeight)) peakWeight = cw;
                        bool samePrev = (f > a && cw == weights[f - 1 - startFrame]) ||
                                        (f == a && f == startFrame && f > 0 && cw == EvalAt(f - 1));
                        bool sameNext = (f < b && cw == weights[f + 1 - startFrame]) ||
                                        (f == b && f == tail && cw == EvalAt(f + 1));
                        isHold[k] = samePrev || sameNext;
                    }

                    // Identify hold plateaus [hs..he] within [a..b].
                    var plateaus = new List<(int Start, int End, bool AtPeak)>();
                    int pk = 0;
                    while (pk < spanLen)
                    {
                        if (!isHold[pk]) { pk++; continue; }
                        int pStart = a + pk;
                        bool atPeak = false;
                        while (pk < spanLen && isHold[pk])
                        {
                            if (weights[a + pk - startFrame] == peakWeight) atPeak = true;
                            pk++;
                        }
                        int pEnd = a + pk - 1;
                        plateaus.Add((pStart, pEnd, atPeak));
                    }

                    (int Start, int End, bool AtPeak)? chosenHold = null;
                    if (plateaus.Count > 0)
                    {
                        chosenHold = plateaus
                            .OrderByDescending(p => p.AtPeak)
                            .ThenByDescending(p => p.End - p.Start)
                            .ThenBy(p => p.Start)
                            .First();
                    }

                    int? holdStart = chosenHold?.Start;
                    int? holdEnd = chosenHold?.End;
                    var spanKinds = new HashSet<string>(StringComparer.Ordinal);
                    for (int k = 0; k < spanLen; k++)
                    {
                        int f = a + k;
                        float cw = weights[f - startFrame];
                        string fKind;
                        if (isHold[k])
                        {
                            fKind = "hold";
                        }
                        else if (holdStart != null)
                        {
                            if (f < holdStart.Value) fKind = "incoming-transition";
                            else if (f > holdEnd!.Value) fKind = "outgoing-transition";
                            else fKind = cw >= EvalAt(f - 1) ? "incoming-transition" : "outgoing-transition";
                        }
                        else
                        {
                            float prevW = EvalAt(f - 1);
                            float nextW = EvalAt(f + 1);
                            float absPrev = Math.Abs(prevW);
                            float absCurr = Math.Abs(cw);
                            float absNext = Math.Abs(nextW);
                            if (f == 0 && absNext > 0 && absNext < absCurr)
                                fKind = "outgoing-transition";
                            else if (absCurr > absPrev && absCurr > absNext)
                                fKind = "pulse";
                            else if (absCurr > absPrev && absCurr <= absNext)
                                fKind = "incoming-transition";
                            else if (absCurr < absPrev && absCurr >= absNext)
                                fKind = "outgoing-transition";
                            else if (absCurr == absPrev && absCurr > absNext)
                                fKind = "outgoing-transition";
                            else if (absCurr == absNext && absCurr > absPrev)
                                fKind = "incoming-transition";
                            else
                                fKind = "transition";
                        }
                        spanKinds.Add(fKind);
                        trackActive[f] = (cw, fKind);
                    }

                    string spanKind = spanKinds.Contains("hold")
                        ? "hold"
                        : spanKinds.Contains("pulse")
                            ? "pulse"
                            : spanKinds.Contains("incoming-transition") && !spanKinds.Contains("outgoing-transition")
                                ? "incoming-transition"
                                : spanKinds.Contains("outgoing-transition") && !spanKinds.Contains("incoming-transition")
                                    ? "outgoing-transition"
                                    : "transition";

                    int spanStart = a > startFrame ? a - 1 : startFrame;
                    int spanEnd = b < tail ? b + 1 : tail;
                    busySpanRecords.Add(new(role.Actor, spanStart, spanEnd, new
                    {
                        actor = role.Actor,
                        id = role.Id,
                        track,
                        start = spanStart,
                        end = spanEnd,
                        firstActiveFrame = a,
                        lastActiveFrame = b,
                        holdStart,
                        holdEnd,
                        peakWeight,
                        kind = spanKind
                    }));
                }

                activeFrames[(role.Actor, track)] = trackActive;
            }
        }

        string[] kindOrder = ["incoming-transition", "hold", "pulse", "outgoing-transition", "transition"];
        var candidates = q.Audit!.BlinkCandidates!;
        var roleByBlink = q.Cast
            .Where(c => c.BlinkTrack != null)
            .ToDictionary(c => c.BlinkTrack!, c => c, StringComparer.Ordinal);

        var candidatePayloads = new List<object>();
        int conflictCount = 0;

        for (int index = 0; index < candidates.Length; index++)
        {
            var cand = candidates[index];
            var role = roleByBlink[cand.Track];
            var eyeTracks = (role.EyeTracks ?? []).Order(StringComparer.Ordinal).ToArray();
            var conflicts = new List<object>();
            var conflictingTracks = new List<string>();
            var unionOverlap = new SortedSet<int>();

            foreach (var eyeTrack in eyeTracks)
            {
                var frameMap = activeFrames[(role.Actor, eyeTrack)];
                var frames = new List<int>();
                var kindsSet = new HashSet<string>(StringComparer.Ordinal);
                float trackPeak = 0f;
                for (int f = cand.Start; f <= cand.End; f++)
                {
                    if (!frameMap.TryGetValue(f, out var info)) continue;
                    frames.Add(f);
                    unionOverlap.Add(f);
                    kindsSet.Add(info.Kind);
                    if (Math.Abs(info.Weight) > Math.Abs(trackPeak)) trackPeak = info.Weight;
                }
                if (frames.Count > 0)
                {
                    conflictingTracks.Add(eyeTrack);
                    var orderedKinds = kindOrder.Where(kindsSet.Contains).ToArray();
                    conflicts.Add(new
                    {
                        track = eyeTrack,
                        kinds = orderedKinds,
                        overlapFrames = frames.ToArray(),
                        peakWeight = trackPeak
                    });
                }
            }

            var overlappingCandidates = new List<int>();
            for (int otherIdx = 0; otherIdx < candidates.Length; otherIdx++)
            {
                if (otherIdx == index) continue;
                var other = candidates[otherIdx];
                if (roleByBlink[other.Track].Actor != role.Actor) continue;
                if (other.Start < cand.End && other.End > cand.Start)
                    overlappingCandidates.Add(otherIdx);
            }

            bool candidateOverlap = overlappingCandidates.Count > 0;
            bool blinkOverlap = conflicts.Count > 0 || candidateOverlap;
            if (blinkOverlap) conflictCount++;

            int? nearestClearMargin;
            if (blinkOverlap)
            {
                nearestClearMargin = 0;
            }
            else
            {
                var actorSpans = busySpanRecords.Where(s => s.Actor == role.Actor).ToArray();
                if (actorSpans.Length == 0)
                {
                    nearestClearMargin = null;
                }
                else
                {
                    nearestClearMargin = actorSpans
                        .Min(s => Math.Max(0, s.Start >= cand.End ? s.Start - cand.End : cand.Start - s.End));
                }
            }

            candidatePayloads.Add(new
            {
                index,
                actor = role.Actor,
                id = role.Id,
                track = cand.Track,
                start = cand.Start,
                end = cand.End,
                blinkOverlap,
                candidateOverlap,
                overlappingCandidates = overlappingCandidates.ToArray(),
                conflictingTracks = conflictingTracks.ToArray(),
                overlapFrames = unionOverlap.ToArray(),
                conflicts,
                nearestClearMargin
            });
        }

        return new
        {
            hasConflict = conflictCount > 0,
            conflictCount,
            busySpans = busySpanRecords.Select(s => s.Payload).ToArray(),
            candidates = candidatePayloads
        };
    }

    internal static object BuildPlaybackAudit(
        Shot q,
        ShotFrame head,
        ShotFrame headDirect,
        ShotFrame headPreroll,
        ShotFrame tail,
        ShotFrame tailDirect,
        ShotFrame tailPreroll,
        PhysicsInfo physics)
    {
        static (bool AllEqual, object Report) CompareFrame(ShotFrame fromStart, ShotFrame direct, ShotFrame preroll)
        {
            var boneTracks = fromStart.World.Keys
                .Where(k => k.StartsWith("m", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            var modelBindings = fromStart.Bindings.Keys
                .Where(k => k.StartsWith("m", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            bool bonesDirect = modelBindings.All(k => ExactEqual(fromStart.Bindings[k], direct.Bindings[k]));
            bool bonesPreroll = modelBindings.All(k => ExactEqual(fromStart.Bindings[k], preroll.Bindings[k]));
            double boneMaxPos = 0, boneMaxRot = 0;
            foreach (var k in boneTracks)
            {
                var a = fromStart.World[k];
                var d = direct.World[k];
                var p = preroll.World[k];
                if (!ExactWorldEqual(a, d)) bonesDirect = false;
                if (!ExactWorldEqual(a, p)) bonesPreroll = false;
                var dd = WorldDiff(a, d);
                var dp = WorldDiff(a, p);
                boneMaxPos = Math.Max(boneMaxPos, Math.Max(dd.PositionDiff, dp.PositionDiff));
                boneMaxRot = Math.Max(boneMaxRot, Math.Max(dd.RotationDiffDeg, dp.RotationDiffDeg));
            }

            var morphTracks = fromStart.Expressions.Keys.Order(StringComparer.Ordinal).ToArray();
            bool morphsDirect = true, morphsPreroll = true;
            double morphMaxWeight = 0;
            foreach (var k in morphTracks)
            {
                var a = fromStart.Expressions[k];
                var d = direct.Expressions[k];
                var p = preroll.Expressions[k];
                if (a != d) morphsDirect = false;
                if (a != p) morphsPreroll = false;
                morphMaxWeight = Math.Max(morphMaxWeight,
                    Math.Max(Math.Abs(a.Weight - d.Weight), Math.Abs(a.Weight - p.Weight)));
            }

            var accTracks = fromStart.World.Keys
                .Where(k => k.StartsWith("a", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            bool accDirect = true, accPreroll = true;
            double accMaxPos = 0, accMaxRot = 0;
            foreach (var k in accTracks)
            {
                var a = fromStart.World[k];
                var d = direct.World[k];
                var p = preroll.World[k];
                if (!ExactWorldEqual(a, d) || !ExactEqual(fromStart.Bindings[k], direct.Bindings[k])) accDirect = false;
                if (!ExactWorldEqual(a, p) || !ExactEqual(fromStart.Bindings[k], preroll.Bindings[k])) accPreroll = false;
                var dd = WorldDiff(a, d);
                var dp = WorldDiff(a, p);
                accMaxPos = Math.Max(accMaxPos, Math.Max(dd.PositionDiff, dp.PositionDiff));
                accMaxRot = Math.Max(accMaxRot, Math.Max(dd.RotationDiffDeg, dp.RotationDiffDeg));
            }

            bool lensDirect = ExactEqual(fromStart.Camera, direct.Camera);
            bool lensPreroll = ExactEqual(fromStart.Camera, preroll.Camera);
            bool camBindDirect = ExactEqual(fromStart.Bindings["camera"], direct.Bindings["camera"]);
            bool camBindPreroll = ExactEqual(fromStart.Bindings["camera"], preroll.Bindings["camera"]);
            bool camDirect = ExactWorldEqual(fromStart.World["camera"], direct.World["camera"]) && lensDirect && camBindDirect;
            bool camPreroll = ExactWorldEqual(fromStart.World["camera"], preroll.World["camera"]) && lensPreroll && camBindPreroll;
            var camDiffD = WorldDiff(fromStart.World["camera"], direct.World["camera"]);
            var camDiffP = WorldDiff(fromStart.World["camera"], preroll.World["camera"]);
            double camPosDiff = Math.Max(camDiffD.PositionDiff, camDiffP.PositionDiff);
            double camRotDiff = Math.Max(camDiffD.RotationDiffDeg, camDiffP.RotationDiffDeg);

            bool allDeterministicEqual = bonesDirect && bonesPreroll && morphsDirect && morphsPreroll &&
                                         accDirect && accPreroll && camDirect && camPreroll;
            return (allDeterministicEqual, new
            {
                frame = fromStart.Frame,
                allDeterministicEqual,
                bones = new
                {
                    fromStartEqualsDirectSeek = bonesDirect,
                    fromStartEqualsPrerollSeek = bonesPreroll,
                    maxPositionDiff = boneMaxPos,
                    maxRotationDiffDeg = boneMaxRot,
                    trackCount = boneTracks.Length
                },
                morphs = new
                {
                    fromStartEqualsDirectSeek = morphsDirect,
                    fromStartEqualsPrerollSeek = morphsPreroll,
                    maxWeightDiff = morphMaxWeight,
                    trackCount = morphTracks.Length
                },
                accessories = new
                {
                    fromStartEqualsDirectSeek = accDirect,
                    fromStartEqualsPrerollSeek = accPreroll,
                    maxPositionDiff = accMaxPos,
                    maxRotationDiffDeg = accMaxRot,
                    trackCount = accTracks.Length
                },
                camera = new
                {
                    fromStartEqualsDirectSeek = camDirect,
                    fromStartEqualsPrerollSeek = camPreroll,
                    positionDiff = camPosDiff,
                    rotationDiffDeg = camRotDiff,
                    lensEqual = lensDirect && lensPreroll
                }
            });
        }

        var headCmp = CompareFrame(head, headDirect, headPreroll);
        var tailCmp = CompareFrame(tail, tailDirect, tailPreroll);

        object physicsChannels = !physics.HasPhysicsElements
            ? new
            {
                status = "none",
                recoverableCheckpoint = false,
                recommendedPrerollFrames = 0,
                affectedActors = Array.Empty<string>(),
                affectedDomains = Array.Empty<string>(),
                note = "no PMX rigid bodies, joints, DeformAfterPhysics bones, or active PMM physics simulation mode"
            }
            : new
            {
                status = "unknown (unsimulated physics; preroll required)",
                recoverableCheckpoint = false,
                recommendedPrerollFrames = physics.RecommendedPrerollFrames,
                affectedActors = physics.AffectedActors,
                affectedDomains = new[] { "hair", "skirt", "cloth", "rigid-body-props" },
                note = "Deterministic bone/morph/accessory/camera parity verified; physics-driven hair/skirt/prop differences are unknown (unsimulated physics; preroll required)"
            };

        return new
        {
            prerollStart = q.PrerollStart,
            allDeterministicEqual = headCmp.AllEqual && tailCmp.AllEqual,
            head = headCmp.Report,
            tail = tailCmp.Report,
            physicsChannels
        };
    }
}
