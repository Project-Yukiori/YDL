using System.Numerics;
using Yukiori.Formats;
using static Fixture;

static class GripFixture
{
    static readonly Vector3 OldOffset=new(.35f,-.2f,.1f),OldAngles=new(.25f,-.35f,.4f);
    static readonly Vector3 NewOffset=new(-.45f,.3f,-.15f),NewAngles=new(-.4f,.2f,-.3f);

    static PmmModel Player(byte id)
    {
        var actor=Actor(id,0);
        var angles=id==7 ? OldAngles : NewAngles;
        var offset=id==7 ? OldOffset : NewOffset;
        var inverse=Quaternion.Inverse(Quaternion.CreateFromYawPitchRoll(angles.Y,angles.X,angles.Z));
        PmmBoneKeyframe Wrist(int f)
        {
            // Different wrist frames carry the same moving object. Both anchors
            // rotate with it even when the hands have different local axes.
            var rotation=Quaternion.Normalize(Director.Rotation(3*(f-20))*inverse);
            var center=new Vector3((f-20)*.125f,11,1);
            return new()
            {
                Frame=f,ObjectIndex=f==0 ? 3 : f+10,PreviousIndex=f==0 ? 0 : f==1 ? 3 : f+9,
                NextIndex=f==26 ? 0 : f+11,Interpolation=Curves(4),Rotation=rotation,
                Translation=center-Vector3.Transform(offset,rotation)-new Vector3(-1.205f,10.1f,0)
            };
        }
        var initial=Enumerable.Range(0,6).Select(i=>i==3 ? Wrist(0) :
            new PmmBoneKeyframe { ObjectIndex=i,Rotation=Quaternion.Identity,Interpolation=Curves(4) }).ToArray();
        return new()
        {
            Index=id,Name=actor.Name,EnglishName=actor.EnglishName,Path=actor.Path,
            BoneNames=actor.BoneNames,MorphNames=actor.MorphNames,Visible=true,
            DrawOrderIndex=actor.DrawOrderIndex,SelectedMorphIndices=actor.SelectedMorphIndices,LastFrame=26,
            InitialBoneKeyframes=initial,BoneKeyframes=Enumerable.Range(1,26).Select(Wrist).ToArray(),
            BoneStates=initial.Select(k=>new PmmBoneState(0,k.Translation,k.Rotation,false,false,0)).ToArray(),
            InitialMorphKeyframes=[new()],MorphStates=[new(0,0)],InitialModelKeyframe=new() { Visible=true }
        };
    }

    public static byte[] Create(string mode)
    {
        Template.Require(mode is "middle" or "tail","invalid grip fixture");
        int end=mode=="middle" ? 23 : 20;
        PmmAccessoryKeyframe Key(int f) => new()
        {
            Frame=f,ObjectIndex=f==0 ? 0 : f-18,PreviousIndex=f<=19 ? 0 : f-19,
            NextIndex=f==0 ? 1 : f==end ? 0 : f-17,Scale=.15f,OpacityAndVisibility=21,
            ParentModelIndex=7,ParentBoneIndex=3,Translation=OldOffset,Rotation=OldAngles,ShadowEnabled=true
        };
        return Scene([Player(7),Player(19)],true,[
            new() { Index=8,Name=S("Grip"),Path=S("grip.x"),Scale=.15f,ParentModelIndex=7,ParentBoneIndex=3,
                Translation=OldOffset,Rotation=OldAngles,InitialKeyframe=Key(0),
                Keyframes=Enumerable.Range(19,end-18).Select(Key).ToArray() },
            new() { Index=9,Name=S("Other"),Path=S("other.x"),Scale=.1f,ParentModelIndex=-1,ParentBoneIndex=-1,
                InitialKeyframe=new() { ParentModelIndex=-1,ParentBoneIndex=-1,Scale=.1f,OpacityAndVisibility=1 } }
        ]);
    }
}
