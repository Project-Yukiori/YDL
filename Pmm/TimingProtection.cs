using Yukiori.Formats;
using static Template;

record TimingWindow(int Actor, int Start, int End, string? Foot = null, double? SlideBudget = null,
    ContactRequest? Contact = null);

record TimingProtection(int MaxFrames, TimingWindow[] Windows)
{
    public record Evidence(bool Passed, long Frames, object[] Windows, string Stage, string[] Unknown);
    record Span(int Start, int End, int Last)
    {
        public int First => Math.Max(0, Start - 1);
        public int Final => Math.Min(Last, End);
        public long Cost => (long)Final - First + 1;
    }

    public Evidence Check(Template source, Template candidate, FrameMap map, int last, int newLast)
    {
        Require(Windows.Length > 0 && MaxFrames > 0, "empty timing protection");
        long cost = 0;
        var results = new List<object>();
        bool passed = true;
        foreach (var w in Windows)
        {
            Require(w.Start >= 0 && w.Start < w.End && w.End - 1 <= last, "invalid protection window");
            var before = new Span(w.Start, w.End, last);
            // A stretched timeline ends at the last actual event, not at the ideal duration.
            var after = new Span(map.At(w.Start), w.End - 1 == last ? checked(newLast + 1) : map.At(w.End), newLast);
            Require(after.Start < after.End && after.End - 1 <= newLast, "collapsed protection window");
            cost += before.Cost + after.Cost;
            Require(cost <= MaxFrames, "timing protection frame budget exceeded");
            Require(w.Contact != null || w.Foot != null, "missing timing probe");
            if (w.Foot != null)
            {
                Require(w.SlideBudget is double budget && double.IsFinite(budget) && budget >= 0 &&
                    before.End - before.Start >= 2 && after.End - after.Start >= 2, "insufficient support evidence");
                ValidateBone(source, w.Actor, w.Foot);
            }
            else Require(w.SlideBudget == null, "missing support bone");
            if (w.Contact != null) ValidateBone(source, w.Actor, w.Contact.Source);

            var links = Enumerable.Range(before.Start, before.End - before.Start)
                .Select(frame => new { frame, target = map.At(frame), error = map.Error(frame) }).ToArray();
            int previous = after.Start;
            foreach (var link in links)
            {
                Require(link.target >= previous && link.target < after.End, "protection mapping crossed boundary");
                previous = link.target;
            }
            var original = Measure(source, w, before);
            var updated = Measure(candidate, w, after);
            bool ok = original.Passed && updated.Passed;
            passed &= ok;
            results.Add(new { request = w, passed = ok, links, original, updated });
        }
        return new(passed, cost, results.ToArray(),
            "Yukiori integer world positions, XZ support proxy, PMX units. Neighbors are context only.",
            ["floor contact", "unsampled surfaces", "physics", "continuous motion", "intent"]);
    }

    static void ValidateBone(Template scene, int actor, string track) =>
        Require(track.StartsWith($"m{actor}/b", StringComparison.Ordinal) &&
            scene.Tracks.TryGetValue(track, out var keys) && keys[0] is PmmBoneKeyframe, "invalid timing probe bone");

    record Sample(int Frame, bool Inside, ContactPoint? Foot, double? Drift, ContactFrame? Contact,
        bool Covered, bool? Detached);
    record Trace(int Start, int End, bool Passed, int? FirstSlip, int? FirstDetached, int? FirstUnknown,
        int? PeakDriftFrame, double? PeakDrift, int? PeakRangeFrame, double? PeakRange,
        double? PeakSurfaceDistance, int? PeakSurfaceFrame, int? CoveredFrames, bool SubstitutedSavedLight,
        List<Sample> Samples);

    static Trace Measure(Template scene, TimingWindow w, Span span)
    {
        var foot = w.Foot == null ? null : Observation.Bone(scene, w.Foot);
        var probe = w.Contact == null ? null : new Contact(scene,
            new(w.Actor, [w.Contact.Source], span.Start, span.End), w.Contact);
        var doc = Observation.ForPlayback(scene.Doc);
        using var play = scene.Playback(doc, bonesOnly: true);
        Require(span.Final < int.MaxValue && span.Final <= play.DurationFrames, "protection exceeds playback");
        var samples = new List<Sample>();
        ContactPoint? origin = null;
        for (int f = span.First; f <= span.Final; f++)
        {
            if (f == span.First) play.Seek(f);
            else play.Advance(f, 1d / 30);
            Require(play.CurrentFrame == f, "inexact protection frame");
            bool inside = f >= span.Start && f < span.End;
            ContactPoint? point = null;
            double? drift = null;
            if (foot != null)
            {
                point = ContactPoint.From(foot(play).World!.Value.Translation);
                if (f == span.Start) origin = point;
                if (inside)
                {
                    var delta = point.Value - origin!.Value;
                    drift = Math.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
                }
            }
            var c = probe?.Sample(play);
            bool visible = play.Plan.Models.Single(m => m.Source.Index == w.Actor).VisibleAt((uint)f);
            bool covered = visible && (c == null || c is { Faces: > 0, AnchorHit: not null } &&
                (w.Contact!.Vertex == null || c.VertexHit != null));
            bool? detached = c == null || !covered ? null :
                c.Range > w.Contact!.Tolerance || !c.AnchorHit!.NearSurface || c.VertexHit?.NearSurface == false;
            samples.Add(new(f, inside, point, drift, c, covered, detached));
        }
        var held = samples.Where(s => s.Inside).ToArray();
        var slip = held.FirstOrDefault(s => s.Drift > w.SlideBudget);
        var lost = held.FirstOrDefault(s => s.Detached == true);
        var missing = held.FirstOrDefault(s => !s.Covered);
        var driftPeak = held.Where(s => s.Drift.HasValue).MaxBy(s => s.Drift);
        var rangePeak = held.Where(s => s.Contact != null).MaxBy(s => s.Contact!.Range);
        static double? Distance(Sample s) => s.Contact?.VertexHit?.Distance ?? s.Contact?.AnchorHit?.Distance;
        var surface = held.Where(s => s.Covered && Distance(s).HasValue).MaxBy(Distance);
        return new(span.Start, span.End, slip == null && lost == null && missing == null,
            slip?.Frame, lost?.Frame, missing?.Frame, driftPeak?.Frame, driftPeak?.Drift,
            rangePeak?.Frame, rangePeak?.Contact?.Range, surface == null ? null : Distance(surface),
            surface?.Frame, probe == null ? null : held.Count(s => s.Covered), doc != scene.Doc, samples);
    }
}
