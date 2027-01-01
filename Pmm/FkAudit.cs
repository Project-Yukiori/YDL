using System.Text.Json.Serialization;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;

static class FkAudit
{
    // Keep the stored quaternion when keyed. Otherwise evaluate the same
    // local track as playback, without a world/parent inverse round trip.
    internal static double[] GroupNeighbor(Template scene, FkSolve.BoneGroup group, int f, Lazy<MotionClip> clip,
        bool allowMultiAxisNeighbors = false, double? referenceAngle = null)
    {
        var track = scene.Tracks[group.Track].Cast<PmmBoneKeyframe>();
        var key = track.SingleOrDefault(k => k.Frame == f);
        if (!group.IsMulti)
        {
            var axis = group.Axes[0];
            var limit = group.Limits[0];
            if (allowMultiAxisNeighbors)
            {
                double reference = referenceAngle ?? 0;
                if (key != null) return [Hinge.ProjectedNeighborAngle(key.Rotation, axis, reference, limit)];
                var left = track.Where(k => k.Frame < f).MaxBy(k => k.Frame);
                var right = track.Where(k => k.Frame > f).MinBy(k => k.Frame);
                if (left != null) Hinge.ValidateUnitKey(left.Rotation);
                if (right != null) Hinge.ValidateUnitKey(right.Rotation);
                var name = scene.Bound(group.Track).PmxName;
                var local = clip.Value.Tracks.Single(t => t.BoneName == name);
                var pose = CharacterAnimator.EvaluateTrack(local, f, clip.Value.CurveOwnership, null);
                return [Hinge.ProjectedNeighborAngle(pose.Rotation, axis, reference, limit)];
            }
            if (key != null) return [Hinge.Angle(key.Rotation, axis, limit)];
            // Validate both source keys before interpolation can hide a small
            // swing. The interpolated sample itself is never written to PMM.
            var leftStrict = track.Where(k => k.Frame < f).MaxBy(k => k.Frame);
            var rightStrict = track.Where(k => k.Frame > f).MinBy(k => k.Frame);
            if (leftStrict != null) Hinge.Angle(leftStrict.Rotation, axis);
            if (rightStrict != null) Hinge.Angle(rightStrict.Rotation, axis);
            var strictName = scene.Bound(group.Track).PmxName;
            var strictLocal = clip.Value.Tracks.Single(t => t.BoneName == strictName);
            var strictPose = CharacterAnimator.EvaluateTrack(strictLocal, f, clip.Value.CurveOwnership, null);
            return [Hinge.SampleAngle(strictPose.Rotation, axis, limit)];
        }
        if (key != null) return MultiAxis.Angles(key.Rotation, group.Axes, group.Limits);
        var mLeft = track.Where(k => k.Frame < f).MaxBy(k => k.Frame);
        var mRight = track.Where(k => k.Frame > f).MinBy(k => k.Frame);
        if (mLeft != null) MultiAxis.Angles(mLeft.Rotation, group.Axes, group.Limits);
        if (mRight != null) MultiAxis.Angles(mRight.Rotation, group.Axes, group.Limits);
        var mName = scene.Bound(group.Track).PmxName;
        var mLocal = clip.Value.Tracks.Single(t => t.BoneName == mName);
        var mPose = CharacterAnimator.EvaluateTrack(mLocal, f, clip.Value.CurveOwnership, null);
        return MultiAxis.SampleAngles(mPose.Rotation, group.Axes, group.Limits);
    }

    internal static double Neighbor(Template scene, FkSolve.Joint joint, int f, Lazy<MotionClip> clip,
        bool allowMultiAxisNeighbors = false, double? referenceAngle = null)
    {
        if (joint.Group is { IsMulti: true } g)
            return GroupNeighbor(scene, g, f, clip, allowMultiAxisNeighbors, referenceAngle)[joint.AxisIndex];
        var group = joint.Group ?? new FkSolve.BoneGroup(joint.Limit.Track, joint.Limit.PmxIndex,
            [joint.Limit], [joint.Axis], [0], joint.Read, joint.Keys);
        return GroupNeighbor(scene, group, f, clip, allowMultiAxisNeighbors, referenceAngle)[0];
    }

