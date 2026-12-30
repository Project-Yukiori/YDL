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
    record Group(int First, int Last, int Target);

    // Inspect the exact integer map, including unselected frames. No inverse rounding:
    // an event alone cannot tell us whether another original sample shares its target.
    static IEnumerable<Group> Groups(Retime.Result result)
    {
        int start = 0, prior = result.Mapping.At(0);
        for (int f = 1; f <= result.Last; f++)
        {
            int target = result.Mapping.At(f);
            Require(target >= prior && target <= result.NewLast, $"unreviewable frame order at {f}");
            if (target == prior) continue;
            yield return new(start,f-1,prior);
            start = f;
            prior = target;
        }
        yield return new(start,result.Last,prior);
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
        int previous = -1;
        foreach (var group in Groups(result))
        {
            int target = group.Target;
            if (target > previous+1) inserted.Add(new { start = previous+1, end = target });
            previous = target;
            bool shared = group.First != group.Last;
            if (shared) merged.Add(group);
            for (int f = group.First; f <= group.Last; f++)
            {
                if (!frames.Contains(f)) continue;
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
        }
        var timeline = new
        {
            revision, token, pmIn = Hash(source.Bytes), pmOut = Hash(result.Updated.Bytes),
            mapping = result.Mapping.Summary, result.Last, result.NewLast,
            requested = selection.Frames, samples, merged, inserted,
            limits = "Original integer samples mapped forward. Merged source bounds are inclusive. " +
                "Inserted target ranges [start,end) have no original integer counterpart and are not paired. " +
                "No inference of equal poses, physics, or continuous playback."
        };
        Workspace.PublishReview(source,result.Updated.Bytes,output,pairs.ToArray(),null,timeline);
    }
}
