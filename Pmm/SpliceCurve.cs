using System.Numerics;
using Yukiori.Animation;
using Yukiori.Formats;
using static Template;

record CurveLimit(double Degrees,double Position,double Weight);
record LocalValue(Vector3 Position,Quaternion Rotation,float Weight)
{
    public object Describe() => new { position=new[]{Position.X,Position.Y,Position.Z},
        rotation=new[]{Rotation.X,Rotation.Y,Rotation.Z,Rotation.W},weight=Weight };

    // Sign-independent quaternion chord. Avoid acos(dot) losing small float32 changes.
    public CurveLimit Difference(LocalValue other)
    {
        var a=Rotation; var b=other.Rotation;
        double normA=Math.Sqrt(Length(a)),normB=Math.Sqrt(Length(b));
        static double Length(Quaternion q) => (double)q.X*q.X+(double)q.Y*q.Y+(double)q.Z*q.Z+(double)q.W*q.W;
        if (Quaternion.Dot(a,b)<0) normB=-normB;
        double Square(double x,double y) => Math.Pow(x/normA-y/normB,2);
        double chord=Math.Sqrt(Square(a.X,b.X)+Square(a.Y,b.Y)+Square(a.Z,b.Z)+Square(a.W,b.W));
        return new(4*Math.Asin(Math.Min(1,chord/2))*180/Math.PI,Vector3.Distance(Position,other.Position),
            Math.Abs((double)Weight-other.Weight));
    }
}

// Direct PMM local channels only. No VMD key conversion or intermediate file.
sealed class SpliceCurve
{
    readonly BoneTrack? bone;
    readonly PmmMorphKeyframe[]? face;

    public SpliceCurve(string name,PmmKeyframe[] keys)
    {
        if (keys[0] is PmmBoneKeyframe)
            bone=new(name,keys.Cast<PmmBoneKeyframe>().Select(k=>
            {
                var p=k.Interpolation;
                BezierCurve Channel(int i) => new(p[i]/127f,p[i+1]/127f,p[i+2]/127f,p[i+3]/127f);
                return new BoneKeyframe((uint)k.Frame,k.Translation,k.Rotation,
                    new(Channel(0),Channel(4),Channel(8),Channel(12)));
            }));
        else face=keys.Cast<PmmMorphKeyframe>().ToArray();
    }

    public LocalValue Read(double frame)
    {
        if (bone!=null)
        {
            var value=CharacterAnimator.EvaluateTrack(bone,frame,SegmentCurveOwnership.Next,null);
            return new(value.Translation,value.Rotation,0);
        }
        var keys=face!;
        int low=0,high=keys.Length-1;
        while (high-low>1)
        {
            int mid=low+(high-low)/2;
            if (keys[mid].Frame<=frame) low=mid; else high=mid;
        }
        double t=low==high ? 0 : Math.Clamp((frame-keys[low].Frame)/(keys[high].Frame-keys[low].Frame),0,1);
        return new(default,Quaternion.Identity,(float)((1-t)*keys[low].Weight+t*keys[high].Weight));
    }

    public object Check(SpliceCurve next,int left,int right,int last,bool tail,CurveLimit? limit)
    {
        var peak=new CurveLimit(0,0,0);
        object At(double f) => new { frame=f,before=Read(f).Describe(),after=next.Read(f).Describe() };
        var outside=new List<object>();
        foreach (double f in new[]{left-.5,left,right,right+.5}.Distinct())
        {
            if (f<0 || f>last || tail && f>=right) continue;
            Require(Read(f)==next.Read(f),"outside interpolation changed");
            outside.Add(At(f));
        }
        for (double f=left;f<=right;f+=.5)
        {
            var d=Read(f).Difference(next.Read(f));
            peak=new(Math.Max(peak.Degrees,d.Degrees),Math.Max(peak.Position,d.Position),Math.Max(peak.Weight,d.Weight));
            Require(double.IsFinite(peak.Degrees+peak.Position+peak.Weight),"nonfinite local curve");
        }
        if (limit!=null && (peak.Degrees>limit.Degrees || peak.Position>limit.Position || peak.Weight>limit.Weight))
            throw new SolveFailure("resample error budget",new { left,right,peak,limit });
        return new { peak,limit,outside,tailHold=tail ? At(right) : null,samples=2L*(right-left)+1 };
    }
}
