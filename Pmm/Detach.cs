using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;
using static Workspace;

record DetachRequest(string Revision,int Actor,string ModelSha256,int Slot,int Bone,int ParentActor,int ParentBone,
    int Frame,int End,int MaxFrames);

record DetachStep(DetachRequest Detach,string Input,string Output)
{
    public Template Replay(Template source,Scope scope)
    {
        Require(Hash(source.Bytes)==Input,"detach input changed");
        var candidate=global::Detach.Solve(source,scope,Detach).Scene;
        Require(Hash(candidate.Bytes)==Output,"detach replay mismatch");
        return candidate;
    }
}

static class Detach
{
    static (Vector3 RestOffset,PmmBoneKeyframe[] Keys,PmmOutsideParent Parent) Validate(
        Template scene,Scope scope,DetachRequest r,int last)
    {
        Require(r.Actor==scope.Actor && r.ModelSha256==ModelProfile.ModelHash(scene,r.Actor),"stale detach binding");
        Require(scene.Doc.Settings.PhysicsSimulationMode==0,"detach needs nonphysical playback");
        Require(last<r.MaxFrames && r.Frame>0 && r.Frame<r.End && r.End<=last &&
            scope.Start<r.Frame && r.End<scope.End,"detach window needs both guards and full replay budget");
        string track=$"m{r.Actor}/b{r.Bone}";
        Require(scope.Tracks.Contains(track) && (scope.OutsideParentSlots??[]).Contains(r.Slot),"unauthorized bone or slot");
        var actor=scene.Doc.Models.Single(m=>m.Index==r.Actor);
        Require(r.Bone>=0 &&
            (uint)r.Slot<(uint)actor.OutsideParentSubjectBoneIndices.Count &&
            actor.OutsideParentSubjectBoneIndices[r.Slot]==r.Bone &&
            actor.OutsideParentSubjectBoneIndices.Distinct().Count()==actor.OutsideParentSubjectBoneIndices.Count &&
            !SpliceChange.HasActiveWholeModelOutsideParent(actor),"invalid OP subject");
        var model=scene.Models[r.Actor].Model;
        Require(actor.BoneNames.Count==model.Bones.Count,"need complete bone bindings");
        int index=scene.Bound(track).PmxIndex;
        var bone=model.Bones[index];
        const PmxBoneFlags allowed=PmxBoneFlags.AllowTranslate|PmxBoneFlags.AllowRotate;
        const PmxBoneFlags unsupported=PmxBoneFlags.Ik|PmxBoneFlags.AppendRotate|PmxBoneFlags.AppendTranslate|
            PmxBoneFlags.FixedAxis|PmxBoneFlags.LocalAxis|PmxBoneFlags.DeformAfterPhysics;
        Require((bone.Flags&allowed)==allowed && (bone.Flags&unsupported)==0,"unsupported local bone controls");
        Require(!model.Morphs.Any(m=>m.BoneOffsets.Any(b=>b.BoneIndex==index)),"unsupported bone morph");
        var rest=bone.Position-(bone.ParentIndex<0 ? Vector3.Zero : model.Bones[bone.ParentIndex].Position);
        var states=actor.ModelKeyframes.OrderBy(k=>k.Frame).ToArray();
        int pos=Array.FindIndex(states,k=>k.Frame==r.Frame);
        Require(pos>=0 && pos+1<states.Length && states[pos+1].Frame==r.End &&
            states.Select(k=>k.Frame).Distinct().Count()==states.Length,"need existing bounded model state interval");
        var parent=states[pos].OutsideParents[r.Slot];
        var prior=PmmTrackSampling.OutsideParentsAt(scene.Doc,r.Actor,r.Frame-1)[r.Slot];
        Require(parent.ModelIndex==r.ParentActor && parent.BoneIndex==r.ParentBone && r.ParentActor>=0 &&
            r.ParentBone>=0 && prior.ModelIndex==r.ParentActor && prior.BoneIndex==r.ParentBone,"wrong OP attachment");
        var keys=scene.Tracks[track].Cast<PmmBoneKeyframe>().Where(k=>k.Frame>=r.Frame-1 && k.Frame<=r.End).ToArray();
        Require(keys.Length==r.End-r.Frame+2 && keys.Select((k,i)=>k.Frame==r.Frame-1+i).All(v=>v),
            "need existing consecutive bone keys and guards");
        Require(keys.Skip(1).SkipLast(1).All(k=>k.RecordIndex>0 && !actor.InitialBoneKeyframes.Contains(k)),
            "initial bone key");
        // Descendants inherit the changed interpolation inside the OP interval even
        // when their own stored keys and every checked integer pose are identical.
        bool Affected(string id)
        {
            if (!id.StartsWith($"m{r.Actor}/b",StringComparison.Ordinal)) return id==$"m{r.Actor}/state";
            int current=scene.Bound(id).PmxIndex;
            for (int depth=0;current>=0;depth++)
            {
                Require(depth<model.Bones.Count,"cyclic PMX hierarchy");
                if (current==index) return true;
                current=model.Bones[current].ParentIndex;
            }
            return false;
        }
        foreach (var g in scope.Locks)
            if (g.Start<=r.End && g.End>r.Frame-1)
                Require(!Affected(g.Track),"detach manual lock "+g.Track);
        return (rest,keys[1..^1],parent);
    }

