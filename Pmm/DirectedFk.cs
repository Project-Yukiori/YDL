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
    readonly List<Candidate[]> rows = [];
    readonly List<PoseIntent.Measurement> baseline = [];

    public DirectedFk(Template scene, Scope scope, SolveRequest request, FkSolve.Joint[] joints, PoseIntentRequest intent)
    {
        source = scene;
        this.scope = scope;
        this.request = request;
        this.joints = joints;
        this.intent = intent;
        Require(request.Mode == "contact" && intent.Source == request.Goal.Source &&
            intent.Point.SequenceEqual(request.Goal.Point), "pose requires the contact anchor");
        Require(intent.Axis != null && intent.Limits?.FacingDegrees is >= 0 and <= 180,
            "pose requires calibrated axis and facing limit");
        original = Bind(scene);
    }

    PoseIntent Bind(Template scene) => new(scene,request.Revision,
        new(request.Actor,[intent.Source],request.Start,request.End),intent);

    static Vector3 V(ContactPoint p) => new((float)p.X,(float)p.Y,(float)p.Z);

    IEnumerable<Edit> Edits(int f, Candidate choice)
    {
        for (int i = 0; i < joints.Length; i++)
        {
            var joint = joints[i];
            double angle = choice.Angles[i];
            if (angle == joint.Angle(f) || joint.Keys[f].Rotation == Hinge.Rotation(joint.Axis,angle)) continue;
            yield return new(joint.Limit.Track,f,"hinge"+joint.Limit.Axis,[angle]);
        }
    }

    public void Propose(PmmProjectPlayback playback, ContactFrame contact, FkSearch.Pivot[] pivots, List<object> trials)
    {
        var m = original.Sample(playback);
        int frame = m.Frame;
        baseline.Add(m);
        if (m.Target == null || m.Desired == null || m.Axis == null || m.Target != contact.Target)
            throw new SolveFailure("unknown pose direction or conflicting contact reference",new { frame,m.Target,contactTarget = contact.Target,m.Desired });
        var search = FkPoseSearch.Find(new(V(m.Anchor),V(m.Axis.Value)),
            new(V(contact.Target),V(m.Desired.Value)),pivots,
            Math.Min(request.MaxError,intent.Limits!.Position ?? request.MaxError),
            intent.Limits.FacingDegrees!.Value,request.Iterations);
        var feasible = new List<Candidate>();
        var considered = new List<object>();
        foreach (var choice in search.Choices)
        {
            var edits = Edits(frame,choice).ToArray();
            var scene = edits.Length == 0 ? source : source.Rebuild(Plan.Apply(source,scope,edits).Data);
            using var p = scene.Playback(Observation.ForPlayback(scene.Doc),bonesOnly:true);
            p.Seek(frame);
            var reader = Bind(scene);
            var measured = reader.Sample(p);
            var checks = reader.Add(measured,false);
            var hit = FkSolve.Probe(scene,request,request.Goal).Sample(p);
            bool ok = checks.Values.All(x => x == true) && measured.Target == m.Target &&
                measured.FacingFrame == m.FacingFrame && hit.Target == contact.Target &&
                FkAudit.MeetsGoal(request,hit,hit.Range);
            string? protection = null;
            if (ok)
            {
                foreach (var spec in request.Protect ?? [])
                {
                    var old = FkSolve.Probe(source,request,spec).Sample(playback);
                    var current = FkSolve.Probe(scene,request,spec).Sample(p);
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
        trials.Add(new { frame, before = m.FacingDegrees, search.Tested, considered });
        if (feasible.Count == 0)
            throw new SolveFailure("no verified pose in bounded search",new { frame,trials });
        rows.Add(feasible.ToArray());
    }

    public IEnumerable<Edit> Select(List<object> trials, PmmProjectPlayback playback)
    {
        double[] Values(int f) => joints.Select(j => j.Angle(f)).ToArray();
        var clip = new Lazy<MotionClip>(() => MmdBoneMotionAdapter.Convert(
            playback.Plan.Models.Single(m => m.Source.Index == request.Actor).Motion));
        double[]? before = request.Start > 0
            ? joints.Select(j => FkAudit.Neighbor(source, j, request.Start - 1, clip)).ToArray() : null;
        double[]? after = request.End <= playback.DurationFrames
            ? joints.Select(j => FkAudit.Neighbor(source, j, request.End, clip)).ToArray() : null;
        var selected = FkPosePath.Select(rows.ToArray(), Values(request.Start), Values(request.End - 1),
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
