using System.Numerics;
using Pivot = FkSearch.Pivot;

// Proposals only. The caller must check stored keys, observation limits and protected contacts.
static class FkPoseSearch
{
    internal readonly record struct End(Vector3 Point, Vector3 Direction);
    internal record Candidate(double[] Angles, double Distance, double Degrees,
        int Changed, double Travel, double Margin,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? ChangedBones = null);
    internal record Search(Candidate[] Choices, int Tested);

    static End Turn(End value, Pivot p, double delta)
    {
        if (delta == 0) return value;
        var q = Quaternion.CreateFromAxisAngle(p.Axis, (float)(delta * Math.PI / 180));
        return new(Vector3.Transform(value.Point-p.Position,q)+p.Position, Vector3.Transform(value.Direction,q));
    }

    // A hinge traces circles in the plane perpendicular to its axis. The dot
    // product of each rotated projection with its target is A cos(t) + B sin(t).
    static (double A, double B) Projection(Vector3 axis, Vector3 from, Vector3 to)
    {
        var u = Vector3.Cross(axis,from);
        return (Vector3.Dot(u,Vector3.Cross(axis,to)), Vector3.Dot(u,to));
    }

    public static Search Find(End initial, End goal, Pivot[] chain,
        double distanceLimit, double angleLimit, int iterations)
    {
        Template.Require(chain.Length is >= 1 and <= 6 && iterations > 0 &&
            double.IsFinite(distanceLimit) && distanceLimit >= 0 && angleLimit is >= 0 and <= 180,
            "invalid pose search bounds");
        static Vector3 Unit(Vector3 v)
        {
            Template.Require(float.IsFinite(v.LengthSquared()) && v.LengthSquared() > 0, "unknown pose direction");
            return Vector3.Normalize(v);
        }
        initial = initial with { Direction = Unit(initial.Direction) };
        goal = goal with { Direction = Unit(goal.Direction) };
        var original = chain.Select(p => p.Original).ToArray();
        var angles = original.ToArray();
        var choices = new List<Candidate>();
        int tested = 0;

        End Forward(int count)
        {
            var v = initial;
            for (int i = 0; i < count; i++) v = Turn(v,chain[i],angles[i]-original[i]);
            return v;
        }

        void Record()
        {
            tested++;
            if (choices.Any(c => c.Angles.SequenceEqual(angles))) return;
            var v = Forward(chain.Length);
            double distance = Vector3.Distance(v.Point,goal.Point);
            double degrees = Math.Atan2(Vector3.Cross(v.Direction,goal.Direction).Length(),
                Vector3.Dot(v.Direction,goal.Direction))*180/Math.PI;
            Template.Require(double.IsFinite(distance) && double.IsFinite(degrees), "invalid pose geometry");
            var deltas = angles.Zip(original,(a,b) => Math.Abs(a-b)).ToArray();
            var margin = chain.Select((p,i) => Math.Min(angles[i]-p.Limit.Min,p.Limit.Max-angles[i])).Min();
            var changedTracks = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < chain.Length; i++)
                if (deltas[i] != 0) changedTracks.Add(chain[i].Limit.Track);
            choices.Add(new(angles.ToArray(),distance,degrees,deltas.Count(d => d != 0),deltas.Sum(),margin,changedTracks.Count));
        }

        // Normalize the direction chord into model units using this chain's reach.
        // This weight only guides iteration. Neither author's limit is relaxed.
        double radius = chain.Max(p => (double)Vector3.Distance(initial.Point,p.Position));
        double weight = radius == 0 ? 1 : radius*radius;
        void Improve(int j)
        {
            var p = chain[j];
            var from = Forward(j);
            var to = goal;
            for (int i = chain.Length-1; i > j; i--) to = Turn(to,chain[i],original[i]-angles[i]);
            var point = Projection(p.Axis,from.Point-p.Position,to.Point-p.Position);
            var aim = Projection(p.Axis,from.Direction,to.Direction);
            double a = point.A+weight*aim.A, b = point.B+weight*aim.B;
            if (a == 0 && b == 0) return;
            double preferred = p.Original + Math.Atan2(b,a)*180/Math.PI;
            // The nearest end of the bounded arc can lie across the signed wrap.
            double arc = Math.IEEERemainder(preferred,360);
            if (arc >= p.Limit.Min && arc <= p.Limit.Max) angles[j] = arc;
            else
            {
                double Error(double angle) => Math.Abs(Math.IEEERemainder(angle-arc,360));
                angles[j] = Error(p.Limit.Min) < Error(p.Limit.Max) ? p.Limit.Min : p.Limit.Max;
            }
        }

        Record();
        // Enumerate distinct joint subsets, including a proximal hinge alone.
        // Retain alternatives for subsequent continuity and contact checks.
        for (int mask = 1; mask < 1 << chain.Length; mask++)
        {
            int[] active = Enumerable.Range(0,chain.Length).Where(i => (mask & (1 << i)) != 0).ToArray();
            void Refine(int seed, double angle)
            {
                original.CopyTo(angles,0);
                if (seed >= 0) angles[seed] = angle;
                for (int pass = 0; pass < iterations; pass++)
                {
                    bool changed = false;
                    foreach (int j in active)
                    {
                        var old = angles[j];
                        Improve(j);
                        changed |= angles[j] != old;
                    }
                    if (!changed) break;
                }
                Record();
            }
            Refine(-1,0);
            foreach (int i in active.Skip(1))
            {
                Refine(i,chain[i].Limit.Min);
                Refine(i,chain[i].Limit.Max);
            }
        }
        bool Feasible(Candidate c) => c.Distance <= distanceLimit && c.Degrees <= angleLimit;
        double ResidualScore(Candidate c) =>
            (c.Distance / Math.Max(distanceLimit, 1e-6)) + (c.Degrees / Math.Max(angleLimit, 1e-6));
        var ordered = choices.Where(Feasible)
            .OrderBy(c => c.ChangedBones ?? c.Changed)
            .ThenBy(c => c.Changed)
            .ThenBy(c => c.Travel)
            .ThenByDescending(c => c.Margin)
            .Concat(choices.Where(c => !Feasible(c))
                .OrderBy(ResidualScore)
                .ThenBy(c => c.Distance)
                .ThenBy(c => c.Degrees)
                .ThenBy(c => c.ChangedBones ?? c.Changed)
                .ThenBy(c => c.Changed)
                .ThenBy(c => c.Travel)
                .ThenByDescending(c => c.Margin))
            .ToArray();
        return new(ordered, tested);
    }
}
