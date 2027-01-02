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
        bool allowMultiAxisNeighbors = false, double[]? referenceAngles = null)
    {
        var track = scene.Tracks[group.Track].Cast<PmmBoneKeyframe>();
        var key = track.SingleOrDefault(k => k.Frame == f);
        if (!group.IsMulti)
        {
            var axis = group.Axes[0];
            var limit = group.Limits[0];
            if (allowMultiAxisNeighbors)
            {
                double reference = referenceAngles != null && referenceAngles.Length > 0 ? referenceAngles[0] : 0;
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
            try
            {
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
            catch (InvalidDataException ex) when (ex.Message == Hinge.SingleAxisKeyError)
            {
                throw new InvalidDataException(Hinge.SingleAxisBoundaryHintError);
            }
        }
        if (allowMultiAxisNeighbors)
        {
            if (key != null) return MultiAxis.ProjectedNeighborAngles(key.Rotation, group.Axes, referenceAngles, group.Limits);
            var mLeftProj = track.Where(k => k.Frame < f).MaxBy(k => k.Frame);
            var mRightProj = track.Where(k => k.Frame > f).MinBy(k => k.Frame);
            if (mLeftProj != null) MultiAxis.ValidateUnitKey(mLeftProj.Rotation);
            if (mRightProj != null) MultiAxis.ValidateUnitKey(mRightProj.Rotation);
            var mNameProj = scene.Bound(group.Track).PmxName;
            var mLocalProj = clip.Value.Tracks.Single(t => t.BoneName == mNameProj);
            var mPoseProj = CharacterAnimator.EvaluateTrack(mLocalProj, f, clip.Value.CurveOwnership, null);
            return MultiAxis.ProjectedNeighborAngles(mPoseProj.Rotation, group.Axes, referenceAngles, group.Limits);
        }
        try
        {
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
        catch (InvalidDataException ex) when (ex.Message == MultiAxis.MultiAxisKeyError)
        {
            throw new InvalidDataException(MultiAxis.MultiAxisBoundaryHintError);
        }
    }

    internal static double Neighbor(Template scene, FkSolve.Joint joint, int f, Lazy<MotionClip> clip,
        bool allowMultiAxisNeighbors = false, double? referenceAngle = null)
    {
        if (joint.Group is { IsMulti: true } g)
            return GroupNeighbor(scene, g, f, clip, allowMultiAxisNeighbors, null)[joint.AxisIndex];
        var group = joint.Group ?? new FkSolve.BoneGroup(joint.Limit.Track, joint.Limit.PmxIndex,
            [joint.Limit], [joint.Axis], [0], joint.Read, joint.Keys);
        double[]? refArr = referenceAngle is double r ? [r] : null;
        return GroupNeighbor(scene, group, f, clip, allowMultiAxisNeighbors, refArr)[0];
    }

    internal static double[] Neighbors(Template scene, FkSolve.Joint[] joints, int f, Lazy<MotionClip> clip,
        bool allowMultiAxisNeighbors = false, double[]? referenceAngles = null)
    {
        var values = new double[joints.Length];
        foreach (var group in FkSolve.Groups(joints))
        {
            double[]? groupRef = referenceAngles != null
                ? group.JointIndices.Select(i => referenceAngles[i]).ToArray()
                : null;
            var sample = GroupNeighbor(scene, group, f, clip, allowMultiAxisNeighbors, groupRef);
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

    static double QuaternionGeodesicDegrees(System.Numerics.Quaternion a, System.Numerics.Quaternion b)
    {
        double la = Math.Sqrt((double)a.X * a.X + (double)a.Y * a.Y + (double)a.Z * a.Z + (double)a.W * a.W);
        double lb = Math.Sqrt((double)b.X * b.X + (double)b.Y * b.Y + (double)b.Z * b.Z + (double)b.W * b.W);
        if (!double.IsFinite(la) || !double.IsFinite(lb) || la <= 0.0 || lb <= 0.0)
            return double.NaN;
        double dot = Math.Abs(((double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z + (double)a.W * b.W) / (la * lb));
        return 2.0 * Math.Acos(Math.Clamp(dot, 0.0, 1.0)) * 180.0 / Math.PI;
    }

    static System.Numerics.Quaternion ComposeGroupQuat(System.Numerics.Vector3[] axes, double[] angles,
        System.Numerics.Quaternion reference) =>
        axes.Length == 1
            ? Hinge.Rotation(axes[0], angles[0])
            : MultiAxis.Compose(axes, angles, reference);

    static object[] Motions(Template after, FkSolve.Joint[] joints, SolveRequest r, uint duration, Lazy<MotionClip> clip)
    {
        var result = new object[joints.Length];
        foreach (var group in FkSolve.Groups(joints))
        {
            var track = after.Tracks[group.Track].Cast<PmmBoneKeyframe>();
            var keys = track.Where(k => k.Frame >= r.Start && k.Frame < r.End).ToArray();
            double[] prevRef = group.Angles(r.Start);
            double[] nextRef = group.Angles(r.End - 1);
            double[]? prevNeighbor = r.Start > 0
                ? GroupNeighbor(after, group, r.Start - 1, clip, r.AllowMultiAxisNeighbors, prevRef)
                : null;
            double[]? nextNeighbor = r.End <= duration
                ? GroupNeighbor(after, group, r.End, clip, r.AllowMultiAxisNeighbors, nextRef)
                : null;
            double[] entryAngles, exitAngles;
            if (!group.IsMulti)
            {
                int idx = group.JointIndices[0];
                var joint = joints[idx];
                double[] angles = keys.Select(k =>
                {
                    if (r.AllowMultiAxisNeighbors && (k.Frame == r.Start || k.Frame == r.End - 1))
                        return Hinge.ProjectedNeighborAngle(k.Rotation, joint.Axis,
                            k.Frame == r.Start ? prevRef[0] : nextRef[0], joint.Limit);
                    return Hinge.Angle(k.Rotation, joint.Axis, joint.Limit);
                }).ToArray();
                double[] original = keys.Select(k => joint.Angle(k.Frame)).ToArray();
                result[idx] = AxisMotion(joint.Limit, joint.Axis, original, angles,
                    prevNeighbor?[0], nextNeighbor?[0], r);
                entryAngles = [angles[0]];
                exitAngles = [angles[^1]];
            }
            else
            {
                var afterByFrame = keys.Select(k =>
                {
                    if (r.AllowMultiAxisNeighbors && (k.Frame == r.Start || k.Frame == r.End - 1))
                        return MultiAxis.ProjectedNeighborAngles(k.Rotation, group.Axes,
                            k.Frame == r.Start ? prevRef : nextRef, group.Limits);
                    return MultiAxis.Angles(k.Rotation, group.Axes, group.Limits);
                }).ToArray();
                var origByFrame = keys.Select(k => group.Angles(k.Frame)).ToArray();
                for (int k = 0; k < group.JointIndices.Length; k++)
                {
                    int idx = group.JointIndices[k];
                    double[] angles = afterByFrame.Select(a => a[k]).ToArray();
                    double[] original = origByFrame.Select(a => a[k]).ToArray();
                    result[idx] = AxisMotion(group.Limits[k], group.Axes[k], original, angles,
                        prevNeighbor?[k], nextNeighbor?[k], r);
                }
                entryAngles = afterByFrame[0];
                exitAngles = afterByFrame[^1];
            }
            if (r.AllowMultiAxisNeighbors && group.Axes.Length <= 2 && keys.Length >= 2)
            {
                double entryOffPlane = QuaternionGeodesicDegrees(
                    keys[0].Rotation, ComposeGroupQuat(group.Axes, entryAngles, keys[0].Rotation));
                double exitOffPlane = QuaternionGeodesicDegrees(
                    keys[^1].Rotation, ComposeGroupQuat(group.Axes, exitAngles, keys[^1].Rotation));
                bool checkEntry = !double.IsFinite(entryOffPlane) || entryOffPlane > 1e-3;
                bool checkExit = !double.IsFinite(exitOffPlane) || exitOffPlane > 1e-3;
                if (checkEntry || checkExit)
                {
                    double entryGeo = checkEntry ? QuaternionGeodesicDegrees(keys[0].Rotation, keys[1].Rotation) : 0.0;
                    double exitGeo = checkExit ? QuaternionGeodesicDegrees(keys[^2].Rotation, keys[^1].Rotation) : 0.0;
                    double boundaryStep = Math.Max(entryGeo, exitGeo);
                    if (!double.IsFinite(entryGeo) || !double.IsFinite(exitGeo) ||
                        boundaryStep >= 180.0 || boundaryStep > r.MaxStep + 1e-6)
                        throw new SolveFailure("FK range or continuity budget", new
                        {
                            Track = group.Track,
                            step = boundaryStep,
                            entryGeodesicStep = checkEntry ? (double?)entryGeo : null,
                            exitGeodesicStep = checkExit ? (double?)exitGeo : null,
                            entryOffPlaneDegrees = entryOffPlane,
                            exitOffPlaneDegrees = exitOffPlane,
                            maxStep = r.MaxStep
                        });
                }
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
        var (coreStart, coreEnd) = FkSolve.CoreRange(r);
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
            int frame = (int)t;
            bool isCore = contactFrame.HasValue || (frame >= coreStart && frame <= coreEnd);
            var old = original[frame];
            var current = probe.Sample(b);
            Require(current.Target == old.Target, "moving target changed by candidate");
            if (!isCore)
            {
                foreach (var g in guards) _ = Watch(g.left.Sample(a), g.right.Sample(b), g.p);
                continue;
            }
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
