using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using static Template;
using static TransferAudit;

static class GripAudit
{
    static object Touch(Contact probe,PmmProjectPlayback play,GripHand h)
    {
        Require(play.Plan.Models.Single(m=>m.Source.Index==h.Actor).VisibleAt((uint)play.CurrentFrame),
            "hidden grip participant");
        var hit=probe.Sample(play);
        if (!(hit.Range<=Distance && hit.AnchorHit?.NearSurface==true))
            throw new SolveFailure("grip contact lost",new { h.Actor,hit });
        return new { h.Actor,hit.Anchor,hit.Target,hit.Range,hit.AnchorHit };
    }

    static Matrix4x4 World(PmmProjectPlayback play,PmmAccessoryPose pose)
    {
        Require(pose.Visible && pose.Opacity>0,"hidden grip accessory");
        var parent=play.GetBoneWorldTransform(pose.ParentModelIndex,pose.ParentBoneIndex);
        return Rigid(PmmAccessoryScene.WorldTransform(pose,parent));
    }

    public static object Check(Template source,Template candidate,GripRequest r,int last)
    {
        int f=r.Frames[0],end=r.End;
        bool returns=end<=last;
        int through=returns ? end+1 : last;
        using var before=source.Playback(Observation.ForPlayback(source.Doc),true);
        using var after=candidate.Playback(Observation.ForPlayback(candidate.Doc),true);
        Require(through<=before.DurationFrames && through<=after.DurationFrames,"incomplete accessory playback");
        Contact Anchor(GripHand h) => Probe(candidate,h.Actor,
            new(h.Track(),h.Point,[0,0,1],h.Surface,Distance,Accessory:r.Accessory),f-1,through+1);
        var give=Anchor(r.From); var take=Anchor(r.To);
        var poses=new List<object>(); var halfFrames=new List<object>();
        var path=new Matrix4x4[through-f+2];
        Matrix4x4 reference=default,returnReference=default,prior=default;
        float maxPosition=0,maxAngle=0,maxSpeed=0,maxSpin=0;
        for (int frame=f-1;frame<=through;frame++)
        {
            before.Seek(frame); after.Seek(frame);
            var a=PmmTrackSampling.AccessoryAt(source.Doc,r.Accessory,frame);
            var b=PmmTrackSampling.AccessoryAt(candidate.Doc,r.Accessory,frame);
            var expected=frame>=f && frame<end ? r.To : r.From;
            Require(b.ParentModelIndex==expected.Actor && b.ParentBoneIndex==expected.Bone,"unexpected grip holder");
            Require(a.Scale==b.Scale && a.ShadowEnabled==b.ShadowEnabled && a.Visible==b.Visible &&
                a.Opacity==b.Opacity,"grip display controls changed");
            var old=World(before,a); var current=World(after,b);
            int i=frame-f+1;
            path[i]=current;
            if (frame==f) reference=old;
            if (frame==end) returnReference=old;
            maxPosition=Math.Max(maxPosition,Vector3.Distance(old.Translation,current.Translation));
            maxAngle=Math.Max(maxAngle,MotionTrace.AngularStep(old,current).Length());
            Require(maxPosition<=Distance && maxAngle<=Degrees,"grip world mismatch at "+frame);
            float[]? velocity=null,spin=null;
            if (i>0)
            {
                var v=current.Translation-path[i-1].Translation;
                var w=MotionTrace.AngularStep(path[i-1],current);
                velocity=ModelProfile.V(v); spin=ModelProfile.V(w);
                maxSpeed=Math.Max(maxSpeed,Vector3.Distance(v,old.Translation-prior.Translation));
                maxSpin=Math.Max(maxSpin,Vector3.Distance(w,MotionTrace.AngularStep(prior,old)));
                Require(maxSpeed<=Distance && maxSpin<=Degrees,"grip velocity mismatch at "+frame);
            }
            prior=old;
            poses.Add(new { frame,b.ParentModelIndex,b.ParentBoneIndex,b.Scale,b.ShadowEnabled,b.Opacity,
                original=new Pose(old).Describe(null),actual=new Pose(current).Describe(null),velocity,spin,
                giver=frame<=f || frame>=end ? Touch(give,after,r.From) : null,
                receiver=frame>=f && frame<=end ? Touch(take,after,r.To) : null });

            // Parent switches are discrete, but translation and Euler channels interpolate.
            // Expose subframe loss separately even for adjacent protected keys.
            if (frame<through && frame<end)
            {
                double time=frame+.5;
                before.Seek(time); after.Seek(time);
                var left=World(before,PmmTrackSampling.AccessoryAt(source.Doc,r.Accessory,time));
                var right=World(after,PmmTrackSampling.AccessoryAt(candidate.Doc,r.Accessory,time));
                halfFrames.Add(new { time,drift=Vector3.Distance(left.Translation,right.Translation),
                    angle=MotionTrace.AngularStep(left,right).Length() });
            }
        }
        var transfer=Transition("take",reference,path[..3],"incoming grip discontinuity");
        var handback=returns ? Transition("return",returnReference,path[^3..],"return grip discontinuity") : null;
        return new { transfer,handback,poses,halfFrames,maxPosition,maxAngle,maxSpeed,maxSpin,
            distanceBudget=Distance,degreeBudget=Degrees,integerFramesOnly=true,
            warning=before.Plan.Document!=source.Doc ? Observation.StartupLightWarning : null,
            unknown=new[]{"continuous contact and subframe continuity","finger pressure","physics","final image"} };
    }
}
