using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using static Template;

static class TransferAudit
{
    internal const double Distance = .0001, Degrees = .001;
    public static ContactRequest Look(string source,int prop) =>
        new(source,[0,0,0],[-1,0,0],[0,0,0],Distance,Accessory:prop);
    public static Contact Probe(Template scene,int actor,ContactRequest goal,int first,int end) =>
        new(scene,new(actor,[goal.Source],first,end),goal);

    // Only the counterfactual copy keeps the OP slot attached at the release key.
    static Template StillAttached(Template scene, int actor,int slotBone,int frame,int receiver)
    {
        var m = scene.Doc.Models.Single(m=>m.Index==actor);
        int slot = m.OutsideParentSubjectBoneIndices.ToList().IndexOf(slotBone);
        var key = m.ModelKeyframes.Single(k=>k.Frame==frame);
        var prior = PmmTrackSampling.OutsideParentsAt(scene.Doc,actor,frame-1);
        Require(slot>=0 && prior[slot].ModelIndex==receiver && key.OutsideParents[slot].ModelIndex==-1,"expected OP release");
        var bytes = scene.Bytes.ToArray();
        int pos = checked((int)key.OutsideParents[slot].Offset);
        BitConverter.GetBytes(prior[slot].ModelIndex).CopyTo(bytes,pos);
        BitConverter.GetBytes(prior[slot].BoneIndex).CopyTo(bytes,pos+4);
        return new(scene.FileName,scene.Doc.AnsiCodePage,bytes);
    }

    static Matrix4x4 Prop(PmmProjectPlayback p,int id)
    {
        var pose = PmmTrackSampling.AccessoryAt(p.Plan.Document,id,p.CurrentFrame);
        Require(pose.Visible && pose.Opacity>0,"invisible prop");
        var world = PmmAccessoryScene.WorldTransform(pose,p.GetBoneWorldTransform(pose.ParentModelIndex,pose.ParentBoneIndex));
        return Rigid(world);
    }

