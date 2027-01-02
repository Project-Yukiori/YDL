using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;
using static Workspace;

record GripHand(int Actor,int Bone,string ModelSha256,float[] Point,float[] Surface)
{
    public string Track() => $"m{Actor}/b{Bone}";
}
record GripRequest(string Revision,int Accessory,GripHand From,GripHand To,int[] Frames,int End,int MaxFrames,
    bool IntegerFramesOnly);
record GripStep(GripRequest Grip,string Output);

static class Grip
{
    static (PmmAccessoryKeyframe[] Keys,int Last) Validate(Template t,Scope scope,string revision,GripRequest r)
    {
        Require(r.Revision==revision && r.IntegerFramesOnly,"stale grip or missing integer-frame acknowledgement");
        Require(t.Doc.Settings.PhysicsSimulationMode==0,"grip requires nonphysical playback");
        Require(r.From.Actor!=r.To.Actor && r.To.Actor==scope.Actor && scope.Tracks.Contains(r.To.Track()) &&
            (scope.Accessories??[]).Contains(r.Accessory),"unauthorized receiver or accessory");
        foreach (var h in new[]{r.From,r.To})
            Require(t.Tracks.ContainsKey(h.Track()) && ModelProfile.ModelHash(t,h.Actor)==h.ModelSha256,
                "invalid grip binding");
        string track=$"accessory/{r.Accessory}";
        var tracks=Clock.Tracks(t);
        int last=Clock.Last(t.Doc,tracks);
        var keys=tracks[track].Cast<PmmAccessoryKeyframe>().ToArray();
        for (int i=0;i<keys.Length;i++)
        {
            var k=keys[i];
            Require((i==0 ? k.Frame==0 : k.Frame>keys[i-1].Frame && k.PreviousIndex==keys[i-1].ObjectIndex) &&
                k.NextIndex==(i+1==keys.Length ? 0 : keys[i+1].ObjectIndex),"ambiguous accessory chain");
        }
        Require(r.Frames.Length>0 && last<r.MaxFrames,"missing grip frames or replay budget");
        int first=r.Frames[0];
        int start=Array.FindIndex(keys,k=>k.Frame==first);
        Require(first>0 && first<last && start>0 && keys[start-1].Frame==first-1 &&
            r.Frames.Length<=keys.Length-start,"need existing keys and adjacent prior guard");
        int stop=start+r.Frames.Length;
        bool tail=stop==keys.Length;
        Require(r.End==(tail ? last+1 : keys[stop].Frame) && (tail || r.End<last) &&
            (tail || r.End==r.Frames[^1]+1),"need exact hold end and adjacent return guard");
        Require(first-1>=scope.Start && (tail ? last : r.End)<scope.End,"grip interpolation outside scope");
        Require(!scope.Locks.Any(g=>g.Track==track && g.Start<=Math.Min(r.End,last) && g.End>first-1),"grip interpolation lock");
        for (int i=start-1;i<Math.Min(stop+1,keys.Length);i++)
        {
            var k=keys[i];
            Require(k.ParentModelIndex==r.From.Actor && k.ParentBoneIndex==r.From.Bone,
                "expected old hand through return guard");
            if (i>=start && i<stop)
                Require(k.Frame==r.Frames[i-start] && k.Frame==first+i-start,"need consecutive named grip keys");
        }
        return (keys[start..stop],last);
    }

    // PMM row vectors rotate Z, X, Y. Recover the principal chart from
    // M32=-sin(X), (M31,M33)=cos(X)*(sin(Y),cos(Y)), likewise M12,M22 for Z.
    static Vector3 Angles(Matrix4x4 local,Vector3 prior)
    {
        double cosine=Math.Sqrt((double)local.M31*local.M31+(double)local.M33*local.M33);
        Require(cosine>8*(MathF.BitIncrement(1)-1),"ambiguous grip Euler axes");
        double x=Math.Atan2(-local.M32,cosine),y=Math.Atan2(local.M31,local.M33),z=Math.Atan2(local.M12,local.M22);
        static float Near(double a,float old) => (float)(old+Math.IEEERemainder(a-old,Math.Tau));
        Vector3 Branch(double a,double b,double c) => new(Near(a,prior.X),Near(b,prior.Y),Near(c,prior.Z));
        var one=Branch(x,y,z);
        var two=Branch(Math.PI-x,y+Math.PI,z+Math.PI);
        return Vector3.DistanceSquared(one,prior)<=Vector3.DistanceSquared(two,prior) ? one : two;
    }

