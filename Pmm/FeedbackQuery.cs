using System.Numerics;
using Yukiori.Formats;
using static Template;

record ReviewRange(string Revision,int Actor,string ModelSha256,string Track,int Start,int End);
record KeyReading(int Frame,double? Value);
record Bend(int Frame,int Left,int Right,double Value,double Reference,double Error,bool Reversal,bool Accent);

static class FeedbackQuery
{
    const int SummaryLimit = 12;

    public static object Summary(Template t,Scope scope,string revision,bool detail)
    {
        var ids = scope.Tracks;
        var cuts = CameraSafety.Cuts(t,scope);
        return new { revision,scope.Actor,modelSha256=ModelProfile.ModelHash(t,scope.Actor),
            scope.Start,scope.End,trackCount=ids.Length,lockCount=scope.Locks.Length,cutCount=cuts.Length,
            tracks=ids.Take(detail ? ids.Length : SummaryLimit).Select(track=> new
            {
                track,count=t.Tracks[track].Length,first=t.Tracks[track][0].Frame,last=t.Tracks[track][^1].Frame,
                binding=track=="camera" ? null : t.Bound(track)
            }),
            cuts=cuts.Take(detail ? cuts.Length : SummaryLimit),locks=scope.Locks.Take(detail ? scope.Locks.Length : SummaryLimit),
            expand="--detail",fps=30 };
    }

    public static PmmKeyframe[] Bind(Template t,Scope scope,string revision,ReviewRange r)
    {
        Require(r.Revision==revision && r.Actor==scope.Actor &&
            ModelProfile.ModelHash(t,r.Actor)==r.ModelSha256,"stale revision or actor binding");
        Require(r.Start>=scope.Start && r.End<=scope.End && r.End>r.Start &&
            scope.Tracks.Contains(r.Track),"outside authorized track or window");
        Require(r.End-1<=Clock.Last(t.Doc,Clock.Tracks(t)),"query exceeds timeline");
        return t.Tracks[r.Track];
    }

    public static Bend[] Bends(KeyReading[] keys,ReviewRange r)
    {
        var found = new List<Bend>();
        for (int i=1;i+1<keys.Length;i++)
        {
            var a = keys[i-1]; var b = keys[i]; var c = keys[i+1];
            if (b.Frame<r.Start || b.Frame>=r.End || a.Value is not double x ||
                b.Value is not double y || c.Value is not double z) continue;
            double expected = x+(z-x)*(b.Frame-a.Frame)/(c.Frame-a.Frame);
            bool accent = b.Frame-a.Frame==1 && x!=y || c.Frame-b.Frame==1 && y!=z;
            found.Add(new(b.Frame,a.Frame,c.Frame,y,expected,y-expected,(y-x)*(z-y)<0,accent));
        }
        return found.ToArray();
    }

    public static object Read(Template t,Scope scope,string revision,ReviewRange r,bool detail)
    {
        var track = Bind(t,scope,revision,r);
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
        var keys = track.Select(k=>new KeyReading(k.Frame,Value(k))).ToArray();
        var inside = keys.Where(k=>k.Frame>=r.Start && k.Frame<r.End).ToArray();
        var bends = Bends(keys,r);
        var flags = bends.Where(b=>b.Reversal || b.Accent).OrderByDescending(b=>Math.Abs(b.Error)).ToArray();
        var impacts = bends.Where(b=>b.Left<r.Start || b.Right>=r.End).Select(b=>new
            { b.Frame,openInterval=new[]{b.Left,b.Right} });
        return new { range=r,channel,keyCount=inside.Length,unsupportedValues=inside.Count(k=>k.Value==null),
            leftNeighbor=keys.LastOrDefault(k=>k.Frame<r.Start),rightNeighbor=keys.FirstOrDefault(k=>k.Frame>=r.End),
            boundaryImpacts=impacts,flagCount=flags.Length,flags=flags.Take(detail ? flags.Length : SummaryLimit),
            keys=detail ? inside : null,
            observation=detail ? Observation.Read(t,scope,revision,new(r.Actor,[r.Track],r.Start,r.End,true)) : null,
            interpretation="slope reversal or one-frame change, not proof of a defect; null means unsupported" };
    }
}