    internal static Matrix4x4 Rigid(Matrix4x4 world)
    {
        // Separate uniform accessory scale before extracting orientation or angular velocity.
        Require(Matrix4x4.Decompose(world,out _,out var rotation,out var position),"singular accessory");
        return Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation))*Matrix4x4.CreateTranslation(position);
    }

    internal static object Transition(string name,Matrix4x4 reference,Matrix4x4[] path,string failure)
    {
        var a = path[0]; var b = path[1]; var c = path[2];
        float drift = Vector3.Distance(reference.Translation,b.Translation);
        float angle = MotionTrace.AngularStep(reference,b).Length();
        var incoming = b.Translation-a.Translation;
        var outgoing = c.Translation-b.Translation;
        float speedError = Vector3.Distance(incoming,outgoing);
        float spinError = Vector3.Distance(MotionTrace.AngularStep(a,b),MotionTrace.AngularStep(b,c));
        var evidence = new { name, sameFrameAttached = new Pose(reference).Describe(null),
            released = new Pose(b).Describe(null),drift,angle,speedError,spinError,
            incoming=ModelProfile.V(incoming),outgoing=ModelProfile.V(outgoing) };
        if (!(drift<=Distance && angle<=Degrees && speedError<=Distance && spinError<=Degrees))
            throw new SolveFailure(failure,evidence);
        return evidence;
    }

    public static object Check(Template prior,Template scene,Delivery d,CastMember a,CastMember b)
    {
        int f=d.Frame;
        using var playback = scene.Playback(Observation.ForPlayback(scene.Doc),true);
        using var old = prior.Playback(Observation.ForPlayback(prior.Doc),true);
        var keep = StillAttached(scene,a.Actor,d.Release,f,b.Actor);
        using var attached = keep.Playback(Observation.ForPlayback(keep.Doc),true);
        old.Seek(f);
        attached.Seek(f);
        var prop = new Matrix4x4[3];
        var op = new Matrix4x4[3];
        var samples = new List<object>();
        var stage = new Stage(scene);
        Contact Hold(CastMember role,Hand hand) => Probe(scene,role.Actor,
            new($"m{role.Actor}/b{hand.Wrist}",[hand.Grip,0,-.3f],[0,0,1],[hand.Grip,0,-.3f],Distance,
                Accessory:d.Prop),f-1,f+2);
        var left = Hold(a,d.From); var right = Hold(b,d.To);
        var watch = Probe(scene,b.Actor,Look(b.Gaze!,d.Prop),f-2,f);
        double Gaze(Contact probe)
        {
            var sample = probe.Sample(playback);
            Require(sample.GazeDegrees<=Degrees,"gaze error at "+playback.CurrentFrame);
            return sample.GazeDegrees!.Value;
        }
        foreach (var model in scene.Doc.Models.Where(m=>m.Index==a.Actor || m.Index==b.Actor))
            for (int t=f-2;t<=d.Meet;t++)
                Require(PmmMotionAdapter.EvaluateDiscreteKeyframe(model.InitialModelKeyframe,model.ModelKeyframes,(uint)t).Visible,
                    "hidden performer");
        playback.Seek(f-3);
        var beforeWalk = playback.GetBoneWorldTransform(b.Actor,d.Root).Translation;
        playback.Seek(f-2);
        var arrived = playback.GetBoneWorldTransform(b.Actor,d.Root).Translation;
        var walk = new { before=ModelProfile.V(beforeWalk),after=ModelProfile.V(arrived),
            distance=Vector3.Distance(beforeWalk,arrived) };
        foreach (int t in new[]{f-2,f-1})
        {
            playback.Seek(t);
            samples.Add(new { frame=t,watchDegrees=Gaze(watch) });
        }
        for (int i=0;i<3;i++)
        {
            int t=f-1+i;
            playback.Seek(t);
            prop[i]=Prop(playback,d.Prop);
            op[i]=playback.GetBoneWorldTransform(a.Actor,d.Release);
        }
        int previous = prior.Doc.Accessories.Single(x=>x.Index==d.Prop).Keyframes.Select(k=>k.Frame)
            .Where(t=>t<f).DefaultIfEmpty(0).Max();
        var handoff = Transition("accessory",Prop(old,d.Prop),prop,
            $"noncontinuous transfer; local compensation affects [{previous},{f})");
        var release = Transition("model OP",attached.GetBoneWorldTransform(a.Actor,d.Release),op,"OP discontinuity");
        for (int i=0;i<3;i++)
        {
            int t=f-1+i;
            playback.Seek(t);
            var giver = left.Sample(playback); var receiver = right.Sample(playback);
            foreach (var point in new[]{giver,receiver})
                if (!(point.Range<=Distance && point.AnchorHit?.NearSurface==true))
                    throw new SolveFailure("unreachable grip",point);
            var view = new CameraView(stage.Sample(playback),playback.Camera,playback.Plan.OutputWidth,playback.Plan.OutputHeight)
                .Sample(t,null,null,new() { ["grip"]=Vector3.Transform(new(0,0,-.31f),prop[i]) },0);
            if (view.State!="available") throw new SolveFailure("handoff framing",view);
            samples.Add(new { frame=t,giver,receiver,view, parent=PmmTrackSampling.AccessoryAt(scene.Doc,d.Prop,t).ParentModelIndex });
        }
        playback.Seek(d.Meet);
        double Face(CastMember who,CastMember other,float dir) => Gaze(Probe(scene,who.Actor,
            new(who.Gaze!,[0,0,0],[dir,0,0],[0,0,0],Distance,TargetBone:other.Gaze),d.Meet,d.Meet+1));
        return new { samples,handoff,release,walk,
            warning=playback.Plan.Document!=scene.Doc ? Observation.StartupLightWarning : null,
            meet=new { frame=d.Meet,giver=Face(a,b,1),receiver=Face(b,a,-1) },
            distanceBudget=Distance,degreeBudget=Degrees,
            unknown=new[]{"between samples","actual eye direction","finger pressure","physics","art direction"} };
    }
}
