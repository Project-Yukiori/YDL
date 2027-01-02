using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

record JointLimit(string Track, int PmxIndex, string Axis, double Min, double Max);
record SolveRequest(string Revision, int Actor, int Start, int End, string Mode, ContactRequest Goal,
    JointLimit[] Joints, int Iterations, double MaxError, double MaxStep, double MaxAcceleration,
    ContactRequest[]? Protect = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    PoseIntentRequest? PoseIntent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? BakeSparse = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool AllowMultiAxisNeighbors = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? AllowAppendFollowers = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? AllowSubordinateIk = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? RampInFrames = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? RampOutFrames = null);
sealed class SolveFailure(string message, object evidence) : Exception(message)
{
    public object Evidence { get; } = evidence;
}
internal sealed record SolveOutcome(Book NextBook, byte[] Bytes, string NextRevision, string Token, object Report, object Summary,
    double PeakError = 0, float[]? SnappedTargetPoint = null);

static class FkSolve
{
    sealed record GroupSpec(string Track, int PmxIndex, JointLimit[] Limits, Vector3[] Axes, int[] JointIndices);

    sealed record SolveReport(
        string Revision,
        string Token,
        string NextRevision,
        SolveRequest Request,
        List<object> Changes,
        List<object> Trials,
        object Audit,
        bool SubstitutedSavedLight,
        string? Warning,
        string PmIn,
        string PmOut,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        object? Bake = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? DegenerateTargetFaces = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string[]? Warnings = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        float[]? SnappedTargetPoint = null);

    internal sealed record RigAnalysis(
        HashSet<int> Affected,
        HashSet<int> Descendants,
        HashSet<int> AllowedFollowerSubtree,
        HashSet<int> SubordinateIkSubtree,
        HashSet<int> SelfExcludedBones);

    internal static string DegenerateTargetWarning(int count) =>
        $"Skipped {count} degenerate target triangle(s); contact distance evaluated over valid triangles only (interior penetration unproven).";

    internal static (int CoreStart, int CoreEnd) CoreRange(SolveRequest r) =>
        (r.Start + 1 + (r.RampInFrames ?? 0), r.End - 2 - (r.RampOutFrames ?? 0));

    internal static double Smoothstep(int stepIndex, int rampFrames)
    {
        double t = stepIndex / (double)(rampFrames + 1);
        return t * t * (3.0 - 2.0 * t);
    }

    internal static double[] BlendAngles(Joint[] joints, double[] from, double[] to, double s)
    {
        var blended = new double[joints.Length];
        for (int j = 0; j < joints.Length; j++)
        {
            double val = from[j] + (to[j] - from[j]) * s;
            blended[j] = Math.Clamp(val, joints[j].Limit.Min, joints[j].Limit.Max);
        }
        return blended;
    }

    internal static double[] FrameAngles(Joint[] joints, int f)
    {
        var values = new double[joints.Length];
        foreach (var g in Groups(joints))
        {
            var a = g.Angles(f);
            for (int k = 0; k < g.JointIndices.Length; k++)
                values[g.JointIndices[k]] = a[k];
        }
        return values;
    }

    internal sealed record BoneGroup(
        string Track,
        int PmxIndex,
        JointLimit[] Limits,
        Vector3[] Axes,
        int[] JointIndices,
        Func<PmmProjectPlayback, Pose> Read,
        Dictionary<int, PmmBoneKeyframe> Keys,
        Dictionary<int, double[]>? DecodedAngles = null,
        HashSet<int>? StrictInteriorKeys = null)
    {
        public bool IsMulti => Axes.Length > 1;
        public double[] Angles(int f) =>
            DecodedAngles != null && DecodedAngles.TryGetValue(f, out var cached)
                ? cached
                : (IsMulti
                    ? MultiAxis.Angles(Keys[f].Rotation, Axes, Limits)
                    : [Hinge.Angle(Keys[f].Rotation, Axes[0], Limits[0])]);
        public bool IsStrictKey(int f) =>
            StrictInteriorKeys == null || StrictInteriorKeys.Contains(f);
    }

    internal record Joint(JointLimit Limit, Vector3 Axis, Func<PmmProjectPlayback, Pose> Read,
        Dictionary<int, PmmBoneKeyframe> Keys, BoneGroup? Group = null, int AxisIndex = 0)
    {
        public double Angle(int f) => Group != null
            ? Group.Angles(f)[AxisIndex]
            : Hinge.Angle(Keys[f].Rotation, Axis, Limit);

        public FkSearch.Pivot Pivot(PmmProjectPlayback playback, int f)
        {
            var world = Read(playback).World!.Value;
            if (Group is { IsMulti: true } g)
            {
                var angles = g.Angles(f);
                var worldAxes = MultiAxis.WorldAxes(world, Keys[f].Rotation, g.Axes, angles);
                return new(world.Translation, worldAxes[AxisIndex], angles[AxisIndex], Limit);
            }
            return new(world.Translation, Vector3.Normalize(Vector3.TransformNormal(Axis, world)), Angle(f), Limit);
        }
    }

    internal static BoneGroup[] Groups(Joint[] joints)
    {
        var result = new List<BoneGroup>();
        var seen = new HashSet<BoneGroup>();
        for (int i = 0; i < joints.Length; i++)
        {
            var j = joints[i];
            if (j.Group != null)
            {
                if (seen.Add(j.Group)) result.Add(j.Group);
            }
            else
            {
                result.Add(new(j.Limit.Track, j.Limit.PmxIndex, [j.Limit], [j.Axis], [i], j.Read, j.Keys));
            }
        }
        return result.ToArray();
    }

    internal static FkSearch.Pivot[] Pivots(Joint[] joints, PmmProjectPlayback playback, int f)
    {
        var pivots = new FkSearch.Pivot[joints.Length];
        foreach (var group in Groups(joints))
        {
            var world = group.Read(playback).World!.Value;
            if (group.IsMulti)
            {
                var angles = group.Angles(f);
                var worldAxes = MultiAxis.WorldAxes(world, group.Keys[f].Rotation, group.Axes, angles);
                for (int k = 0; k < group.JointIndices.Length; k++)
                    pivots[group.JointIndices[k]] = new(world.Translation, worldAxes[k], angles[k], group.Limits[k]);
            }
            else
            {
                int idx = group.JointIndices[0];
                var joint = joints[idx];
                pivots[idx] = new(world.Translation, Vector3.Normalize(Vector3.TransformNormal(joint.Axis, world)),
                    joint.Angle(f), joint.Limit);
            }
        }
        return pivots;
    }

    internal static IEnumerable<Edit> BuildEdits(Joint[] joints, int f, double[] targetAngles)
    {
        var edits = new List<Edit>();
        foreach (var group in Groups(joints))
        {
            if (!group.IsMulti)
            {
                int idx = group.JointIndices[0];
                var joint = joints[idx];
                double angle = targetAngles[idx];
                if (angle == joint.Angle(f) || joint.Keys[f].Rotation == Hinge.Rotation(joint.Axis, angle)) continue;
                edits.Add(new(joint.Limit.Track, f, "hinge" + joint.Limit.Axis, [angle]));
                continue;
            }
            var origAngles = group.Angles(f);
            var groupAngles = new double[group.JointIndices.Length];
            bool anyDiff = false;
            for (int k = 0; k < group.JointIndices.Length; k++)
            {
                groupAngles[k] = targetAngles[group.JointIndices[k]];
                if (groupAngles[k] != origAngles[k]) anyDiff = true;
            }
            if (!anyDiff && group.IsStrictKey(f)) continue;
            var stored = group.Keys[f].Rotation;
            var origQuat = Quaternion.Normalize(stored);
            var qNew = MultiAxis.Compose(group.Axes, groupAngles, origQuat);
            if ((qNew - origQuat).LengthSquared() <= 1e-12f || qNew == stored) continue;
            if (MathF.Abs(qNew.W) <= MultiAxis.HalfTurnDot ||
                MathF.Abs(Quaternion.Dot(origQuat, qNew)) <= MultiAxis.HalfTurnDot)
                throw new SolveFailure("ambiguous half turn " + group.Track,
                    new { frame = f, track = group.Track, angles = groupAngles });
            double[] verify;
            try { verify = MultiAxis.Angles(qNew, group.Axes, group.Limits); }
            catch (InvalidDataException ex)
            {
                throw new SolveFailure(ex.Message, new { frame = f, track = group.Track, angles = groupAngles });
            }
            for (int k = 0; k < group.Limits.Length; k++)
                if (verify[k] < group.Limits[k].Min || verify[k] > group.Limits[k].Max)
                    throw new SolveFailure("FK range or continuity budget",
                        new { frame = f, limit = group.Limits[k], angle = verify[k], angles = verify });
            edits.Add(new(group.Track, f, "localQuaternion", [
                Plan.CanonicalScalar(qNew.X),
                Plan.CanonicalScalar(qNew.Y),
                Plan.CanonicalScalar(qNew.Z),
                Plan.CanonicalScalar(qNew.W)
            ]));
        }
        return edits;
    }

