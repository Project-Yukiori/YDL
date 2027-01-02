using Yukiori.Formats;
using static Template;
using static Workspace;

record Blink(string Track, int Frame);
record ShotPatch(string Snapshot, Edit[] Edits, Blink[] Blinks)
{
    Edit[] Compile(Template scene, Shot shot, Scope scope)
    {
        if (Edits is null || Edits.Any(e => e is null)) throw new InvalidDataException("invalid edit");
        if (Blinks is null || Blinks.Any(b => b is null)) throw new InvalidDataException("invalid blink");
        var eyes = shot.Cast.SelectMany(c => c.EyeTracks ?? []).ToHashSet();
        Require(!Edits.Any(e=>eyes.Contains(e.Track)),"use blink for declared eye tracks");
        var changes = Edits.ToList();
        var ranges = new List<(string Track,int Start,int End)>();
        foreach (var blink in Blinks)
        {
            var role = shot.Cast.SingleOrDefault(c => c.BlinkTrack != null && c.BlinkTrack == blink.Track)
                ?? throw new InvalidDataException("undeclared blink");
            var keys = scene.Tracks[blink.Track];
            int i = Array.FindIndex(keys,k=>k.Frame==blink.Frame);
            Require(i>0 && i+1<keys.Length,"blink requires interior peak");
            int start = keys[i-1].Frame, end = keys[i+1].Frame;
            Require(!ranges.Any(r=>r.Track==blink.Track && r.Start<end && r.End>start),"overlapping blinks");
            ranges.Add((blink.Track,start,end));
            foreach (var id in role.EyeTracks ?? [])
            {
                var existing = scene.Tracks[id];
                var reader = MorphTiming.Evaluator(id,existing);
                // PMM morph interpolation is piecewise linear. Endpoints and
                // all enclosed keys cover the full requested interval.
                Require(reader.Evaluate(start)[0]==0 && reader.Evaluate(end)[0]==0 &&
                    !existing.Cast<PmmMorphKeyframe>().Any(k=>k.Frame>start && k.Frame<end && k.Weight!=0),
                    "eye conflict "+id);
            }
            changes.Add(new(blink.Track,blink.Frame,"weight",[1]));
        }
        foreach (var e in changes.Where(e=>e.Track=="camera"))
            Require(!(scope.Cuts ?? []).Any(f=>e.Frame==f || e.Frame==f+1),"hard cut guard");
        return changes.ToArray();
    }

    public static void Run(string[] args, Book book, Template scene, ShotSnapshot before)
    {
        Require(scene.Doc.Settings.PhysicsSimulationMode == 0, "preview does not simulate physics");
        var patch = Load<ShotPatch>(args[3]);
        Require(patch.Snapshot==before.Digest(),"stale shot patch");
        var shot = before.Request;
        var scope = before.Scope;
        var edits = patch.Compile(scene,shot,scope);
        // Retain both shot endpoint keys, including the interpolation segments outside them.
        var local = scope with { Start = Math.Max(scope.Start,shot.Start+1), End = Math.Min(scope.End,shot.End-1) };
        var (data,changes) = Plan.Apply(scene,local,edits);
        var next = book with { History = [..book.History,new Step(edits,null)] };
        string revision = Hash(Encode(next));
        var candidate = scene.Rebuild(data);
        var after = ShotSnapshot.Capture(candidate,scope,revision,shot with { Revision = revision });
        bool SamePose(ShotFrame a,ShotFrame b) => Encode(a.World).SequenceEqual(Encode(b.World)) &&
            Encode(a.Camera).SequenceEqual(Encode(b.Camera)) && a.Expressions.All(p=>p.Value.Weight==b.Expressions[p.Key].Weight);
        Require(SamePose(before.Head,after.Head) && SamePose(before.Tail,after.Tail),"shot boundary changed");
        foreach (var (old,item) in before.Holds.Zip(after.Holds))
            Require(item.Peak<=Math.Max(old.Peak,item.Request.Tolerance) &&
                !(item.FirstDrift is int f && (old.FirstDrift==null || f<old.FirstDrift)),"plant regression");
        Require(Encode(new { before.EntryStep,before.ExitStep }).SequenceEqual(Encode(new { after.EntryStep,after.ExitStep })),
            "shot boundary velocity changed");
        Require(before.Replay.Consistent && after.Replay.Consistent,"inconsistent replay");
        var token = Hash(Encode(new { patch,revision, result = after.Digest() }));
        var output = Encode(new { token, revision, changes, result = after.Summary() });
        if (args[0]=="shot-apply")
        {
            Require(args[4]==token,"stale shot preview");
            Save(args[1],args[5],next);
        }
        Console.OpenStandardOutput().Write(output);
    }
}
