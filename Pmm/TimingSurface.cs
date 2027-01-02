using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

// The first group belongs to the selected actor. The second may point to the
// same actor, another actor, or an accessory in the original dependency set.
record SurfaceGroup(string Sha256, int[] Faces, int? Actor = null, int? Accessory = null)
{
    public Func<PmmProjectPlayback, ContactTriangle[]?> Bind(Template scene)
    {
        Require((Actor != null) != (Accessory != null), "select one surface object");
        Require(Faces.Length > 0 && Faces.Distinct().Count() == Faces.Length, "empty or duplicate surface faces");
        var sorted = Faces.Order().ToArray();
        int LowerBound(int index)
        {
            Require(index % 3 == 0, "unaligned material range");
            int pos = Array.BinarySearch(sorted, index/3);
            return pos < 0 ? ~pos : pos;
        }
        int Selected(int start, int count) => LowerBound(checked(start+count))-LowerBound(start);
        if (Actor is int actor)
        {
            Require(scene.Models.ContainsKey(actor) && ModelProfile.ModelHash(scene, actor) == Sha256,
                "stale surface actor");
            Require(Faces.All(i => i >= 0 && i < scene.Models[actor].Model.Faces.Count), "invalid PMX surface face");
            return play =>
            {
                if (ContactGeometry.Slice(play, actor) is not { } slice) return null;
                var frame = play.Frame;
                var materials = frame.Surface.Snapshot.Materials;
                int covered = 0;
                for (int i = 0; i < materials.Count; i++)
                {
                    var m = materials[i];
                    int n = Selected(m.StartIndex-slice.Index, m.IndexCount);
                    if (n == 0) continue;
                    covered += n;
                    if (!frame.Materials[i].SurfaceEnabled || !(m.Diffuse.W > 0) ||
                        Math.Min(1,m.Diffuse.W) < m.AlphaCutoff) return null;
                }
                Require(covered == Faces.Length, "incomplete surface material coverage");
                return BlendSurface.PublishedFaces(play, slice, Faces);
            };
        }

        int id = Accessory!.Value;
        var mesh = ContactGeometry.ReadAccessory(scene, id, out string path);
        Require(scene.Files[Path.GetRelativePath(Path.GetDirectoryName(scene.FileName)!, path)] == Sha256,
            "stale surface accessory");
        Require(Faces.All(i => i >= 0 && i < mesh.Indices.Count/3), "invalid accessory surface face");
        bool enabled = mesh.Materials.Where(m => m.Material.Diffuse.W > 0)
            .Sum(m => Selected(m.StartIndex, m.IndexCount)) == Faces.Length;
        return play =>
        {
            var (world, pose) = ContactGeometry.AccessoryWorld(scene, id, play);
            if (!enabled || !pose.Visible || !(pose.Opacity > 0)) return null;
            ContactPoint At(int i) => ContactPoint.From(Vector3.Transform(mesh.Vertices[i].Position, world));
            return Faces.Select(f =>
            {
                int a = checked((int)mesh.Indices[3*f]);
                int b = checked((int)mesh.Indices[3*f+1]);
                int c = checked((int)mesh.Indices[3*f+2]);
                return new ContactTriangle(f, a, b, c, At(a), At(b), At(c));
            }).ToArray();
        };
    }
}

record TimingSurface(int Start, int End, SurfaceGroup Left, SurfaceGroup Right, long MaxPairs, long MaxVertices)
{
    public record Pair(int A, int B, BlendHit Hit);
    public record Sample(int Frame, ContactTriangle[]? Left, ContactTriangle[]? Right, Pair[] Pairs);
    public record Trace(int Start, int End, long Tested, long Apart, long Cross, long Unknown, Sample[] Samples);
    public record Difference(int? Frame, int Target, int A, int B, string Change);
    public record Evidence(bool Passed, TimingSurface Request, long PairCount, long VertexCount,
        Trace Original, Trace Updated, object[] Mapping, List<Difference> Differences, string Limits);