    static bool IsOutsideParentSlotActive(PmmModel model, int slotIndex, int? windowStart = null, int? windowEnd = null)
    {
        static bool ActiveAt(PmmModelKeyframe key, int slot) =>
            slot < key.OutsideParents.Count && key.OutsideParents[slot].ModelIndex != -1;

        if (windowStart is not int ws || windowEnd is not int we)
        {
            if (ActiveAt(model.InitialModelKeyframe, slotIndex)) return true;
            if (model.ModelKeyframes.Any(k => ActiveAt(k, slotIndex))) return true;
            return slotIndex < model.OutsideParentStates.Count &&
                model.OutsideParentStates[slotIndex].Parent.ModelIndex != -1;
        }

        PmmModelKeyframe? entering = null;
        if (model.InitialModelKeyframe.Frame <= ws)
            entering = model.InitialModelKeyframe;
        else if (model.InitialModelKeyframe.Frame <= we && ActiveAt(model.InitialModelKeyframe, slotIndex))
            return true;
        foreach (var k in model.ModelKeyframes)
        {
            if (k.Frame <= ws && (entering == null || k.Frame >= entering.Frame))
                entering = k;
        }
        if (entering != null && ActiveAt(entering, slotIndex)) return true;
        foreach (var k in model.ModelKeyframes)
            if (k.Frame > ws && k.Frame <= we && ActiveAt(k, slotIndex))
                return true;
        return model.ModelKeyframes.Count == 0 &&
            slotIndex < model.OutsideParentStates.Count &&
            model.OutsideParentStates[slotIndex].Parent.ModelIndex != -1;
    }

    static IEnumerable<PmmOutsideParent> OutsideParentsInWindow(PmmModel model, int ws, int we)
    {
        PmmModelKeyframe? entering = null;
        if (model.InitialModelKeyframe.Frame <= ws)
            entering = model.InitialModelKeyframe;
        else if (model.InitialModelKeyframe.Frame <= we)
            foreach (var op in model.InitialModelKeyframe.OutsideParents)
                yield return op;
        foreach (var k in model.ModelKeyframes)
        {
            if (k.Frame <= ws && (entering == null || k.Frame >= entering.Frame))
                entering = k;
        }
        if (entering != null)
            foreach (var op in entering.OutsideParents)
                yield return op;
        foreach (var k in model.ModelKeyframes)
            if (k.Frame > ws && k.Frame <= we)
                foreach (var op in k.OutsideParents)
                    yield return op;
        if (model.ModelKeyframes.Count == 0)
            foreach (var s in model.OutsideParentStates)
                yield return s.Parent;
    }

    const PmxBoneFlags AppendFlags = PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate;

    // Matches Yukiori 421c5712 (PmxCharacterRigAdapter.cs:37): MMD 9.32 treats unassigned (-1) or
    // self-referential (boneIndex) append grants with finite weight |w| <= 1000 as harmless no-ops.
    internal static bool IsNoOpAppendGrant(PmxBone bone, int boneIndex) =>
        (bone.AppendBoneIndex == -1 || bone.AppendBoneIndex == boneIndex) &&
        float.IsFinite(bone.AppendWeight) &&
        MathF.Abs(bone.AppendWeight) <= 1000f;

    internal static bool HasActiveAppend(PmxBone bone, int boneIndex) =>
        (bone.Flags & AppendFlags) != 0 && !IsNoOpAppendGrant(bone, boneIndex);

    internal static void RequireIndependent(Template scene,int actor)
    {
        Require(scene.Doc.Models.All(m =>
                !Enumerable.Range(0, m.OutsideParentSubjectBoneIndices.Count)
                    .Any(s => IsOutsideParentSlotActive(m, s))) &&
            scene.Doc.Settings.PhysicsSimulationMode == 0, "unsupported outside parents or physics");
        var model = scene.Models[actor].Model;
        const PmxBoneFlags hardUnsupported = PmxBoneFlags.Ik | PmxBoneFlags.DeformOuterParent | PmxBoneFlags.DeformAfterPhysics;
        for (int i = 0; i < model.Bones.Count; i++)
        {
            var b = model.Bones[i];
            Require((b.Flags & hardUnsupported) == 0 && !HasActiveAppend(b, i), "requires independent FK rig");
        }
        Require(model.Morphs.All(m => m.Type != PmxMorphType.Bone), "requires independent FK rig");
    }

    static bool IsMorphTrackNonZeroInWindow(PmmKeyframe[] rawKeys, int winStart, int winEnd)
    {
        if (rawKeys.Length == 0) return false;
        static bool NonZero(float w) => !float.IsFinite(w) || w != 0f;
        var first = (PmmMorphKeyframe)rawKeys[0];
        if (winStart <= first.Frame && NonZero(first.Weight)) return true;
        var last = (PmmMorphKeyframe)rawKeys[^1];
        if (winEnd >= last.Frame && NonZero(last.Weight)) return true;
        for (int i = 0; i < rawKeys.Length - 1; i++)
        {
            var a = (PmmMorphKeyframe)rawKeys[i];
            var b = (PmmMorphKeyframe)rawKeys[i + 1];
            int lo = Math.Max(a.Frame, winStart);
            int hi = Math.Min(b.Frame, winEnd);
            if (lo > hi) continue;
            if (!float.IsFinite(a.Weight) || !float.IsFinite(b.Weight)) return true;
            if (a.Weight == 0f && b.Weight == 0f) continue;
            if (lo < hi || (lo > a.Frame && lo < b.Frame)) return true;
            if (lo == a.Frame && a.Weight != 0f) return true;
            if (lo == b.Frame && b.Weight != 0f) return true;
        }
        return false;
    }

    internal static bool HasActiveBoneMorph(Template scene, int actor, IReadOnlySet<int> checkedBones, int winStart, int winEnd)
    {
        var model = scene.Models[actor].Model;
        int morphCount = model.Morphs.Count;
        if (morphCount == 0 || checkedBones.Count == 0) return false;
        bool anyBoneMorphHitsScope = false;
        for (int mi = 0; mi < morphCount; mi++)
        {
            var morph = model.Morphs[mi];
            if (morph.Type == PmxMorphType.Bone && morph.BoneOffsets.Any(o => checkedBones.Contains(o.BoneIndex)))
            {
                anyBoneMorphHitsScope = true;
                break;
            }
        }
        if (!anyBoneMorphHitsScope) return false;

        var pmmModel = scene.Doc.Models.Single(m => m.Index == actor);
        var activeMorph = new bool[morphCount];
        var morphQueue = new Queue<int>();
        for (int slot = 0; slot < pmmModel.MorphNames.Count; slot++)
        {
            string trackId = $"m{actor}/f{slot}";
            if (!scene.TryBound(trackId, out var bound) || bound == null) continue;
            int pmxIdx = bound.PmxIndex;
            if ((uint)pmxIdx >= (uint)morphCount || activeMorph[pmxIdx]) continue;
            bool isActive = scene.Tracks.TryGetValue(trackId, out var rawKeys) &&
                IsMorphTrackNonZeroInWindow(rawKeys, winStart, winEnd);
            if (!isActive && slot < pmmModel.MorphStates.Count)
            {
                float sw = pmmModel.MorphStates[slot].Weight;
                if (!float.IsFinite(sw) || sw != 0f)
                    isActive = true;
            }
            if (isActive)
            {
                activeMorph[pmxIdx] = true;
                morphQueue.Enqueue(pmxIdx);
            }
        }
        while (morphQueue.Count > 0)
        {
            int u = morphQueue.Dequeue();
            var morph = model.Morphs[u];
            var childOffsets = morph.Type switch
            {
                PmxMorphType.Group => morph.GroupOffsets,
                PmxMorphType.Flip => morph.FlipOffsets,
                _ => null
            };
            if (childOffsets == null) continue;
            foreach (var offset in childOffsets)
            {
                int child = offset.MorphIndex;
                if ((uint)child < (uint)morphCount && !activeMorph[child])
                {
                    activeMorph[child] = true;
                    morphQueue.Enqueue(child);
                }
            }
        }
        for (int mi = 0; mi < morphCount; mi++)
        {
            var morph = model.Morphs[mi];
            if (morph.Type == PmxMorphType.Bone && activeMorph[mi] &&
                morph.BoneOffsets.Any(o => checkedBones.Contains(o.BoneIndex)))
                return true;
        }
        return false;
    }

    internal static void RequireIndependent(Template scene, SolveRequest r, Scope? scope = null) =>
        _ = AnalyzeRig(scene, r, scope);

