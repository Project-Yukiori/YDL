using Yukiori.Application;
using Yukiori.Formats;
using static Template;

record SeamGoal(int Frame, double Velocity, double Tolerance, double MaxSpeed, double MaxDeviation,
    double MaxEdgeChange, int MaxSamples);
record SeamRequest(string Revision, int Actor, string Track, int Start, int End, SeamGoal? Goal = null);
internal sealed record SeamOutcome(object Report, object Summary);

// Both PMM channels store the curve on the destination key. Never infer world velocity
// from a scalar local channel, or a continuous camera move from an adjacent pair.
sealed class CurveSeam
{
    readonly bool camera;
    readonly PmmKeyframe[] keys;
    readonly Func<double, double> read;
    readonly HashSet<int> cuts;

    CurveSeam(Template scene, Scope scope, string track)
    {
        camera = track == "camera";
        keys = scene.Tracks[track];
        cuts = (scope.Cuts ?? []).ToHashSet();
        Require(keys.Zip(keys.Skip(1)).All(pair => pair.First.Frame < pair.Second.Frame), "unordered seam track");
        if (camera)
        {
            var tracks = new PmmSceneTracks(scene.Doc);
            read = f => tracks.CameraAt(f).Distance;
        }
        else
        {
            Require(keys[0] is PmmBoneKeyframe, "expected bone or camera distance");
            var curve = new SpliceCurve(track, keys);
            read = f => curve.Read(f).Position.X;
        }
    }

    record Side(int Start, int End, int Frames, double From, double To, int[] Controls,
        double Mean, double? Tangent, string Endpoint, double Step);
    record Joint(int Frame, Side Left, Side Right, double? TangentJump, double StepJump, string? Keep);
    record Row(double Frame, double Before, double After);

    Side Measure(int index, bool incoming)
    {
        var a = keys[index - 1];
        var b = keys[index];
        int duration = b.Frame - a.Frame;
        var controls = b is PmmBoneKeyframe bone
            ? bone.Interpolation.Take(4).Select(v => (int)v).ToArray()
            : Plan.CameraField((PmmCameraKeyframe)b, "easeDistance").Values.Select(v => (int)v).ToArray();
        Require(controls.Length == 4 && controls.All(v => v is >= 0 and <= 127), "invalid seam controls");
        double from = read(a.Frame), to = read(b.Frame);
        double mean = (to - from) / duration;
        double step = incoming ? to - read(b.Frame - 1) : read(a.Frame + 1) - from;
        Require(double.IsFinite(mean) && double.IsFinite(step), "nonfinite seam samples");

        // At a repeated endpoint, the first noncoincident control determines the limiting slope.
        int[] d = incoming ? [127-controls[2],127-controls[3],127-controls[0],127-controls[1]] : controls;
        int first = d[0] != 0 || d[1] != 0 ? 0 : d[2] != 0 || d[3] != 0 ? 2 : 4;
        bool vertical = first < 4 && d[first] == 0;
        bool cut = camera && duration == 1;
        double? tangent = cut ? null : mean == 0 ? 0 : vertical ? null :
            first == 4 ? mean : mean * d[first+1] / d[first];
        string endpoint = cut ? "camera cut" : vertical ? "vertical" : first == 0 ? "regular" : "repeated endpoint";
        return new(a.Frame, b.Frame, duration, from, to, controls, mean, tangent, endpoint, step);
    }

    Joint At(int i)
    {
        var l = Measure(i, true);
        var r = Measure(i+1, false);
        string? reason = null;
        if (camera && keys[(i-1)..(i+2)].Cast<PmmCameraKeyframe>().Any(k => k.ParentModelIndex >= 0))
            reason = "parented camera distance unused";
        else if (camera && (l.Frames == 1 || r.Frames == 1)) reason = "camera cut";
        else if (cuts.Any(f => f+1 >= l.Start && f <= r.End)) reason = "declared cut";
        else if (l.Frames == 1 || r.Frames == 1) reason = "adjacent keys";
        else if (l.Mean == 0 || r.Mean == 0) reason = "hold";
        else if (Math.Sign(l.Mean) != Math.Sign(r.Mean)) reason = "reversal";
        else if (l.Endpoint != "regular" || r.Endpoint != "regular") reason = "singular endpoint";
        else if (l.Tangent == 0 || r.Tangent == 0 || l.Step == 0 || r.Step == 0) reason = "stop or start";
        else if (l.Tangent == r.Tangent || l.Step == r.Step) reason = "already matched";
        return new(keys[i].Frame, l, r, r.Tangent-l.Tangent, r.Step-l.Step, reason);
    }

