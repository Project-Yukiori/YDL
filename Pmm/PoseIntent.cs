using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static PoseReference;

sealed class PoseIntent
{
    readonly PoseIntentRequest request;
    readonly int actor;
    readonly int? parent;
    readonly Func<PmmProjectPlayback, Pose> bone;
    readonly Func<PmmProjectPlayback, Matrix4x4?> target, facing;
    readonly Vector3 point, goal, aim;
    readonly Vector3? axis, desired, twist;
    readonly int[] vertices;
    readonly Stage stage;
    readonly List<object> samples = [];
    readonly Dictionary<string,List<Run>> intervals = new();
    Measurement? previous;

    public PoseIntent(Template scene, string revision, ObservationRequest window, PoseIntentRequest r)
    {
        request = r;
        actor = window.Actor;
        Require(r.Revision == revision && ModelProfile.ModelHash(scene, actor) == r.ModelSha256,
            "stale pose binding");
        Require(window.Tracks.Contains(r.Source) && scene.Tracks.TryGetValue(r.Source, out var track) &&
            track[0] is PmmBoneKeyframe, "select pose source bone");
        bone = Observation.Bone(scene, r.Source, out parent);
        Require(r.Target.Axis == null, "position target takes no axis");
        target = r.Target.Bind(scene);
        facing = r.Facing.Bind(scene);
        point = PoseReference.Vector(r.Point);
        goal = PoseReference.Vector(r.Target.Point);
        aim = PoseReference.Vector(r.Facing.Point);
        axis = Unit(r.Axis);
        desired = Unit(r.Facing.Axis);
        twist = Unit(r.TwistAxis);
        vertices = r.Vertices ?? [];
        Require(vertices.Distinct().Count() == vertices.Length &&
            vertices.All(i => (uint)i < scene.Models[actor].Model.Vertices.Count), "invalid pose vertices");
        if (r.Intent != null) Require(!string.IsNullOrWhiteSpace(r.Intent), "empty pose intent");
        if (r.Limits is { } limits)
        {
            Require(r.Intent != null, "pose limits require declared intent");
            foreach (var limit in new[] { limits.Position, limits.FacingDegrees, limits.BendDegrees,
                limits.AbsoluteTwistDegrees, limits.JointStepDegrees, limits.WorldStepDegrees, limits.Travel })
                Require(limit == null || double.IsFinite(limit.Value) && limit >= 0, "invalid pose limit");
        }
        stage = new(scene);
    }

    internal record Basis(ContactPoint Origin, ContactPoint X, ContactPoint Y, ContactPoint Z)
    {
        public static Basis? Read(Matrix4x4? frame) => frame is Matrix4x4 m
            ? new(ContactPoint.From(m.Translation),ContactPoint.From(Vector3.TransformNormal(Vector3.UnitX,m)),
                ContactPoint.From(Vector3.TransformNormal(Vector3.UnitY,m)),
                ContactPoint.From(Vector3.TransformNormal(Vector3.UnitZ,m))) : null;
    }

    internal record Measurement(int Frame, Pose Pose, Basis? TargetFrame, Basis? FacingFrame,
        ContactPoint Anchor, ContactPoint? Target,
        ContactPoint? Reference, ContactPoint? Axis, ContactPoint? Desired, double? PositionError,
        double? FacingDegrees, double? BendDegrees, double? TwistDegrees, Sight? AnchorFraming, ViewSample? View,
        double? CameraDegrees);

    static double Angle(ContactPoint a, ContactPoint b) =>
        Math.Atan2(a.Cross(b).Length(), a.Dot(b)) * 180 / Math.PI;

    // For rigid frames the row dot products form A B^T. The skew part gives
    // 2 sin(theta) along the rotation axis, and trace - 1 gives 2 cos(theta).
    // Keep the scalar in double precision, including close to 0 and pi.
    static double Turn(Matrix4x4 a, Matrix4x4 b)
    {
        var x = new ContactPoint(a.M11,a.M12,a.M13);
        var y = new ContactPoint(a.M21,a.M22,a.M23);
        var z = new ContactPoint(a.M31,a.M32,a.M33);
        var u = new ContactPoint(b.M11,b.M12,b.M13);
        var v = new ContactPoint(b.M21,b.M22,b.M23);
        var w = new ContactPoint(b.M31,b.M32,b.M33);
        var skew = new ContactPoint(y.Dot(w)-z.Dot(v), z.Dot(u)-x.Dot(w), x.Dot(v)-y.Dot(u));
        return Math.Atan2(skew.Length(), x.Dot(u)+y.Dot(v)+z.Dot(w)-1)*180/Math.PI;
    }

    // Swing is the change of the calibrated parent-space axis. Twist is the
    // normalized quaternion projection on that axis, undefined at a half-turn swing.
    (double? Bend, double? Twist) Joint(Matrix4x4? local)
    {
        if (parent == null || twist is not Vector3 t || local is not Matrix4x4 m) return (null,null);
        var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
        double bend = Angle(ContactPoint.From(t), ContactPoint.From(Vector3.Transform(t,q)));
        double projection = Vector3.Dot(t,new(q.X,q.Y,q.Z));
        if (Math.Sqrt(projection*projection + q.W*q.W) <= 8*(MathF.BitIncrement(1)-1))
            return (bend,null);
        double degrees = Math.Atan2(projection,q.W)*360/Math.PI;
        return (bend, degrees > 180 ? degrees-360 : degrees <= -180 ? degrees+360 : degrees);
    }

