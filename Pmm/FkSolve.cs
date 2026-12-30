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
    PoseIntentRequest? PoseIntent = null);
sealed class SolveFailure(string message, object evidence) : Exception(message)
{
    public object Evidence { get; } = evidence;
}

static class FkSolve
{
    internal record Joint(JointLimit Limit, Vector3 Axis, Func<PmmProjectPlayback, Pose> Read,
        Dictionary<int, PmmBoneKeyframe> Keys)
    {
        public double Angle(int f) => Hinge.Angle(Keys[f].Rotation, Axis, Limit);
        public FkSearch.Pivot Pivot(PmmProjectPlayback playback, int f)
        {
            var world = Read(playback).World!.Value;
            return new(world.Translation, Vector3.Normalize(Vector3.TransformNormal(Axis, world)), Angle(f), Limit);
        }
    }

    internal static void RequireIndependent(Template scene,int actor)
    {
        Require(scene.Doc.Models.All(m => m.OutsideParentSubjectBoneIndices.Count == 0) &&
            scene.Doc.Settings.PhysicsSimulationMode == 0, "unsupported outside parents or physics");
        var model = scene.Models[actor].Model;
        const PmxBoneFlags unsupported = PmxBoneFlags.Ik | PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate |
            PmxBoneFlags.DeformOuterParent | PmxBoneFlags.DeformAfterPhysics;
        Require(model.Bones.All(b => (b.Flags & unsupported) == 0) &&
            model.Morphs.All(m => m.Type != PmxMorphType.Bone), "requires independent FK rig");
    }

    internal static Joint[] Bind(Template scene, Scope scope, SolveRequest r)
    {
        Require(scope.Actor == r.Actor && r.Start >= scope.Start && r.End <= scope.End &&
            r.End-r.Start >= 3 && r.Start >= 0 && r.End > r.Start, "invalid solve window or actor");
        Require(r.Mode is "contact" or "gaze" && r.Iterations > 0 &&
            new[] { r.MaxError, r.MaxStep, r.MaxAcceleration }.All(n => double.IsFinite(n) && n >= 0),
            "invalid solve budget");
        Require(r.Joints.Length is >= 1 and <= 4 && r.Joints[0].Track == r.Goal.Source, "invalid distal chain");
        if (r.Mode == "gaze")
            Require(r.Joints.Length == 1 && r.Goal.Point.All(v => v == 0) && r.Goal.Vertex == null &&
                r.MaxError < 180, "gaze requires a single pivot at its origin");
        else Require(r.MaxError <= r.Goal.Tolerance, "contact error exceeds contact band");
        RequireIndependent(scene,r.Actor);
        var model = scene.Models[r.Actor].Model;
        var joints = new List<Joint>();
        foreach (var limit in r.Joints)
        {
            string track = limit.Track;
            Require(scope.Tracks.Contains(track) && scene.Tracks[track][0] is PmmBoneKeyframe &&
                scene.Bound(track).PmxIndex == limit.PmxIndex, "unauthorized or stale joint " + track);
            Require(limit.Min > -180 && limit.Max < 180 && limit.Min < limit.Max, "invalid limits " + track);
            var bone = model.Bones[limit.PmxIndex];
            Require(bone.ParentIndex >= 0 && (joints.Count == 0 ||
                model.Bones[joints[^1].Limit.PmxIndex].ParentIndex == limit.PmxIndex), "invalid joint order " + track);
            var keys = scene.Tracks[track].Cast<PmmBoneKeyframe>().Where(k => k.Frame >= r.Start && k.Frame < r.End)
                .ToDictionary(k => k.Frame);
            Require(keys.Count == r.End-r.Start, "missing FK key or boundary guard " + track);
            var joint = new Joint(limit, Hinge.Axis(scene,track,limit.Axis), Observation.Bone(scene,track), keys);
            double? last = null;
            foreach (int f in keys.Keys.Order())
            {
                double angle = joint.Angle(f);
                Require(angle >= limit.Min && angle <= limit.Max, "original outside limits " + track);
                Require(last == null || Math.Abs(angle-last.Value) < 180, "ambiguous FK turn " + track);
                last = angle;
            }
            joints.Add(joint);
        }
        return joints.ToArray();
    }

