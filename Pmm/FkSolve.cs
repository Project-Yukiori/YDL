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
    string[]? AllowAppendFollowers = null);
sealed class SolveFailure(string message, object evidence) : Exception(message)
{
    public object Evidence { get; } = evidence;
}
internal sealed record SolveOutcome(Book NextBook, byte[] Bytes, string NextRevision, string Token, object Report, object Summary);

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
        string[]? Warnings = null);

    internal static string DegenerateTargetWarning(int count) =>
        $"Skipped {count} degenerate target triangle(s); contact distance evaluated over valid triangles only (interior penetration unproven).";

    internal sealed record BoneGroup(
        string Track,
        int PmxIndex,
        JointLimit[] Limits,
        Vector3[] Axes,
        int[] JointIndices,
        Func<PmmProjectPlayback, Pose> Read,
        Dictionary<int, PmmBoneKeyframe> Keys)
    {
        public bool IsMulti => Axes.Length > 1;
        public double[] Angles(int f) => IsMulti
            ? MultiAxis.Angles(Keys[f].Rotation, Axes, Limits)
            : [Hinge.Angle(Keys[f].Rotation, Axes[0], Limits[0])];
    }

    internal record Joint(JointLimit Limit, Vector3 Axis, Func<PmmProjectPlayback, Pose> Read,
        Dictionary<int, PmmBoneKeyframe> Keys, BoneGroup? Group = null, int AxisIndex = 0)
    {
        public double Angle(int f) => Group is { IsMulti: true } g
            ? g.Angles(f)[AxisIndex]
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
            if (!anyDiff) continue;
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

    // Matches Yukiori 6ee0d338 (PmxCharacterRigAdapter.cs:32): MMD 9.32 treats unassigned (-1) or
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
            if (lo < hi) return true;
            if (lo == a.Frame && a.Weight != 0f) return true;
            if (lo == b.Frame && b.Weight != 0f) return true;
        }
        return false;
    }

    internal static void RequireIndependent(Template scene, SolveRequest r, Scope? scope = null)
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
        var allowedFollowerSubtree = new HashSet<int>();
        if (allowedFollowerPmx.Count > 0)
        {
            for (int i = 0; i < boneCount; i++)
                if (HitsAny(i, allowedFollowerPmx)) allowedFollowerSubtree.Add(i);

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
                        if (overlappingLocks.Contains(trackId) &&
                            allowedFollowerSubtree.Contains(scene.Bound(trackId).PmxIndex))
                            throw new InvalidDataException("invalid append follower");
                    }
                }
            }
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
            var tokens = unauthorizedExternal.Select(FormatToken).OrderBy(t => t, StringComparer.Ordinal).ToArray();
            string joined = tokens.Length <= 8
                ? string.Join(", ", tokens)
                : string.Join(", ", tokens.Take(8)) + ", ...";
            throw new InvalidDataException($"requires independent FK rig (external append dependent: {joined})");
        }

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

        for (int c = 0; c < boneCount; c++)
        {
            var bone = model.Bones[c];
            if ((bone.Flags & PmxBoneFlags.Ik) == 0) continue;
            bool Touches(int idx) => (uint)idx < (uint)boneCount &&
                (evalClosure.Contains(idx) || descendants.Contains(idx) || affected.Contains(idx) ||
                 allowedFollowerSubtree.Contains(idx));
            if (Touches(c) || Touches(bone.IkTargetBoneIndex) || bone.IkLinks.Any(link => Touches(link.BoneIndex)))
                throw new InvalidDataException("requires independent FK rig (ik coupled)");
        }

        int morphCount = model.Morphs.Count;
        if (morphCount > 0)
        {
            var morphCheckedBones = new HashSet<int>(evalClosure);
            morphCheckedBones.UnionWith(affected);
            morphCheckedBones.UnionWith(allowedFollowerSubtree);
            bool anyBoneMorphHitsScope = false;
            for (int mi = 0; mi < morphCount; mi++)
            {
                var morph = model.Morphs[mi];
                if (morph.Type == PmxMorphType.Bone && morph.BoneOffsets.Any(o => morphCheckedBones.Contains(o.BoneIndex)))
                {
                    anyBoneMorphHitsScope = true;
                    break;
                }
            }
            if (anyBoneMorphHitsScope)
            {
                int winStart = Math.Max(0, r.Start - 1);
                int winEnd = r.End;
                var activeMorph = new bool[morphCount];
                var morphQueue = new Queue<int>();
                for (int slot = 0; slot < pmmModel.MorphNames.Count; slot++)
                {
                    string trackId = $"m{r.Actor}/f{slot}";
                    if (!scene.TryBound(trackId, out var bound) || bound == null) continue;
                    int pmxIdx = bound.PmxIndex;
                    if ((uint)pmxIdx < (uint)morphCount &&
                        scene.Tracks.TryGetValue(trackId, out var rawKeys) &&
                        IsMorphTrackNonZeroInWindow(rawKeys, winStart, winEnd) &&
                        !activeMorph[pmxIdx])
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
                        morph.BoneOffsets.Any(o => morphCheckedBones.Contains(o.BoneIndex)))
                        throw new InvalidDataException("requires independent FK rig (bone morph coupled)");
                }
            }
        }

        int opWindowStart = Math.Max(0, r.Start - 1), opWindowEnd = r.End;
        for (int s = 0; s < pmmModel.OutsideParentSubjectBoneIndices.Count; s++)
        {
            if (!IsOutsideParentSlotActive(pmmModel, s, opWindowStart, opWindowEnd)) continue;
            int subj = pmmModel.OutsideParentSubjectBoneIndices[s];
            Require(subj >= 0 && (uint)subj < (uint)pmmModel.BoneNames.Count, "unsupported outside parents or physics");
            int pmxIdx = scene.Bound($"m{r.Actor}/b{subj}").PmxIndex;
            Require(!evalClosure.Contains(pmxIdx) && !descendants.Contains(pmxIdx) &&
                !affected.Contains(pmxIdx) && !allowedFollowerSubtree.Contains(pmxIdx),
                "unsupported outside parents or physics");
        }

        void CheckOutsideParent(PmmOutsideParent op)
        {
            if (op.ModelIndex != r.Actor) return;
            Require(op.BoneIndex >= 0 && (uint)op.BoneIndex < (uint)pmmModel.BoneNames.Count,
                "unsupported outside parents or physics");
            int pmxIdx = scene.Bound($"m{r.Actor}/b{op.BoneIndex}").PmxIndex;
            Require(!affected.Contains(pmxIdx) && !allowedFollowerSubtree.Contains(pmxIdx),
                "unsupported outside parents or physics");
        }

        foreach (var m in scene.Doc.Models)
            foreach (var op in OutsideParentsInWindow(m, opWindowStart, opWindowEnd))
                CheckOutsideParent(op);
    }

    static GroupSpec[] ValidateStructure(Template scene, Scope scope, SolveRequest r)
    {
        Require(scope.AllowsActor(r.Actor) && r.Start >= scope.Start && r.End <= scope.End &&
            r.End-r.Start >= 3 && r.Start >= 0 && r.End > r.Start, "invalid solve window or actor");
        Require(r.Mode is "contact" or "gaze" && r.Iterations > 0 &&
            new[] { r.MaxError, r.MaxStep, r.MaxAcceleration }.All(n => double.IsFinite(n) && n >= 0),
            "invalid solve budget");
        if (r.Goal == null || string.IsNullOrEmpty(r.Goal.Source) || r.Joints == null ||
            r.Joints.Any(j => j == null || string.IsNullOrEmpty(j.Track)))
            throw new InvalidDataException("invalid distal chain");
        Require(r.Joints.Length is >= 1 and <= 6 &&
            r.Joints.Select(j => j.Track).Distinct().Count() is >= 1 and <= 4, "invalid distal chain");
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
            Require(r.Goal.TargetWorld == null, "targetWorld is only supported in gaze mode");
            Require(r.Goal.TargetPoint != null, "invalid contact vector");
            if (r.Goal.Tolerance is not double tol)
                throw new InvalidDataException("missing contact tolerance");
            Require(tol >= 0 && double.IsFinite(tol), "invalid contact tolerance");
            Require(r.MaxError <= tol, "contact error exceeds contact band");
        }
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

        RequireIndependent(scene, r, scope);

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
        return specs;
    }

    internal static Joint[] Bind(Template scene, Scope scope, SolveRequest r)
    {
        var specs = ValidateStructure(scene, scope, r);
        var joints = new Joint[r.Joints.Length];
        foreach (var spec in specs)
        {
            var keys = scene.Tracks[spec.Track].Cast<PmmBoneKeyframe>().Where(k => k.Frame >= r.Start && k.Frame < r.End)
                .ToDictionary(k => k.Frame);
            Require(keys.Count == r.End - r.Start, "missing FK key or boundary guard " + spec.Track);
            var group = new BoneGroup(spec.Track, spec.PmxIndex, spec.Limits, spec.Axes, spec.JointIndices,
                Observation.Bone(scene, spec.Track), keys);
            var last = new double?[spec.Limits.Length];
            foreach (int f in keys.Keys.Order())
            {
                var angles = group.Angles(f);
                for (int k = 0; k < spec.Limits.Length; k++)
                {
                    var limit = spec.Limits[k];
                    double angle = angles[k];
                    Require(angle >= limit.Min && angle <= limit.Max, "original outside limits " + spec.Track);
                    Require(last[k] == null || Math.Abs(angle - last[k]!.Value) < 180, "ambiguous FK turn " + spec.Track);
                    last[k] = angle;
                }
            }
            for (int k = 0; k < spec.Limits.Length; k++)
                joints[spec.JointIndices[k]] = new(spec.Limits[k], spec.Axes[k], group.Read, keys, group, k);
        }
        return joints;
    }

    internal static Contact Probe(Template scene, SolveRequest r, ContactRequest goal, bool gazeOnly = false)
    {
        Require(!string.IsNullOrEmpty(goal.Source) &&
            goal.Source.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) &&
            scene.Tracks.ContainsKey(goal.Source), "unknown solve source");
        return new(scene, new(r.Actor, [goal.Source], r.Start, r.End), goal, gazeOnly);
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
            var specs = ValidateStructure(scene, scope, r);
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

        var joints = Bind(workScene, scope, r);
        var probe = Probe(workScene, r, r.Goal, gazeOnly: r.Mode == "gaze");
        var directed = r.PoseIntent == null ? null : new DirectedFk(workScene, scope, r, joints, r.PoseIntent);
        var edits = new List<Edit>();
        var trials = new List<object>();
        var original = new Dictionary<int,ContactFrame>();
        int maxDegenerateTargetFaces = 0;
        var doc = Observation.ForPlayback(workScene.Doc);
        using (var playback = workScene.Playback(doc, bonesOnly:true))
        {
            Require(r.End-1 <= playback.DurationFrames, "solve exceeds playback");
            for (int f = r.Start+1; f < r.End-1; f++)
            {
                playback.Seek(f);
                var measurement = probe.Sample(playback);
                original.Add(f, measurement);
                double initial = Residual(r, measurement);
                if (r.Goal.Accessory is int prop)
                {
                    var pose = Yukiori.Application.MotionEditing.PmmTrackSampling.AccessoryAt(workScene.Doc, prop, f);
                    Require(pose.ParentModelIndex != r.Actor, "goal depends on solving actor");
                }
                if (r.Mode == "contact")
                {
                    Require(measurement.Faces > 0, "missing or degenerate target geometry");
                    if (measurement.Degenerate > maxDegenerateTargetFaces)
                        maxDegenerateTargetFaces = measurement.Degenerate;
                }
                foreach (var joint in joints)
                    if (scope.Locks.Any(g => g.Track == joint.Limit.Track && g.Start <= f && f < g.End))
                        throw new SolveFailure("manual lock " + joint.Limit.Track,
                            new { frame = f, bestMeasured = initial, blocked = joint.Limit, tested = 1 });
                var pivots = Pivots(joints, playback, f);
                if (directed != null)
                {
                    directed.Propose(playback,measurement,pivots,trials);
                    continue;
                }
                var result = FkSearch.Find(measurement, pivots, r);
                trials.Add(new { frame = f, result });
                edits.AddRange(BuildEdits(joints, f, result.Angles));
            }
            if (directed != null) edits.AddRange(directed.Select(trials, playback));
        }

        if (edits.Count == 0)
        {
            var worst = original.Values.MaxBy(m => Residual(r,m))!;
            throw new SolveFailure(Residual(r,worst) > r.MaxError ? "target not reached" : "no FK change",
                new { worst.Frame, bestMeasured = Residual(r,worst), limits = r.Joints, trials });
        }
        (byte[] Data, List<object> Changes) applied;
        try { applied = Plan.Apply(workScene, scope, edits.ToArray()); }
        catch (InvalidDataException ex) when (ex.Message is "ambiguous half turn" or "ambiguous rotation arc")
        {
            throw new SolveFailure(ex.Message, new { edits, trials });
        }
        var (data, changes) = applied;
        var candidate = workScene.Rebuild(data);
        var audit = FkAudit.CheckDetailed(workScene, candidate, r, joints, original, trials);
        directed?.Verify(candidate, trials);
        var step = addedKeys > 0
            ? new Step(null, null, Bake: new BakeStep(bakeKeys!, edits.ToArray(), Hash(data)))
            : new Step(edits.ToArray(), null);
        var next = book with { History = [..book.History, step] };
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
            warnings);
        var summary = new
        {
            revision, token, nextRevision, actor = r.Actor, mode = r.Mode,
            start = r.Start, end = r.End, jointCount = r.Joints.Length,
            editCount = changes.Count, addedKeys,
            peakError = audit.PeakError, changedWorldBoneCount = audit.ChangedWorldBoneCount,
            pmIn, pmOut, substitutedSavedLight
        };
        return new(next, data, nextRevision, token, report, summary);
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
