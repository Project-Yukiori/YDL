using System.Text.Json;

static partial class Scene
{
    static byte[] Audit(View before, View after)
    {
        var edits = new List<object>();
        var shifts = new List<object>();
        var guards = before.Protected.Concat(after.Protected).ToLookup(x => x.Track);
        foreach (var (id,b) in before.Beats)
        {
            var n = after.Beats[id];
            if (b.Start == n.Start) continue;
            Require(!b.Source.List("solve").Any(), id + ": shifting solve requires evaluation");
            shifts.Add(new { id, from=b.Start, to=n.Start, end=n.End });
        }
        foreach (var pair in before.Protected.Zip(after.Protected))
        {
            if (pair.First.Pin == "beat" && pair.First.Start != pair.Second.Start)
                throw new InvalidDataException(pair.First.Id + ": shifting a pinned lock requires separate review");
        }
        foreach (var track in before.Keys.Values.GroupBy(x => x.Track))
        {
            var old = track.OrderBy(x => x.AbsoluteFrame).ToArray();
            var next = old.Select(k => after.Keys[k.Id]).ToArray();
            for (int i=0; i<old.Length; i++)
            {
                var a = old[i];
                var b = next[i];
                if (i > 0)
                    Require(next[i-1].AbsoluteFrame < b.AbsoluteFrame,
                        $"{track.Key}/{next[i-1].Id}/{b.Id}@{b.AbsoluteFrame}: crossing keys");
                if (a.AbsoluteFrame == b.AbsoluteFrame && a.Key.GetRawText() == b.Key.GetRawText()) continue;
                // Neighbour keys themselves remain fixed. Outside the first/last key
                // there is no evaluator here to disprove an effect, so protect the hold.
                int start = i == 0 ? 0 : Math.Min(old[i-1].AbsoluteFrame,next[i-1].AbsoluteFrame)+1;
                int end = i+1 == old.Length ? int.MaxValue : Math.Max(old[i+1].AbsoluteFrame,next[i+1].AbsoluteFrame);
                var hits = guards[track.Key].Where(g => g.Start < end && g.End > start)
                    .Distinct().OrderByDescending(g => g.Pin is "timeline" or "beat")
                    .Select(g => $"{g.Pin}/{g.Id} [{g.Start},{g.End})").ToArray();
                if (hits.Length > 0)
                    throw new InvalidDataException($"{track.Key}/{a.Id}@{a.AbsoluteFrame}->{b.AbsoluteFrame}: protected " + string.Join(", ",hits));
                edits.Add(new { id=a.Id, beat=a.Beat, track=track.Key, from=a.AbsoluteFrame, to=b.AbsoluteFrame,
                    previous=a.Key.GetProperty("value"), value=b.Key.GetProperty("value"),
                    possibleImpact=new[]{start,end} });
            }
        }
        Require(edits.Count + shifts.Count > 0, "no changes");
        return JsonSerializer.SerializeToUtf8Bytes(new {
            sourceSha256=before.SourceSha256, resultSha256=after.SourceSha256, shifts, edits
        },ViewJson);
    }
}
