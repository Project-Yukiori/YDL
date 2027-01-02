using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;
using static Template;
using Candidate = FkPoseSearch.Candidate;

// Restrict only the explicitly requested pose mode. Position-only solves
// still take the existing search path and serialize exactly the old request.
sealed class DirectedFk
{
    readonly Template source;
    readonly Scope scope;
    readonly SolveRequest request;
    readonly FkSolve.Joint[] joints;
    readonly PoseIntentRequest intent;
    readonly PoseIntent original;
    readonly IReadOnlySet<int>? selfExcludedBones;
    readonly List<Candidate[]> rows = [];
    readonly List<PoseIntent.Measurement> baseline = [];

    public DirectedFk(Template scene, Scope scope, SolveRequest request, FkSolve.Joint[] joints, PoseIntentRequest intent,
        IReadOnlySet<int>? selfExcludedBones = null)
    {
        source = scene;
        this.scope = scope;
        this.request = request;
        this.joints = joints;
        this.intent = intent;
        this.selfExcludedBones = selfExcludedBones;
        Require(request.Mode == "contact" && intent.Source == request.Goal.Source &&
            intent.Point.SequenceEqual(request.Goal.Point), "pose requires the contact anchor");
        Require(intent.Axis != null && intent.Limits?.FacingDegrees is >= 0 and <= 180,
            "pose requires calibrated axis and facing limit");
        original = Bind(scene);
    }

    PoseIntent Bind(Template scene) => new(scene,request.Revision,
        new(request.Actor,[intent.Source],request.Start,request.End),intent);

    static Vector3 V(ContactPoint p) => new((float)p.X,(float)p.Y,(float)p.Z);

    IEnumerable<Edit> Edits(int f, Candidate choice) =>
        FkSolve.BuildEdits(joints, f, choice.Angles);

    public void Propose(PmmProjectPlayback playback, ContactFrame contact, FkSearch.Pivot[] pivots, List<object> trials,
        PmmProjectPlayback? searchPlayback = null)
    {
        var m = original.Sample(playback);
        var searchM = searchPlayback != null ? original.Sample(searchPlayback) : m;
        int frame = m.Frame;
        baseline.Add(m);
        if (m.Target == null || m.Desired == null || m.Axis == null || m.Target != contact.Target ||
            searchM.Axis == null || searchM.Desired == null)
            throw new SolveFailure("unknown pose direction or conflicting contact reference",new { frame,m.Target,contactTarget = contact.Target,m.Desired });
        double distanceLimit = Math.Min(request.MaxError, intent.Limits!.Position ?? request.MaxError);
        double angleLimit = intent.Limits.FacingDegrees!.Value;
        var search = FkPoseSearch.Find(new(V(searchM.Anchor),V(searchM.Axis.Value)),
            new(V(contact.Target),V(searchM.Desired.Value)),pivots,
            distanceLimit, angleLimit, request.Iterations);
        var feasible = new List<Candidate>();
        var considered = new List<object>();

        void Evaluate(Candidate choice)
        {
            Edit[] edits;
            Template scene;
            try
            {
                edits = Edits(frame, choice).ToArray();
                scene = edits.Length == 0 ? source : source.Rebuild(Plan.Apply(source, scope, edits).Data);
            }
            catch (Exception ex) when (ex is InvalidDataException or SolveFailure)
            {
                considered.Add(new { choice, error = ex.Message, eligible = false });
                return;
            }
            using var p = scene.Playback(Observation.ForPlayback(scene.Doc),bonesOnly:true);
            p.Seek(frame);
            var reader = Bind(scene);
            var measured = reader.Sample(p);
            var checks = reader.Add(measured,false);
            var hit = FkSolve.Probe(scene, request, request.Goal, selfExcludedBones: selfExcludedBones).Sample(p);
            bool ok = checks.Values.All(x => x == true) && measured.Target == m.Target &&
                measured.FacingFrame == m.FacingFrame && hit.Target == contact.Target &&
                FkAudit.MeetsGoal(request, hit, hit.Range);
            string? protection = null;
            if (ok)
            {
                foreach (var spec in request.Protect ?? [])
                {
                    var old = FkSolve.Probe(source, request, spec, selfExcludedBones: selfExcludedBones).Sample(playback);
                    var current = FkSolve.Probe(scene, request, spec, selfExcludedBones: selfExcludedBones).Sample(p);
                    try { FkAudit.Watch(old,current,spec); }
                    catch (SolveFailure failure)
                    {
                        protection = failure.Message;
                        ok = false;
                        break;
                    }
                }
            }
            considered.Add(new { choice, checks, measured.FacingDegrees, measured.TwistDegrees,
                measured.BendDegrees, hit.Range, protection, eligible = ok });
            if (ok) feasible.Add(choice);
        }

        if (joints.Length <= 4)
        {
            foreach (var choice in search.Choices) Evaluate(choice);
        }
        else
        {
            bool PredictedFeasible(Candidate c) => c.Distance <= distanceLimit && c.Degrees <= angleLimit;
            double ResidualScore(Candidate c) =>
                (c.Distance / Math.Max(distanceLimit, 1e-6)) + (c.Degrees / Math.Max(angleLimit, 1e-6));
            foreach (var choice in search.Choices.Where(PredictedFeasible)) Evaluate(choice);
            if (feasible.Count == 0)
                foreach (var choice in search.Choices.Where(c => !PredictedFeasible(c))
                    .OrderBy(ResidualScore)
                    .ThenBy(c => c.Distance)
                    .ThenBy(c => c.Degrees)
                    .Take(16))
                    Evaluate(choice);
        }
        trials.Add(new { frame, before = m.FacingDegrees, search.Tested, considered });
        if (feasible.Count == 0)
            throw new SolveFailure("no verified pose in bounded search",new { frame,trials });
        rows.Add(feasible.ToArray());
    }

