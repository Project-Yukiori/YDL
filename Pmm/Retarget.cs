using System.Numerics;
using static Template;
using static Workspace;
using static MotionLibrary;

record Placement(string Digest, string Purpose, string ModelSha256, string[] From, SolveRequest Motion);

static class Retarget
{
    record Mapping(MotionSegment Source, MotionSegment Target, int Sign, float Scale);

    static Mapping Match(MotionSegment a,MotionSegment b)
    {
        var from = new Vector3(a.Basis);
        var to = new Vector3(b.Basis);
        var x = new Vector3(a.Rest);
        var y = new Vector3(b.Rest);
        float scale = y.Length()/x.Length();
        if (a.Name!=b.Name || Vector3.Normalize(x)!=Vector3.Normalize(y) || from!=to && from!=-to ||
            !float.IsFinite(scale) || scale<=0)
            throw new SolveFailure("incompatible joint or basis",new { source=a,target=b,
                remedy="bind matching anatomical names, aligned rest directions and parallel or opposite hinge axes" });
        return new(a,b,from==to ? 1 : -1,scale);
    }

    public static void Run(string[] args, ExternalPmx? selection = null)
    {
        var (book,scene,scope,revision) = Open(args[1], selection);
        var (clip,digest) = Read(args[2]);
        var placement = Load<Placement>(args[3]);
        var r = placement.Motion;
        Require(placement.Digest==digest && placement.Purpose==clip.Source.Purpose,"clip digest or purpose mismatch");
        Require(r.Revision==revision && scope.Actor==r.Actor &&
            placement.ModelSha256==ModelProfile.ModelHash(scene,r.Actor),"stale destination or model");
        Require((long)r.End-r.Start==clip.Frames && r.Joints.Length==clip.Tracks.Length &&
            placement.From.SequenceEqual(clip.Tracks.Select(p=>p.Segment.Track)) &&
            r.Goal.Point.Length==0,"explicit mapping, duration and automatic anchor required");
        var joints = Chain(scene,scope,r);
        var map = joints.Select((j,i)=>Match(clip.Tracks[i].Segment,Describe(scene,r.Actor,j))).ToArray();
        int touch = checked(r.Start+clip.ContactOffset);
        r = r with { Goal=r.Goal with { Point=ModelProfile.V(new Vector3(clip.Point)*map[0].Scale) } };
        var angles = new double[joints.Length][];
        for (int i=0;i<joints.Length;i++)
        {
            var limit = joints[i].Limit;
            Require(!scope.Locks.Any(g=>g.Track==limit.Track && g.Start<r.End-1 && r.Start+1<g.End),
                "manual lock "+limit.Track);
            angles[i] = clip.Tracks[i].Angles.Select(a=>a*map[i].Sign).ToArray();
            Require(angles[i].All(a=>a>=limit.Min && a<=limit.Max),"mapped angle outside limits "+limit.Track);
        }

        Edit[] Edits()
        {
            var edits = new List<Edit>();
            for (int i=0;i<joints.Length;i++)
            for (int offset=1;offset<clip.Frames-1;offset++)
            {
                int frame = r.Start+offset;
                var j = joints[i];
                double a = angles[i][offset];
                if (Hinge.Rotation(j.Axis,a)!=j.Keys[frame].Rotation)
                    edits.Add(new(j.Limit.Track,frame,"hinge"+j.Limit.Axis,[a]));
            }
            return edits.ToArray();
        }

        var before = Measure(scene,r,touch);
        var mapped = Edits();
        var stage = mapped.Length==0 ? scene : scene.Rebuild(Plan.Apply(scene,scope,mapped).Data);
        var provisional = Measure(stage,r,touch);
        var staged = Chain(stage,scope,r);
        FkSearch.Result correction;
        using (var player = stage.Playback(Observation.ForPlayback(stage.Doc),true))
        {
            player.Seek(touch);
            correction = FkSearch.Find(provisional,staged.Select(j=>j.Pivot(player,touch)).ToArray(),r);
        }
        for (int i=0;i<joints.Length;i++)
            if (correction.Angles[i]!=staged[i].Angle(touch))
                angles[i][clip.ContactOffset]=correction.Angles[i];

        var edits = Edits();
        if (edits.Length==0) throw new SolveFailure(before.Range>r.MaxError ? "target not reached" : "no retarget change",
            new { before,provisional,correction });
        var (bytes,changes) = Plan.Apply(scene,scope,edits);
        var candidate = scene.Rebuild(bytes);
        var audit = FkAudit.Check(scene,candidate,r,joints,new() { [touch]=before },[new { provisional,correction }],touch);
        var after = Measure(candidate,r,touch);
        var reuse = new Reuse(digest,clip.Source,edits);
        var next = book with { History=[..book.History,new Step(edits,null,null,reuse)] };
        string nextRevision = Hash(Encode(next));
        string token = Hash(Encode(new { revision,placement,nextRevision }));
        var report = Encode(new { revision,nextRevision,token,digest,clip.Source,map,request=r,touch,
            before,provisional,correction,after,changes,audit,
            losses=new[]{"rotation samples only; target curves retained","one accessory contact frame; no continuous guarantee",
                "local locks do not pin descendant world positions"},
            substitutedSavedLight=Observation.ForPlayback(scene.Doc)!=scene.Doc,
            pmIn=Hash(scene.Bytes),pmOut=Hash(bytes) });
        if (args[0]=="clip-apply")
        {
            Require(args[4]==token,"stale retarget preview");
            Save(args[1],args[5],next);
        }
        Console.OpenStandardOutput().Write(report);
    }
}
