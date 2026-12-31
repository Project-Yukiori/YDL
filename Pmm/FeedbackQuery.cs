using System.Globalization;
using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;

record ReviewRange(string Revision,int Actor,string ModelSha256,string Track,int Start,int End);
record CutPair(int Left,int Right,string Source)
{
    public bool Touches(ReviewRange r) => Left<r.End && Right>=r.Start;
}
record KeyReading(int Frame,double? Value);
record Bend(int Frame,int Left,int Right,double Value,double Reference,double Error,bool Reversal,bool Accent);

static class FeedbackQuery
{
    const int SummaryLimit = 12;

    sealed record SummaryReport(
        string Revision,
        int Actor,
        string ModelSha256,
        int Start,
        int End,
        int TrackCount,
        int LockCount,
        int CutCount,
        IEnumerable<object> Tracks,
        IEnumerable<int> Cuts,
        IEnumerable<CutPair> CutPairs,
        IEnumerable<Guard> Locks,
        string Expand,
        int Fps,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Actors = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ModelSha256ByActor = null);

    public static CutPair[] Cuts(Template scene,Scope scope)
    {
        var declared = (scope.Cuts??[]).ToHashSet();
        return CameraSafety.Cuts(scene,scope).Select(f=>
            new CutPair(f,f+1,declared.Contains(f) ? "declared" : "inferred")).ToArray();
    }

    // A presentation filter only. Never feed this scope to a repair or change the stored locks.
    static Scope Visible(Scope scope) => scope with
    {
        Locks=scope.Locks.Where(g=>scope.Tracks.Contains(g.Track) && g.Start<scope.End && g.End>scope.Start)
            .Select(g=>g with { Start=Math.Max(g.Start,scope.Start),End=Math.Min(g.End,scope.End) }).ToArray()
    };

    public static object Summary(Template t,Scope scope,string revision,bool detail,bool scoped=false)
    {
        var ids = scope.Tracks;
        if (scoped) scope=Visible(scope);
        var cuts = Cuts(t,scope).Where(c=>!scoped || c.Left<scope.End && c.Right>=scope.Start).ToArray();
        var cutPairs = cuts.Take(detail ? cuts.Length : SummaryLimit);
        var tracks = ids.Take(detail ? ids.Length : SummaryLimit).Select(track =>
        {
            Require(Clock.TryGetTrack(t, track, out var keys), "unknown track " + track);
            if (scoped) keys = keys.Where(k => k.Frame >= scope.Start && k.Frame < scope.End).ToArray();
            bool noBinding = track == "camera" || Clock.TryParseStateTrack(track, out _);
            return (object)new { track, count = keys.Length, first = keys.FirstOrDefault()?.Frame,
                last = keys.LastOrDefault()?.Frame, binding = noBinding ? null : t.Bound(track) };
        });
        Dictionary<string, string>? actorHashes = scope.Actors is null ? null
            : scope.Actors.ToDictionary(a => a.ToString(CultureInfo.InvariantCulture), a => ModelProfile.ModelHash(t, a));
        return new SummaryReport(revision, scope.Actor, ModelProfile.ModelHash(t, scope.Actor),
            scope.Start, scope.End, ids.Length, scope.Locks.Length, cuts.Length,
            tracks, cutPairs.Select(c => c.Left), cutPairs,
            scope.Locks.Take(detail ? scope.Locks.Length : SummaryLimit),
            "--detail", 30, scope.Actors, actorHashes);
    }

    public static PmmKeyframe[] Bind(Template t,Scope scope,string revision,ReviewRange r)
    {
        Require(r.Revision==revision && scope.AllowsActor(r.Actor) &&
            ModelProfile.ModelHash(t,r.Actor)==r.ModelSha256,"stale revision or actor binding");
        Require(r.Start>=scope.Start && r.End<=scope.End && r.End>r.Start &&
            scope.Tracks.Contains(r.Track) && !Clock.TryParseStateTrack(r.Track, out _) &&
            (r.Track=="camera" || r.Track.StartsWith($"m{r.Actor}/", StringComparison.Ordinal)) &&
            t.Tracks.ContainsKey(r.Track),"outside authorized track or window");
        Require(r.End-1<=Clock.Last(t.Doc,Clock.Tracks(t)),"query exceeds timeline");
        return t.Tracks[r.Track];
    }