    internal static double[] Neighbors(Template scene, FkSolve.Joint[] joints, int f, Lazy<MotionClip> clip,
        bool allowMultiAxisNeighbors = false, double[]? referenceAngles = null)
    {
        var values = new double[joints.Length];
        foreach (var group in FkSolve.Groups(joints))
        {
            double? referenceAngle = !group.IsMulti && referenceAngles != null
                ? referenceAngles[group.JointIndices[0]]
                : null;
            var sample = GroupNeighbor(scene, group, f, clip, allowMultiAxisNeighbors, referenceAngle);
            for (int k = 0; k < group.JointIndices.Length; k++)
                values[group.JointIndices[k]] = sample[k];
        }
        return values;
    }

    static object AxisMotion(JointLimit limit, System.Numerics.Vector3 axis, double[] original, double[] angles,
        double? prevNeighbor, double? nextNeighbor, SolveRequest r)
    {
        static double[] Diff(double[] a) => a.Zip(a.Skip(1), (x, y) => y - x).ToArray();
        static double Peak(double[] a) => a.Max(x => Math.Abs(x));
        var velocity = Diff(angles);
        var beforeSteps = Diff(original);
        var whole = velocity;
        if (prevNeighbor is double before)
        {
            double entry = angles[0] - before;
            whole = [entry, ..whole];
            beforeSteps = [entry, ..beforeSteps];
        }
        if (nextNeighbor is double after)
        {
            double exit = after - angles[^1];
            whole = [..whole, exit];
            beforeSteps = [..beforeSteps, exit];
        }
        double step = Peak(velocity), acceleration = Peak(Diff(whole));
        if (angles.Any(a => a < limit.Min || a > limit.Max) || step >= 180 ||
            step > r.MaxStep || acceleration > r.MaxAcceleration)
            throw new SolveFailure("FK range or continuity budget", new { Limit = limit, step, acceleration, angles });
        return new
        {
            limit.Track, basis = ModelProfile.V(axis), original, angles,
            stepBefore = Peak(Diff(original)), step, accelerationBefore = Peak(Diff(beforeSteps)), acceleration,
            stepsWithNeighbors = whole, accelerationSeries = Diff(whole)
        };
    }

    static object[] Motions(Template after, FkSolve.Joint[] joints, SolveRequest r, uint duration, Lazy<MotionClip> clip)
    {
        var result = new object[joints.Length];
        foreach (var group in FkSolve.Groups(joints))
        {
            var track = after.Tracks[group.Track].Cast<PmmBoneKeyframe>();
            var keys = track.Where(k => k.Frame >= r.Start && k.Frame < r.End).ToArray();
            double? prevRef = !group.IsMulti ? joints[group.JointIndices[0]].Angle(r.Start) : null;
            double? nextRef = !group.IsMulti ? joints[group.JointIndices[0]].Angle(r.End - 1) : null;
            double[]? prevNeighbor = r.Start > 0
                ? GroupNeighbor(after, group, r.Start - 1, clip, r.AllowMultiAxisNeighbors, prevRef)
                : null;
            double[]? nextNeighbor = r.End <= duration
                ? GroupNeighbor(after, group, r.End, clip, r.AllowMultiAxisNeighbors, nextRef)
                : null;
            if (!group.IsMulti)
            {
                int idx = group.JointIndices[0];
                var joint = joints[idx];
                double[] angles = keys.Select(k => Hinge.Angle(k.Rotation, joint.Axis, joint.Limit)).ToArray();
                double[] original = keys.Select(k => joint.Angle(k.Frame)).ToArray();
                result[idx] = AxisMotion(joint.Limit, joint.Axis, original, angles,
                    prevNeighbor?[0], nextNeighbor?[0], r);
                continue;
            }
            var afterByFrame = keys.Select(k => MultiAxis.Angles(k.Rotation, group.Axes, group.Limits)).ToArray();
            var origByFrame = keys.Select(k => group.Angles(k.Frame)).ToArray();
            for (int k = 0; k < group.JointIndices.Length; k++)
            {
                int idx = group.JointIndices[k];
                double[] angles = afterByFrame.Select(a => a[k]).ToArray();
                double[] original = origByFrame.Select(a => a[k]).ToArray();
                result[idx] = AxisMotion(group.Limits[k], group.Axes[k], original, angles,
                    prevNeighbor?[k], nextNeighbor?[k], r);
            }
        }
        return result;
    }