    internal static RigAnalysis AnalyzeRig(Template scene, SolveRequest r, Scope? scope = null)
    {
        Require(scene.Doc.Settings.PhysicsSimulationMode == 0, "unsupported outside parents or physics");
        var model = scene.Models[r.Actor].Model;
        var pmmModel = scene.Doc.Models.Single(m => m.Index == r.Actor);
        int boneCount = model.Bones.Count;

        bool HitsAny(int boneIdx, HashSet<int> targets)
        {
            var visited = new HashSet<int>();
            int cur = boneIdx;
            while ((uint)cur < (uint)boneCount && visited.Add(cur))
            {
                if (targets.Contains(cur)) return true;
                cur = model.Bones[cur].ParentIndex;
            }
            return false;
        }

        void AddActorTrackSeed(string? id, HashSet<int> target)
        {
            if (string.IsNullOrEmpty(id) ||
                !id.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) ||
                !scene.Tracks.TryGetValue(id, out var track) ||
                track.Length == 0 || track[0] is not PmmBoneKeyframe)
                return;
            int pmxIdx = scene.Bound(id).PmxIndex;
            if ((uint)pmxIdx < (uint)boneCount) target.Add(pmxIdx);
        }

        void AddVertexSkinSeeds(int vertexIndex, HashSet<int> target)
        {
            if ((uint)vertexIndex >= (uint)model.Vertices.Count) return;
            var v = model.Vertices[vertexIndex];
            int slots = v.WeightType switch
            {
                PmxVertexWeightType.Bdef1 => 1,
                PmxVertexWeightType.Bdef4 or PmxVertexWeightType.Qdef => 4,
                _ => 2
            };
            int count = Math.Min(slots, Math.Min(v.BoneIndices.Count, v.BoneWeights.Count));
            int firstValidBone = -1;
            bool added = false;
            for (int i = 0; i < count; i++)
            {
                int bi = v.BoneIndices[i];
                if ((uint)bi < (uint)boneCount)
                {
                    if (firstValidBone < 0) firstValidBone = bi;
                    if (v.BoneWeights[i] > 0f)
                    {
                        target.Add(bi);
                        added = true;
                    }
                }
            }
            if (!added && boneCount > 0)
                target.Add(firstValidBone >= 0 ? firstValidBone : 0);
        }

        var solvedJoints = r.Joints.Select(j => j.PmxIndex).ToHashSet();
        var descendants = new HashSet<int>();
        for (int i = 0; i < boneCount; i++)
            if (HitsAny(i, solvedJoints)) descendants.Add(i);

        var seeds = new HashSet<int>(solvedJoints);
        AddActorTrackSeed(r.Goal.Source, seeds);
        if (r.Goal.Vertex is int gv) AddVertexSkinSeeds(gv, seeds);
        foreach (var p in r.Protect ?? [])
        {
            if (p == null) throw new InvalidDataException("invalid protected probe");
            AddActorTrackSeed(p.Source, seeds);
            if (p.Vertex is int pv) AddVertexSkinSeeds(pv, seeds);
        }
        if (r.PoseIntent is { } pi)
        {
            AddActorTrackSeed(pi.Source, seeds);
            AddActorTrackSeed(pi.Target?.Frame, seeds);
            AddActorTrackSeed(pi.Facing?.Frame, seeds);
            foreach (int v in pi.Vertices ?? []) AddVertexSkinSeeds(v, seeds);
        }

        var closure = new HashSet<int>();
        foreach (int seed in seeds)
        {
            int cur = seed;
            while ((uint)cur < (uint)boneCount && closure.Add(cur))
                cur = model.Bones[cur].ParentIndex;
        }

        const PmxBoneFlags hardUnsupported = PmxBoneFlags.Ik | PmxBoneFlags.DeformOuterParent | PmxBoneFlags.DeformAfterPhysics;

        foreach (int j in solvedJoints)
        {
            Require((uint)j < (uint)boneCount, "requires independent FK rig (unsupported bone flags)");
            var jb = model.Bones[j];
            Require((jb.Flags & hardUnsupported) == 0 && !HasActiveAppend(jb, j),
                "requires independent FK rig (unsupported bone flags)");
        }

        var localChanged = new HashSet<int>(solvedJoints);
        bool grew;
        do
        {
            grew = false;
            for (int i = 0; i < boneCount; i++)
            {
                var b = model.Bones[i];
                if (HasActiveAppend(b, i) && localChanged.Contains(b.AppendBoneIndex) && localChanged.Add(i))
                    grew = true;
            }
        } while (grew);

        var affected = new HashSet<int>();
        for (int i = 0; i < boneCount; i++)
            if (HitsAny(i, localChanged)) affected.Add(i);

