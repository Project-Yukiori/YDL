using Yukiori.Formats;
using static Template;

record WeightBand(string Track, float Min, float Max);
record ExpressionWindow(int Start, int End)
{
    public bool Contains(int frame) => frame >= Start && frame < End;
    public IEnumerable<int> Frames => Enumerable.Range(Start, End-Start);
    public void Validate(int last) =>
        Require(Start >= 0 && Start < End && End-Start <= 2048 && End-1 <= last, "invalid expression window");
}
record ExpressionQuery(int Actor, WeightBand[] Conditions, string Basis,
    ExpressionWindow Before, ExpressionWindow After, bool Detail = false);

static class ExpressionTiming
{
    record Point(int Frame, float[] Weights);
    record Span(int Start, int End);
    record Run(int Start, int End, int? Enter, int? Leave, Point? Previous, Point First, Point Last, Point? Next);

    static IEnumerable<Span> Spans(IEnumerable<int> frames)
    {
        Span? run = null;
        foreach (int f in frames)
        {
            if (run != null && run.End == f) run = run with { End = f+1 };
            else
            {
                if (run != null) yield return run;
                run = new(f,f+1);
            }
        }
        if (run != null) yield return run;
    }

    // Read one extra sample at either boundary. A run continuing outside
    // the requested window is not an observed entry or exit.
    sealed class Series
    {
        readonly ExpressionWindow window;
        readonly WeightBand[] bands;
        readonly Dictionary<int,Point> points = [];

        public Series(Template scene, WeightBand[] conditions, ExpressionWindow range, int last)
        {
            window = range;
            bands = conditions;
            var readers = bands.Select(c => MorphTiming.Evaluator(c.Track,scene.Tracks[c.Track])).ToArray();
            int first = Math.Max(0,range.Start-1);
            for (int f = first; ; f++)
            {
                points[f] = new(f,readers.Select(reader => reader.Evaluate(f)[0]).ToArray());
                if (f == Math.Min(range.End,last)) break;
            }
        }

        public Point this[int frame] => points[frame];
        public IEnumerable<Point> Samples => window.Frames.Select(f => points[f]);
        public bool Active(int f, int? lane)
        {
            bool InBand(int i) => points[f].Weights[i] >= bands[i].Min && points[f].Weights[i] <= bands[i].Max;
            return lane is int slot ? InBand(slot) : Enumerable.Range(0,bands.Length).All(InBand);
        }

        public Run[] Runs(int? lane) => Spans(window.Frames.Where(f => Active(f,lane))).Select(s =>
        {
            var prior = points.GetValueOrDefault(s.Start-1);
            var next = points.GetValueOrDefault(s.End);
            int? enter = prior != null && !Active(prior.Frame,lane) ? s.Start : null;
            int? leave = next != null && !Active(next.Frame,lane) ? s.End : null;
            return new Run(s.Start,s.End,enter,leave,prior,points[s.Start],points[s.End-1],next);
        }).ToArray();
    }

    // Count owners over the whole source, not just the selected frames.
    // A cut-left correction can skip or revisit a target in source order.
    sealed class Alignment
    {
        readonly Dictionary<int,int> owners = [];
        readonly List<int> unpaired = [], outside = [];
        readonly List<object> reversals = [];
        public readonly List<(int Source,int Target)> Pairs = [];
        public readonly int[] Inserted;
        public int ReversalCount => reversals.Count;
        public int UnpairedCount => unpaired.Count;
        readonly ExpressionQuery query;
        readonly Retime.Result result;

        public Alignment(Retime.Result timing, ExpressionQuery request)
        {
            result = timing;
            query = request;
            Require(result.Last < 1_000_000, "expression source budget");
            int previous = -1;
            for (int f=0; f<=result.Last; f++)
            {
                if (!result.Mapping.TryAt(f,out int target) || target > result.NewLast)
                {
                    if (query.Before.Contains(f)) unpaired.Add(f);
                    continue;
                }
                if (query.After.Contains(target)) owners[target] = owners.GetValueOrDefault(target)+1;
                if (!query.Before.Contains(f)) continue;
                if (target < previous) reversals.Add(new { source = f, previousTarget = previous, target });
                previous = target;
                if (query.After.Contains(target)) Pairs.Add((f,target));
                else outside.Add(f);
            }
            Inserted = query.After.Frames.Where(f => !owners.ContainsKey(f)).ToArray();
        }

        public object Report()
        {
            var selected = Pairs.Select(p => p.Target).ToHashSet();
            return new
            {
                inserted = Spans(Inserted),
                shared = Spans(query.After.Frames.Where(f => owners.GetValueOrDefault(f)>1)),
                outsideSourceWindow = Spans(owners.Keys.Where(f => !selected.Contains(f)).Order()),
                outsideTargetWindow = Spans(outside), unpaired = Spans(unpaired), reversals,
                pairs = query.Detail ? Pairs.Select(p => new { p.Source, p.Target, owners = owners[p.Target],
                    error = result.Mapping.Error(p.Source) }) : null
            };
        }
    }

    static object Events(Template scene, WeightBand condition, ExpressionWindow window)
    {
        var keys = scene.Tracks[condition.Track].Cast<PmmMorphKeyframe>().ToArray();
        return keys.Where((key,i) => (i == 0 || keys[i-1].Frame < window.End) &&
            (i+1 == keys.Length || keys[i+1].Frame >= window.Start))
            .Select(k => new { k.ObjectIndex, k.Frame, k.Weight });
    }