    internal static object Watch(ContactFrame a, ContactFrame b, ContactRequest request)
    {
        var old = request.Vertex == null ? a.AnchorHit : a.VertexHit;
        var current = request.Vertex == null ? b.AnchorHit : b.VertexHit;
        var p = request.Vertex == null ? a.Anchor : a.Vertex;
        var q = request.Vertex == null ? b.Anchor : b.Vertex;
        Require(old != null && current != null && p != null && q != null, "missing protected geometry");
        double drift = (q!.Value-p!.Value).Length();
        double tolerance = request.Tolerance ?? 0.0;
        if (drift > tolerance || old!.NearSurface && !current!.NearSurface ||
            current!.Penetrating == true && (old.Penetrating != true || current.Distance > old.Distance) ||
            old.Penetrating != null && current.Penetrating == null)
            throw new SolveFailure("protected point regression", new { a.Frame, request, drift, old, current });
        return new { request.Source, request.Vertex, drift, before = old, after = current };
    }

    internal static bool MeetsGoal(SolveRequest r, ContactFrame current, double error)
    {
        if (error > r.MaxError) return false;
        if (r.Mode != "contact") return true;
        double tolerance = r.Goal.Tolerance ?? 0.0;
        if (r.Goal.TargetWorld != null)
            return r.Goal.Vertex == null ||
                (current.Vertex != null && (current.Vertex.Value - current.Target).Length() <= tolerance);
        bool missedVertex = r.Goal.Vertex != null && (current.VertexHit?.NearSurface != true ||
            current.Vertex == null || (current.Vertex.Value - current.Target).Length() > tolerance);
        return current.AnchorHit?.NearSurface == true && !missedVertex;
    }

    sealed record AuditReport(
        object[] Motion,
        List<object> Review,
        double PeakError,
        SortedSet<string> ChangedWorldBones,
        List<double> UnchangedGuards,
        string Interpolation,
        string[] Unknown,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? DegenerateTargetFaces = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string[]? Warnings = null);

    internal sealed record AuditOutcome(object Report, double PeakError, int ChangedWorldBoneCount, int DegenerateTargetFaces = 0);

    public static object Check(Template before, Template after, SolveRequest r, FkSolve.Joint[] joints,
        Dictionary<int,ContactFrame> original, List<object> trials, int? contactFrame = null) =>
        CheckDetailed(before, after, r, joints, original, trials, contactFrame).Report;