        var allowedFollowerPmx = new HashSet<int>();
        foreach (string? follower in r.AllowAppendFollowers ?? [])
        {
            if (string.IsNullOrEmpty(follower) ||
                !follower.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) ||
                !scene.Tracks.TryGetValue(follower, out var ft) ||
                ft.Length == 0 || ft[0] is not PmmBoneKeyframe)
                throw new InvalidDataException("invalid append follower");
            int pmxIdx = scene.Bound(follower).PmxIndex;
            Require((uint)pmxIdx < (uint)boneCount, "invalid append follower");
            var fb = model.Bones[pmxIdx];
            Require(HasActiveAppend(fb, pmxIdx) &&
                localChanged.Contains(fb.AppendBoneIndex) &&
                !descendants.Contains(pmxIdx),
                "invalid append follower");
            allowedFollowerPmx.Add(pmxIdx);
        }
        var lockedPmx = new HashSet<int>();
        if (scope != null)
        {
            var overlappingLocks = scope.Locks
                .Where(g => g.Start < r.End && r.Start < g.End)
                .Select(g => g.Track)
                .ToHashSet(StringComparer.Ordinal);
            if (overlappingLocks.Count > 0)
            {
                for (int slot = 0; slot < pmmModel.BoneNames.Count; slot++)
                {
                    string trackId = $"m{r.Actor}/b{slot}";
                    if (overlappingLocks.Contains(trackId))
                        lockedPmx.Add(scene.Bound(trackId).PmxIndex);
                }
            }
        }

        string FormatBoneTokenList(IEnumerable<int> indices)
        {
            var pmxToUniqueSlot = new Dictionary<int, int>();
            var duplicatePmx = new HashSet<int>();
            for (int slot = 0; slot < pmmModel.BoneNames.Count; slot++)
            {
                int pmxIdx = scene.Bound($"m{r.Actor}/b{slot}").PmxIndex;
                if (!duplicatePmx.Contains(pmxIdx) && !pmxToUniqueSlot.TryAdd(pmxIdx, slot))
                {
                    pmxToUniqueSlot.Remove(pmxIdx);
                    duplicatePmx.Add(pmxIdx);
                }
            }
            string FormatToken(int pmxIdx) =>
                pmxToUniqueSlot.TryGetValue(pmxIdx, out int slot) ? $"m{r.Actor}/b{slot}" : $"pmx#{pmxIdx}";
            var tokens = indices.Distinct().Select(FormatToken).OrderBy(t => t, StringComparer.Ordinal).ToArray();
            return tokens.Length <= 8
                ? string.Join(", ", tokens)
                : string.Join(", ", tokens.Take(8)) + ", ...";
        }

        var allowedFollowerSubtree = new HashSet<int>();
        if (allowedFollowerPmx.Count > 0)
        {
            for (int i = 0; i < boneCount; i++)
                if (HitsAny(i, allowedFollowerPmx)) allowedFollowerSubtree.Add(i);

            foreach (int locked in lockedPmx)
                if (allowedFollowerSubtree.Contains(locked))
                    throw new InvalidDataException("invalid append follower");
        }

        var unauthorizedExternal = new List<int>();
        for (int b = 0; b < boneCount; b++)
        {
            var bone = model.Bones[b];
            if (HasActiveAppend(bone, b) && localChanged.Contains(bone.AppendBoneIndex) &&
                !descendants.Contains(b) && !allowedFollowerSubtree.Contains(b))
                unauthorizedExternal.Add(b);
        }
        if (unauthorizedExternal.Count > 0)
            throw new InvalidDataException($"requires independent FK rig (external append dependent: {FormatBoneTokenList(unauthorizedExternal)})");

        // Expand closure through passive upstream/intermediate append sources (and their parent ancestors)
        // so that IK, DeformAfterPhysics, DeformOuterParent, append cycles, coupled intermediate appends,
        // upstream feedback, active bone morphs, and outside-parent dependencies are strictly checked
        // across the full forward chain.
        var evalClosure = new HashSet<int>(closure);
        var queue = new Queue<int>(closure);
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            var bone = model.Bones[i];
            Require((bone.Flags & hardUnsupported) == 0, "requires independent FK rig (unsupported bone flags)");
            if (!HasActiveAppend(bone, i)) continue;

            bool isDownstream = descendants.Contains(i);
            var chainSeen = new HashSet<int> { i };
            int cur = i;
            while ((model.Bones[cur].Flags & AppendFlags) != 0)
            {
                var cb = model.Bones[cur];
                if (IsNoOpAppendGrant(cb, cur)) break;
                int src = cb.AppendBoneIndex;
                Require((uint)src < (uint)boneCount &&
                    float.IsFinite(cb.AppendWeight) && MathF.Abs(cb.AppendWeight) <= 1000f &&
                    chainSeen.Add(src),
                    "requires independent FK rig (append cycle or feedback)");
                if (localChanged.Contains(src) || affected.Contains(src))
                    throw new InvalidDataException(isDownstream
                        ? "requires independent FK rig (coupled intermediate append)"
                        : "requires independent FK rig (append cycle or feedback)");
                int anc = src;
                while ((uint)anc < (uint)boneCount && evalClosure.Add(anc))
                {
                    queue.Enqueue(anc);
                    anc = model.Bones[anc].ParentIndex;
                }
                cur = src;
            }
        }

        // Validate authorized external followers (allowedFollowerSubtree and affected outside descendants)
        // for feedback into evalClosure, unsupported flags, and append cycles / invalid append sources.
        var authorizedFollowers = new HashSet<int>(allowedFollowerSubtree);
        foreach (int i in affected)
            if (!descendants.Contains(i)) authorizedFollowers.Add(i);
        foreach (int f in authorizedFollowers)
        {
            Require(!evalClosure.Contains(f), "requires independent FK rig (append cycle or feedback)");
            var bone = model.Bones[f];
            Require((bone.Flags & hardUnsupported) == 0, "requires independent FK rig (unsupported bone flags)");
            if (!HasActiveAppend(bone, f)) continue;

            var chainSeen = new HashSet<int> { f };
            int cur = f;
            while ((model.Bones[cur].Flags & AppendFlags) != 0)
            {
                var cb = model.Bones[cur];
                if (IsNoOpAppendGrant(cb, cur)) break;
                int src = cb.AppendBoneIndex;
                Require((uint)src < (uint)boneCount &&
                    float.IsFinite(cb.AppendWeight) && MathF.Abs(cb.AppendWeight) <= 1000f &&
                    chainSeen.Add(src),
                    "requires independent FK rig (append cycle or feedback)");
                Require((model.Bones[src].Flags & hardUnsupported) == 0,
                    "requires independent FK rig (unsupported bone flags)");
                cur = src;
            }
        }

        bool Touches(int idx, HashSet<int> extra) => (uint)idx < (uint)boneCount &&
            (evalClosure.Contains(idx) || descendants.Contains(idx) || affected.Contains(idx) ||
             allowedFollowerSubtree.Contains(idx) || extra.Contains(idx));

        var ikDrivenBy = new Dictionary<int, HashSet<int>>();
        for (int k = 0; k < boneCount; k++)
        {
            var kb = model.Bones[k];
            if ((kb.Flags & PmxBoneFlags.Ik) == 0) continue;
            void AddIkDriver(int driven)
            {
                if ((uint)driven >= (uint)boneCount) return;
                if (!ikDrivenBy.TryGetValue(driven, out var set))
                    ikDrivenBy[driven] = set = [];
                set.Add(k);
            }
            AddIkDriver(kb.IkTargetBoneIndex);
            foreach (var link in kb.IkLinks)
                AddIkDriver(link.BoneIndex);
        }
        bool IsDrivenByOtherIk(int idx, int selfIk) =>
            ikDrivenBy.TryGetValue(idx, out var drivers) && drivers.Any(d => d != selfIk);
        bool IsAnyIkControlled(int idx) =>
            (uint)idx < (uint)boneCount && ((model.Bones[idx].Flags & PmxBoneFlags.Ik) != 0 || ikDrivenBy.ContainsKey(idx));

        bool TryValidateSubordinateIk(int c, out HashSet<int> ikSubtree, out HashSet<int> ikUpstream)
        {
            var subtree = new HashSet<int>();
            var upstream = new HashSet<int>();
            ikSubtree = subtree;
            ikUpstream = upstream;
            var bone = model.Bones[c];
            if (!descendants.Contains(c) || evalClosure.Contains(c))
                return false;
            if ((bone.Flags & (PmxBoneFlags.DeformAfterPhysics | PmxBoneFlags.DeformOuterParent)) != 0)
                return false;
            if ((uint)bone.IkTargetBoneIndex >= (uint)boneCount || evalClosure.Contains(bone.IkTargetBoneIndex))
                return false;
            var linkSet = new HashSet<int>();
            foreach (var link in bone.IkLinks)
            {
                if ((uint)link.BoneIndex >= (uint)boneCount || evalClosure.Contains(link.BoneIndex))
                    return false;
                linkSet.Add(link.BoneIndex);
            }

            // Step A: Build subtree = {c, IkTargetBoneIndex} U IkLinks, growing via children and append followers.
            subtree.Add(c);
            subtree.Add(bone.IkTargetBoneIndex);
            foreach (int li in linkSet)
                subtree.Add(li);

            bool ikGrew;
            do
            {
                ikGrew = false;
                for (int i = 0; i < boneCount; i++)
                {
                    if (subtree.Contains(i)) continue;
                    var ib = model.Bones[i];
                    if (HitsAny(i, subtree) || (HasActiveAppend(ib, i) && subtree.Contains(ib.AppendBoneIndex)))
                    {
                        subtree.Add(i);
                        ikGrew = true;
                    }
                }
            } while (ikGrew);

            bool HasValidAcyclicAppendChain(int startBone)
            {
                var chainSeen = new HashSet<int> { startBone };
                int cur = startBone;
                while ((model.Bones[cur].Flags & AppendFlags) != 0)
                {
                    var cb = model.Bones[cur];
                    if (IsNoOpAppendGrant(cb, cur)) break;
                    int src = cb.AppendBoneIndex;
                    if ((uint)src >= (uint)boneCount ||
                        !float.IsFinite(cb.AppendWeight) || MathF.Abs(cb.AppendWeight) > 1000f ||
                        !chainSeen.Add(src))
                        return false;
                    cur = src;
                }
                return true;
            }

            // Verify acyclicity of combined (ParentIndex U AppendBoneIndex U {link -> c}) graph inside subtree.
            var color = new Dictionary<int, byte>(subtree.Count);
            bool HasSubtreeCycle(int node)
            {
                color[node] = 1;
                var nb = model.Bones[node];
                int parent = nb.ParentIndex;
                if ((uint)parent < (uint)boneCount && subtree.Contains(parent))
                {
                    if (color.TryGetValue(parent, out byte pc) ? pc == 1 : HasSubtreeCycle(parent))
                        return true;
                }
                if (HasActiveAppend(nb, node))
                {
                    int src = nb.AppendBoneIndex;
                    if ((uint)src < (uint)boneCount && subtree.Contains(src))
                    {
                        if (color.TryGetValue(src, out byte sc) ? sc == 1 : HasSubtreeCycle(src))
                            return true;
                    }
                }
                if (linkSet.Contains(node) && subtree.Contains(c))
                {
                    if (color.TryGetValue(c, out byte cc) ? cc == 1 : HasSubtreeCycle(c))
                        return true;
                }
                color[node] = 2;
                return false;
            }
            foreach (int u in subtree)
                if (!color.ContainsKey(u) && HasSubtreeCycle(u))
                    return false;

            var upstreamQueue = new Queue<int>();
            void EnqueueUpstream(int idx)
            {
                if ((uint)idx < (uint)boneCount && !evalClosure.Contains(idx) && upstream.Add(idx))
                    upstreamQueue.Enqueue(idx);
            }

            // Step B: Validate every u in subtree and seed upstreamQueue from both ParentIndex and AppendBoneIndex.
            foreach (int u in subtree)
            {
                if (evalClosure.Contains(u) || lockedPmx.Contains(u))
                    return false;
                var ub = model.Bones[u];
                if ((ub.Flags & (PmxBoneFlags.DeformAfterPhysics | PmxBoneFlags.DeformOuterParent)) != 0)
                    return false;
                if (IsDrivenByOtherIk(u, c))
                    return false;
                if (u != c && (ub.Flags & PmxBoneFlags.Ik) != 0)
                    return false;
                bool isCore = u == c || u == bone.IkTargetBoneIndex || linkSet.Contains(u);
                if (HasActiveAppend(ub, u))
                {
                    if (!HasValidAcyclicAppendChain(u))
                        return false;
                    int src = ub.AppendBoneIndex;
                    if (isCore && (subtree.Contains(src) || IsAnyIkControlled(src)))
                        return false;
                    if (!isCore && (IsDrivenByOtherIk(src, c) || (model.Bones[src].Flags & PmxBoneFlags.Ik) != 0))
                        return false;
                    if (!subtree.Contains(src) && !evalClosure.Contains(src))
                        EnqueueUpstream(src);
                }
                int p = ub.ParentIndex;
                if (u == c && subtree.Contains(p))
                    return false;
                if ((uint)p < (uint)boneCount && !subtree.Contains(p) && !evalClosure.Contains(p))
                    EnqueueUpstream(p);
            }

            // Step C: Unified transitive upstream BFS over BOTH ParentIndex and AppendBoneIndex.
            while (upstreamQueue.Count > 0)
            {
                int w = upstreamQueue.Dequeue();
                if (evalClosure.Contains(w)) continue;
                if (subtree.Contains(w)) return false;
                var wb = model.Bones[w];
                if ((wb.Flags & (PmxBoneFlags.DeformAfterPhysics | PmxBoneFlags.DeformOuterParent | PmxBoneFlags.Ik)) != 0)
                    return false;
                if (IsAnyIkControlled(w))
                    return false;

                int p = wb.ParentIndex;
                if ((uint)p < (uint)boneCount)
                {
                    if (subtree.Contains(p)) return false;
                    EnqueueUpstream(p);
                }
                if (HasActiveAppend(wb, w))
                {
                    if (!HasValidAcyclicAppendChain(w))
                        return false;
                    int src = wb.AppendBoneIndex;
                    if (subtree.Contains(src) || IsAnyIkControlled(src))
                        return false;
                    EnqueueUpstream(src);
                }
            }

            return true;
        }

        var subordinateIkSubtree = new HashSet<int>();
        var subordinateIkUpstream = new HashSet<int>();
        var validSubordinateIks = new HashSet<int>();
        var rejectedIks = new HashSet<int>();
        bool checkAgain;
        do
        {
            checkAgain = false;
            for (int c = 0; c < boneCount; c++)
            {
                var bone = model.Bones[c];
                if ((bone.Flags & PmxBoneFlags.Ik) == 0) continue;
                if (validSubordinateIks.Contains(c) || rejectedIks.Contains(c)) continue;
                if (!Touches(c, subordinateIkSubtree) &&
                    !Touches(bone.IkTargetBoneIndex, subordinateIkSubtree) &&
                    !bone.IkLinks.Any(link => Touches(link.BoneIndex, subordinateIkSubtree)))
                    continue;
                if (r.AllowSubordinateIk == true && TryValidateSubordinateIk(c, out var ikSubtree, out var ikUpstream))
                {
                    validSubordinateIks.Add(c);
                    subordinateIkUpstream.UnionWith(ikUpstream);
                    int beforeCount = subordinateIkSubtree.Count;
                    subordinateIkSubtree.UnionWith(ikSubtree);
                    if (subordinateIkSubtree.Count > beforeCount)
                        checkAgain = true;
                }
                else
                {
                    rejectedIks.Add(c);
                }
            }
        } while (checkAgain);

        if (rejectedIks.Count > 0)
            throw new InvalidDataException($"requires independent FK rig (ik coupled: {FormatBoneTokenList(rejectedIks)})");

        var morphCheckedBones = new HashSet<int>(evalClosure);
        morphCheckedBones.UnionWith(affected);
        morphCheckedBones.UnionWith(allowedFollowerSubtree);
        morphCheckedBones.UnionWith(subordinateIkSubtree);
        morphCheckedBones.UnionWith(subordinateIkUpstream);
        if (HasActiveBoneMorph(scene, r.Actor, morphCheckedBones, Math.Max(0, r.Start - 1), r.End))
            throw new InvalidDataException("requires independent FK rig (bone morph coupled)");

        int opWindowStart = Math.Max(0, r.Start - 1), opWindowEnd = r.End;
        for (int s = 0; s < pmmModel.OutsideParentSubjectBoneIndices.Count; s++)
        {
            if (!IsOutsideParentSlotActive(pmmModel, s, opWindowStart, opWindowEnd)) continue;
            int subj = pmmModel.OutsideParentSubjectBoneIndices[s];
            Require(subj >= 0 && (uint)subj < (uint)pmmModel.BoneNames.Count, "unsupported outside parents or physics");
            int pmxIdx = scene.Bound($"m{r.Actor}/b{subj}").PmxIndex;
            Require(!evalClosure.Contains(pmxIdx) && !descendants.Contains(pmxIdx) &&
                !affected.Contains(pmxIdx) && !allowedFollowerSubtree.Contains(pmxIdx) &&
                !subordinateIkSubtree.Contains(pmxIdx) && !subordinateIkUpstream.Contains(pmxIdx),
                "unsupported outside parents or physics");
        }

        void CheckOutsideParent(PmmOutsideParent op)
        {
            if (op.ModelIndex != r.Actor) return;
            Require(op.BoneIndex >= 0 && (uint)op.BoneIndex < (uint)pmmModel.BoneNames.Count,
                "unsupported outside parents or physics");
            int pmxIdx = scene.Bound($"m{r.Actor}/b{op.BoneIndex}").PmxIndex;
            Require(!affected.Contains(pmxIdx) && !allowedFollowerSubtree.Contains(pmxIdx) &&
                !subordinateIkSubtree.Contains(pmxIdx) && !subordinateIkUpstream.Contains(pmxIdx),
                "unsupported outside parents or physics");
        }

        foreach (var m in scene.Doc.Models)
            foreach (var op in OutsideParentsInWindow(m, opWindowStart, opWindowEnd))
                CheckOutsideParent(op);

        var selfExcludedBones = new HashSet<int>(affected);
        selfExcludedBones.UnionWith(descendants);
        selfExcludedBones.UnionWith(allowedFollowerSubtree);
        selfExcludedBones.UnionWith(subordinateIkSubtree);

        bool TryGetSameActorTargetBone(string? targetBone, out int targetPmx)
        {
            targetPmx = -1;
            if (string.IsNullOrEmpty(targetBone) || !targetBone.StartsWith($"m{r.Actor}/", StringComparison.Ordinal))
                return false;
            Require(scene.Tracks.TryGetValue(targetBone, out var keys) && keys.Length > 0 && keys[0] is PmmBoneKeyframe,
                "unknown target bone");
            targetPmx = scene.Bound(targetBone).PmxIndex;
            return true;
        }

        if (TryGetSameActorTargetBone(r.Goal.TargetBone, out int goalTargetPmx))
            Require(!selfExcludedBones.Contains(goalTargetPmx), "self-contact target moves with solved chain");
        foreach (var p in r.Protect ?? [])
            if (TryGetSameActorTargetBone(p.TargetBone, out int protectTargetPmx))
                Require(!selfExcludedBones.Contains(protectTargetPmx), "self-contact target moves with solved chain");

        return new RigAnalysis(affected, descendants, allowedFollowerSubtree, subordinateIkSubtree, selfExcludedBones);
    }

    static (GroupSpec[] Specs, RigAnalysis Rig) ValidateStructure(Template scene, Scope scope, SolveRequest r)
    {
        Require(scope.AllowsActor(r.Actor) && r.Start >= scope.Start && r.End <= scope.End &&
            r.End-r.Start >= 3 && r.Start >= 0 && r.End > r.Start, "invalid solve window or actor");
        int rampIn = r.RampInFrames ?? 0;
        int rampOut = r.RampOutFrames ?? 0;
        Require(rampIn >= 0 && rampOut >= 0 && (long)rampIn + rampOut < (long)r.End - r.Start - 2, "invalid ramp frames");
        Require(r.Mode is "contact" or "gaze" && r.Iterations > 0 &&
            new[] { r.MaxError, r.MaxStep, r.MaxAcceleration }.All(n => double.IsFinite(n) && n >= 0),
            "invalid solve budget");
        if (r.Goal == null || string.IsNullOrEmpty(r.Goal.Source) || r.Joints == null ||
            r.Joints.Any(j => j == null || string.IsNullOrEmpty(j.Track)))
            throw new InvalidDataException("invalid distal chain");
        Require(r.Joints.Length is >= 1 and <= 6 &&
            r.Joints.Select(j => j.Track).Distinct().Count() is >= 1 and <= 4, "invalid distal chain");
        if (r.Goal.SnapToSurface == true)
            Require(r.Mode == "contact" && r.Goal.TargetWorld == null, "snapToSurface requires a contact mesh target");
        if (r.Goal.TargetPoint != null)
            Require(r.Goal.TargetPoint.Length == 3 && r.Goal.TargetPoint.All(float.IsFinite), "invalid contact vector");
        if (r.Mode == "gaze")
        {
            Require(r.Joints.All(j => j.Track == r.Goal.Source) && r.Joints.Length <= 3 &&
                r.Goal.Point != null && r.Goal.Point.All(v => v == 0) && r.Goal.Vertex == null &&
                r.MaxError < 180, "gaze requires a single pivot at its origin");
            if (r.Goal.Tolerance is double tol)
                Require(tol >= 0 && double.IsFinite(tol), "invalid contact tolerance");
        }
        else
        {
            if (r.Goal.TargetWorld == null && r.Goal.SnapToSurface != true)
                Require(r.Goal.TargetPoint != null, "invalid contact vector");
            if (r.Goal.Tolerance is not double tol)
                throw new InvalidDataException("missing contact tolerance");
            Require(tol >= 0 && double.IsFinite(tol), "invalid contact tolerance");
            Require(r.MaxError <= tol, "contact error exceeds contact band");
        }
        int targetKinds = (r.Goal.TargetBone != null ? 1 : 0) + (r.Goal.Accessory != null ? 1 : 0) + (r.Goal.TargetWorld != null ? 1 : 0);
        Require(targetKinds == 1, "select one contact target");
        if (r.Goal.TargetWorld is { } tw)
        {
            Require(r.Goal.TargetBone == null && r.Goal.Accessory == null, "select one contact target");
            Require(tw.Length == 3 && tw.All(v => double.IsFinite(v) && float.IsFinite((float)v)),
                "invalid contact vector");
        }
        foreach (var p in r.Protect ?? [])
        {
            if (p == null) throw new InvalidDataException("invalid protected probe");
            Require(p.TargetWorld == null, "targetWorld is only supported in gaze mode");
            Require(p.SnapToSurface != true, "snapToSurface requires a contact mesh target");
        }

        var model = scene.Models[r.Actor].Model;
        int boneCount = model.Bones.Count;

        bool IsStrictAncestor(int descendant, int ancestor)
        {
            if ((uint)descendant >= (uint)boneCount || (uint)ancestor >= (uint)boneCount) return false;
            int cur = model.Bones[descendant].ParentIndex;
            var visited = new HashSet<int> { descendant };
            while ((uint)cur < (uint)boneCount && visited.Add(cur))
            {
                if (cur == ancestor) return true;
                cur = model.Bones[cur].ParentIndex;
            }
            return false;
        }

        bool IsAncestorOrEqual(int descendant, int ancestor) =>
            descendant == ancestor && (uint)descendant < (uint)boneCount || IsStrictAncestor(descendant, ancestor);

        var seenBones = new HashSet<int>();
        var usedAxesOnBone = new HashSet<string>(StringComparer.Ordinal);
        var rawGroups = new List<(string Track, int PmxIndex, List<JointLimit> Limits, List<int> Indices)>();
        for (int i = 0; i < r.Joints.Length; i++)
        {
            var limit = r.Joints[i];
            string track = limit.Track;
            Require(track.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) &&
                scope.Tracks.Contains(track) && scene.Tracks.TryGetValue(track, out var rawTrack) &&
                rawTrack.Length > 0 && rawTrack[0] is PmmBoneKeyframe &&
                scene.Bound(track).PmxIndex == limit.PmxIndex &&
                (uint)limit.PmxIndex < (uint)boneCount, "unauthorized or stale joint " + track);
            Require(limit.Min > -180 && limit.Max < 180 && limit.Min < limit.Max, "invalid limits " + track);
            var bone = model.Bones[limit.PmxIndex];
            Require(bone.ParentIndex >= 0, "invalid joint order " + track);
            if (i == 0)
            {
                seenBones.Add(limit.PmxIndex);
                usedAxesOnBone.Add(limit.Axis);
                rawGroups.Add((track, limit.PmxIndex, [limit], [i]));
            }
            else
            {
                var prev = r.Joints[i - 1];
                if (limit.Track == prev.Track && limit.PmxIndex == prev.PmxIndex)
                {
                    Require(usedAxesOnBone.Add(limit.Axis), "invalid joint order " + track);
                    rawGroups[^1].Limits.Add(limit);
                    rawGroups[^1].Indices.Add(i);
                }
                else
                {
                    Require(IsStrictAncestor(prev.PmxIndex, limit.PmxIndex) &&
                        seenBones.Add(limit.PmxIndex), "invalid joint order " + track);
                    usedAxesOnBone.Clear();
                    usedAxesOnBone.Add(limit.Axis);
                    rawGroups.Add((track, limit.PmxIndex, [limit], [i]));
                }
            }
        }

        if (r.Mode == "contact")
        {
            Require(r.Goal.Source.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) &&
                scene.Tracks.TryGetValue(r.Goal.Source, out var goalTrack) &&
                goalTrack.Length > 0 && goalTrack[0] is PmmBoneKeyframe, "invalid distal chain");
            int goalPmx = scene.Bound(r.Goal.Source).PmxIndex;
            Require(IsAncestorOrEqual(goalPmx, r.Joints[0].PmxIndex), "invalid distal chain");
        }

        if (r.AllowAppendFollowers != null)
        {
            var seenFollowerTracks = new HashSet<string>(StringComparer.Ordinal);
            var seenFollowerPmx = new HashSet<int>();
            foreach (string? follower in r.AllowAppendFollowers)
            {
                if (string.IsNullOrEmpty(follower))
                    throw new InvalidDataException("invalid append follower");
                Require(follower.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) &&
                    scene.Tracks.TryGetValue(follower, out var rawFollower) &&
                    rawFollower.Length > 0 && rawFollower[0] is PmmBoneKeyframe &&
                    seenFollowerTracks.Add(follower),
                    "invalid append follower");
                int followerPmx = scene.Bound(follower).PmxIndex;
                Require((uint)followerPmx < (uint)boneCount &&
                    seenFollowerPmx.Add(followerPmx) &&
                    !seenBones.Contains(followerPmx) &&
                    !scope.Locks.Any(g => g.Track == follower && g.Start < r.End && r.Start < g.End),
                    "invalid append follower");
            }
        }

        var rig = AnalyzeRig(scene, r, scope);

        var specs = new GroupSpec[rawGroups.Count];
        for (int g = 0; g < rawGroups.Count; g++)
        {
            var (track, pmxIndex, limits, indices) = rawGroups[g];
            var limArr = limits.ToArray();
            var axes = limArr.Length == 1
                ? [Hinge.Axis(scene, track, limArr[0].Axis)]
                : MultiAxis.Axes(scene, r.Actor, track, limArr.Select(l => l.Axis).ToArray());
            specs[g] = new(track, pmxIndex, limArr, axes, indices.ToArray());
        }
        return (specs, rig);
    }

    internal static Joint[] Bind(Template scene, Scope scope, SolveRequest r) =>
        BindWithRig(scene, scope, r).Joints;

    static (Joint[] Joints, RigAnalysis Rig) BindWithRig(Template scene, Scope scope, SolveRequest r)
    {
        var (specs, rig) = ValidateStructure(scene, scope, r);
        var joints = new Joint[r.Joints.Length];
        foreach (var spec in specs)
        {
            var keys = scene.Tracks[spec.Track].Cast<PmmBoneKeyframe>().Where(k => k.Frame >= r.Start && k.Frame < r.End)
                .ToDictionary(k => k.Frame);
            Require(keys.Count == r.End - r.Start, "missing FK key or boundary guard " + spec.Track);
            bool isMulti = spec.Axes.Length > 1;
            var decodedAngles = new Dictionary<int, double[]>(keys.Count);
            HashSet<int>? strictKeys = null;
            if (!r.AllowMultiAxisNeighbors)
            {
                foreach (int f in keys.Keys.Order())
                {
                    bool guard = f == r.Start || f == r.End - 1;
                    try
                    {
                        decodedAngles[f] = isMulti
                            ? MultiAxis.Angles(keys[f].Rotation, spec.Axes, spec.Limits)
                            : [Hinge.Angle(keys[f].Rotation, spec.Axes[0], spec.Limits[0])];
                    }
                    catch (InvalidDataException ex) when (guard && !isMulti && ex.Message == Hinge.SingleAxisKeyError)
                    {
                        throw new InvalidDataException(Hinge.SingleAxisBoundaryHintError);
                    }
                    catch (InvalidDataException ex) when (guard && isMulti && ex.Message == MultiAxis.MultiAxisKeyError)
                    {
                        throw new InvalidDataException(MultiAxis.MultiAxisBoundaryHintError);
                    }
                }
            }
            else if (!isMulti)
            {
                for (int f = r.Start + 1; f < r.End - 1; f++)
                    decodedAngles[f] = [Hinge.Angle(keys[f].Rotation, spec.Axes[0], spec.Limits[0])];
                double startRef = decodedAngles[r.Start + 1][0];
                double endRef = decodedAngles[r.End - 2][0];
                decodedAngles[r.Start] = [Hinge.ProjectedNeighborAngle(keys[r.Start].Rotation, spec.Axes[0], startRef, spec.Limits[0])];
                decodedAngles[r.End - 1] = [Hinge.ProjectedNeighborAngle(keys[r.End - 1].Rotation, spec.Axes[0], endRef, spec.Limits[0])];
            }
            else
            {
                strictKeys = new HashSet<int>();
                for (int f = r.Start + 1; f < r.End - 1; f++)
                {
                    if (MultiAxis.TryStrictAngles(keys[f].Rotation, spec.Axes, spec.Limits, out var strictAng))
                    {
                        decodedAngles[f] = strictAng;
                        strictKeys.Add(f);
                    }
                }
                double[]? firstStrict = null;
                for (int f = r.Start + 1; f < r.End - 1; f++)
                {
                    if (decodedAngles.TryGetValue(f, out var a)) { firstStrict = a; break; }
                }
                double[]? prevRef = firstStrict;
                for (int f = r.Start + 1; f < r.End - 1; f++)
                {
                    if (decodedAngles.TryGetValue(f, out var existing))
                    {
                        prevRef = existing;
                        continue;
                    }
                    var ang = MultiAxis.ProjectedNeighborAngles(keys[f].Rotation, spec.Axes, prevRef, spec.Limits);
                    decodedAngles[f] = ang;
                    prevRef = ang;
                }
                double[] startRef = decodedAngles[r.Start + 1];
                double[] endRef = decodedAngles[r.End - 2];
                decodedAngles[r.Start] = MultiAxis.ProjectedNeighborAngles(keys[r.Start].Rotation, spec.Axes, startRef, spec.Limits);
                decodedAngles[r.End - 1] = MultiAxis.ProjectedNeighborAngles(keys[r.End - 1].Rotation, spec.Axes, endRef, spec.Limits);
            }

            var last = new double?[spec.Limits.Length];
            for (int f = r.Start; f < r.End; f++)
            {
                bool guard = f == r.Start || f == r.End - 1;
                var angles = decodedAngles[f];
                bool clampedInterior = false;
                for (int k = 0; k < spec.Limits.Length; k++)
                {
                    var limit = spec.Limits[k];
                    double angle = angles[k];
                    if (r.AllowMultiAxisNeighbors && isMulti && !guard && (angle < limit.Min || angle > limit.Max))
                    {
                        angle = Math.Clamp(angle, limit.Min, limit.Max);
                        angles[k] = angle;
                        clampedInterior = true;
                    }
                    else
                    {
                        Require(angle >= limit.Min && angle <= limit.Max, "original outside limits " + spec.Track);
                    }
                    Require(last[k] == null || Math.Abs(angle - last[k]!.Value) < 180, "ambiguous FK turn " + spec.Track);
                    last[k] = angle;
                }
                if (clampedInterior) strictKeys?.Remove(f);
            }

            var group = new BoneGroup(spec.Track, spec.PmxIndex, spec.Limits, spec.Axes, spec.JointIndices,
                Observation.Bone(scene, spec.Track), keys, decodedAngles, strictKeys);
            for (int k = 0; k < spec.Limits.Length; k++)
                joints[spec.JointIndices[k]] = new(spec.Limits[k], spec.Axes[k], group.Read, keys, group, k);
        }
        return (joints, rig);
    }

    internal static Contact Probe(Template scene, SolveRequest r, ContactRequest goal, bool gazeOnly = false,
        IReadOnlySet<int>? selfExcludedBones = null)
    {
        Require(!string.IsNullOrEmpty(goal.Source) &&
            goal.Source.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) &&
            scene.Tracks.ContainsKey(goal.Source), "unknown solve source");
        return new(scene, new(r.Actor, [goal.Source], r.Start, r.End), goal, gazeOnly, selfExcludedBones);
    }

    internal static double Residual(SolveRequest r, ContactFrame measurement) =>
        r.Mode == "contact" ? measurement.Range : measurement.GazeDegrees ??
            throw new InvalidDataException("coincident gaze target");

    internal static SolveOutcome Evaluate(Book book, Template scene, Scope scope, string revision, SolveRequest r)
    {
        Require(r.Revision == revision, "stale solve revision");

        Template workScene = scene;
        BakeKeys? bakeKeys = null;
        object? bakeReport = null;
        int addedKeys = 0;
        if (r.BakeSparse == true)
        {
            var (specs, _) = ValidateStructure(scene, scope, r);
            var bakeTracks = new List<BakeTrack>();
            int bakeStart = Math.Max(1, r.Start);
            foreach (var spec in specs)
            {
                var trackKeys = scene.Tracks[spec.Track].Cast<PmmBoneKeyframe>().ToArray();
                Require(trackKeys.Length > 0 && trackKeys[0].Frame == 0, "unsupported initial key");
                var existing = trackKeys.Select(k => k.Frame).ToHashSet();
                var missing = new List<int>();
                for (int f = bakeStart; f < r.End; f++)
                    if (!existing.Contains(f)) missing.Add(f);
                if (missing.Count > 0)
                    bakeTracks.Add(new(spec.Track, missing.ToArray()));
            }
            if (bakeTracks.Count > 0)
            {
                bakeKeys = new BakeKeys(revision, r.Actor, ModelProfile.ModelHash(scene, r.Actor), bakeTracks.ToArray());
                (workScene, bakeReport, addedKeys) = Splice.Bake(scene, scope, revision, bakeKeys);
                if (addedKeys == 0) bakeReport = null;
            }
        }

        var (joints, rig) = BindWithRig(workScene, scope, r);
        var (coreStart, coreEnd) = CoreRange(r);
        int rampIn = r.RampInFrames ?? 0;
        int rampOut = r.RampOutFrames ?? 0;

        Template searchScene = workScene;
        Joint[] searchJoints = joints;
        if (r.AllowMultiAxisNeighbors)
        {
            var seedEdits = new List<Edit>();
            foreach (var group in Groups(joints))
            {
                if (!group.IsMulti) continue;
                for (int f = coreStart; f <= coreEnd; f++)
                {
                    if (group.IsStrictKey(f)) continue;
                    var seedAngles = group.Angles(f);
                    var stored = group.Keys[f].Rotation;
                    var origQuat = Quaternion.Normalize(stored);
                    var qProj = MultiAxis.Compose(group.Axes, seedAngles, origQuat);
                    if ((qProj - origQuat).LengthSquared() <= 1e-12f || qProj == stored) continue;
                    if (MathF.Abs(qProj.W) <= MultiAxis.HalfTurnDot ||
                        MathF.Abs(Quaternion.Dot(origQuat, qProj)) <= MultiAxis.HalfTurnDot) continue;
                    seedEdits.Add(new(group.Track, f, "localQuaternion", [
                        Plan.CanonicalScalar(qProj.X),
                        Plan.CanonicalScalar(qProj.Y),
                        Plan.CanonicalScalar(qProj.Z),
                        Plan.CanonicalScalar(qProj.W)
                    ]));
                }
            }
            if (seedEdits.Count > 0)
            {
                try
                {
                    var seedBytes = Plan.Apply(workScene, scope, seedEdits.ToArray()).Data;
                    searchScene = workScene.Rebuild(seedBytes);
                    searchJoints = BindWithRig(searchScene, scope, r).Joints;
                }
                catch (Exception ex) when (ex is InvalidDataException or SolveFailure)
                {
                    searchScene = workScene;
                    searchJoints = joints;
                }
            }
        }

        var edits = new List<Edit>();
        var coreEdits = new List<Edit>();
        double[]? coreStartAngles = null;
        double[]? coreEndAngles = null;
        var trials = new List<object>();
        var original = new Dictionary<int, ContactFrame>();
        int maxDegenerateTargetFaces = 0;
        float[]? snappedTargetPoint = null;
        ContactRequest effectiveGoal = r.Goal;
        SolveRequest effectiveRequest = r;
        DirectedFk? directed = null;
        var doc = Observation.ForPlayback(workScene.Doc);
        using (var playback = workScene.Playback(doc, bonesOnly: true))
        {
            Require(r.End - 1 <= playback.DurationFrames, "solve exceeds playback");
            if (r.Goal.SnapToSurface == true)
            {
                Vector3 seedLocal = r.Goal.TargetPoint != null
                    ? new Vector3(r.Goal.TargetPoint)
                    : Vector3.Zero;
                var snapGoal = r.Goal with { TargetPoint = [seedLocal.X, seedLocal.Y, seedLocal.Z], SnapToSurface = null };
                var snapGeom = new ContactGeometry(workScene, new(r.Actor, [r.Goal.Source], r.Start, r.End), snapGoal,
                    gazeOnly: false, selfExcludedBones: rig.SelfExcludedBones);
                playback.Seek(r.Start);
                if (r.Goal.Accessory is int snapProp)
                {
                    var snapPose = Yukiori.Application.MotionEditing.PmmTrackSampling.AccessoryAt(workScene.Doc, snapProp, r.Start);
                    Require(snapPose.ParentModelIndex != r.Actor, "goal depends on solving actor");
                }
                var (targetWorld, mesh) = snapGeom.Target(playback);
                Require(mesh != null && mesh.ValidFaces > 0, "missing or degenerate target geometry");
                if (mesh!.Degenerate > maxDegenerateTargetFaces)
                    maxDegenerateTargetFaces = mesh.Degenerate;
                Require(Matrix4x4.Invert(targetWorld, out var invTargetWorld), "singular contact target");
                var seedWorld = ContactPoint.From(Vector3.Transform(seedLocal, targetWorld));
                var hit = mesh.Probe(seedWorld, r.Goal.Tolerance ?? 0.0);
                Require(hit != null, "missing or degenerate target geometry");
                var closestWorld = new Vector3((float)hit!.Closest.X, (float)hit.Closest.Y, (float)hit.Closest.Z);
                var snappedLocal = Vector3.Transform(closestWorld, invTargetWorld);
                Require(float.IsFinite(snappedLocal.X) && float.IsFinite(snappedLocal.Y) && float.IsFinite(snappedLocal.Z),
                    "nonfinite contact data");
                snappedTargetPoint = [snappedLocal.X, snappedLocal.Y, snappedLocal.Z];
                effectiveGoal = r.Goal with { TargetPoint = snappedTargetPoint, SnapToSurface = null };
                effectiveRequest = r with { Goal = effectiveGoal };
            }

            var probe = Probe(workScene, effectiveRequest, effectiveGoal, gazeOnly: r.Mode == "gaze",
                selfExcludedBones: rig.SelfExcludedBones);
            using var searchPlayback = ReferenceEquals(searchScene, workScene)
                ? null
                : searchScene.Playback(Observation.ForPlayback(searchScene.Doc), bonesOnly: true);
            var searchProbe = searchPlayback == null
                ? null
                : Probe(searchScene, effectiveRequest, effectiveGoal, gazeOnly: r.Mode == "gaze",
                    selfExcludedBones: rig.SelfExcludedBones);
            directed = effectiveRequest.PoseIntent == null
                ? null
                : new DirectedFk(workScene, scope, effectiveRequest, joints, effectiveRequest.PoseIntent, rig.SelfExcludedBones);

            for (int f = r.Start + 1; f < r.End - 1; f++)
            {
                playback.Seek(f);
                var measurement = probe.Sample(playback);
                original.Add(f, measurement);
                bool isCore = f >= coreStart && f <= coreEnd;
                if (effectiveGoal.Accessory is int prop)
                {
                    var pose = Yukiori.Application.MotionEditing.PmmTrackSampling.AccessoryAt(workScene.Doc, prop, f);
                    Require(pose.ParentModelIndex != r.Actor, "goal depends on solving actor");
                }
                if (r.Mode == "contact" && effectiveGoal.TargetWorld == null)
                {
                    Require(measurement.Faces > 0, "missing or degenerate target geometry");
                    if (measurement.Degenerate > maxDegenerateTargetFaces)
                        maxDegenerateTargetFaces = measurement.Degenerate;
                }
                double initial = isCore
                    ? Residual(effectiveRequest, measurement)
                    : (r.Mode == "contact" ? measurement.Range : (measurement.GazeDegrees ?? 0));
                foreach (var joint in joints)
                    if (scope.Locks.Any(g => g.Track == joint.Limit.Track && g.Start <= f && f < g.End))
                        throw new SolveFailure("manual lock " + joint.Limit.Track,
                            new { frame = f, bestMeasured = initial, blocked = joint.Limit, tested = 1 });
                if (!isCore) continue;
                ContactFrame searchMeasurement;
                FkSearch.Pivot[] pivots;
                if (searchPlayback != null)
                {
                    searchPlayback.Seek(f);
                    searchMeasurement = searchProbe!.Sample(searchPlayback);
                    pivots = Pivots(searchJoints, searchPlayback, f);
                }
                else
                {
                    searchMeasurement = measurement;
                    pivots = Pivots(joints, playback, f);
                }
                if (directed != null)
                {
                    directed.Propose(playback, measurement, pivots, trials, searchPlayback);
                    continue;
                }
                var result = FkSearch.Find(searchMeasurement, pivots, effectiveRequest);
                trials.Add(new { frame = f, result });
                if (f == coreStart) coreStartAngles = result.Angles;
                if (f == coreEnd) coreEndAngles = result.Angles;
                coreEdits.AddRange(BuildEdits(joints, f, result.Angles));
            }
            if (directed != null)
            {
                edits.AddRange(directed.Select(trials, playback));
            }
            else
            {
                if (rampIn > 0)
                {
                    var startGuard = FrameAngles(joints, r.Start);
                    for (int f = r.Start + 1; f < coreStart; f++)
                    {
                        double s = Smoothstep(f - r.Start, rampIn);
                        var blended = BlendAngles(joints, startGuard, coreStartAngles!, s);
                        edits.AddRange(BuildEdits(joints, f, blended));
                    }
                }
                edits.AddRange(coreEdits);
                if (rampOut > 0)
                {
                    var endGuard = FrameAngles(joints, r.End - 1);
                    for (int f = coreEnd + 1; f < r.End - 1; f++)
                    {
                        double s = Smoothstep(f - coreEnd, rampOut);
                        var blended = BlendAngles(joints, coreEndAngles!, endGuard, s);
                        edits.AddRange(BuildEdits(joints, f, blended));
                    }
                }
            }
        }

        if (edits.Count == 0)
        {
            var worst = original.Values
                .Where(m => m.Frame >= coreStart && m.Frame <= coreEnd)
                .MaxBy(m => Residual(effectiveRequest, m))!;
            throw new SolveFailure(Residual(effectiveRequest, worst) > r.MaxError ? "target not reached" : "no FK change",
                new { worst.Frame, bestMeasured = Residual(effectiveRequest, worst), limits = r.Joints, trials });
        }
        (byte[] Data, List<object> Changes) applied;
        try { applied = Plan.Apply(workScene, scope, edits.ToArray()); }
        catch (InvalidDataException ex) when (ex.Message is "ambiguous half turn" or "ambiguous rotation arc")
        {
            throw new SolveFailure(ex.Message, new { edits, trials });
        }
        var (data, changes) = applied;
        var candidate = workScene.Rebuild(data);
        var audit = FkAudit.CheckDetailed(workScene, candidate, effectiveRequest, joints, original, trials,
            subordinateIkSubtree: rig.SubordinateIkSubtree, selfExcludedBones: rig.SelfExcludedBones);
        directed?.Verify(candidate, trials);
        var step = addedKeys > 0
            ? new Step(null, null, Bake: new BakeStep(bakeKeys!, edits.ToArray(), Hash(data)))
            : new Step(edits.ToArray(), null);
        var next = book with { History = [.. book.History, step] };
        string nextRevision = Hash(Encode(next));
        string token = Hash(Encode(new { revision, request = r, nextRevision }));
        string pmIn = Hash(scene.Bytes), pmOut = Hash(data);
        bool substitutedSavedLight = doc != workScene.Doc;
        int degenerateFaces = Math.Max(maxDegenerateTargetFaces, audit.DegenerateTargetFaces);
        string[]? warnings = degenerateFaces > 0 ? [DegenerateTargetWarning(degenerateFaces)] : null;
        var report = new SolveReport(revision, token, nextRevision, r, changes, trials, audit.Report,
            substitutedSavedLight,
            substitutedSavedLight ? Observation.StartupLightWarning : null,
            pmIn, pmOut,
            addedKeys > 0 ? bakeReport : null,
            degenerateFaces > 0 ? degenerateFaces : null,
            warnings,
            snappedTargetPoint);
        var summary = new
        {
            revision, token, nextRevision, actor = r.Actor, mode = r.Mode,
            start = r.Start, end = r.End, jointCount = r.Joints.Length,
            editCount = changes.Count, addedKeys,
            peakError = audit.PeakError, changedWorldBoneCount = audit.ChangedWorldBoneCount,
            pmIn, pmOut, substitutedSavedLight
        };
        return new(next, data, nextRevision, token, report, summary, audit.PeakError, snappedTargetPoint);
    }

    public static void Run(string[] args, ExternalPmx? selection = null, CliReport? cli = null)
    {
        var (book, scene, scope, revision) = Open(args[1], selection, cli);
        cli?.At("request", 2, jsonInput: true);
        var r = Load<SolveRequest>(args[2]);
        cli?.At("solve", 2);
        var outcome = Evaluate(book, scene, scope, revision, r);
        if (args[0] == "solve-apply")
        {
            cli?.At("approval", 3);
            Require(args[3] == outcome.Token, "stale solve preview");
            cli?.At("save", 4);
            Save(args[1], args[4], outcome.NextBook);
        }
        if (cli == null) Print(outcome.Report);
        else cli.Success(outcome.Summary);
    }
}
