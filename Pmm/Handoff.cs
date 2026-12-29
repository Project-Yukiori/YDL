using System.Globalization;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;
using static Workspace;

record Hand(string Role,int Wrist,float Grip);
record Delivery(string Snapshot,Hand From,Hand To,int Prop,int Frame,int Root,double Walk,double Reach,
    int Release,int Meet,Dictionary<int,double> Overrides)
{
    public static Delivery Parse(string file)
    {
        AssetPathSafety.RejectReparsePoints(Path.GetFullPath(file));
        var lines = File.ReadAllLines(file).Where(s=>!string.IsNullOrWhiteSpace(s))
            .Select(s=>s.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).ToArray();
        string[] Line(int i,string verb,int n)
        {
            Require(i<lines.Length && lines[i].Length==n && lines[i][0]==verb,"expected "+verb);
            return lines[i];
        }
        int I(string s) => int.Parse(s,NumberStyles.None,CultureInfo.InvariantCulture);
        float F(string s) => float.Parse(s,NumberStyles.Float,CultureInfo.InvariantCulture);
        Hand Role(int i,string verb)
        {
            var row = Line(i,verb,i==2 ? 5 : 4);
            return new(row[1],I(row[2]),F(row[3]));
        }
        var take = Line(3,"transfer",3);
        var walk = Line(4,"arrive",4);
        var overrides = new Dictionary<int,double>();
        for (int i=8;i<lines.Length;i++)
        {
            var row = Line(i,"override-gaze",3);
            Require(overrides.TryAdd(I(row[1]),double.Parse(row[2],NumberStyles.Float,CultureInfo.InvariantCulture)),"duplicate override");
        }
        int frame = I(take[2]);
        Require(frame>=3 && frame<int.MaxValue-2 && I(walk[2])==frame-2 &&
            I(Line(5,"cut",2)[1])==frame-1,"invalid beats: arrive at transfer-2 and cut at transfer-1");
        var release = Line(6,"release-op",2);
        var meet = Line(7,"meet",2);
        return new(Line(0,"snapshot",2)[1],Role(1,"give"),Role(2,"receive"),I(take[1]),frame,
            I(walk[1]),double.Parse(walk[3],NumberStyles.Float,CultureInfo.InvariantCulture),
            double.Parse(Line(2,"receive",5)[4],NumberStyles.Float,CultureInfo.InvariantCulture),I(release[1]),I(meet[1]),overrides);
    }
}

record TransferKeys(int Transfer,int Frame,int Giver,int OldBone,int NewBone,Edit[] Edits)
{
    public (Template Scene, List<object> Changes) Apply(Template scene,Scope scope)
    {
        var a = scene.Doc.Accessories.Single(p=>p.Index==Transfer);
        var k = a.Keyframes.OrderBy(k=>k.Frame).Last();
        int end = checked(Clock.Last(scene.Doc,Clock.Tracks(scene))+1);
        Require((scope.Accessories??[]).Contains(Transfer) && Frame>=scope.Start && end<=scope.End,
            "accessory outside authorization");
        Require(!scope.Locks.Any(l=>l.Track==$"accessory/{Transfer}" && l.Start<end && Frame<l.End),"accessory lock");
        var previous = PmmTrackSampling.AccessoryAt(scene.Doc,Transfer,Frame-1);
        Require(previous.ParentModelIndex==Giver && previous.ParentBoneIndex==OldBone,"wrong prior attachment");
        Require(k.Frame==Frame && k.ParentModelIndex==Giver && k.ParentBoneIndex==OldBone &&
            Giver!=scope.Actor && k.Visible,"requires final attached accessory key");
        var (bytes,changes) = Edits.Length==0
            ? (scene.Bytes.ToArray(),new List<object>())
            : Plan.Apply(scene,scope,Edits);
        int offset = checked((int)k.Offset+17);
        BitConverter.GetBytes(scope.Actor).CopyTo(bytes,offset);
        BitConverter.GetBytes(NewBone).CopyTo(bytes,offset+4);
        changes.Add(new { track=$"accessory/{Transfer}", Frame, action="parent", offset,
            before=new[]{Giver,OldBone}, after=new[]{scope.Actor,NewBone}, impact=new[]{Frame,end} });
        return (new(scene.FileName,scene.Doc.AnsiCodePage,bytes),changes);
    }
}

