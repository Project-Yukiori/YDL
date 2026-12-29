using System.Numerics;
using static Template;

record Signal(string Role, string Track, string Component, double Target);
record Pause(string Role, int Start, int End);
record Effort(string Label, int Start, int End, Signal[] Signals, double FractionTolerance, Pause[]? Pauses = null)
{
    record Peak(int Frame, double Value);
    record Hold(int Start, int End, bool Intended);
    record Result(string Role, int? Onset, int? Arrival, Peak Peak, double? Overshoot, Peak? Rebound,
        Peak Speed, Peak? Acceleration, Hold[] Holds, double[]? Progress);

    public void Validate(Rhythm motion)
    {
        motion.CheckWindow(Start, End);
        Require(!string.IsNullOrWhiteSpace(Label) && End-Start >= 2 && Signals.Length > 0 &&
            FractionTolerance is >= 0 and < 0.5, "invalid effort");
        var roles = new HashSet<string>();
        foreach (var s in Signals)
        {
            motion.CheckBone(s.Track);
            Require(!string.IsNullOrWhiteSpace(s.Role) && roles.Add(s.Role) &&
                s.Component is "x" or "y" or "z" or "yaw" && double.IsFinite(s.Target) && s.Target != 0 &&
                (s.Component != "yaw" || Math.Abs(s.Target) < 180), "invalid effort signal");
        }
        foreach (var p in Pauses ?? [])
            Require(roles.Contains(p.Role) && p.Start >= Start && p.End <= End && p.Start < p.End &&
                p.End-p.Start >= 2, "invalid pause");
    }

    static double Delta(Matrix4x4 initial, Matrix4x4 current, string component)
    {
        var v = current.Translation - initial.Translation;
        if (component == "x") return v.X;
        if (component == "y") return v.Y;
        if (component == "z") return v.Z;
        var q = Quaternion.CreateFromRotationMatrix(current) * Quaternion.Inverse(Quaternion.CreateFromRotationMatrix(initial));
        Require(q.Y != 0 || q.W != 0, "undefined Y twist");
        if (q.W < 0) q = -q;
        return 360 / Math.PI * Math.Atan2(q.Y, q.W);
    }

    Result Analyze(Rhythm motion, Signal signal)
    {
        Matrix4x4 Local(int f) => motion.At(signal.Track, f).Local
            ?? throw new InvalidDataException("unavailable local transform " + signal.Track);
        var initial = Local(Start);
        var frames = Enumerable.Range(Start, End-Start).ToArray();
        var values = frames.Select(f => Delta(initial, Local(f), signal.Component)).ToArray();
        Require(values.All(double.IsFinite), "invalid effort sample");
        if (signal.Component == "yaw")
            for (int i = 1; i < values.Length; i++)
                Require(Math.Abs(values[i] - values[i-1]) < 180, "ambiguous Y twist");
        double At(int f) => values[f-Start];
        double Progress(int f) => At(f) / signal.Target;
        double Velocity(int f) => At(f) - At(f-1);
        Peak Max(IEnumerable<int> range, Func<int, double> get) =>
            range.Select(f => new Peak(f, get(f))).MaxBy(x => x.Value)!;
        Require(frames.All(f => double.IsFinite(Progress(f))), "invalid effort scale");
        var peak = Max(frames, Progress);
        int? First(Func<int, bool> match) => frames.Where(match).Cast<int?>().FirstOrDefault();
        var onset = First(f => Math.Abs(Progress(f)) > FractionTolerance);
        var arrival = First(f => Progress(f) >= 1 - FractionTolerance);
        var holds = new List<Hold>();
        for (int a = Start; a < End;)
        {
            int b = a + 1;
            while (b < End && Math.Abs(Progress(b) - Progress(a)) <= FractionTolerance) b++;
            if (b-a >= 2)
                holds.Add(new(a, b, (Pauses ?? []).Any(p => p.Role == signal.Role && a <= p.Start && b >= p.End)));
            a = b;
        }
        var rebound = arrival != null && peak.Frame + 1 < End
            ? Max(frames.Where(f => f > peak.Frame), f => peak.Value - Progress(f)) : null;
        return new(signal.Role, onset, arrival, peak,
            arrival == null ? null : Math.Max(0, peak.Value - 1), rebound,
            Max(frames.Skip(1), f => Math.Abs(Velocity(f))),
            frames.Length < 3 ? null : Max(frames.Skip(2), f => Math.Abs(Velocity(f) - Velocity(f-1))),
            holds.ToArray(), motion.Detail ? frames.Select(Progress).ToArray() : null);
    }

    public object Measure(Rhythm motion, int? period)
    {
        var signals = Signals.Select(s => Analyze(motion, s)).ToArray();
        var byRole = signals.ToDictionary(s => s.Role);
        int? Lag(string role, string reference) =>
            byRole.GetValueOrDefault(role)?.Onset - byRole.GetValueOrDefault(reference)?.Onset;
        var pauses = (Pauses ?? []).Select(p => new
        {
            p.Role, p.Start, p.End, observed = byRole[p.Role].Holds.Any(h => h.Start <= p.Start && h.End >= p.End)
        });
        var review = signals.Where(s => s.Arrival == null || s.Overshoot > FractionTolerance ||
            s.Rebound?.Value > FractionTolerance).Select(s => new
            {
                s.Role, start = s.Onset ?? Start, end = End,
                missingArrival = s.Arrival == null, exceedsTarget = s.Overshoot > FractionTolerance,
                fallsBack = s.Rebound?.Value > FractionTolerance
            });
        return new
        {
            Label, Start, End, review, periodFrames = period, durationFrames = End-Start, signals, pauses,
            headAfterTrunk = Lag("head", "trunk"), wristAfterShoulder = Lag("wrist", "shoulder"),
            gazeAfterHead = Lag("gaze", "head"),
            starts = signals.Where(s => s.Onset.HasValue).GroupBy(s => s.Onset).OrderBy(g => g.Key)
                .Select(g => new { frame = g.Key, roles = g.Select(s => s.Role) }),
            arrivals = signals.Where(s => s.Arrival.HasValue).GroupBy(s => s.Arrival).OrderBy(g => g.Key)
                .Select(g => new { frame = g.Key, roles = g.Select(s => s.Role) })
        };
    }
}
