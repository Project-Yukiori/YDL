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

    public void Propose(PmmProjectPlayback playback, ContactFrame contact, FkSearch.Pivot[] pivots, List<object> trials)
    {
        var m = original.Sample(playback);
        int frame = m.Frame;
        baseline.Add(m);
        if (m.Target == null || m.Desired == null || m.Axis == null || m.Target != contact.Target)
            throw new SolveFailure("unknown pose direction or conflicting contact reference",new { frame,m.Target,contactTarget = contact.Target,m.Desired });
        double distanceLimit = Math.Min(request.MaxError, intent.Limits!.Position ?? request.MaxError);
        double angleLimit = intent.Limits.FacingDegrees!.Value;
        var search = FkPoseSearch.Find(new(V(m.Anchor),V(m.Axis.Value)),
            new(V(contact.Target),V(m.Desired.Value)),pivots,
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

    public IEnumerable<Edit> Select(List<object> trials, PmmProjectPlayback playback)
    {
        double[] Values(int f)
        {
            var values = new double[joints.Length];
            foreach (var g in FkSolve.Groups(joints))
            {
                var a = g.Angles(f);
                for (int k = 0; k < g.JointIndices.Length; k++) values[g.JointIndices[k]] = a[k];
            }
            return values;
        }
        var startValues = Values(request.Start);
        var endValues = Values(request.End - 1);
        var clip = new Lazy<MotionClip>(() => MmdBoneMotionAdapter.Convert(
            playback.Plan.Models.Single(m => m.Source.Index == request.Actor).Motion));
        double[]? before = request.Start > 0
            ? FkAudit.Neighbors(source, joints, request.Start - 1, clip, request.AllowMultiAxisNeighbors, startValues)
            : null;
        double[]? after = request.End <= playback.DurationFrames
            ? FkAudit.Neighbors(source, joints, request.End, clip, request.AllowMultiAxisNeighbors, endValues)
            : null;
        var selected = FkPosePath.Select(rows.ToArray(), startValues, endValues,
            request.MaxStep, request.MaxAcceleration, before, after);
        if (selected == null)
            throw new SolveFailure("no continuous path among pose candidates", new { request.MaxStep, request.MaxAcceleration, trials });
        trials.Add(new { selected, priority = "fewest changed keys, least angular travel, then largest minimum margin" });
        return selected.SelectMany((choice, i) => Edits(request.Start + i + 1, choice));
    }

    public void Verify(Template scene, List<object> trials)
    {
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
            bool interior = f > request.Start && f < request.End-1;
            bool violated = checks.Any(c => (interior || c.Key is "travel" or "world step" or "joint step") && c.Value != true);
            if (violated || !Workspace.Encode(m).AsSpan().SequenceEqual(Workspace.Encode(reader.Sample(independent))) ||
                interior && (m.Target != baseline[f-request.Start-1].Target || m.FacingFrame != baseline[f-request.Start-1].FacingFrame))
                throw new SolveFailure("pose readback conflict",new { frame = f,checks, observed = reader.Report() });
        }
        trials.Add(new { poseIntent = reader.Report(), window = "interior targets, fixed guards included for steps" });
    }
}
