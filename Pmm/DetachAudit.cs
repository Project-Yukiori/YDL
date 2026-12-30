using System.Numerics;
using Yukiori.Application;
using static Template;
using static TransferAudit;

static class DetachAudit
{
    public static object Check(Template source,Template candidate,Scope scope,DetachRequest r,int last)
    {
        var original=source.Doc.Models.Single(m=>m.Index==r.Actor);
        var edited=candidate.Doc.Models.Single(m=>m.Index==r.Actor);
        var readback=edited.ModelKeyframes.ToDictionary(k=>k.Frame);
        foreach (var k in original.ModelKeyframes)
        {
            var current=readback[k.Frame];
            Require(k.Visible==current.Visible && k.ConstraintEnabled.SequenceEqual(current.ConstraintEnabled),
                "model controls changed");
            for (int slot=0;slot<k.OutsideParents.Count;slot++)
            {
                var prior=k.OutsideParents[slot];
                var now=current.OutsideParents[slot];
                Require(k.Frame==r.Frame && slot==r.Slot ? now.ModelIndex==-1 && now.BoneIndex==-1 : prior==now,
                    "unexpected OP readback");
            }
        }

        using var a=source.Playback(Observation.ForPlayback(source.Doc),true);
        using var b=candidate.Playback(Observation.ForPlayback(candidate.Doc),true);
        Require(last<=a.DurationFrames && last<=b.DurationFrames,"short playback");
        var participants=a.Plan.Models.Where(m=>m.Source.Index==r.Actor || m.Source.Index==r.ParentActor).ToArray();
        var bones=source.Doc.Models.SelectMany(m=>Enumerable.Range(0,m.BoneNames.Count)
            .Select(i=>(actor:(int)m.Index,bone:i))).ToArray();
        var previous=new (Matrix4x4 A,Matrix4x4 B)[bones.Length];
        var path=new Matrix4x4[3];
        var reference=Matrix4x4.Identity;
        var samples=new List<object>();
        var cuts=FeedbackQuery.Cuts(source,scope);
        var inspect=cuts.SelectMany(c=>new[]{c.Left,c.Right}).ToHashSet();
        float drift=0,angle=0,speedError=0,spinError=0;
        int checkedHalfFrames=0;
        for (int f=0;f<=last;f++)
        {
            a.Seek(f);
            b.Seek(f);
            if (f>=r.Frame-1 && f<=r.End)
                foreach (var m in participants)
                    Require(m.VisibleAt((uint)f),"hidden OP participant");
            bool detail=f==0 || f==last || inspect.Contains(f) || f>=r.Frame-1 && f<=r.End;
            var poses=new List<object>();
            for (int i=0;i<bones.Length;i++)
            {
                var (actor,bone)=bones[i];
                var x=a.GetBoneWorldTransform(actor,bone);
                var y=b.GetBoneWorldTransform(actor,bone);
                CheckPose(x,y,f,actor,bone);
                var (old,updated)=previous[i];
                if (f>0)
                {
                    speedError=Math.Max(speedError,Vector3.Distance(x.Translation-old.Translation,y.Translation-updated.Translation));
                    spinError=Math.Max(spinError,Vector3.Distance(MotionTrace.AngularStep(old,x),MotionTrace.AngularStep(updated,y)));
                    Require(speedError<=Distance && spinError<=Degrees,$"velocity mismatch m{actor}/b{bone} at {f}");
                }
                previous[i]=(x,y);
                if (actor==r.Actor && bone==r.Bone && f>=r.Frame-1 && f<=r.Frame+1)
                {
                    path[f-r.Frame+1]=y;
                    if (f==r.Frame) reference=x;
                }
                if (detail && actor==r.Actor)
                    poses.Add(new { bone,before=new Pose(x).Describe(null),after=new Pose(y).Describe(null),
                        velocity=f==0 ? null : ModelProfile.V(y.Translation-updated.Translation),
                        angularVelocity=f==0 ? null : ModelProfile.V(MotionTrace.AngularStep(updated,y)) });
            }
            if (detail) samples.Add(new { frame=f,poses });
            if (f<last && (f<r.Frame || f>=r.End))
            {
                a.Seek(f+.5);
                b.Seek(f+.5);
                foreach (var (actor,bone) in bones)
                    CheckPose(a.GetBoneWorldTransform(actor,bone),b.GetBoneWorldTransform(actor,bone),f+.5,actor,bone);
                checkedHalfFrames++;
            }
        }
        var release=Transition("model OP",reference,path,"OP discontinuity");
        return new { release,frames=last+1,checkedHalfFrames,bones=bones.Length,cuts,samples,
            drift,angle,speedError,spinError,distanceBudget=Distance,degreeBudget=Degrees,
            warning=a.Plan.Document!=source.Doc ? Observation.StartupLightWarning : null,
            savedEditorPose="unchanged",unknown=new[]{"between samples","physics","rendered appearance"} };

        void CheckPose(Matrix4x4 x,Matrix4x4 y,double f,int actor,int bone)
        {
            drift=Math.Max(drift,Vector3.Distance(x.Translation,y.Translation));
            angle=Math.Max(angle,MotionTrace.AngularStep(x,y).Length());
            Require(drift<=Distance && angle<=Degrees,$"world mismatch m{actor}/b{bone} at {f}");
        }
    }
}
