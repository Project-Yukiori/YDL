using System.Numerics;
using Yukiori.Formats;
using static Fixture;

static class DetachFixture
{
    static PmmModel Player(byte id,bool turn=false)
    {
        bool child=id==7;
        var actor=Actor(id,0);
        var initial=new List<PmmBoneKeyframe>();
        var keys=new List<PmmBoneKeyframe>();
        for (int f=0;f<=26;f++)
        for (int i=0;i<7;i++)
        {
            int k=7*f+i;
            bool moving=!child && i==0;
            (f==0 ? initial : keys).Add(new()
            {
                ObjectIndex=k,Frame=f,PreviousIndex=f==0 ? 0 : k-7,NextIndex=f==26 ? 0 : k+7,
                Translation=moving ? new(2+(f-20)*.125f,11,1) : child && i==0 ? new(-3,0,0) : default,
                Rotation=moving ? Director.Rotation(30+5*(f-20)) :
                    turn && i==0 ? Director.Rotation(90) : Quaternion.Identity,Interpolation=Curves(4)
            });
        }
        PmmModelKeyframe State(int f,int index,int previous,int next) => new()
        {
            Frame=f,ObjectIndex=index,PreviousIndex=previous,NextIndex=next,Visible=true,ConstraintEnabled=[!child && f==20],
            OutsideParents=child ? [new(0,19,0),new(0,19,5)] : [new(0,-1,-1)]
        };
        return new()
        {
            Index=id,Name=actor.Name,EnglishName=actor.EnglishName,Path=actor.Path,
            BoneNames=[..actor.BoneNames,S("WristIK")],MorphNames=actor.MorphNames,
            ConstraintBoneIndices=[6],ConstraintStates=[new(0,false)],
            Visible=true,SelectedMorphIndices=actor.SelectedMorphIndices,DrawOrderIndex=actor.DrawOrderIndex,
            LastFrame=26,InitialBoneKeyframes=initial,BoneKeyframes=keys,
            BoneStates=initial.Select(k=>new PmmBoneState(0,k.Translation,k.Rotation,false,false,0)).ToArray(),
            InitialMorphKeyframes=[new()],MorphStates=[new(0,0)],
            OutsideParentSubjectBoneIndices=child ? [3,5] : [3],
            OutsideParentStates=child ? [new(0,0,0,new(0,19,0)),new(0,0,0,new(0,19,5))] : [new(0,0,0,new(0,-1,-1))],
            InitialModelKeyframe=State(0,0,0,1),ModelKeyframes=[State(20,1,0,2),State(24,2,1,0)]
        };
    }

    public static byte[] Create(string order)
    {
        Template.Require(order is "parent-first" or "child-first","invalid model order");
        return Scene(order=="parent-first" ? [Player(19),Player(7,turn:true)] : [Player(7),Player(19)],true,
            [new() { Index=8,Name=S("Case"),Path=S("case.x"),Scale=.1f,ParentModelIndex=7,ParentBoneIndex=3,
                InitialKeyframe=new() { Scale=.1f,ParentModelIndex=7,ParentBoneIndex=3,OpacityAndVisibility=1 } }]);
    }
}