    public static (Template Scene,object Report) Apply(Template t,Scope scope,string revision,GripRequest r)
    {
        var (keys,last)=Validate(t,scope,revision,r);
        var changes=new List<object>();
        var bytes=t.Bytes.ToArray();
        Vector3 previous=PmmTrackSampling.AccessoryAt(t.Doc,r.Accessory,r.Frames[0]-1).Rotation;
        using (var play=t.Playback(Observation.ForPlayback(t.Doc),true))
        foreach (var k in keys)
        {
            play.Seek(k.Frame);
            var old=PmmTrackSampling.AccessoryAt(t.Doc,r.Accessory,k.Frame);
            var world=PmmAccessoryScene.WorldTransform(old,play.GetBoneWorldTransform(r.From.Actor,r.From.Bone));
            Require(Matrix4x4.Invert(play.GetBoneWorldTransform(r.To.Actor,r.To.Bone),out var inverse),
                "singular receiving hand");
            var relative=world*inverse;
            var rotation=Angles(TransferAudit.Rigid(relative),previous);
            previous=rotation;
            var changed=old with { ParentModelIndex=r.To.Actor,ParentBoneIndex=r.To.Bone,
                Translation=relative.Translation,Rotation=rotation };
            int offset=checked((int)k.Offset+17);
            var before=Payload(old);
            Require(bytes.AsSpan(offset,before.Length).SequenceEqual(before),"unexpected accessory layout");
            Payload(changed).CopyTo(bytes,offset);
            object Describe(PmmAccessoryPose p) => new { p.ParentModelIndex,p.ParentBoneIndex,
                translation=ModelProfile.V(p.Translation),rotation=ModelProfile.V(p.Rotation) };
            changes.Add(new { k.Frame,k.ObjectIndex,offset,length=before.Length,before=Describe(old),
                after=Describe(changed),k.Scale,k.ShadowEnabled,k.OpacityAndVisibility,
                interpolationStart=k.Frame-1,interpolationEnd=k==keys[^1] ? Math.Min(last,r.End) : k.Frame+1 });
        }
        var scene=t.Rebuild(bytes);
        var evidence=GripAudit.Check(t,scene,r,last);
        return (scene,new { changes,hold=new[]{r.Frames[0],r.End},interpolationStart=r.Frames[0]-1,
            interpolationEnd=Math.Min(last,r.End),evidence });
    }

    // Only the two signed parent indices and six native float channels.
    static byte[] Payload(PmmAccessoryPose p) =>
        [..BitConverter.GetBytes(p.ParentModelIndex),..BitConverter.GetBytes(p.ParentBoneIndex),
         ..ModelProfile.V(p.Translation).SelectMany(BitConverter.GetBytes),
         ..ModelProfile.V(p.Rotation).SelectMany(BitConverter.GetBytes)];

    public static void Run(string[] args, ExternalPmx? selection = null)
    {
        var (book,t,scope,revision)=Open(args[1], selection);
        var request=Load<GripRequest>(args[2]);
        var (candidate,report)=Apply(t,scope,revision,request);
        var step=new GripStep(request,Hash(candidate.Bytes));
        var next=book with { History=[..book.History,new Step(null,null,Grip:step)] };
        string token=Hash(Encode(next));
        var output=Encode(new { revision,token,pmIn=Hash(t.Bytes),pmOut=step.Output,request,report });
        if (args[0]=="grip-apply")
        {
            Require(args[3]==token,"stale grip preview");
            Save(args[1],args[4],next);
        }
        Console.OpenStandardOutput().Write(output);
    }
}