    sealed record RampState(RampState? Prior, double[] Angles, Candidate? Choice, int ChangedBones, int Changes, double Travel, double Margin)
    {
        public bool BetterThan(RampState other) =>
            ChangedBones != other.ChangedBones ? ChangedBones < other.ChangedBones :
            Changes != other.Changes ? Changes < other.Changes :
            Travel != other.Travel ? Travel < other.Travel :
            Margin > other.Margin;
    }

    static bool ConnectRamp(RampState from, double[] to, double? step, double acceleration)
    {
        for (int i = 0; i < to.Length; i++)
        {
            double velocity = to[i] - from.Angles[i];
            if (!double.IsFinite(velocity) || step is double bound && (Math.Abs(velocity) >= 180 || Math.Abs(velocity) > bound)) return false;
            if (from.Prior is not null &&
                Math.Abs(velocity - (from.Angles[i] - from.Prior.Angles[i])) > acceleration) return false;
        }
        return true;
    }

    Candidate[]? SelectWithRamps(Candidate[][] candidateRows, double[] first, double[] last,
        int rampIn, int rampOut, double maxStep, double maxAcceleration, double[]? before, double[]? after)
    {
        static RampState Guard(RampState? prior, double[] angles) =>
            new(prior, angles, null, 0, 0, 0, double.PositiveInfinity);
        if (candidateRows.Length == 0) return null;

        var initialFrontier = new List<RampState>();
        RampState startGuard = Guard(before == null ? null : Guard(null, before), first);
        foreach (var c0 in candidateRows[0])
        {
            RampState prev = startGuard;
            bool ok = true;
            for (int k = 1; k <= rampIn; k++)
            {
                double s = FkSolve.Smoothstep(k, rampIn);
                var stepAngles = FkSolve.BlendAngles(joints, first, c0.Angles, s);
                if (!ConnectRamp(prev, stepAngles, maxStep, maxAcceleration)) { ok = false; break; }
                prev = Guard(prev, stepAngles);
            }
            if (!ok || !ConnectRamp(prev, c0.Angles, maxStep, maxAcceleration)) continue;
            initialFrontier.Add(new RampState(prev, c0.Angles, c0,
                c0.ChangedBones ?? c0.Changed, c0.Changed, c0.Travel, c0.Margin));
        }
        if (initialFrontier.Count == 0) return null;

        IEnumerable<RampState> frontier = initialFrontier;
        for (int r = 1; r < candidateRows.Length; r++)
        {
            var next = new Dictionary<(Candidate?, Candidate), RampState>();
            foreach (var previous in frontier)
            foreach (var candidate in candidateRows[r])
            {
                if (!ConnectRamp(previous, candidate.Angles, maxStep, maxAcceleration)) continue;
                var key = (previous.Choice, candidate);
                var state = new RampState(previous, candidate.Angles, candidate,
                    previous.ChangedBones + (candidate.ChangedBones ?? candidate.Changed),
                    previous.Changes + candidate.Changed,
                    previous.Travel + candidate.Travel,
                    Math.Min(previous.Margin, candidate.Margin));
                if (!next.TryGetValue(key, out var old) || state.BetterThan(old)) next[key] = state;
            }
            if (next.Count == 0) return null;
            frontier = next.Values;
        }

        RampState? best = null;
        foreach (var end in frontier)
        {
            RampState cur = end;
            bool ok = true;
            for (int k = 1; k <= rampOut; k++)
            {
                double s = FkSolve.Smoothstep(k, rampOut);
                var stepAngles = FkSolve.BlendAngles(joints, end.Angles, last, s);
                if (!ConnectRamp(cur, stepAngles, maxStep, maxAcceleration)) { ok = false; break; }
                cur = Guard(cur, stepAngles);
            }
            if (!ok || !ConnectRamp(cur, last, maxStep, maxAcceleration)) continue;
            if (after != null && !ConnectRamp(Guard(cur, last), after, null, maxAcceleration)) continue;
            if (best == null || end.BetterThan(best)) best = end;
        }
        if (best == null) return null;
        var choices = new Candidate[candidateRows.Length];
        var walk = best;
        for (int i = candidateRows.Length - 1; i >= 0; i--)
        {
            choices[i] = walk!.Choice!;
            walk = walk.Prior;
        }
        return choices;
    }

