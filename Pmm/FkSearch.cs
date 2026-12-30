using System.Numerics;

// Bounded coordinate descent on the published pose. The PMM readback is authoritative.
static class FkSearch
{
    public sealed record Pivot(Vector3 Position, Vector3 Axis, double Original, JointLimit Limit);
    public sealed record Result(double[] Angles, double PredictedError, int Tested, int Depth);
    sealed record MultiCandidate(double[] Angles, double Error, int Depth, bool Feasible,
        int ChangedBones, int ChangedAxes, double Travel, double Margin);

    static Vector3 V(ContactPoint p) => new((float)p.X, (float)p.Y, (float)p.Z);

    static bool Better(MultiCandidate a, MultiCandidate b)
    {
        if (a.Feasible != b.Feasible) return a.Feasible;
        if (!a.Feasible && a.Error != b.Error) return a.Error < b.Error;
        if (a.ChangedBones != b.ChangedBones) return a.ChangedBones < b.ChangedBones;
        if (a.ChangedAxes != b.ChangedAxes) return a.ChangedAxes < b.ChangedAxes;
        if (a.Travel != b.Travel) return a.Travel < b.Travel;
        if (a.Margin != b.Margin) return a.Margin > b.Margin;
        return a.Error < b.Error;
    }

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
        if (chain.Select(p => p.Limit.Track).Distinct().Count() < chain.Length)
        {
            double EvalFull()
            {
                var v = Forward(chain.Length);
                double error = gaze ? Math.Atan2(Vector3.Cross(v, goal).Length(), Vector3.Dot(v, goal)) * 180 / Math.PI
                    : Vector3.Distance(v, goal);
                Template.Require(double.IsFinite(error), "degenerate FK geometry");
                tested++;
                return error;
            }

            void ImproveFull(int j)
            {
                var p = chain[j];
                var pivot = gaze ? Vector3.Zero : p.Position;
                var from = Forward(j) - pivot;
                var to = goal;
                for (int i = chain.Length - 1; i > j; i--)
                    if (angles[i] != original[i]) to = Rotate(to, i, -1);
                to -= pivot;
                var a = from - p.Axis * Vector3.Dot(from, p.Axis);
                var b = to - p.Axis * Vector3.Dot(to, p.Axis);
                if (a.LengthSquared() == 0 || b.LengthSquared() == 0) return;
                double correction = Math.Atan2(Vector3.Dot(p.Axis, Vector3.Cross(a, b)), Vector3.Dot(a, b)) * 180 / Math.PI;
                double optimum = p.Original + correction;
                if (optimum > 180) optimum -= 360;
                if (optimum < -180) optimum += 360;
                double keep = angles[j], error = EvalFull();
                foreach (var candidate in new[] { Math.Clamp(0d, p.Limit.Min, p.Limit.Max),
                    Math.Clamp(optimum, p.Limit.Min, p.Limit.Max), p.Limit.Min, p.Limit.Max })
                {
                    angles[j] = candidate;
                    double trial = EvalFull();
                    if (trial < error) (keep, error) = (candidate, trial);
                }
                angles[j] = keep;
            }

            MultiCandidate? bestMulti = null;
            void Record()
            {
                double error = EvalFull();
                bool feasible = error <= request.MaxError;
                var changedTracks = new HashSet<string>(StringComparer.Ordinal);
                int changedAxes = 0, lastChanged = -1;
                double travel = 0, margin = double.PositiveInfinity;
                for (int i = 0; i < chain.Length; i++)
                {
                    if (angles[i] != original[i])
                    {
                        changedTracks.Add(chain[i].Limit.Track);
                        changedAxes++;
                        lastChanged = i;
                        travel += Math.Abs(angles[i] - original[i]);
                    }
                    margin = Math.Min(margin, Math.Min(angles[i] - chain[i].Limit.Min, chain[i].Limit.Max - angles[i]));
                }
                var cand = new MultiCandidate(angles.ToArray(), error, lastChanged + 1,
                    feasible, changedTracks.Count, changedAxes, travel, margin);
                if (bestMulti == null || Better(cand, bestMulti)) bestMulti = cand;
            }

            Record();
            if (bestMulti!.Feasible)
                return new(bestMulti.Angles, bestMulti.Error, tested, bestMulti.Depth);

            for (int mask = 1; mask < (1 << chain.Length); mask++)
            {
                int[] active = Enumerable.Range(0, chain.Length).Where(i => (mask & (1 << i)) != 0).ToArray();
                void RunSeed(int seedIdx, double seedVal)
                {
                    original.CopyTo(angles, 0);
                    if (seedIdx >= 0) angles[seedIdx] = seedVal;
                    for (int pass = 0; pass < request.Iterations; pass++)
                    {
                        var prior = angles.ToArray();
                        for (int j = active.Length - 1; j >= 0; j--) ImproveFull(active[j]);
                        if (prior.SequenceEqual(angles)) break;
                    }
                    Record();
                }
                RunSeed(-1, 0);
                RunSeed(active[0], chain[active[0]].Limit.Min);
                RunSeed(active[0], chain[active[0]].Limit.Max);
                if (active.Length > 1)
                {
                    RunSeed(active[^1], chain[active[^1]].Limit.Min);
                    RunSeed(active[^1], chain[active[^1]].Limit.Max);
                }
            }
            return new(bestMulti!.Angles, bestMulti.Error, tested, bestMulti.Depth);
        }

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