    // Inverting a published float matrix also inverts its small scale errors.
    // Restore a rigid basis before converting to a key. Round against the actual
    // parent, since the nearest local quaternion need not give the nearest world pose.
    static Quaternion LocalRotation(Matrix4x4 local,Matrix4x4 parent,Matrix4x4 target)
    {
        var rigid=Matrix4x4.CreateWorld(Vector3.Zero,new(-local.M31,-local.M32,-local.M33),new(local.M21,local.M22,local.M23));
        var q=Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rigid));
        static float[] Neighbors(float x) => x==0 ? [0] : [x,MathF.BitDecrement(x),MathF.BitIncrement(x)];
        var best=q;
        double error=double.PositiveInfinity;
        var xs=Neighbors(q.X); var ys=Neighbors(q.Y); var zs=Neighbors(q.Z); var ws=Neighbors(q.W);
        foreach (float x in xs)
        foreach (float y in ys)
        foreach (float z in zs)
        foreach (float w in ws)
        {
            // The native key reader normalizes in double before the animation
            // controller normalizes the local rotation in single precision.
            var key=new BoneKeyframe(0,Vector3.Zero,new(x,y,z,w),BoneCurves.Linear);
            var world=Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(key.Rotation))*parent;
            double distance=MotionTrace.AngularStep(target,world).LengthSquared();
            if (distance<error) { best=new(x,y,z,w); error=distance; }
            if (error==0) return best;
        }
        return best;
    }

    internal static (Template Scene,List<object> Changes,object Evidence) Solve(Template scene,Scope scope,DetachRequest r)
    {
        int last=Clock.ValidateLinks(scene);
        var (rest,keys,parent)=Validate(scene,scope,r,last);
        var bytes=scene.Bytes.ToArray();
        int offset=checked((int)parent.Offset);
        var changes=new List<object>();
        Require(BitConverter.ToInt32(bytes,offset)==parent.ModelIndex &&
            BitConverter.ToInt32(bytes,offset+4)==parent.BoneIndex,"unexpected OP layout");
        BitConverter.GetBytes(-1).CopyTo(bytes,offset);
        BitConverter.GetBytes(-1).CopyTo(bytes,offset+4);
        changes.Add(new { track=$"m{r.Actor}/state",r.Frame,r.Slot,offset,length=8,
            before=new[]{parent.ModelIndex,parent.BoneIndex},after=new[]{-1,-1},impact=new[]{r.Frame,r.End} });

        string track=$"m{r.Actor}/b{r.Bone}";
        var read=Observation.Bone(scene,track,out var parentSlot);
        using (var play=scene.Playback(Observation.ForPlayback(scene.Doc),true))
        foreach (var k in keys)
        {
            play.Seek(k.Frame);
            // Express the still-attached pose against the ordinary PMX parent at this same frame.
            var pose=read(play);
            var local=pose.Local ?? throw new InvalidDataException("missing invertible parent");
            var delta=local.Translation-rest;
            var ordinary=parentSlot is int slot ? play.GetBoneWorldTransform(r.Actor,slot) : Matrix4x4.Identity;
            var rotation=LocalRotation(local,ordinary,pose.World!.Value);
            if (Quaternion.Dot(k.Rotation,rotation)<0) rotation=-rotation;
            int start=checked((int)k.Offset+32);
            static byte[] Payload(Vector3 t,Quaternion q) =>
                [..BitConverter.GetBytes(t.X),..BitConverter.GetBytes(t.Y),..BitConverter.GetBytes(t.Z),..Director.Bytes(q)];
            var before=Payload(k.Translation,k.Rotation);
            Require(bytes.AsSpan(start,before.Length).SequenceEqual(before),"unexpected bone layout");
            var after=Payload(delta,rotation);
            after.CopyTo(bytes,start);
            changes.Add(new { track,k.Frame,k.ObjectIndex,offset=start,length=after.Length,
                before=ModelProfile.V(k.Translation),after=ModelProfile.V(delta),
                oldRotation=new[]{k.Rotation.X,k.Rotation.Y,k.Rotation.Z,k.Rotation.W},
                newRotation=new[]{rotation.X,rotation.Y,rotation.Z,rotation.W},impact=new[]{k.Frame,k.Frame+1} });
        }
        var candidate=scene.Rebuild(bytes);
        return (candidate,changes,DetachAudit.Check(scene,candidate,scope,r,last));
    }

    public static void Run(string[] args, ExternalPmx? selection = null)
    {
        var (book,scene,scope,revision)=Open(args[1], selection);
        var request=Load<DetachRequest>(args[2]);
        Require(request.Revision==revision,"stale detach request");
        var (candidate,changes,evidence)=Solve(scene,scope,request);
        var step=new DetachStep(request,Hash(scene.Bytes),Hash(candidate.Bytes));
        var next=book with { History=[..book.History,new Step(null,null,Detach:step)] };
        string token=Hash(Encode(next));
        var output=Encode(new { revision,token,nextRevision=token,request,changes,evidence,pmIn=step.Input,pmOut=step.Output });
        if (args[0]=="detach-apply")
        {
            Require(args[3]==token,"stale detach preview");
            Save(args[1],args[4],next);
        }
        Console.OpenStandardOutput().Write(output);
    }
}
