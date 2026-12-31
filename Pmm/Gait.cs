using System.Numerics;
using Yukiori.Formats;
using static Template;

sealed class Gait
{
    record Chain(Leg Bones, float Length);
    record Extension(float Reach, float Ratio, float Reserve, float? KneeDegrees);
    record Sample(int Frame, float PelvisY, Extension Left, Extension Right);
    readonly Rhythm motion;
    readonly GaitRequest input;
    readonly Chain left, right;
    readonly Support[] supports;

    static bool IsAncestor(IReadOnlyList<PmxBone> bones, int ancestor, int descendant, out List<int> intermediates)
    {
        intermediates = [];
        if ((uint)ancestor >= (uint)bones.Count || (uint)descendant >= (uint)bones.Count || ancestor == descendant)
            return false;
        var visited = new HashSet<int> { descendant };
        int cur = bones[descendant].ParentIndex;
        int steps = 0;
        while ((uint)cur < (uint)bones.Count && steps++ <= bones.Count)
        {
            if (cur == ancestor) return true;
            if (!visited.Add(cur)) return false;
            intermediates.Add(cur);
            cur = bones[cur].ParentIndex;
        }
        return false;
    }

    public Gait(Template scene, Rhythm motion, GaitRequest input)
    {
        this.motion = motion;
        this.input = input;
        if (input == null || input.Pelvis == null || input.Left == null || input.Right == null ||
            input.Left.Hip == null || input.Left.Knee == null || input.Left.Foot == null ||
            input.Right.Hip == null || input.Right.Knee == null || input.Right.Foot == null)
            throw new InvalidDataException("select actor bone");
        if (input.Supports == null || input.Supports.Any(s => s == null || s.Side == null))
            throw new InvalidDataException("invalid or overlapping support");
        var bones = scene.Models[motion.Actor].Model.Bones;
        var ids = new HashSet<string>();
        int Joint(string track)
        {
            motion.CheckBone(track);
            Require(ids.Add(track), "duplicate gait joint");
            return scene.Bound(track).PmxIndex;
        }
        int pelvis = Joint(input.Pelvis);
        int lHip = Joint(input.Left.Hip), lKnee = Joint(input.Left.Knee), lFoot = Joint(input.Left.Foot);
        int rHip = Joint(input.Right.Hip), rKnee = Joint(input.Right.Knee), rFoot = Joint(input.Right.Foot);
        var allJoints = new HashSet<int> { pelvis, lHip, lKnee, lFoot, rHip, rKnee, rFoot };
        Chain Bind(Leg leg, int hip, int knee, int foot)
        {
            Require(hip != pelvis && knee != hip && foot != knee &&
                IsAncestor(bones, pelvis, hip, out var pelvisToHip) &&
                IsAncestor(bones, hip, knee, out var hipToKnee) &&
                IsAncestor(bones, knee, foot, out var kneeToFoot) &&
                !pelvisToHip.Any(allJoints.Contains) &&
                !hipToKnee.Any(allJoints.Contains) &&
                !kneeToFoot.Any(allJoints.Contains),
                "expected pelvis-hip-knee-foot hierarchy");
            var a = Vector3.Distance(bones[hip].Position, bones[knee].Position);
            var b = Vector3.Distance(bones[knee].Position, bones[foot].Position);
            Require(a > 0 && b > 0 && float.IsFinite(a+b), "invalid rest leg");
            return new(leg, a+b);
        }
        left = Bind(input.Left, lHip, lKnee, lFoot);
        right = Bind(input.Right, rHip, rKnee, rFoot);
        if (input.SlideBudget is double budget)
            Require(double.IsFinite(budget) && budget >= 0, "invalid slide budget");
        supports = input.Supports.OrderBy(x => x.Start).ToArray();
        var ends = new Dictionary<string, int>();
        foreach (var s in supports)
        {
            motion.CheckWindow(s.Start, s.End);
            Require(s.Side is "left" or "right" && (!ends.TryGetValue(s.Side, out int last) ||
                last < s.Start), "invalid or overlapping support");
            ends[s.Side] = s.End;
        }
    }

    Chain Side(Support s) => s.Side == "left" ? left : right;
    Vector3 Foot(Support s, int f) => motion.Position(Side(s).Bones.Foot, f);
    static Vector3 Horizontal(Vector3 p) => new(p.X, 0, p.Z);

