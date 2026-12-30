using System.Numerics;
using static Template;

record BlendHit(string State,ContactPoint? From=null,ContactPoint? To=null)
{
    public bool Known => State is "apart" or "cross";
}

// A cross requires a nonzero common segment through both triangle interiors.
// Published float32 coordinates are exact integer multiples of 2^-149. Do the
// plane signs and interval ordering on that grid; round only the reported points.
static class BlendIntersection
{
    readonly record struct Grid(BigInteger X,BigInteger Y,BigInteger Z)
    {
        public static Grid At(ContactPoint p) =>
            new(new(Math.ScaleB(p.X,149)),new(Math.ScaleB(p.Y,149)),new(Math.ScaleB(p.Z,149)));
        public static Grid operator -(Grid a,Grid b) => new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        public Grid Cross(Grid b) => new(Y*b.Z-Z*b.Y,Z*b.X-X*b.Z,X*b.Y-Y*b.X);
        public BigInteger Dot(Grid b) => X*b.X+Y*b.Y+Z*b.Z;
        public BigInteger Coordinate(int axis) => axis==0 ? X : axis==1 ? Y : Z;
    }

    record SectionPoint(BigInteger N,BigInteger D,ContactPoint Point)
    {
        public int Compare(SectionPoint other) => (N*other.D).CompareTo(other.N*D);
    }

    sealed class Face(ContactTriangle t)
    {
        readonly ContactPoint[] points=[t.A,t.B,t.C];
        readonly Grid[] vertices=[Grid.At(t.A),Grid.At(t.B),Grid.At(t.C)];
        public Grid Normal => (vertices[1]-vertices[0]).Cross(vertices[2]-vertices[0]);
        public BigInteger[] Distances(Face plane)
        {
            var normal=plane.Normal;
            return vertices.Select(p=>normal.Dot(p-plane.vertices[0])).ToArray();
        }

        public (SectionPoint Start,SectionPoint End) Section(BigInteger[] signs,int axis)
        {
            var hits=new List<SectionPoint>();
            for (int i=0;i<3;i++)
            {
                int j=(i+1)%3;
                var a=vertices[i].Coordinate(axis);
                if (signs[i].IsZero) hits.Add(new(a,1,points[i]));
                else if (signs[i].Sign*signs[j].Sign<0)
                {
                    var first=BigInteger.Abs(signs[j]);
                    var second=BigInteger.Abs(signs[i]);
                    var total=first+second;
                    // Sum before conversion so opposite large coordinates can cancel exactly.
                    double Coordinate(int k)
                    {
                        var n=vertices[i].Coordinate(k)*first+vertices[j].Coordinate(k)*second;
                        int shift=Math.Max(0,(int)n.GetBitLength()-64);
                        return Math.ScaleB((double)(n>>shift)/(double)total,shift-149);
                    }
                    var value=new ContactPoint(Coordinate(0),Coordinate(1),Coordinate(2));
                    hits.Add(new(a*first+vertices[j].Coordinate(axis)*second,total,value));
                }
            }
            Require(hits.Count==2,"invalid plane section");
            return hits[0].Compare(hits[1])<0 ? (hits[0],hits[1]) : (hits[1],hits[0]);
        }
    }

    static bool Disjoint(ContactTriangle a,ContactTriangle b)
    {
        static bool Gap(double x,double y,double z,double u,double v,double w) =>
            Math.Max(x,Math.Max(y,z))<Math.Min(u,Math.Min(v,w));
        return Gap(a.A.X,a.B.X,a.C.X,b.A.X,b.B.X,b.C.X) ||
            Gap(a.A.Y,a.B.Y,a.C.Y,b.A.Y,b.B.Y,b.C.Y) || Gap(a.A.Z,a.B.Z,a.C.Z,b.A.Z,b.B.Z,b.C.Z);
    }

    public static string Quality(ContactTriangle t)
    {
        double area=t.Normal().Length();
        if (area==0) return "degenerate";
        var ab=t.B-t.A; var bc=t.C-t.B; var ca=t.A-t.C;
        double scale=Math.Max(ab.Dot(ab),Math.Max(bc.Dot(bc),ca.Dot(ca)));
        return area<=8*(MathF.BitIncrement(1)-1)*scale ? "thin" : "regular";
    }

    public static BlendHit Test(ContactTriangle a,ContactTriangle b)
    {
        if (Quality(a)!="regular" || Quality(b)!="regular") return new("degenerate-or-thin");
        if (Disjoint(a,b) || Disjoint(b,a)) return new("apart");
        var left=new Face(a); var right=new Face(b);
        var x=left.Distances(right); var y=right.Distances(left);
        static bool Separate(BigInteger[] d) => d.All(n=>n.Sign>0) || d.All(n=>n.Sign<0);
        static bool Split(BigInteger[] d) => d.Any(n=>n.Sign>0) && d.Any(n=>n.Sign<0);
        if (Separate(x) || Separate(y)) return new("apart");
        if (!Split(x) || !Split(y)) return new("boundary-or-coplanar");
        var line=left.Normal.Cross(right.Normal);
        int axis=!line.X.IsZero ? 0 : !line.Y.IsZero ? 1 : 2;
        var l=left.Section(x,axis); var r=right.Section(y,axis);
        var start=l.Start.Compare(r.Start)>0 ? l.Start : r.Start;
        var end=l.End.Compare(r.End)<0 ? l.End : r.End;
        return start.Compare(end) switch
        {
            <0 => new("cross",start.Point,end.Point),
            0 => new("boundary-or-coplanar"),
            _ => new("apart")
        };
    }
}
