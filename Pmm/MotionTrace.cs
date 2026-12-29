using System.Numerics;
using static ModelProfile;

record Pose(Matrix4x4? World = null, Matrix4x4? Local = null, float? Weight = null,
    float? Distance = null, float? Fov = null, bool? Perspective = null)
{
    static object? Transform(Matrix4x4? transform)
    {
        if (transform is not Matrix4x4 m) return null;
        var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
        return new { position = V(m.Translation), rotation = new[] { q.X, q.Y, q.Z, q.W } };
    }

    public object Describe(Vector3? origin)
    {
        var offset = World?.Translation - origin;
        return new
        {
            world = Transform(World), local = Transform(Local), Weight, Distance, Fov, Perspective,
            range = offset?.Length(), direction = offset is Vector3 v && v.LengthSquared() > 0 ? V(Vector3.Normalize(v)) : null
        };
    }
}

sealed class MotionTrace(string track, ObservationRequest request)
{
    record Peak(int Frame, double Value);
    sealed class Interval(int first, int last)
    {
        public int First { get; } = first;
        public int Last { get; set; } = last;
    }
    readonly List<Interval> holds = new(), rapid = new();
    readonly List<object> cuts = new(), samples = new();
    Peak? speed, acceleration, rotation, angularAcceleration, weightChange;
    Pose? previous;
    object? first, last;
    Vector3? velocity, spin;
    int transitions;

    static void Include(List<Interval> runs, int frame)
    {
        if (runs.Count > 0 && runs[^1].Last == frame - 1) runs[^1].Last = frame;
        else runs.Add(new(frame, frame));
    }

    internal static Vector3 AngularStep(Matrix4x4 a, Matrix4x4 b)
    {
        var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(b) *
            Quaternion.Inverse(Quaternion.CreateFromRotationMatrix(a)));
        if (q.W < 0) q = -q;
        var axis = new Vector3(q.X, q.Y, q.Z);
        float length = axis.Length();
        return length == 0 ? Vector3.Zero : axis * (360 / MathF.PI * MathF.Atan2(length, q.W) / length);
    }

    public void Add(int frame, Pose pose, Vector3? origin, bool cut)
    {
        void Record(ref Peak? peak, double value)
        {
            if (peak == null || value > peak.Value) peak = new(frame, value);
        }

        Vector3? step = null, turn = null, delta = null, deltaTurn = null;
        if (previous != null && cut)
            cuts.Add(new { left = frame - 1, right = frame, before = previous.Describe(null), after = pose.Describe(null) });
        else if (previous != null)
        {
            transitions++;
            if (pose.World == previous.World && pose.Weight == previous.Weight && pose.Distance == previous.Distance &&
                pose.Fov == previous.Fov && pose.Perspective == previous.Perspective) Include(holds, frame);
            if (pose.Weight is float weight && previous.Weight is float old)
                Record(ref weightChange, Math.Abs(weight - old));
            if (pose.World is Matrix4x4 current && previous.World is Matrix4x4 prior)
            {
                step = current.Translation - prior.Translation;
                turn = AngularStep(prior, current);
                Record(ref speed, step.Value.Length());
                Record(ref rotation, turn.Value.Length());
                if (turn.Value.Length() > request.RapidDegreesPerFrame) Include(rapid, frame);
                delta = step - velocity;
                deltaTurn = turn - spin;
                if (delta != null) Record(ref acceleration, delta.Value.Length());
                if (deltaTurn != null) Record(ref angularAcceleration, deltaTurn.Value.Length());
            }
        }
        if (request.Detail || frame == request.Start || frame == request.End - 1)
        {
            var description = pose.Describe(origin);
            if (frame == request.Start) first = description;
            if (frame == request.End - 1) last = description;
            if (request.Detail)
                samples.Add(new { frame, cut, pose = description, velocity = Vector(step),
                    acceleration = Vector(delta), angularVelocity = Vector(turn), angularAcceleration = Vector(deltaTurn) });
        }
        previous = pose;
        velocity = step;
        spin = turn;
    }

    static float[]? Vector(Vector3? v) => v == null ? null : V(v.Value);

    public object Report() => new
    {
        track, first, last, transitions, speed, acceleration, rotation, angularAcceleration, weightChange,
        holds, rapid, cuts, samples = request.Detail ? samples : null
    };
}