    sealed record Comparison(object Report, int BeforeRuns, int AfterRuns,
        int GainedSpans, int LostSpans, int ActiveInsertedSpans, int? OnsetShift);

    internal sealed record Outcome(object Report, int Actor, string Basis, int ConditionCount,
        int PairedCount, int InsertedCount, int ReversalCount, int UnpairedCount,
        int? TogetherBeforeRuns, int? TogetherAfterRuns, int? TogetherGainedSpans,
        int? TogetherLostSpans, int? TogetherActiveInsertedSpans, int? TogetherOnsetShift);

    public static object Read(Template scene, Retime.Result result, ExpressionQuery query) =>
        ReadDetailed(scene, result, query).Report;

    internal static Outcome ReadDetailed(Template scene, Retime.Result result, ExpressionQuery query)
    {
        var bands = query.Conditions;
        if (bands is null) throw new InvalidDataException("invalid expression tracks");
        Require(bands.Length is > 0 and <= 8 && bands.All(c => c is not null && c.Track is not null) &&
            bands.Select(c => c.Track).Distinct().Count() == bands.Length,
            "invalid expression tracks");
        foreach (var c in bands)
        {
            Require(c.Track.StartsWith($"m{query.Actor}/f",StringComparison.Ordinal) &&
                scene.Tracks.TryGetValue(c.Track,out var keys) && keys[0] is PmmMorphKeyframe &&
                c.Min >= 0 && c.Min <= c.Max && c.Max <= 1, "invalid expression condition");
            Require(!scene.IsAmbiguousMorph(c.Track), "ambiguous PMX binding");
        }
        if (query.Before is null || query.After is null) throw new InvalidDataException("invalid expression window");
        query.Before.Validate(result.Last);
        query.After.Validate(result.NewLast);
        bool absolute = query.Basis == "absolute";
        Require(absolute ? query.Before == query.After : query.Basis == "mapped", "invalid expression comparison");
        var a = new Series(scene,bands,query.Before,result.Last);
        var b = new Series(result.Updated,bands,query.After,result.NewLast);
        var alignment = new Alignment(result,query);
        var pairs = absolute ? query.Before.Frames.Select(f => (Source:f,Target:f)).ToList() : alignment.Pairs;

        object? Peak(int lane)
        {
            if (pairs.Count == 0) return null;
            var worst = pairs.MaxBy(p => Math.Abs(b[p.Target].Weights[lane]-a[p.Source].Weights[lane]));
            return new { before = a[worst.Source], after = b[worst.Target],
                delta = b[worst.Target].Weights[lane]-a[worst.Source].Weights[lane] };
        }

        Comparison Compare(int? lane)
        {
            var before = a.Runs(lane);
            var after = b.Runs(lane);
            int? onsetShift = null;
            if (absolute && before is [{ Enter: int first }] && after is [{ Enter: int second }])
                onsetShift = second-first;
            var gained = pairs.Where(p => !a.Active(p.Source,lane) && b.Active(p.Target,lane)).ToArray();
            var lost = pairs.Where(p => a.Active(p.Source,lane) && !b.Active(p.Target,lane)).ToArray();
            var gainedSpans = Spans(gained.Select(p => p.Source)).ToArray();
            var lostSpans = Spans(lost.Select(p => p.Source)).ToArray();
            var activeInsertedSpans = Spans(alignment.Inserted.Where(f => b.Active(f,lane))).ToArray();
            object? Evidence((int Source,int Target)[] changes) => changes.Length == 0 ? null :
                new { before = a[changes[0].Source], after = b[changes[0].Target] };
            var report = new
            {
                before, after, onsetShift, paired = pairs.Count,
                gained = gainedSpans, firstGain = Evidence(gained),
                lost = lostSpans, firstLoss = Evidence(lost),
                activeInserted = activeInsertedSpans
            };
            return new(report, before.Length, after.Length, gainedSpans.Length, lostSpans.Length,
                activeInsertedSpans.Length, onsetShift);
        }

        var together = bands.Length > 1 ? Compare(null) : null;
        var report = new
        {
            query, result.Last, result.NewLast, mapping = result.Mapping.Summary, coverage = alignment.Report(),
            tracks = bands.Select((c,i) => new
            {
                c.Track, beforeKeys = Events(scene,c,query.Before), afterKeys = Events(result.Updated,c,query.After),
                peak = Peak(i), activity = Compare(i).Report
            }).ToArray(),
            together = together?.Report,
            beforeSamples = query.Detail ? a.Samples : null, afterSamples = query.Detail ? b.Samples : null,
            units = "30 fps, integer [start,end), inclusive scalar bands in request order; gained/lost use source frames",
            unknown = new[] { "outside the windows", "subframes", "visible expression", "conflict or intent" }
        };
        return new(report, query.Actor, query.Basis, bands.Length, pairs.Count, alignment.Inserted.Length,
            alignment.ReversalCount, alignment.UnpairedCount,
            together?.BeforeRuns, together?.AfterRuns, together?.GainedSpans,
            together?.LostSpans, together?.ActiveInsertedSpans, together?.OnsetShift);
    }
}
