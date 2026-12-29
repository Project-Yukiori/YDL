using Yukiori.Application;
using Yukiori.Formats;

static class MorphTiming
{
    // The playback adapter needs only one scalar track. No geometry or physics is sampled.
    public static MmdMorphMotionAdapter Evaluator(string id, PmmKeyframe[] keys) =>
        new(new Dictionary<string, int> { [id] = 0 }, new VmdMotion
        {
            MorphKeyframes = keys.Cast<PmmMorphKeyframe>().Select(k => new VmdMorphKeyframe
            {
                MorphName = id, Frame = (uint)k.Frame, Weight = k.Weight
            }).ToArray()
        });

    static object Sample(MmdMorphMotionAdapter evaluator, int frame, int end)
    {
        float At(double position) => evaluator.Evaluate(position)[0];
        float weight = At(frame), following = At(frame + 1.0);
        return new
        {
            frame, end, previous = At(Math.Max(0, frame - 1)), weight,
            following, middle = At(frame + (end - frame) / 2.0),
            firstPositive = weight == 0 && following > 0 ? (int?)(frame + 1) : null
        };
    }

    public static IEnumerable<object> Compare(Template source, Template edited)
    {
        foreach (var (track, original) in source.Tracks)
        {
            if (original[0] is not PmmMorphKeyframe) continue;
            var updated = edited.Tracks[track];
            if (original.Select(k => k.Frame).SequenceEqual(updated.Select(k => k.Frame))) continue;
            var a = Evaluator(track, original);
            var b = Evaluator(track, updated);
            for (int i = 0; i < original.Length; i++)
            {
                int next = Math.Min(i + 1, original.Length - 1);
                yield return new
                {
                    track, original[i].ObjectIndex,
                    before = Sample(a, original[i].Frame, original[next].Frame),
                    after = Sample(b, updated[i].Frame, updated[next].Frame)
                };
            }
        }
    }
}