    internal static Contact Probe(Template scene, SolveRequest r, ContactRequest goal)
    {
        Require(goal.Source.StartsWith($"m{r.Actor}/b", StringComparison.Ordinal) &&
            scene.Tracks.ContainsKey(goal.Source), "unknown solve source");
        return new(scene, new(r.Actor, [goal.Source], r.Start, r.End), goal);
    }

    internal static double Residual(SolveRequest r, ContactFrame measurement) =>
        r.Mode == "contact" ? measurement.Range : measurement.GazeDegrees ??
            throw new InvalidDataException("coincident gaze target");

    public static void Run(string[] args, ExternalPmx? selection = null)
    {
        var (book, scene, scope, revision) = Open(args[1], selection);
        var r = Load<SolveRequest>(args[2]);
        Require(r.Revision == revision, "stale solve revision");
        var joints = Bind(scene,scope,r);
        var probe = Probe(scene,r,r.Goal);
        var directed = r.PoseIntent == null ? null : new DirectedFk(scene,scope,r,joints,r.PoseIntent);
        var edits = new List<Edit>();
        var trials = new List<object>();
        var original = new Dictionary<int,ContactFrame>();
        var doc = Observation.ForPlayback(scene.Doc);
        using (var playback = scene.Playback(doc, bonesOnly:true))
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
                    var pose = Yukiori.Application.MotionEditing.PmmTrackSampling.AccessoryAt(scene.Doc, prop, f);
                    Require(pose.ParentModelIndex != r.Actor, "goal depends on solving actor");
                }
                Require(measurement.Faces > 0 && measurement.Degenerate == 0, "missing or degenerate target geometry");
                foreach (var joint in joints)
                    if (scope.Locks.Any(g => g.Track == joint.Limit.Track && g.Start <= f && f < g.End))
                        throw new SolveFailure("manual lock " + joint.Limit.Track,
                            new { frame = f, bestMeasured = initial, blocked = joint.Limit, tested = 1 });
                var pivots = joints.Select(j => j.Pivot(playback,f)).ToArray();
                if (directed != null)
                {
                    directed.Propose(playback,measurement,pivots,trials);
                    continue;
                }
                var result = FkSearch.Find(measurement, pivots, r);
                trials.Add(new { frame = f, result });
                for (int i = 0; i < joints.Length; i++)
                {
                    var joint = joints[i];
                    double angle = result.Angles[i];
                    if (angle == joint.Angle(f) || joint.Keys[f].Rotation == Hinge.Rotation(joint.Axis,angle)) continue;
                    edits.Add(new(joint.Limit.Track, f, "hinge"+joint.Limit.Axis, [angle]));
                }
            }
            if (directed != null) edits.AddRange(directed.Select(trials, playback));
        }

        if (edits.Count == 0)
        {
            var worst = original.Values.MaxBy(m => Residual(r,m))!;
            throw new SolveFailure(Residual(r,worst) > r.MaxError ? "target not reached" : "no FK change",
                new { worst.Frame, bestMeasured = Residual(r,worst), limits = r.Joints, trials });
        }
        var (data,changes) = Plan.Apply(scene,scope,edits.ToArray());
        var candidate = scene.Rebuild(data);
        var audit = FkAudit.Check(scene,candidate,r,joints,original,trials);
        directed?.Verify(candidate,trials);
        var next = book with { History = [..book.History, new Step(edits.ToArray(),null)] };
        string nextRevision = Hash(Encode(next));
        string token = Hash(Encode(new { revision, request = r, nextRevision }));
        var report = Encode(new { revision, token, nextRevision, request = r, changes, trials, audit,
            substitutedSavedLight = doc != scene.Doc,
            warning = doc == scene.Doc ? null : Observation.StartupLightWarning,
            pmIn = Hash(scene.Bytes), pmOut = Hash(data) });
        if (args[0] == "solve-apply")
        {
            Require(args[3] == token, "stale solve preview");
            Save(args[1], args[4], next);
        }
        Console.OpenStandardOutput().Write(report);
    }
}
