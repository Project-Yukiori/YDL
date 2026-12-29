using System.Numerics;
using static Template;

// Playback publishes singles. Use doubles for all subsequent distance and orientation tests.
readonly record struct ContactPoint(double X, double Y, double Z)
{
    public static ContactPoint From(Vector3 v)
    {
        Require(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z), "nonfinite contact data");
        return new(v.X, v.Y, v.Z);
    }

    public static ContactPoint operator +(ContactPoint a, ContactPoint b) => new(a.X+b.X, a.Y+b.Y, a.Z+b.Z);
    public static ContactPoint operator -(ContactPoint a, ContactPoint b) => new(a.X-b.X, a.Y-b.Y, a.Z-b.Z);
    public static ContactPoint operator *(ContactPoint a, double s) => new(a.X*s, a.Y*s, a.Z*s);
    public double Dot(ContactPoint b) => X*b.X + Y*b.Y + Z*b.Z;
    public ContactPoint Cross(ContactPoint b) => new(Y*b.Z-Z*b.Y, Z*b.X-X*b.Z, X*b.Y-Y*b.X);
    public double Length() => Math.Sqrt(Dot(this));
    public ContactPoint Unit() => this * (1/Length());
}

record ContactTriangle(int Index, int I, int J, int K, ContactPoint A, ContactPoint B, ContactPoint C)
{
    public ContactPoint Normal() => (B-A).Cross(C-A);

    static ContactPoint Segment(ContactPoint p, ContactPoint a, ContactPoint b)
    {
        var d = b-a;
        return a + d * Math.Clamp(d.Dot(p-a)/d.Dot(d), 0, 1);
    }

    public ContactPoint Closest(ContactPoint p)
    {
        var n = Normal();
        if (n.Dot((B-A).Cross(p-A)) >= 0 && n.Dot((C-B).Cross(p-B)) >= 0 &&
            n.Dot((A-C).Cross(p-C)) >= 0)
            return p - n * (n.Dot(p-A)/n.Dot(n));
        var ab = Segment(p,A,B);
        var bc = Segment(p,B,C);
        var ca = Segment(p,C,A);
        var best = (ab-p).Length() <= (bc-p).Length() ? ab : bc;
        return (best-p).Length() <= (ca-p).Length() ? best : ca;
    }
}

record SurfaceHit(ContactTriangle Face, ContactPoint Closest, double Distance, bool NearSurface,
    bool? Penetrating, double? SignedDistance);

sealed class ContactMesh
{
    readonly List<ContactTriangle> faces = new();
    public int ValidFaces => faces.Count;
    public int Degenerate { get; }
    public string Evidence { get; }
    readonly int orientation;

    public ContactMesh(ContactPoint[] vertices, int[] indices, ContactPoint[]? expandedSource = null)
    {
        // .x is expanded by the reader. Reconnect exact matches only, without a proximity weld.
        var ids = new Dictionary<ContactPoint,int>();
        var edges = new Dictionary<(int,int), int>();
        int Id(int i)
        {
            if (expandedSource == null) return i;
            ids.TryAdd(expandedSource[i], i);
            return ids[expandedSource[i]];
        }
        void Edge(int i, int j)
        {
            var key = (Id(i), Id(j));
            edges[key] = edges.GetValueOrDefault(key)+1;
        }
        for (int f = 0; f < indices.Length; f += 3)
        {
            int i = indices[f], j = indices[f+1], k = indices[f+2];
            var face = new ContactTriangle(f/3, i, j, k, vertices[i], vertices[j], vertices[k]);
            if (face.Normal().Length() == 0) { Degenerate++; continue; }
            faces.Add(face);
            Edge(i,j);
            Edge(j,k);
            Edge(k,i);
        }
        if (Degenerate > 0 || faces.Count == 0) Evidence = "degenerate or empty";
        else if (edges.Any(e => e.Value != 1 || !edges.ContainsKey((e.Key.Item2, e.Key.Item1))))
            Evidence = "open or inconsistent";
        else
        {
            orientation = ConvexOrientation(indices.Distinct().Select(i => vertices[i]).ToArray());
            Evidence = orientation == 0 ? "unproven solid" : "closed convex";
        }
    }

    // Each oriented face must support the entire vertex set on the same side.
    // The numerical guard is relative to the extent, independent of the artist's contact band.
    int ConvexOrientation(ContactPoint[] vertices)
    {
        var center = vertices.Aggregate((a,b) => a+b) * (1d/vertices.Length);
        double guard = vertices.Max(v => (v-center).Length()) * 1e-12;
        int sign = 0;
        foreach (var face in faces)
        {
            var n = face.Normal().Unit();
            var d = n.Dot(face.A-center);
            if (Math.Abs(d) <= guard) return 0;
            if (sign == 0) sign = Math.Sign(d);
            if (sign != Math.Sign(d) || vertices.Any(p => sign*n.Dot(p-face.A) > guard)) return 0;
        }
        return sign;
    }

    public SurfaceHit? Probe(ContactPoint p, double tolerance)
    {
        SurfaceHit? best = null;
        bool inside = true;
        foreach (var face in faces)
        {
            if (orientation * face.Normal().Dot(p-face.A) >= 0) inside = false;
            var q = face.Closest(p);
            double gap = (q-p).Length();
            if (best == null || gap < best.Distance)
                best = new(face, q, gap, gap <= tolerance, null, null);
        }
        if (best == null || orientation == 0) return best;
        return best with { Penetrating = inside && !best.NearSurface, SignedDistance = inside ? -best.Distance : best.Distance };
    }
}
