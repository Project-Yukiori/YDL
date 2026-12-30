using static Template;

record ReviewSelection(int[] Frames, int MaxSourceFrames);

record ReviewPair(int Source, int Target, string? Label = null)
{
    public string Left => $"a{Source}.png";
    public string Right => Label == null ? $"b{Source}.png" : $"b{Target}-from-{Source}.png";
    public string Caption => Label == null ? $"{Source} F" :
        $"{Source} F → {Target} F · {System.Net.WebUtility.HtmlEncode(Label)}";
}

static class RetimeReview
{
    readonly record struct Group(int First, int Last, int Target);

    // Only cut-left samples depart from ordinary rounding. Merge the two ordered
    // streams for coverage without allocating a bucket per frame of a long project.
    static IEnumerable<(int Target, int Source)> ByTarget(Retime.Result result,
        HashSet<int> cuts, List<int> unpaired)
    {
        using var adjusted = cuts.Select(f => (Target: result.Mapping.At(f), Source: f)).Order().GetEnumerator();
        bool pending = adjusted.MoveNext();
        for (int f = 0; f <= result.Last; f++)
        {
            if (cuts.Contains(f)) continue;
            if (!result.Mapping.TryAt(f, out int target))
            {
                unpaired.Add(f);
                continue;
            }
            while (pending && adjusted.Current.CompareTo((target,f)) < 0)
            {
                yield return adjusted.Current;
                pending = adjusted.MoveNext();
            }
            yield return (target,f);
        }
        while (pending)
        {
            yield return adjusted.Current;
            pending = adjusted.MoveNext();
        }
    }

    static void Coverage(Retime.Result result, HashSet<int> cuts, List<int> unpaired,
        List<Group> merged, List<object> inserted)
    {
        int previous = -1;
        int priorSource = -1;
        foreach (var (target,f) in ByTarget(result,cuts,unpaired))
        {
            Require(target >= 0 && target <= result.NewLast, $"unreviewable frame target at {f}");
            if (target != previous)
            {
                if (target > previous+1) inserted.Add(new { start = previous+1, end = target });
                previous = target;
            }
            else
            {
                if (merged.Count == 0 || merged[^1].Target != target)
                    merged.Add(new(priorSource,priorSource,target));
                if (f == priorSource+1) merged[^1] = merged[^1] with { Last = f };
                else merged.Add(new(f,f,target));
            }
            priorSource = f;
        }
    }

    public static void Publish(Template source, Scope scope, Retime.Result result, string revision,
        string token, string output, ReviewSelection selection)
    {
        Require((long)result.Last+1 <= selection.MaxSourceFrames, "review source frame budget");
        var frames = new SortedSet<int>(selection.Frames);
        Require(frames.Count > 0 && frames.Count == selection.Frames.Length &&
            frames.Min >= 0 && frames.Max <= result.Last, "invalid original review frames");
        Require(Observation.ForPlayback(source.Doc) == source.Doc, "numeric only with substituted light");
        Require((long)source.Doc.OutputWidth*Raster.Height == (long)source.Doc.OutputHeight*Raster.Width,
            "numeric only for other aspect ratios");

        var cuts = (scope.Cuts ?? []).ToHashSet();
        int first = frames.Min, last = frames.Max;
        foreach (int cut in cuts.Where(c => c <= last && c+1 >= first))
        {
            frames.Add(cut);
            frames.Add(cut+1);
        }

        var merged = new List<Group>();
        var inserted = new List<object>();
        var pairs = new List<ReviewPair>();
        var samples = new List<object>();
        var events = Clock.Tracks(source).SelectMany(lane => lane.Value
            .Where(k => frames.Contains(k.Frame))
            .Select(k => new { track = lane.Key, k.Frame, k.ObjectIndex, state = Clock.Event(k) }))
            .ToLookup(k => k.Frame);
        var markers = Clock.Markers(source.Doc).Where(m => m.Active).ToLookup(m => m.Frame,m => m.Track);
        var unpaired = new List<int>();
        Coverage(result,cuts,unpaired,merged,inserted);
        var sharedTargets = merged.Select(g => g.Target).ToHashSet();
        foreach (int f in frames)
        {
            int target = result.Mapping.At(f);
            bool shared = sharedTargets.Contains(target);
            var keys = events[f].ToArray();
            string? side = cuts.Contains(f) ? "left" : cuts.Contains(f-1) ? "right" : null;
            string label = keys.Length == 0 ? "采样" : string.Join(", ", keys.Select(k => k.track));
            if (side != null) label += side == "left" ? " · 切前" : " · 切后";
            if (shared) label += " · 多对一";
            var pair = new ReviewPair(f,target,label);
            pairs.Add(pair);
            samples.Add(new { source = f, target, pair.Left, pair.Right, keys, markers = markers[f],
                cutSide = side, shared, error = result.Mapping.Error(f) });
        }
        var timeline = new
        {
            revision, token, pmIn = Hash(source.Bytes), pmOut = Hash(result.Updated.Bytes),
            mapping = result.Mapping.Summary, result.Last, result.NewLast,
            requested = selection.Frames, samples, merged, inserted, unpaired,
            limits = "Original integer samples mapped forward. Merged inclusive ranges may repeat a target. Unpaired sources fall outside the mapped interval. " +
                "Inserted target ranges [start,end) have no original integer counterpart and are not paired. " +
                "No inference of equal poses, physics, or continuous playback."
        };
        Workspace.PublishReview(source,result.Updated.Bytes,output,pairs.ToArray(),null,timeline);
    }
}
