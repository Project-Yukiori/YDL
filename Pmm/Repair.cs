using System.Numerics;
using Yukiori.Formats;
using static Template;
using static Workspace;

record RepairPolicy(ReviewRange Range,int[] Targets,int[] Keep,int MaxRounds,int MaxEdits,
    double MaxDeltaDegrees,double MinGain,Landmark[] Points,double Margin,ContactHold[] Contacts,Plant[] Plants);
record RepairPatch(string Audit,Edit[][] Rounds);
record RepairOutcome(Book Book,byte[] Bytes,string Token,object Report)
{
    public object Response(bool confirmed,bool images=false) => new { Report,Token,confirmed,images };
}

sealed class Repair
{
    readonly Template source;
    readonly Scope scope;
    readonly RepairPolicy policy;
    readonly ReviewRange r;
    readonly Vector3 axis;
    readonly Bend[] targets;
    readonly CutPair[] cutPairs;
    readonly int[] keep;
    readonly RepairGuards guards;
    readonly GuardEvidence baseline;
    readonly string audit;
    public int[] Frames { get; }

    public Repair(Template scene,Scope allowed,string revision,RepairPolicy request)
    {
        source=scene;
        policy=request;
        r=policy.Range;
        var keys = FeedbackQuery.Bind(scene,allowed,revision,r);
        Require(keys[0] is PmmBoneKeyframe && policy.MaxRounds>0 && policy.MaxEdits>0 &&
            policy.MaxDeltaDegrees is >0 and <180 && double.IsFinite(policy.MinGain) && policy.MinGain>0,
            "invalid repair channel or budgets");
        Require(policy.Targets.Length>0 && policy.Targets.Distinct().Count()==policy.Targets.Length &&
            policy.Keep.All(f=>f>=r.Start && f<r.End),"invalid targets or protected frames");
        Require(scene.Doc.Models.Single(m=>m.Index==r.Actor).ConstraintBoneIndices.Count==0,
            "cannot certify IK constraints");
        FkSolve.RequireIndependent(scene,r.Actor);
        axis = Hinge.Axis(scene,r.Track,"Z");
        var allCuts = FeedbackQuery.Cuts(scene,allowed);
        scope = allowed with { Cuts=allCuts.Select(c=>c.Left).ToArray() };
        cutPairs = allCuts.Where(c=>c.Touches(r)).ToArray();
        var readings = keys.Cast<PmmBoneKeyframe>().Select(k=>new KeyReading(k.Frame,Hinge.Angle(k.Rotation,axis))).ToArray();
        Require(!readings.Zip(readings.Skip(1)).Any(pair=>pair.Second.Frame>=r.Start && pair.First.Frame<r.End &&
            Math.Abs(pair.First.Value!.Value-pair.Second.Value!.Value)>=180),"ambiguous rotation interval");
        var bends = FeedbackQuery.Bends(readings,r);
        var cuts = cutPairs.SelectMany(c=>new[]{c.Left,c.Right});
        keep = policy.Keep.Concat(cuts).Concat(bends.Where(b=>b.Accent).Select(b=>b.Frame)).Distinct().Order().ToArray();
        targets = policy.Targets.Select(f=>
        {
            var b = bends.SingleOrDefault(k=>k.Frame==f) ?? throw new InvalidDataException("missing interior target "+f);
            if (b.Left<r.Start || b.Right>=r.End) throw new SolveFailure("impact outside repair window",b);
            if (keep.Any(k=>k>b.Left && k<b.Right)) throw new SolveFailure("protected beat or cut",b);
            if (allowed.Locks.Any(g=>g.Track==r.Track && g.Start<b.Right && g.End>b.Left))
                throw new SolveFailure("manual lock",b);
            Require(b.Reversal && !policy.Targets.Contains(b.Left) && !policy.Targets.Contains(b.Right),
                "requires isolated reversals "+f);
            return b;
        }).ToArray();
        Frames = targets.Select(x=>x.Frame).Concat(keep).Concat(policy.Contacts.Select(x=>x.Frame))
            .Distinct().Order().ToArray();
        guards = new(policy,scope,Frames);
        baseline = guards.Measure(source,source);
        audit = Hash(Encode(new { version=1,policy,targets,keep }));
    }

