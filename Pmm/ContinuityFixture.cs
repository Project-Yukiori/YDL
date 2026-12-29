using System.Numerics;
using Yukiori.Formats;
using static Fixture;

static class ContinuityFixture
{
    static PmmModel Role(byte id)
    {
        var actor = Actor(id,id==7 ? -1 : 1);
        var bones = actor.InitialBoneKeyframes.ToList();
        var extra = actor.BoneKeyframes.ToList();
        void Track(int first, int[] frames, Func<int,Vector3> position)
        {
            int slot = bones.Count;
            bones.Add(new() { ObjectIndex = slot, NextIndex = first, Interpolation = Curves(4),
                Rotation = Quaternion.Identity, Translation = position(0) });
            for (int i=0;i<frames.Length;i++) extra.Add(new()
            {
                Frame = frames[i], ObjectIndex = first+i, PreviousIndex = i==0 ? slot : first+i-1,
                NextIndex = i+1==frames.Length ? 0 : first+i+1, Interpolation = Curves(4),
                Rotation = Quaternion.Identity, Translation = position(frames[i])
            });
        }
        Track(60,[100,240,260],f=>new(0,f==260 || f==0 ? 1 : 0,0));
        Track(70,[1,3,5,255,260],f=>new(0,0,f==1 || f==260 ? .25f : 0));
        Track(80,[1,3,5,255,260],f=>new(0,0,f==3 ? .125f : 0));
        var initial = actor.InitialMorphKeyframes.ToList();
        var keys = actor.MorphKeyframes.ToList();
        void Face(int first,int[] frames,params int[] closed)
        {
            int slot = initial.Count;
            initial.Add(new() { ObjectIndex = slot, NextIndex = first });
            for (int i=0;i<frames.Length;i++) keys.Add(new()
            {
                Frame = frames[i], ObjectIndex = first+i, PreviousIndex = i==0 ? slot : first+i-1,
                NextIndex = i+1==frames.Length ? 0 : first+i+1, Weight = closed.Contains(frames[i]) ? 1 : 0
            });
        }
        Face(60,[10,12,14,20,22,24,30,32,34,40,42,44,50,52,54],22);
        Face(80,[24,28,36,38],28,36);
        Face(90,[39,43,49],43);
        bool lead = id==7;
        return new()
        {
            Index=id, Name=actor.Name, EnglishName=actor.EnglishName, Path=actor.Path,
            BoneNames=[.. actor.BoneNames,S("Foot"),S("Hair"),S("Skirt")],
            MorphNames=[.. actor.MorphNames,S("Blink"),S("SmileEye"),S("Wink")],
            Visible=true, SelectedMorphIndices=actor.SelectedMorphIndices, LastFrame=260,
            DrawOrderIndex=actor.DrawOrderIndex, InitialBoneKeyframes=bones, BoneKeyframes=extra,
            BoneStates=bones.Select(k=>new PmmBoneState(0,k.Translation,k.Rotation,false,k.PhysicsDisabled,0)).ToArray(),
            InitialMorphKeyframes=initial,MorphKeyframes=keys,MorphStates=initial.Select(_=>new PmmMorphState(0,0)).ToArray(),
            OutsideParentSubjectBoneIndices=lead ? [4] : [],
            OutsideParentStates=lead ? [new(0,25,45,new(0,19,3))] : [],
            InitialModelKeyframe=new() { Visible=true,NextIndex=lead ? 1 : 0,OutsideParents=lead ? [new(0,-1,-1)] : [] },
            ModelKeyframes=lead ? [
                new() { Visible=true,Frame=25,ObjectIndex=1,NextIndex=2,OutsideParents=[new(0,19,3)] },
                new() { Visible=true,Frame=45,ObjectIndex=2,PreviousIndex=1,OutsideParents=[new(0,-1,-1)] }
            ] : []
        };
    }

    public static byte[] Create() => Scene([Role(7),Role(19)],true,[
        new()
        {
            Index=2,Name=S("Ribbon"),Path=S("ribbon.x"),Scale=.1f,ParentModelIndex=7,ParentBoneIndex=7,
            InitialKeyframe=new() { Scale=.1f,ParentModelIndex=7,ParentBoneIndex=7,OpacityAndVisibility=1 }
        }
    ]);
}
