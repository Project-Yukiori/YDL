using System.Numerics;

// Bounded coordinate descent on the published pose. The PMM readback is authoritative.
static class FkSearch
{
    public sealed record Pivot(Vector3 Position, Vector3 Axis, double Original, JointLimit Limit);
    public sealed record Result(double[] Angles, double PredictedError, int Tested, int Depth);

    static Vector3 V(ContactPoint p) => new((float)p.X, (float)p.Y, (float)p.Z);

    public static Result Find(ContactFrame frame, Pivot[] chain, SolveRequest request)
    {
        bool gaze = request.Mode == "gaze";
        var target = V(frame.Target);
        var initial = gaze ? V(frame.Axis) : V(frame.Anchor);
        var original = chain.Select(p => p.Original).ToArray();
        var angles = original.ToArray();
        int tested = 0;
        Result? best = null;

        // Apply the distal correction first. A proximal correction subsequently moves the entire subtree.
        Vector3 Rotate(Vector3 value, int j, int sign)
        {
            var p = chain[j];
            var rotation = Quaternion.CreateFromAxisAngle(p.Axis, (float)(sign*(angles[j]-p.Original)*Math.PI/180));
            var pivot = gaze ? Vector3.Zero : p.Position;
            return Vector3.Transform(value-pivot, rotation) + pivot;
        }

        Vector3 Forward(int count)
        {
            var value = initial;
            for (int i = 0; i < count; i++)
                if (angles[i] != original[i]) value = Rotate(value, i, 1);
            return value;
        }

        var goal = gaze ? Vector3.Normalize(target-V(frame.Anchor)) : target;
        double Try(int depth)
        {
            var v = Forward(depth);
            double error = gaze ? Math.Atan2(Vector3.Cross(v, goal).Length(), Vector3.Dot(v,goal))*180/Math.PI
                : Vector3.Distance(v, goal);
            Template.Require(double.IsFinite(error), "degenerate FK geometry");
            tested++;
            if (best == null || error < best.PredictedError) best = new(angles.ToArray(), error, tested, depth);
            return error;
        }

        void Improve(int j, int depth)
        {
            var p = chain[j];
            var pivot = gaze ? Vector3.Zero : p.Position;
            var from = Forward(j)-pivot;
            var to = goal;
            for (int i = depth-1; i > j; i--) to = Rotate(to, i, -1);
            to -= pivot;
            var a = from-p.Axis*Vector3.Dot(from,p.Axis);
            var b = to-p.Axis*Vector3.Dot(to,p.Axis);
            if (a.LengthSquared() == 0 || b.LengthSquared() == 0) return;
            double correction = Math.Atan2(Vector3.Dot(p.Axis,Vector3.Cross(a,b)), Vector3.Dot(a,b))*180/Math.PI;
            double optimum = p.Original + correction;
            if (optimum > 180) optimum -= 360;
            if (optimum < -180) optimum += 360;
            double keep = angles[j], error = Try(depth);
            foreach (var candidate in new[] { Math.Clamp(0d,p.Limit.Min,p.Limit.Max),
                Math.Clamp(optimum,p.Limit.Min,p.Limit.Max), p.Limit.Min, p.Limit.Max })
            {
                angles[j] = candidate;
                double trial = Try(depth);
                if (trial < error) (keep,error) = (candidate,trial);
            }
            angles[j] = keep;
        }

        Try(0);
        for (int depth = 1; depth <= chain.Length && best!.PredictedError > request.MaxError; depth++)
        {
            original.CopyTo(angles, 0);
            Improve(depth-1, depth);
            if (best.PredictedError <= request.MaxError || depth == 1) continue;
            // Opposite distal seeds also cover the initially straight, collinear case.
            foreach (double seed in new[] { original[0], chain[0].Limit.Min, chain[0].Limit.Max })
            {
                original.CopyTo(angles, 0);
                angles[0] = seed;
                for (int pass = 0; pass < request.Iterations && best.PredictedError > request.MaxError; pass++)
                {
                    var prior = angles.ToArray();
                    for (int j = depth-1; j >= 0; j--) Improve(j, depth);
                    if (prior.SequenceEqual(angles)) break;
                }
            }
        }
        return best! with { Tested = tested };
    }
}
