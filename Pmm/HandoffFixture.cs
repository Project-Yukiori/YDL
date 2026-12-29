using System.Numerics;
using Yukiori.Formats;
using static Fixture;

static class HandoffFixture
{
    static PmmModel Player(byte id)
    {
        bool giver = id==7;
        var actor = Actor(id,0);
        var initial = new List<PmmBoneKeyframe>();
        var keys = new List<PmmBoneKeyframe>();
        for (int f=0;f<=26;f++)
        for (int i=0;i<7;i++)
        {
            float x = i switch
            {
                0 => giver ? -3 : f<=17 ? 3.5f : f==18 ? 3.25f : 3,
                3 => (giver ? 3 : -3)+1.205f + (!giver && f==20 ? .125f : 0),
                6 => (giver ? Math.Max(0,f-20) : f-20)*.125f,
                _ => 0
            };
            float y = i==3 ? .125f*(f-20)+(f>21 && giver ? -(f-21)*.25f : 0) : 0;
            int k = f*7+i;
            (f==0 ? initial : keys).Add(new()
            {
                ObjectIndex=k,Frame=f,PreviousIndex=f==0 ? 0 : k-7,NextIndex=f==26 ? 0 : k+7,
                Translation=new(x,y,0),Rotation=Quaternion.Identity,Interpolation=Curves(4)
            });
        }
        return new()
        {
            Index=id,Name=actor.Name,EnglishName=actor.EnglishName,Path=actor.Path,
            BoneNames=[..actor.BoneNames,S("Locator")],MorphNames=actor.MorphNames,
            Visible=true,SelectedMorphIndices=actor.SelectedMorphIndices,DrawOrderIndex=actor.DrawOrderIndex,
            LastFrame=26,InitialBoneKeyframes=initial,BoneKeyframes=keys,
            BoneStates=initial.Select(k=>new PmmBoneState(0,k.Translation,k.Rotation,false,false,0)).ToArray(),
            InitialMorphKeyframes=[new()],MorphStates=[new(0,0)],
            OutsideParentSubjectBoneIndices=giver ? [6] : [],
            OutsideParentStates=giver ? [new(0,0,20,new(0,19,6))] : [],
            InitialModelKeyframe=new() { Visible=true,NextIndex=giver ? 1 : 0,OutsideParents=giver ? [new(0,19,6)] : [] },
            ModelKeyframes=giver ? [new() { Frame=20,ObjectIndex=1,Visible=true,OutsideParents=[new(0,-1,-1)] }] : []
        };
    }

    public static byte[] Create() => Scene([Player(7),Player(19)],true,[
        new()
        {
            Index=8,Name=S("Case"),Path=S("case.x"),Scale=.1f,ParentModelIndex=7,ParentBoneIndex=3,
            InitialKeyframe=new() { Scale=.1f,ParentModelIndex=7,ParentBoneIndex=3,OpacityAndVisibility=1,NextIndex=1 },
            Keyframes=[new() { Frame=20,ObjectIndex=1,Scale=.1f,ParentModelIndex=7,ParentBoneIndex=3,OpacityAndVisibility=1 }]
        },
        new()
        {
            Index=9,Name=S("Panel"),Path=S("panel.x"),Scale=.1f,ParentModelIndex=-1,ParentBoneIndex=-1,
            InitialKeyframe=new() { Scale=.1f,ParentModelIndex=-1,ParentBoneIndex=-1,OpacityAndVisibility=1 }
        }
    ]);
}