    public Evidence Check(Template source, Template candidate, Scope scope, FrameMap map, int last, int newLast)
    {
        Require(Left.Actor == scope.Actor, "surface outside selected actor");
        Require(Start >= scope.Start && End <= scope.End && Start < End && End-1 <= last,
            "invalid surface window");
        int first = map.At(Start), end = End-1 == last ? checked(newLast+1) : map.At(End);
        Require(first < end && end-1 <= newLast, "collapsed surface window");
        long frames = (long)(End-Start) + end-first;
        long pairs = checked(frames * Left.Faces.Length * Right.Faces.Length);
        long vertices = checked(frames * source.Models.Values.Sum(m => (long)m.Model.Vertices.Count));
        Require(pairs > 0 && pairs <= MaxPairs, "surface pair budget");
        Require(vertices > 0 && vertices <= MaxVertices, "surface vertex budget");

        var links = Enumerable.Range(Start, End-Start)
            .Select(f => new { frame = f, target = map.At(f), error = map.Error(f) }).ToArray();
        Require(links.All(l => l.target >= first && l.target < end) &&
            links.Zip(links.Skip(1)).All(p => p.First.target <= p.Second.target), "invalid surface mapping");
        var original = Measure(source, Start, End);
        var updated = Measure(candidate, first, end);
        var lookup = links.ToLookup(l => l.target, l => l.frame);
        var differences = new List<Difference>();
        bool oneToOne = true;
        foreach (var row in updated.Samples)
        {
            var prior = lookup[row.Frame].ToArray();
            // A new integer sample is not a measurement of the old subframe.
            if (prior.Length != 1)
            {
                if (prior.Length > 1) oneToOne = false;
                foreach (var p in row.Pairs)
                    differences.Add(new(null, row.Frame, p.A, p.B, prior.Length == 0 ? "inserted" : "many-to-one"));
                continue;
            }
            var before = original.Samples[prior[0]-Start];
            foreach (var (a,b) in before.Pairs.Zip(row.Pairs))
            {
                Require(a.A == b.A && a.B == b.B, "surface pair changed");
                string change = (a.Hit.State, b.Hit.State) switch
                {
                    ("apart", "apart") => "apart",
                    ("cross", "cross") => "existing",
                    ("apart", "cross") => "appeared",
                    ("cross", "apart") => "cleared",
                    _ => "unknown"
                };
                differences.Add(new(before.Frame, row.Frame, b.A, b.B, change));
            }
        }
        bool passed = oneToOne && original.Apart + updated.Apart == pairs;
        return new(passed, this, pairs, vertices, original, updated, links, differences,
            "Only these face pairs at integer frames. Inserted samples have no original integer counterpart. " +
            "No inference about interiors, physics, other surfaces or unsampled time.");
    }

    Trace Measure(Template scene, int start, int end)
    {
        var left = Left.Bind(scene);
        var right = Right.Bind(scene);
        var model = Left.Actor == Right.Actor ? scene.Models[Left.Actor!.Value].Model : null;
        using var play = scene.Playback(Observation.ForPlayback(scene.Doc), bonesOnly: true);
        Require(end-1 <= play.DurationFrames, "surface exceeds playback");
        var samples = new Sample[end-start];
        long apart = 0, cross = 0, unknown = 0;
        for (int f = start; f < end; f++)
        {
            play.Seek(f);
            Require(play.CurrentFrame == f, "inexact surface frame");
            var a = left(play);
            var b = right(play);
            var pairs = new List<Pair>();
            for (int i = 0; i < Left.Faces.Length; i++)
            for (int j = 0; j < Right.Faces.Length; j++)
            {
                int x = Left.Faces[i], y = Right.Faces[j];
                BlendHit hit;
                if (a == null || b == null) hit = new("hidden");
                else if (model != null && BlendCommand.Adjacent(model.Faces[x], model.Faces[y])) hit = new("adjacent");
                else hit = BlendIntersection.Test(a[i], b[j]);
                if (hit.State == "apart") apart++;
                else if (hit.State == "cross") cross++;
                else unknown++;
                pairs.Add(new(x, y, hit));
            }
            samples[f-start] = new(f, a, b, pairs.ToArray());
        }
        return new(start, end, apart+cross, apart, cross, unknown, samples);
    }
}
