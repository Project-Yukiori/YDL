using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;

record ImpactRequest(int Start, int End, string[] Tracks, bool Detail = false);

static class PatchImpact
{
    // The local transform is reconstructed from world matrices. Report resolution
    // explicitly so a round-off residual cannot masquerade as an edited joint.
    const float PositionResolution = 1e-5f, DegreeResolution = 1e-4f;

    sealed record Sample(string? Parent, Matrix4x4 World, Matrix4x4? Local);
    sealed record Peak(int Frame, float Value, WorldPose Before, WorldPose After);
    sealed record Binding(int Frame, string? Parent);

    sealed class Delta
    {
        Peak? distance, angle;
        int changed, unknown;

        public object? Add(int frame, Matrix4x4? a, Matrix4x4? b, bool detail)
        {
            if (a == null || b == null)
            {
                unknown++;
                return null;
            }
            var before = ShotState.World(a.Value);
            var after = ShotState.World(b.Value);
            float units = Vector3.Distance(a.Value.Translation, b.Value.Translation);
            static Matrix4x4 Rotation(WorldPose pose)
            {
                var q = pose.Rotation;
                return Matrix4x4.CreateFromQuaternion(new(q[0],q[1],q[2],q[3]));
            }
            float degrees = MotionTrace.AngularStep(Rotation(before), Rotation(after)).Length();
            Require(float.IsFinite(units) && float.IsFinite(degrees), "invalid transform");
            if (units > PositionResolution || degrees > DegreeResolution) changed++;
            if (distance == null || units > distance.Value) distance = new(frame,units,before,after);
            if (angle == null || degrees > angle.Value) angle = new(frame,degrees,before,after);
            return detail ? new { before, after, units, degrees } : null;
        }

        public int Changed => changed;
        public int Unknown => unknown;
        public object Summary() => new { changed, unknown, distance, angle };
    }

    static Func<PmmProjectPlayback,int,Sample> Reader(Template scene, string track)
    {
        if (scene.Tracks.TryGetValue(track, out var keys) && keys[0] is PmmBoneKeyframe)
        {
            var read = Observation.Bone(scene, track, out var parent);
            string? id = parent == null ? null : track[..track.IndexOf('/')] + "/b" + parent;
            return (play, _) =>
            {
                var pose = read(play);
                return new(id, pose.World!.Value, pose.Local);
            };
        }
        var accessory = scene.Doc.Accessories.Single(a => track == $"accessory/{a.Index}");
        return (play, frame) =>
        {
            var pose = PmmTrackSampling.AccessoryAt(scene.Doc, accessory.Index, frame);
            int actor = pose.ParentModelIndex, bone = pose.ParentBoneIndex;
            var local = PmmAccessoryScene.WorldTransform(pose, Matrix4x4.Identity);
            return actor < 0 ? new(null, local, local) :
                new($"m{actor}/b{bone}", local * play.GetBoneWorldTransform(actor, bone), local);
        };
    }

    sealed class Trace(Template scene, Scope scope, string track, bool detail)
    {
        // Ordinary edits never change a binding or hierarchy. Read both poses
        // through the same PMM slots, using each side's own playback.
        readonly Func<PmmProjectPlayback,int,Sample> read = Reader(scene,track);
        readonly Delta local = new(), world = new();
        readonly List<Binding> bindings = [];
        readonly List<object> samples = [];

        public void Add(PmmProjectPlayback a, PmmProjectPlayback b, int frame)
        {
            var left = read(a,frame);
            var right = read(b,frame);
            if (bindings.Count == 0 || bindings[^1].Parent != left.Parent)
                bindings.Add(new(frame,left.Parent));
            var l = local.Add(frame,left.Local,right.Local,detail);
            var w = world.Add(frame,left.World,right.World,detail);
            if (detail) samples.Add(new { frame, local = l, world = w });
        }

        public int WorldChanged => world.Changed;
        public int LocalChanged => local.Changed;
        public int UnknownLocal => local.Unknown;

        public object Report() => new
        {
            track, bindings, locks = scope.Locks.Where(g => g.Track == track),
            local = local.Summary(), world = world.Summary(), samples = detail ? samples : null
        };
    }

    internal sealed record Outcome(object Report, int Start, int End, int TrackCount,
        int WorldChangedTraces, int LocalChangedTraces, int WorldChangedSamples,
        int LocalChangedSamples, int UnknownLocalSamples, bool SubstitutedSavedLight);

    public static object Read(Template scene, Scope scope, byte[] candidate, ImpactRequest request) =>
        ReadDetailed(scene, scope, candidate, request).Report;

    internal static Outcome ReadDetailed(Template scene, Scope scope, byte[] candidate, ImpactRequest request)
    {
        int start = request.Start, end = request.End;
        var tracks = request.Tracks;
        if (tracks is null) throw new InvalidDataException("impact selection");
        Require(start >= 0 && end > start && end - start <= 300 && tracks.Length is > 0 and <= 64 &&
            tracks.All(id => id is not null) && (end-start)*tracks.Length <= 4096 &&
            tracks.Distinct().Count() == tracks.Length, "impact selection");
        var traces = tracks.Select(id => new Trace(scene,scope,id,request.Detail)).ToArray();
        var updated = scene.Rebuild(candidate);
        var doc = Observation.ForPlayback(scene.Doc);
        using var a = scene.Playback(doc,bonesOnly:true);
        using var b = updated.Playback(Observation.ForPlayback(updated.Doc),bonesOnly:true);
        Require(end-1 <= Math.Min(a.DurationFrames,b.DurationFrames), "impact window exceeds playback");
        for (int frame=start; frame<end; frame++)
        {
            a.Seek(frame);
            b.Seek(frame);
            foreach (var trace in traces) trace.Add(a,b,frame);
        }
        bool substitutedSavedLight = doc != scene.Doc;
        var report = new
        {
            start, end, sampling = "integer Seek at 30 fps, [start,end)",
            coordinates = "MMD Y up, PMX units, quaternion xyzw, degrees; local relative to PMX parent or accessory mount",
            positionResolution = PositionResolution, degreeResolution = DegreeResolution,
            substitutedSavedLight,
            unknown = new[] { "unselected tracks", "subframes", "unbound local parents", "physics", "visibility", "occlusion", "intent" },
            traces = traces.Select(t => t.Report()).ToArray()
        };
        return new(report, start, end, traces.Length,
            traces.Count(t => t.WorldChanged > 0), traces.Count(t => t.LocalChanged > 0),
            traces.Sum(t => t.WorldChanged), traces.Sum(t => t.LocalChanged),
            traces.Sum(t => t.UnknownLocal), substitutedSavedLight);
    }
}