    public static object Review(string path, SeamRequest q, ExternalPmx? selection = null)
    {
        var session = Workspace.Open(path, selection);
        return Review(session.Current, session.Scope, session.Revision, q);
    }

    public static object Review(Template scene, Scope scope, string revision, SeamRequest q) =>
        ReviewDetailed(scene, scope, revision, q).Report;

    internal static SeamOutcome ReviewDetailed(Template scene, Scope scope, string revision, SeamRequest q)
    {
        Require(q.Revision == revision, "stale seam revision");
        if (q.Track is null) throw new InvalidDataException("outside seam selection");
        Require(q.Actor == scope.Actor && scope.Tracks.Contains(q.Track), "outside seam selection");
        Require(q.Start >= scope.Start && q.End <= scope.End && q.Start < q.End, "outside seam window");
        var lane = new CurveSeam(scene, scope, q.Track);
        var joints = new List<Joint>();
        object? proposal = null;
        string proposalStatus = "none";
        string? proposalReason = null;
        int proposedEditCount = 0;
        string? pmOut = null;
        bool found = false;
        for (int i = 1; i+1 < lane.keys.Length; i++)
        {
            int frame = lane.keys[i].Frame;
            if (frame < q.Start || frame >= q.End) continue;
            var joint = lane.At(i);
            joints.Add(joint);
            if (q.Goal is not { } goal || goal.Frame != frame) continue;
            found = true;
            Require(double.IsFinite(goal.Velocity) && goal.Velocity != 0 &&
                double.IsFinite(goal.Tolerance) && goal.Tolerance >= 0 &&
                double.IsFinite(goal.MaxSpeed) && goal.MaxSpeed >= Math.Abs(goal.Velocity) &&
                double.IsFinite(goal.MaxDeviation) && goal.MaxDeviation >= 0 &&
                double.IsFinite(goal.MaxEdgeChange) && goal.MaxEdgeChange >= 0 && goal.MaxSamples > 0,
                "invalid seam goal");
            int start = joint.Left.Start, end = joint.Right.End;
            Require(start >= q.Start && end < q.End, "seam segments outside window");
            Require(2L * (end-start) + 1 <= goal.MaxSamples, "seam sample budget");
            if (joint.Keep == null)
            {
                var proposed = lane.Propose(scene, scope, q.Track, goal, joint, i);
                proposal = proposed.Report;
                proposalStatus = proposed.Status;
                proposalReason = proposed.Reason;
                proposedEditCount = proposed.EditCount;
                pmOut = proposed.PmOut;
            }
            else
            {
                proposalStatus = "kept";
                proposalReason = joint.Keep;
            }
        }
        Require(q.Goal == null || found, "missing interior seam");
        var report = new
        {
            revision, request = q, joints, proposal,
            space = lane.camera ? "raw independent camera distance" : "PMM local translation X",
            units = "model units per frame, signed; jumps are right minus left",
            samples = "one-frame steps from Yukiori; endpoint tangents from native controls",
            unknown = new[] { "world motion", "IK and outside parents", "physics", "intent", "unsampled times" }
        };
        var summary = new
        {
            revision, actor = q.Actor, start = q.Start, end = q.End, camera = lane.camera,
            jointCount = joints.Count, adjustableJointCount = joints.Count(j => j.Keep == null),
            goalFrame = q.Goal?.Frame, proposalStatus, proposalReason, proposedEditCount, pmOut
        };
        return new(report, summary);
    }