    Extension Measure(Chain chain, int f)
    {
        var hip = motion.Position(chain.Bones.Hip, f);
        var knee = motion.Position(chain.Bones.Knee, f);
        var foot = motion.Position(chain.Bones.Foot, f);
        float reach = Vector3.Distance(hip, foot);
        float scale = Vector3.Distance(hip, knee) * Vector3.Distance(foot, knee);
        float cosine = scale == 0 ? 0 : Vector3.Dot(hip-knee, foot-knee) / scale;
        return new(reach, reach / chain.Length, chain.Length - reach,
            scale == 0 ? null : MathF.Acos(Math.Clamp(cosine, -1, 1)) * 180 / MathF.PI);
    }

    object Slide(Support s)
    {
        var first = Foot(s, s.Start);
        float path = 0, peak = 0;
        int frame = s.Start;
        for (int f = s.Start + 1; f < s.End; f++)
        {
            var p = Foot(s, f);
            path += Horizontal(p - Foot(s, f-1)).Length();
            var drift = Horizontal(p - first).Length();
            if (drift > peak) (frame, peak) = (f, drift);
        }
        bool sampled = s.End - s.Start > 1;
        return new
        {
            s.Side, s.Start, s.End, frame = sampled ? (int?)frame : null, horizontalPath = sampled ? (float?)path : null,
            maxDrift = sampled ? (float?)peak : null,
            review = sampled && input.SlideBudget.HasValue ? (bool?)(peak > input.SlideBudget.Value) : null
        };
    }

    IEnumerable<object> Steps()
    {
        var previous = new Dictionary<string, Support>();
        Support? prior = null;
        var landings = supports.Where(s => s.Landing).ToArray();
        var times = landings.ToLookup(s => s.Start);
        foreach (var s in landings)
        {
            float Distance(Support p) => Horizontal(Foot(s, s.Start) - Foot(p, p.Start)).Length();
            float? stride = previous.TryGetValue(s.Side, out var same) ? Distance(same) : null;
            bool simultaneous = times[s.Start].Count() > 1;
            var alternate = !simultaneous && prior != null && prior.Side != s.Side;
            float? step = alternate ? Distance(prior!) : null;
            yield return new
            {
                s.Side, frame = s.Start, step, normalizedStep = step / Side(s).Length,
                stride, normalizedStride = stride / Side(s).Length,
                stepsPerMinute = alternate ? 1800d / (s.Start - prior!.Start) : (double?)null
            };
            previous[s.Side] = s;
            prior = simultaneous ? null : s;
        }
    }

    IEnumerable<object> DoubleSupport(Sample[] frames)
    {
        // Each side's intervals are strictly disjoint. Advance whichever one ends first.
        var ls = supports.Where(s => s.Side == "left").ToArray();
        var rs = supports.Where(s => s.Side == "right").ToArray();
        int i = 0, j = 0;
        while (i < ls.Length && j < rs.Length)
        {
            var a = ls[i];
            var b = rs[j];
            if (a.End <= b.End) i++;
            if (a.End >= b.End) j++;
            int start = Math.Max(a.Start, b.Start), end = Math.Min(a.End, b.End);
            if (start >= end) continue;
            var segment = frames[(start-motion.Start)..(end-motion.Start)];
            var stays = a.End > b.End ? a : b;
            var leaves = a.End > b.End ? b : a;
            bool lift = stays.End > leaves.End;
            var axis = Horizontal(motion.Position(Side(stays).Bones.Hip, start) -
                motion.Position(Side(leaves).Bones.Hip, start));
            var shift = motion.Position(input.Pelvis, end-1) - motion.Position(input.Pelvis, start);
            float? toward = lift && segment.Length > 1 && axis.LengthSquared() > 0
                ? Vector3.Dot(shift, Vector3.Normalize(axis)) : null;
            yield return new
            {
                start, end, nextSupport = lift ? stays.Side : null, pelvisTowardSupport = toward,
                first = segment[0], last = segment[^1], highest = segment.MaxBy(p => p.PelvisY),
                leftMostExtended = segment.MaxBy(p => p.Left.Ratio), rightMostExtended = segment.MaxBy(p => p.Right.Ratio)
            };
        }
    }

    public object Report()
    {
        var frames = Enumerable.Range(motion.Start, motion.End - motion.Start).Select(f =>
            new Sample(f, motion.Position(input.Pelvis, f).Y, Measure(left, f), Measure(right, f))).ToArray();
        return new
        {
            leftLength = left.Length, rightLength = right.Length,
            steps = Steps(), support = supports.Select(Slide), doubleSupport = DoubleSupport(frames),
            leftMostExtended = frames.MaxBy(p => p.Left.Ratio), rightMostExtended = frames.MaxBy(p => p.Right.Ratio),
            samples = motion.Detail ? frames : null
        };
    }
}