    public IEnumerable<Edit> Select(List<object> trials, PmmProjectPlayback playback)
    {
        var (coreStart, coreEnd) = FkSolve.CoreRange(request);
        int rampIn = request.RampInFrames ?? 0;
        int rampOut = request.RampOutFrames ?? 0;
        var startValues = FkSolve.FrameAngles(joints, request.Start);
        var endValues = FkSolve.FrameAngles(joints, request.End - 1);
        var clip = new Lazy<MotionClip>(() => MmdBoneMotionAdapter.Convert(
            playback.Plan.Models.Single(m => m.Source.Index == request.Actor).Motion));
        double[]? before = request.Start > 0
            ? FkAudit.Neighbors(source, joints, request.Start - 1, clip, request.AllowMultiAxisNeighbors, startValues)
            : null;
        double[]? after = request.End <= playback.DurationFrames
            ? FkAudit.Neighbors(source, joints, request.End, clip, request.AllowMultiAxisNeighbors, endValues)
            : null;
        var selected = rampIn == 0 && rampOut == 0
            ? FkPosePath.Select(rows.ToArray(), startValues, endValues,
                request.MaxStep, request.MaxAcceleration, before, after)
            : SelectWithRamps(rows.ToArray(), startValues, endValues, rampIn, rampOut,
                request.MaxStep, request.MaxAcceleration, before, after);
        if (selected == null)
            throw new SolveFailure("no continuous path among pose candidates", new { request.MaxStep, request.MaxAcceleration, trials });
        trials.Add(new { selected, priority = "fewest changed keys, least angular travel, then largest minimum margin" });
        var edits = new List<Edit>();
        if (rampIn > 0)
        {
            for (int f = request.Start + 1; f < coreStart; f++)
            {
                double s = FkSolve.Smoothstep(f - request.Start, rampIn);
                var blended = FkSolve.BlendAngles(joints, startValues, selected[0].Angles, s);
                edits.AddRange(FkSolve.BuildEdits(joints, f, blended));
            }
        }
        for (int i = 0; i < selected.Length; i++)
            edits.AddRange(Edits(coreStart + i, selected[i]));
        if (rampOut > 0)
        {
            for (int f = coreEnd + 1; f < request.End - 1; f++)
            {
                double s = FkSolve.Smoothstep(f - coreEnd, rampOut);
                var blended = FkSolve.BlendAngles(joints, selected[^1].Angles, endValues, s);
                edits.AddRange(FkSolve.BuildEdits(joints, f, blended));
            }
        }
        return edits;
    }

    public void Verify(Template scene, List<object> trials)
    {
        var (coreStart, coreEnd) = FkSolve.CoreRange(request);
        var reader = Bind(scene);
        var doc = Observation.ForPlayback(scene.Doc);
        using var p = scene.Playback(doc,bonesOnly:true);
        using var independent = scene.Playback(doc,bonesOnly:true);
        for (int f = request.Start; f < request.End; f++)
        {
            if (f == request.Start) p.Seek(f);
            else p.Advance(f,1d/30);
            independent.Seek(f);
            var m = reader.Sample(p);
            var checks = reader.Add(m,(scope.Cuts ?? []).Contains(f-1));
            bool isCore = f >= coreStart && f <= coreEnd;
            bool violated = checks.Any(c => (isCore || c.Key is "travel" or "world step" or "joint step") && c.Value != true);
            if (violated || !Workspace.Encode(m).AsSpan().SequenceEqual(Workspace.Encode(reader.Sample(independent))) ||
                isCore && (m.Target != baseline[f-coreStart].Target || m.FacingFrame != baseline[f-coreStart].FacingFrame))
                throw new SolveFailure("pose readback conflict",new { frame = f,checks, observed = reader.Report() });
        }
        trials.Add(new { poseIntent = reader.Report(), window = "interior targets, fixed guards included for steps" });
    }
}