    // Keep time handles and far-end tangents fixed. Quantize only the two near ordinates.
    static int[]? Fit(Side side, double velocity, bool incoming)
    {
        int[] p = [..side.Controls];
        if (p[0] > p[2] || p[1] > p[3]) return null;
        double slope = velocity / side.Mean;
        double ordinate = incoming ? 127 - (127-p[2]) * slope : p[0] * slope;
        if (ordinate is < 0 or > 127) return null;
        p[incoming ? 3 : 1] = (int)Math.Round(ordinate, MidpointRounding.AwayFromZero);
        return p[1] <= p[3] && p[1] > 0 && p[3] < 127 ? p : null;
    }

    sealed record ProposalResult(object Report, string Status, string? Reason, int EditCount, string? PmOut);

    ProposalResult Propose(Template scene, Scope scope, string track, SeamGoal goal, Joint old, int index)
    {
        ProposalResult Keep(string reason) => new(new { reason, edits = Array.Empty<Edit>() }, "kept", reason, 0, null);
        if (Math.Sign(goal.Velocity) != Math.Sign(old.Left.Mean)) return Keep("direction change");
        var edits = new List<Edit>();
        foreach (var side in new[] { old.Left, old.Right })
        {
            var fit = Fit(side, goal.Velocity, side.End == old.Frame);
            if (fit == null) return Keep("cannot represent target");
            if (fit.SequenceEqual(side.Controls)) continue;
            if (side.End == keys[^1].Frame) return Keep("terminal key");
            edits.Add(new(track, side.End, camera ? "easeDistance" : "curveX",
                fit.Select(v => (double)v).ToArray()));
        }
        if (edits.Count == 0) return Keep("unchanged after quantization");
        var patch = Plan.Apply(scene, scope, edits.ToArray());
        var updated = scene.Rebuild(patch.Data);
        var candidate = new CurveSeam(updated, scope, track);
        var next = candidate.At(index);
        double Error(Joint j) => new[] { j.Left.Step, j.Right.Step, j.Left.Tangent!.Value, j.Right.Tangent!.Value }
            .Max(value => Math.Abs(value-goal.Velocity));
        if (next.Keep is not (null or "already matched") || Error(next) > goal.Tolerance ||
            Error(next) >= Error(old) || Math.Abs(next.StepJump) >= Math.Abs(old.StepJump) ||
            Math.Abs(next.TangentJump!.Value) >= Math.Abs(old.TangentJump!.Value))
            return Keep("insufficient improvement");

        var rows = new List<Row>();
        int start = old.Left.Start, end = old.Right.End;
        double peak = 0, speed = 0, edge = 0;
        for (double f = start; f <= end; f += .5)
        {
            var row = new Row(f, read(f), candidate.read(f));
            Require(double.IsFinite(row.Before) && double.IsFinite(row.After), "nonfinite seam sample");
            if (f == start || f == old.Frame || f == end)
                Require(row.Before == row.After, "seam endpoint changed");
            peak = Math.Max(peak, Math.Abs(row.After-row.Before));
            if (rows.Count > 0)
            {
                var prev = rows[^1];
                speed = Math.Max(speed, 2*Math.Max(Math.Abs(row.Before-prev.Before), Math.Abs(row.After-prev.After)));
            }
            if (f == start+1 || f == end-1) edge = Math.Max(edge, Math.Abs(row.After-row.Before));
            rows.Add(row);
        }
        if (speed > goal.MaxSpeed || new[] { old.Left, old.Right, next.Left, next.Right }
            .Any(s => Math.Abs(s.Tangent!.Value) > goal.MaxSpeed)) return Keep("speed guard");
        if (peak > goal.MaxDeviation || edge > goal.MaxEdgeChange) return Keep("deviation guard");
        string pmOut = Hash(patch.Data);
        return new(new { edits, patch.Changes, next, peak, speed, edge, rows, pmOut }, "proposed", null, edits.Count, pmOut);
    }
}