    double[] Errors(Template scene)
    {
        var keys = scene.Tracks[r.Track].Cast<PmmBoneKeyframe>().ToDictionary(k=>k.Frame);
        return targets.Select(b=>Hinge.Angle(keys[b.Frame].Rotation,axis)-b.Reference).ToArray();
    }
    static double Score(double[] errors) => Math.Sqrt(errors.Average(e=>e*e));

    public object Audit() => new
    {
        audit,policy,targets,keep,cutPairs,frames=Frames,baseline,
        metric="RMS degrees from fixed time-linear neighbors at selected reversals only",
        original=Score(Errors(source)),
        unknown=new[]{"intent beyond protected beats","unprobed contacts and plants","between samples",
            "dynamics, lighting and final pixels","manual effort and performance"}
    };

    public RepairOutcome Preview(Book book,RepairPatch patch,Action<string> locate)
    {
        Require(patch.Audit==audit,"stale audit");
        Require(patch.Rounds.Length>0 && patch.Rounds.Length<=policy.MaxRounds,"round budget");
        Require(patch.Rounds.Sum(a=>(long)a.Length)<=policy.MaxEdits,"edit budget");
        var last = source;
        var previous = Errors(source);
        var rounds = new List<object>();
        var accepted = new Dictionary<int,Edit>();
        for (int round=0;round<patch.Rounds.Length;round++)
        {
            string path = $"patch.rounds[{round}]";
            locate(path);
            var edits = patch.Rounds[round];
            Require(edits.Length>0,"empty round");
            for (int i=0;i<edits.Length;i++)
            {
                locate($"{path}[{i}]");
                var e = edits[i];
                Require(e.Track==r.Track && e.Action=="hingeZ" && e.Values.Length==1,"unapproved track or channel");
                Require(!keep.Contains(e.Frame),"protected beat or cut");
                var b = targets.SingleOrDefault(t=>t.Frame==e.Frame) ?? throw new InvalidDataException("unapproved target");
                Require(Math.Abs(e.Values[0]-b.Value)<=policy.MaxDeltaDegrees,"angle budget");
                var keys = source.Tracks[r.Track].Cast<PmmBoneKeyframe>();
                Require(keys.Where(k=>k.Frame==b.Left || k.Frame==b.Right).All(k=>
                    Math.Abs(e.Values[0]-Hinge.Angle(k.Rotation,axis))<180),"ambiguous rotation interval");
                accepted[e.Frame]=e;
            }
            locate(path);
            var (bytes,changes) = Plan.Apply(last,scope,edits);
            var scene = new Template(source.FileName,book.Page,bytes);
            var errors = Errors(scene);
            var gain = Score(previous)-Score(errors);
            for (int i=0;i<targets.Length;i++)
            {
                var b = targets[i];
                Require(Math.Abs(errors[i]-b.Error)<=policy.MaxDeltaDegrees,"native angle budget");
                if (edits.Any(e=>e.Frame==b.Frame) && Math.Abs(errors[i])>=Math.Abs(previous[i]))
                    throw new SolveFailure("no local improvement",new { b.Frame,prior=previous[i],current=errors[i] });
            }
            if (!(gain>=policy.MinGain)) throw new SolveFailure("insufficient improvement",new { gain,policy.MinGain });
            var safety = guards.Measure(scene,source);
            rounds.Add(new { round=round+1,changes,gain,oldScore=Score(previous),score=Score(errors),errors,safety,
                pmOut=Hash(bytes) });
            last=scene;
            previous=errors;
        }

        locate("result");
        var final = accepted.Values.ToArray();
        var combined = Plan.Apply(source,scope,final);
        Require(combined.Data.SequenceEqual(last.Bytes),"replay differs from draft");
        var next = book with { History=[..book.History,new Step(final,null)] };
        string nextRevision = Hash(Encode(next));
        string token = Hash(Encode(new { audit,patch,nextRevision }));
        return new(next,last.Bytes,token,new { review=Audit(),rounds,final,combined.Changes,nextRevision,
            pmIn=Hash(source.Bytes),pmOut=Hash(last.Bytes),score=Score(previous),
            rendering="optional fixed 800x600 CPU model comparison; opaque accessory subset, no effect or final lighting claim" });
    }
}