    internal static AuditOutcome CheckDetailed(Template before, Template after, SolveRequest r, FkSolve.Joint[] joints,
        Dictionary<int,ContactFrame> original, List<object> trials, int? contactFrame = null,
        IReadOnlySet<int>? subordinateIkSubtree = null, IReadOnlySet<int>? selfExcludedBones = null)
    {
        using var a = before.Playback(Observation.ForPlayback(before.Doc), bonesOnly:true);
        using var b = after.Playback(Observation.ForPlayback(after.Doc), bonesOnly:true);
        Require(a.DurationFrames == b.DurationFrames, "changed duration");
        var probe = FkSolve.Probe(after, r, r.Goal, gazeOnly: r.Mode == "gaze", selfExcludedBones: selfExcludedBones);
        var guards = (r.Protect ?? []).Select(p => (p,
            left: FkSolve.Probe(before, r, p, selfExcludedBones: selfExcludedBones),
            right: FkSolve.Probe(after, r, p, selfExcludedBones: selfExcludedBones))).ToArray();
        var review = new List<object>();
        var changed = new SortedSet<string>();
        var outside = new List<double>();
        var allowedRoots = joints.Select(j => j.Limit.PmxIndex).ToHashSet();
        foreach (string follower in r.AllowAppendFollowers ?? [])
            allowedRoots.Add(before.Bound(follower).PmxIndex);
        var model = before.Models[r.Actor].Model;
        int boneCount = model.Bones.Count;
        bool InChain(int i)
        {
            if (subordinateIkSubtree != null && subordinateIkSubtree.Contains(i)) return true;
            int steps = 0;
            while ((uint)i < (uint)boneCount && steps++ <= boneCount)
            {
                if (allowedRoots.Contains(i)) return true;
                i = model.Bones[i].ParentIndex;
            }
            return false;
        }
        var tracks = before.Doc.Models.SelectMany(m => Enumerable.Range(0,m.BoneNames.Count).Select(i =>
        {
            string id = $"m{m.Index}/b{i}";
            return (actor:m.Index, bone:i, id, allowed:m.Index == r.Actor && InChain(before.Bound(id).PmxIndex));
        })).ToArray();
        var samples = Enumerable.Range(r.Start,r.End-r.Start).Select(f => (double)f).ToList();
        if (r.Start > 0) samples.Insert(0,r.Start-.5);
        if (r.End <= a.DurationFrames) samples.Add(r.End-.5);
        double peakError = 0;
        int maxDegenerateTargetFaces = 0;
        foreach (double t in samples)
        {
            a.Seek(t);
            b.Seek(t);
            bool guard = t <= r.Start || t >= r.End-1;
            foreach (var (actor,bone,id,allowed) in tracks)
            {
                if (a.GetBoneWorldTransform(actor,bone) == b.GetBoneWorldTransform(actor,bone)) continue;
                Require(!guard && allowed, "unexpected world change " + id);
                changed.Add(id);
            }
            Require(a.Camera.Equals(b.Camera), "affected camera");
            foreach (var prop in before.Doc.Accessories)
            {
                var pose = PmmTrackSampling.AccessoryAt(before.Doc, prop.Index,t);
                if (pose.ParentModelIndex == r.Actor && pose.Visible)
                    Require(a.GetBoneWorldTransform(r.Actor,pose.ParentBoneIndex) ==
                        b.GetBoneWorldTransform(r.Actor,pose.ParentBoneIndex), "affected attached accessory");
            }
            if (guard) { outside.Add(t); continue; }
            if (contactFrame.HasValue && t!=contactFrame.Value) continue;
            var old = original[(int)t];
            var current = probe.Sample(b);
            Require(current.Target == old.Target, "moving target changed by candidate");
            if (r.Mode == "contact" && r.Goal.TargetWorld == null)
                maxDegenerateTargetFaces = Math.Max(maxDegenerateTargetFaces, Math.Max(old.Degenerate, current.Degenerate));
            double error = FkSolve.Residual(r,current);
            peakError = Math.Max(peakError,error);
            if (!MeetsGoal(r,current,error))
                throw new SolveFailure("target not reached", new
                {
                    frame = t, bestMeasured = Math.Min(FkSolve.Residual(r,old),error), error,
                    current.AnchorHit, current.VertexHit, limits = r.Joints, trials
                });
            var protectedPoints = guards.Select(g => Watch(g.left.Sample(a),g.right.Sample(b),g.p)).ToArray();
            review.Add(new { frame = t, error, before = old, after = current, protectedPoints });
        }
        var clip = new Lazy<MotionClip>(() => MmdBoneMotionAdapter.Convert(
            b.Plan.Models.Single(m => m.Source.Index == r.Actor).Motion));
        var motion = Motions(after, joints, r, b.DurationFrames, clip);
        string[]? warnings = maxDegenerateTargetFaces > 0
            ? [FkSolve.DegenerateTargetWarning(maxDegenerateTargetFaces)]
            : null;
        var report = new AuditReport(
            motion, review, peakError, changed, outside,
            "dense keys, both endpoints fixed; rotation bytes only",
            ["unprobed contact, torso overlap and foot slip", "visibility", "physics", "lighting", "external player"],
            maxDegenerateTargetFaces > 0 ? maxDegenerateTargetFaces : null,
            warnings);
        return new(report, peakError, changed.Count, maxDegenerateTargetFaces);
    }
}
