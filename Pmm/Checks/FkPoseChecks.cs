using System.Numerics;
using End = FkPoseSearch.End;
using Pivot = FkSearch.Pivot;

static class FkPoseChecks
{
    static Pivot Joint(Vector3 at, Vector3 axis, double original = 0, double min = -120, double max = 120) =>
        new(at,axis,original,new("test",0,"X",min,max));

    public static void Run()
    {
        var o = Vector3.Zero;
        var x = Vector3.UnitX;
        var y = Vector3.UnitY;
        var z = Vector3.UnitZ;
        static void Check(bool ok, string label)
        {
            if (!ok) throw new Exception(label);
            Console.WriteLine("PASS " + label);
        }
        static FkPoseSearch.Search Search(End input, End target, params Pivot[] joints) =>
            FkPoseSearch.Find(input,target,joints,.00005,.001,48);
        static bool Meets(FkPoseSearch.Candidate c) => c.Distance <= .00005 && c.Degrees <= .001;

        var same = Search(new(o,x),new(o,x),Joint(o,y,19));
        Check(same.Choices[0] is { Changed: 0, Travel: 0 } && Meets(same.Choices[0]),"unchanged first");
        var flip = Search(new(o,x),new(o,-x),Joint(o,y,90));
        Check(Meets(flip.Choices[0]) && flip.Choices[0].Angles[0]==-90,"opposite calibrated axes at one pivot");
        var side = Search(new(o,z),new(o,x),Joint(o,y),Joint(o,y));
        Check(side.Choices[0].Changed==1 && side.Choices.Count(c => Meets(c) && c.Changed==1)==2,
            "two single-joint alternatives before coordinated motion");
        var limited = Search(new(o,z),new(o,x),Joint(o,y,0,-55,55),Joint(o,y,0,-55,55));
        Check(Meets(limited.Choices[0]) && limited.Choices[0].Changed==2 && limited.Choices.All(c => c.Margin>=0),
            "bounded simultaneous axes");
        // +90 around distal Z sends the point to (0,-2,0) and X to Y.
        // +90 around proximal X restores the origin and sends Y to Z.
        var pair = Search(new(o,x),new(o,z),Joint(new(1,-1,0),z),Joint(new(0,-1,1),x));
        Check(pair.Choices[0].Changed==2 && Meets(pair.Choices[0]) &&
            pair.Choices[0].Angles.All(a => Math.Abs(a-90)<.001),"non-coaxial compensation at one position");
        foreach (int deg in new[] { -72,-13,21,58 })
        {
            double a = deg*Math.PI/180;
            var d = new Vector3((float)Math.Cos(a),(float)Math.Sin(a),0);
            var moving = Search(new(x,x),new(d,d),Joint(o,z));
            Check(Meets(moving.Choices[0]) && Math.Abs(moving.Choices[0].Angles[0]-deg)<.001,
                "moving anchor and direction " + deg);
        }
        var conflict = Search(new(x,x),new(x,y),Joint(o,z));
        Check(!conflict.Choices.Any(Meets),"no proposal satisfies incompatible goals");
        var wrap = Search(new(o,x),new(o,-x),Joint(o,z,0,-35,165));
        Check(wrap.Choices.Any(c => c.Angles[0]==165) && !wrap.Choices.Any(Meets),"nearest limit across wrap");
        static FkPoseSearch.Candidate Key(double angle) =>
            new([angle],0,0,angle==0 ? 0 : 1,Math.Abs(angle),120-Math.Abs(angle));
        var smooth = FkPosePath.Select([[Key(0),Key(10)],[Key(20)]],[0],[30],20,10);
        Check(smooth != null && smooth[0].Angles[0]==10,"choose continuous alternative over locally cheaper key");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],10,10,[-25],[30])==null,
            "entry acceleration includes previous fixed step");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],10,10,[-10],[9])==null,
            "exit acceleration includes following fixed step");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],10,10,[-20],[40])!=null,
            "exact acceleration boundary, outside steps unchanged");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],9,20)==null,"step budget blocks entire path");
        try { Search(new(o,o),new(o,x),Joint(o,y)); }
        catch (InvalidDataException e) when (e.Message.Contains("unknown pose direction"))
        {
            Check(true,"unknown direction rejected");
            return;
        }
        throw new Exception("missing direction accepted");
    }
}
