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

record CameraValue(Vector3 LookAt,Vector3 Angle,float Distance,float Fov,bool Perspective,
    int ParentModelIndex,int ParentBoneIndex)
{
    public object Describe() => new
    {
        lookAt = new[] { LookAt.X, LookAt.Y, LookAt.Z },
        angle = new[] { Angle.X, Angle.Y, Angle.Z },
        distance = Distance,
        fov = Fov,
        perspective = Perspective,
        parentModelIndex = ParentModelIndex,
        parentBoneIndex = ParentBoneIndex
    };

    public CurveLimit Difference(CameraValue other)
    {
        double angleDeg = Vector3.Distance(Angle, other.Angle) * 180.0 / Math.PI;
        double fovDiff = Math.Abs((double)Fov - other.Fov);
        double posDiff = Math.Max(Vector3.Distance(LookAt, other.LookAt), Math.Abs((double)Distance - other.Distance));
        return new(Math.Max(angleDeg, fovDiff), posDiff, 0);
    }
}

// Direct PMM local channels only. No VMD key conversion or intermediate file.
sealed class SpliceCurve
{
    readonly BoneTrack? bone;
    readonly PmmMorphKeyframe[]? face;
    readonly PmmCameraKeyframe[]? camera;
    readonly PmmModelKeyframe[]? state;

    public SpliceCurve(string name,PmmKeyframe[] keys)
    {
        switch (keys[0])
        {
            case PmmBoneKeyframe:
                bone=new(name,keys.Cast<PmmBoneKeyframe>().Select(k=>
                {
                    var p=k.Interpolation;
                    BezierCurve Channel(int i) => new(p[i]/127f,p[i+1]/127f,p[i+2]/127f,p[i+3]/127f);
                    return new BoneKeyframe((uint)k.Frame,k.Translation,k.Rotation,
                        new(Channel(0),Channel(4),Channel(8),Channel(12)));
                }));
                break;
            case PmmMorphKeyframe:
                face=keys.Cast<PmmMorphKeyframe>().ToArray();
                break;
            case PmmCameraKeyframe:
                camera=keys.Cast<PmmCameraKeyframe>().ToArray();
                break;
            case PmmModelKeyframe:
                state=keys.Cast<PmmModelKeyframe>().ToArray();
                break;
            default:
                throw new InvalidDataException("unsupported splice curve keyframe type");
        }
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

    public CameraValue ReadCamera(double frame)
    {
        var keys=camera!;
        PmmCameraKeyframe a=keys[0], b=keys[0];
        double t=0;
        if (frame>keys[0].Frame)
        {
            a=keys[^1]; b=keys[^1];
            for (int i=1;i<keys.Length;i++)
            {
                if (frame<keys[i].Frame)
                {
                    a=keys[i-1]; b=keys[i];
                    t=(frame-a.Frame)/(b.Frame-a.Frame);
                    break;
                }
            }
        }
        if (b.Frame-a.Frame<=1) t=0;
        float Curve(int channel)
        {
            int i=channel*4;
            var c=b.Interpolation;
            return (float)new BezierCurve(c[i]/127f,c[i+1]/127f,c[i+2]/127f,c[i+3]/127f).Evaluate(t);
        }
        static float Lerp(float x,float y,float w) => x+(y-x)*w;
        return new(
            new(Lerp(a.LookAt.X,b.LookAt.X,Curve(0)),Lerp(a.LookAt.Y,b.LookAt.Y,Curve(1)),Lerp(a.LookAt.Z,b.LookAt.Z,Curve(2))),
            Vector3.Lerp(a.Angle,b.Angle,Curve(3)),
            Lerp(a.Distance,b.Distance,Curve(4)),
            Lerp(a.Fov,b.Fov,Curve(5)),
            a.Perspective,
            a.ParentModelIndex,
            a.ParentBoneIndex);
    }

    public PmmModelKeyframe ReadState(double frame)
    {
        var keys=state!;
        int low=0,high=keys.Length-1;
        if (frame<=keys[0].Frame) return keys[0];
        if (frame>=keys[high].Frame) return keys[high];
        while (high-low>1)
        {
            int mid=low+(high-low)/2;
            if (keys[mid].Frame<=frame) low=mid; else high=mid;
        }
        return keys[low];
    }

    internal static bool SameState(PmmModelKeyframe a,PmmModelKeyframe b) =>
        a.Visible==b.Visible &&
        a.ConstraintEnabled.SequenceEqual(b.ConstraintEnabled) &&
        a.OutsideParents.Count==b.OutsideParents.Count &&
        a.OutsideParents.Zip(b.OutsideParents).All(p=>p.First.ModelIndex==p.Second.ModelIndex && p.First.BoneIndex==p.Second.BoneIndex);

    public object? DescribeAt(double frame)
    {
        if (camera!=null) return ReadCamera(frame).Describe();
        if (state!=null) return Clock.Event(ReadState(frame));
        return Read(frame).Describe();
    }

    bool EqualAt(double frame,SpliceCurve other)
    {
        if (camera!=null) return ReadCamera(frame)==other.ReadCamera(frame);
        if (state!=null) return SameState(ReadState(frame),other.ReadState(frame));
        return Read(frame)==other.Read(frame);
    }

    public object Check(SpliceCurve next,int left,int right,int last,bool tail,CurveLimit? limit,bool modifiedLeft=false)
    {
        var peak=new CurveLimit(0,0,0);
        object At(double f) => new { frame=f,before=DescribeAt(f),after=next.DescribeAt(f) };
        var outside=new List<object>();
        foreach (double f in new[]{left-.5,left,right,right+.5}.Distinct())
        {
            if (f<0 || f>last) continue;
            if (modifiedLeft && f==left) continue;
            if (tail && f>=right) continue;
            Require(EqualAt(f,next),"outside interpolation changed");
            outside.Add(At(f));
        }
        long hStart=left*2L, hEnd=right*2L;
        for (long h=hStart;h<=hEnd;h++)
        {
            double f=h*0.5;
            if (f>last) break;
            CurveLimit d;
            if (camera!=null) d=ReadCamera(f).Difference(next.ReadCamera(f));
            else if (state!=null) d=new(0,0,0);
            else d=Read(f).Difference(next.Read(f));
            peak=new(Math.Max(peak.Degrees,d.Degrees),Math.Max(peak.Position,d.Position),Math.Max(peak.Weight,d.Weight));
            Require(double.IsFinite(peak.Degrees+peak.Position+peak.Weight),"nonfinite local curve");
        }
        if (limit!=null && (peak.Degrees>limit.Degrees || peak.Position>limit.Position || peak.Weight>limit.Weight))
            throw new SolveFailure("resample error budget",new { left,right,peak,limit });
        return new { peak,limit,outside,tailHold=tail ? At(Math.Min(right,last)) : null,samples=2L*(right-left)+1 };
    }
}