static class Handoff
{
    public static void Run(string[] args)
    {
        var (book,scene,scope,revision) = Open(args[1]);
        var shot = Continuity.Verify(args[2],scene,scope,revision);
        var d = Delivery.Parse(args[3]);
        Require(d.Snapshot==shot.Digest() && shot.Replay.Consistent,"stale delivery");
        var q = shot.Request;
        var a = q.Cast.Single(c=>c.Id==d.From.Role);
        var b = q.Cast.Single(c=>c.Id==d.To.Role);
        int f = d.Frame;
        Require(a.Actor!=b.Actor && b.Actor==scope.Actor && a.Gaze!=null && b.Gaze!=null,"invalid cast");
        Require(q.Start<=f-6 && q.End>=d.Meet+1L && d.Meet>=f+2 && q.End==Clock.Last(scene.Doc,Clock.Tracks(scene))+1L &&
            (scope.Cuts??[]).Contains(f-1),"need six lead frames, cut at transfer-1, meet >= transfer+2 and shot through project end");
        Require(d.Overrides.Keys.All(i=>i==f-2 || i==f-1),"override outside watch: transfer-2 or transfer-1 only");
        var local = scope with { Start=Math.Max(scope.Start,q.Start+1), End=Math.Min(scope.End,q.End-1) };
        string root = $"m{b.Actor}/b{d.Root}", wrist = $"m{b.Actor}/b{d.To.Wrist}";
        Require(scene.Models[b.Actor].Model.Bones[scene.Bound(root).PmxIndex].ParentIndex<0 &&
            root!=wrist && root!=b.Gaze && wrist!=b.Gaze && d.From.Grip!=d.To.Grip,"invalid root or grip");
        var (stage,edits) = Plan.Translations(scene,local,[new(root,f-2,"x",[d.Walk]),new(wrist,f,"x",[d.Reach])]);
        int translations = edits.Count;
        using (var p = stage.Playback(Observation.ForPlayback(stage.Doc),true))
        {
            var goal = TransferAudit.Look(b.Gaze!,d.Prop);
            var probe = TransferAudit.Probe(stage,b.Actor,goal,f-2,d.Meet+1);
            var axis = Hinge.Axis(stage,b.Gaze!,"Z");
            var read = Observation.Bone(stage,b.Gaze!);
            var limit = new JointLimit(b.Gaze!,stage.Bound(b.Gaze!).PmxIndex,"Z",-90,90);
            var request = new SolveRequest(revision,b.Actor,f-2,f,"gaze",goal,[limit],8,.001,180,360);
            var track = stage.Tracks[b.Gaze!].Cast<PmmBoneKeyframe>().ToDictionary(k=>k.Frame);
            double Angle(int i) => Hinge.Angle(track[i].Rotation,axis);
            void Set(int i,double angle)
            {
                Require(angle>=limit.Min && angle<=limit.Max,"gaze outside limits");
                if (Hinge.Rotation(axis,angle)!=track[i].Rotation) edits.Add(new(b.Gaze!,i,"hingeZ",[angle]));
            }
            void Ease(int start,int end,double first,double last)
            {
                for (int i=start+1;i<end;i++)
                {
                    _ = Angle(i);
                    double t = (double)(i-start)/(end-start);
                    Set(i,first+(last-first)*t*t*(3-2*t));
                }
            }
            for (int i=f-2;i<f;i++)
            {
                p.Seek(i);
                var w = read(p).World!.Value;
                double original = Angle(i);
                var result = FkSearch.Find(probe.Sample(p),
                    [new(w.Translation,Vector3.Normalize(Vector3.TransformNormal(axis,w)),original,limit)],request);
                double angle = d.Overrides.GetValueOrDefault(i,result.Angles[0]);
                Set(i,angle);
                if (i==f-2) Ease(f-6,i,Angle(f-6),angle);
                else Ease(i,d.Meet,angle,Angle(d.Meet));
            }
        }
        var prior = edits.Count==translations ? stage :
            new Template(scene.FileName,book.Page,Plan.Apply(scene,local,edits.ToArray()).Data);
        var transfer = new TransferKeys(d.Prop,f,a.Actor,d.From.Wrist,d.To.Wrist,edits.ToArray());
        var (candidate,changes) = transfer.Apply(scene,local with { End=scope.End });
        var evidence = TransferAudit.Check(prior,candidate,d,a,b);
        var next = book with { History=[..book.History,new Step(null,null,transfer)] };
        string nextRevision = Hash(Encode(next));
        string token = Hash(Encode(new { revision,d,nextRevision }));
        var output = Encode(new { revision,nextRevision,token,script=d,changes,evidence,pmIn=Hash(scene.Bytes),pmOut=Hash(candidate.Bytes) });
        if (args[0]=="handoff-apply")
        {
            Require(args[4]==token,"stale handoff preview");
            Save(args[1],args[5],next);
        }
        Console.OpenStandardOutput().Write(output);
    }
}