    public Measurement Sample(PmmProjectPlayback p)
    {
        var pose = bone(p);
        var world = pose.World!.Value;
        var anchor = Vector3.Transform(point,world);
        var origin = ContactPoint.From(anchor);
        var (bend,spin) = Joint(pose.Local);
        var goalFrame = target(p);
        ContactPoint? position = goalFrame is Matrix4x4 to ? ContactPoint.From(Vector3.Transform(goal,to)) : null;
        var reference = facing(p);
        ContactPoint? aimPoint = reference is Matrix4x4 basis ? ContactPoint.From(Vector3.Transform(aim,basis)) : null;
        ContactPoint? direction = axis is Vector3 v ? ContactPoint.From(Vector3.TransformNormal(v,world)).Unit() : null;
        ContactPoint? expected = desired is Vector3 d && reference is Matrix4x4 m
            ? ContactPoint.From(Vector3.TransformNormal(d,m)) : aimPoint-origin;
        expected = expected is { } e && e.Length() > 0 ? e.Unit() : null;
        ViewSample? view = null;
        Sight? anchorFraming = null;
        if (ContactGeometry.Slice(p,actor) != null)
        {
            // A skeletal anchor can be inside the mesh. Only authored surface
            // vertices are visibility probes, including for same-model occluders.
            var camera = new CameraView(stage.Sample(p),p.Camera,p.Plan.OutputWidth,p.Plan.OutputHeight);
            anchorFraming = camera.FramePoint("anchor",anchor,0);
            var points = new Dictionary<string,Vector3>();
            foreach (int i in vertices)
            {
                var a = ContactGeometry.Vertex(p,actor,i)!.Value;
                points.Add($"v{i}",new((float)a.X,(float)a.Y,(float)a.Z));
            }
            view = camera.Sample(p.CurrentFrame,null,null,points,0);
            if (points.Count == 0 && view.State == "available") view = view with { State = "unknown" };
        }
        var towardEye = ContactPoint.From(p.Camera.VerticalFovDegrees == null
            ? p.Camera.Eye-p.Camera.Target : p.Camera.Eye-anchor);
        return new((int)p.CurrentFrame,pose,Basis.Read(goalFrame),Basis.Read(reference),
            origin,position,aimPoint,direction,expected,
            (position-origin)?.Length(), direction != null && expected != null ? Angle(direction.Value,expected.Value) : null,
            bend,spin,anchorFraming,view,direction != null && towardEye.Length()>0 ? Angle(direction.Value,towardEye) : null);
    }

    record Run(int Start, int End);
    public IReadOnlyDictionary<string,bool?> Add(Measurement m, bool cut)
    {
        var limits = request.Limits;
        var issues = new List<string>();
        var checks = new Dictionary<string,bool?>();
        void Flag(string reason)
        {
            issues.Add(reason);
            if (!intervals.TryGetValue(reason, out var runs)) intervals[reason] = runs = [];
            if (!cut && runs.Count > 0 && runs[^1].End == m.Frame) runs[^1] = runs[^1] with { End = m.Frame+1 };
            else runs.Add(new(m.Frame,m.Frame+1));
        }
        void Check(string key, double? value, double? limit)
        {
            if (limit.HasValue) checks[key] = value == null ? null : value <= limit.Value;
            if (value == null) Flag(key+" unknown");
            else if (limit.HasValue && value > limit.Value) Flag(key+" exceeds limit");
        }
        double? travel = null, worldStep = null, jointStep = null;
        if (!cut && previous is { } prior)
        {
            travel = (m.Anchor-prior.Anchor).Length();
            worldStep = Turn(prior.Pose.World!.Value,m.Pose.World!.Value);
            if (parent != null && prior.Pose.Local is Matrix4x4 a && m.Pose.Local is Matrix4x4 b)
                jointStep = Turn(a,b);
            Check("travel",travel,limits?.Travel);
            Check("world step",worldStep,limits?.WorldStepDegrees);
            Check("joint step",jointStep,limits?.JointStepDegrees);
        }
        Check("position",m.PositionError,limits?.Position);
        Check("facing",m.FacingDegrees,limits?.FacingDegrees);
        Check("bend",m.BendDegrees,limits?.BendDegrees);
        Check("twist",m.TwistDegrees is double t ? Math.Abs(t) : null,limits?.AbsoluteTwistDegrees);
        bool blocked = m.View?.Points.Any(p => p.Visibility == "blocked") == true;
        bool unknown = m.View == null || m.View.Points.Length == 0 || m.View.Missing.Length > 0 ||
            m.View.Points.Any(p => p.Visibility is "unknown" or "not cast");
        if (limits?.ClearRays == true) checks["clearRays"] = blocked ? false : unknown ? null : true;
        if (unknown) Flag("rays unknown");
        if (m.AnchorFraming is { Framing: not "inside" }) Flag("review anchor framing");
        if (blocked && limits?.ClearRays == true) Flag("required view blocked");
        else if (m.View?.State == "blocked") Flag("review framing or obstruction");
        samples.Add(new { m.Frame, m.Anchor, m.Target, m.Reference, m.TargetFrame, m.FacingFrame,
            m.Axis, m.Desired, m.PositionError,
            m.FacingDegrees, m.BendDegrees, m.TwistDegrees, m.CameraDegrees, m.AnchorFraming, m.View,
            cut, travel, worldStep, jointStep, pose = m.Pose.Describe(null), checks, issues });
        previous = m;
        return checks;
    }

    public object Report() => new
    {
        request.Intent, parentSlot = parent, samples, intervals,
        judgement = request.Intent == null ? "undeclared; review observations only" : "creator review required",
        limits = "Integer frames only. Local swing and signed principal twist use the evaluated PMX parent. " +
            "Clear point rays cannot establish whole-surface visibility, contact, or performance intent."
    };
}