    public static Bend[] Bends(KeyReading[] keys,ReviewRange r,HashSet<int>? cameraCuts=null)
    {
        var found = new List<Bend>();
        for (int i=1;i+1<keys.Length;i++)
        {
            var a = keys[i-1]; var b = keys[i]; var c = keys[i+1];
            if (b.Frame<r.Start || b.Frame>=r.End || a.Value is not double x ||
                b.Value is not double y || c.Value is not double z) continue;
            // Adjacent camera keys define a cut. Neither endpoint has a same-shot triple.
            if (cameraCuts!=null && (cameraCuts.Contains(a.Frame) || cameraCuts.Contains(b.Frame))) continue;
            double expected = x+(z-x)*(b.Frame-a.Frame)/(c.Frame-a.Frame);
            bool accent = b.Frame-a.Frame==1 && x!=y || c.Frame-b.Frame==1 && y!=z;
            found.Add(new(b.Frame,a.Frame,c.Frame,y,expected,y-expected,(y-x)*(z-y)<0,accent));
        }
        return found.ToArray();
    }

    public static object Read(Template t,Scope scope,string revision,ReviewRange r,bool detail,bool scoped=false)
    {
        var track = Bind(t,scope,revision,r);
        if (scoped) scope=Visible(scope);
        string channel = track[0] switch
        {
            PmmCameraKeyframe=>"distance", PmmMorphKeyframe=>"weight", _=>"hingeZ"
        };
        Vector3? axis=null;
        if (channel=="hingeZ")
            try { axis=Hinge.Axis(t,r.Track,"Z"); } catch (InvalidDataException) { }
        double? Value(PmmKeyframe k)
        {
            if (k is PmmCameraKeyframe c) return c.Distance;
            if (k is PmmMorphKeyframe m) return m.Weight;
            if (axis is {} z && k is PmmBoneKeyframe b)
                try { return Hinge.Angle(b.Rotation,z); } catch (InvalidDataException) { }
            return null;
        }
        if (scoped) track=track.Where(k=>k.Frame>=scope.Start && k.Frame<scope.End).ToArray();
        var keys = track.Select(k=>new KeyReading(k.Frame,Value(k))).ToArray();
        var inside = keys.Where(k=>k.Frame>=r.Start && k.Frame<r.End).ToArray();
        var cuts = Cuts(t,scope).Where(c=>c.Touches(r)).ToArray();
        var lefts = cuts.Select(c=>c.Left).ToArray();
        var window = scope with { Cuts=lefts };
        var bends = Bends(keys,r,r.Track=="camera" ? lefts.ToHashSet() : null);
        var flags = bends.Where(b=>b.Reversal || b.Accent).OrderByDescending(b=>Math.Abs(b.Error)).ToArray();
        // Editing either side of a cut can still affect neighboring interpolation.
        var impacts = Enumerable.Range(1,Math.Max(0,keys.Length-2))
            .Where(i=>keys[i].Frame>=r.Start && keys[i].Frame<r.End &&
                keys[i-1].Value!=null && keys[i].Value!=null && keys[i+1].Value!=null &&
                (keys[i-1].Frame<r.Start || keys[i+1].Frame>=r.End))
            .Select(i=>new { keys[i].Frame,openInterval=new[]{keys[i-1].Frame,keys[i+1].Frame} });
        return new { range=r,channel,keyCount=inside.Length,unsupportedValues=inside.Count(k=>k.Value==null),
            leftNeighbor=keys.LastOrDefault(k=>k.Frame<r.Start),rightNeighbor=keys.FirstOrDefault(k=>k.Frame>=r.End),
            cutCount=cuts.Length,cutPairs=cuts.Take(detail ? cuts.Length : SummaryLimit),
            boundaryImpacts=impacts,flagCount=flags.Length,flags=flags.Take(detail ? flags.Length : SummaryLimit),
            keys=detail ? inside : null,
            observation=detail ? Observation.Read(t,window,revision,new(r.Actor,[r.Track],r.Start,r.End,true)) : null,
            interpretation="slope reversal or one-frame change, not proof of a defect; null means unsupported" };
    }
}
