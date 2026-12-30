using System.Buffers.Binary;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;

static class Retime
{
    public sealed record Result(Template Updated, Scope Scope, object Report, bool Allowed, FrameMap Mapping, int Last, int NewLast,
        int ChangeCount = 0, int MarkerCount = 0, bool? ProtectionPassed = null, bool? SurfacePassed = null);
    record Change(string Track, int Frame, int TargetFrame, int ObjectIndex,
        int[] Impact, long Offset, object Error, object? State);

    sealed record TimingReport(object Mapping, int Last, int NewLast, List<Change> Changes, List<object> Markers,
        object[] Anchors, IEnumerable<object> MorphSamples, IEnumerable<object> Cuts,
        Guard[] LocksBefore, Guard[] LocksAfter, long[] PhysicsRecompute, object Audio,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TimingProtection.Evidence? Protection,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TimingSurface.Evidence? Surface,
        string Limits);

    public static Result Apply(Template source, Scope scope, RetimeRequest request, bool preview = false)
    {
        var tracks = Clock.Tracks(source);
        int last = Clock.Last(source.Doc, tracks);
        var cuts = scope.Cuts ?? [];
        var map = new FrameMap(request, last, cuts);
        var mappedScope = MapScope(scope, map, tracks);
        CheckRanges(source.Doc, map, scope, mappedScope);
        var data = source.Bytes.ToArray();
        var changes = new List<Change>();
        var order = new SortedDictionary<int, string>();
        var guards = scope.Locks.Where(g => g.Pin != "relative").ToLookup(g => g.Track);
        foreach (var (track, keys) in tracks)
        {
            Require(keys[0].Frame == 0, $"{track} missing initial frame 0");
            for (int i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                int frame = key.Frame;
                int target = Map(map, track, frame);
                order.TryAdd(frame, track);
                Require(key.PreviousIndex == (i == 0 ? 0 : keys[i - 1].ObjectIndex)
                    && key.NextIndex == (i + 1 == keys.Length ? 0 : keys[i + 1].ObjectIndex),
                    $"{track} broken chronology at {frame}");
                if (i > 0)
                    Require(map.At(keys[i - 1].Frame) < target,
                        $"{track} collision or reversal {keys[i - 1].Frame}/{frame} at {target}");
                if (frame == target) continue;
                // The new and old interpolation neighborhoods both affect protected holds.
                int start = i == 0 ? 0 : Math.Min(keys[i - 1].Frame, map.At(keys[i - 1].Frame)) + 1;
                int end = i + 1 == keys.Length ? int.MaxValue : Math.Max(keys[i + 1].Frame, Map(map, track, keys[i + 1].Frame));
                foreach (var g in guards[track])
                    Require(start >= g.End || end <= g.Start,
                        $"absolute lock {track} [{g.Start},{g.End}) affected by {frame}->{target} [{start},{end})");
                Require(i > 0, $"{track} cannot move initial key");
                long offset = key.Offset + 4;
                Patch(data, offset, frame, target, track);
                changes.Add(new(track, frame, target, key.ObjectIndex, [start, end], offset, map.Error(frame), Clock.Event(key)));
            }
        }

        // Audio anchors must refer to a key, not just an editor cursor or a range endpoint.
        var anchors = (request.AudioAnchors ?? []).Select(frame =>
        {
            Require(order.ContainsKey(frame), $"missing action at audio anchor {frame}");
            int target = map.At(frame);
            return new { frame, target, error = map.Error(frame), fixedAudioFrame = frame, driftFrames = target - frame };
        }).ToArray();
        var markers = new List<object>();
        foreach (var marker in Clock.Markers(source.Doc))
        {
            if (!marker.Active) continue;
            int target = Map(map, marker.Track, marker.Frame);
            // All active time fields share the same map, including adjustments to hard cuts.
            // A source frame is one synchronization group, regardless of how many fields use it.
            order.TryAdd(marker.Frame, marker.Track);
            Patch(data, marker.Offset, marker.Frame, target, marker.Track);
            markers.Add(new { marker.Track, marker.Frame, targetFrame = target, marker.Offset, error = map.Error(marker.Frame) });
        }
        ValidateOrder(order, map);
        Require(!data.AsSpan().SequenceEqual(source.Bytes), "no timing changes");
        var check = source.Rebuild(data);
        Plan.Validate(check, mappedScope);
        var after = Clock.Tracks(check);
        foreach (var (id, before) in tracks)
        {
            var keys = after[id];
            Require(keys.Length == before.Length, $"key count changed on {id}");
            foreach (var (a, b) in before.Zip(keys))
                Require(map.At(a.Frame) == b.Frame && a.ObjectIndex == b.ObjectIndex && a.Offset == b.Offset &&
                    a.PreviousIndex == b.PreviousIndex && a.NextIndex == b.NextIndex, $"link or time changed on {id}@{a.Frame}");
        }
        foreach (var (a, b) in Clock.Markers(source.Doc).Zip(Clock.Markers(check.Doc)))
            Require(a.Track == b.Track && a.Active == b.Active && b.Frame == (a.Active ? map.At(a.Frame) : a.Frame),
                $"marker mismatch {a.Track}@{a.Frame}");
        int newLast = Clock.Last(check.Doc, after);
        Require(newLast == map.At(last), "project last frame mismatch");
        var protection = request.Protection?.Check(source, check, map, last, newLast);
        var surface = request.Surface?.Check(source, check, scope, map, last, newLast);
        bool protectionOk = protection?.Passed ?? true;
        bool surfaceOk = surface?.Passed ?? true;
        bool allowed = protectionOk && surfaceOk;
        if (!preview)
        {
            Require(protectionOk, "timing protection failed");
            Require(surfaceOk, "timing surface protection failed");
        }
        string limits = (protection != null, surface != null) switch
        {
            (true, true) => "Only declared support/contact probes and selected triangle pairs at integer frames. Physics, continuous contact, other surfaces and rendered results unknown.",
            (true, false) => "Only declared probes at integer frames. Physics, continuous contact, other surfaces and rendered results unknown.",
            (false, true) => "Selected triangle pairs at integer frames only. Physics, contact and continuous motion unknown.",
            (false, false) => "Physics requires replay from rest. Foot sliding, contacts, penetration and rendered expression onset before/after unknown. Only event timing and scalar morph weights evaluated."
        };
        var report = new TimingReport(map.Summary, last, newLast, changes, markers, anchors,
            MorphTiming.Compare(source, check),
            cuts.Select(a => new { from = new[] { a, a + 1 }, to = new[] { map.At(a), map.At(a + 1) } }),
            scope.Locks, mappedScope.Locks, [0, (long)newLast + 1],
            new { enabled = source.Doc.Settings.AudioEnabled, resampled = false, anchors = "declared frame positions" },
            protection, surface, limits);
        return new(check, mappedScope, report, allowed, map, last, newLast,
            changes.Count, markers.Count, protection?.Passed, surface?.Passed);
    }

    static void Patch(byte[] data, long offset, int frame, int target, string track)
    {
        var field = data.AsSpan(checked((int)offset), 4);
        Require(BinaryPrimitives.ReadInt32LittleEndian(field) == frame, $"unexpected {track} field at {offset}");
        BinaryPrimitives.WriteInt32LittleEndian(field, target);
    }

    static int Map(FrameMap map, string track, int frame)
    {
        try { return map.At(frame); }
        catch (Exception e) when (e is InvalidDataException or OverflowException)
        {
            throw new InvalidDataException($"{track} frame {frame}: {e.Message}");
        }
    }

    static void ValidateOrder(SortedDictionary<int, string> order, FrameMap map)
    {
        int previous = -1;
        foreach (var (frame, track) in order)
        {
            if (previous >= 0)
                Require(map.At(previous) < map.At(frame),
                    $"event collision or reversal {order[previous]}@{previous} and {track}@{frame}");
            previous = frame;
        }
    }

    static void CheckRanges(PmmDocument doc, FrameMap map, Scope scope, Scope mapped)
    {
        void Check(string name, int a, int b) =>
            Require(a <= b && (a == b || Map(map, name, a) < Map(map, name, b)), $"collapsed {name} range {a}/{b}");
        if (doc.Settings.BeginFrameEnabled && doc.Settings.EndFrameEnabled)
            Check("play", doc.Settings.BeginFrame, doc.Settings.EndFrame);
        foreach (var m in doc.Models)
            foreach (var state in m.OutsideParentStates)
            {
                string track = $"m{m.Index}/state";
                Check($"m{m.Index}/op", state.BeginFrame, state.EndFrame);
                foreach (var (a, b) in scope.Locks.Zip(mapped.Locks))
                {
                    if (a.Track != track) continue;
                    foreach (var frame in new[] { state.BeginFrame, state.EndFrame })
                    {
                        int target = map.At(frame);
                        if (a.Pin == "relative")
                            Require((frame >= a.Start && frame < a.End) == (target >= b.Start && target < b.End),
                                $"relative OP lock membership changed {track}@{frame}");
                        else
                            Require(frame == target || Math.Max(frame, target) < a.Start || Math.Min(frame, target) >= a.End,
                                $"absolute OP lock {track} [{a.Start},{a.End}) affected by {frame}->{target}");
                    }
                }
            }
    }

    static Scope MapScope(Scope scope, FrameMap map, Dictionary<string, PmmKeyframe[]> tracks)
    {
        Guard Move(Guard guard)
        {
            if (guard.Pin != "relative") return guard;
            int start = Map(map, guard.Track, guard.Start);
            int end = Map(map, guard.Track, guard.End);
            Require(start < end, $"collapsed relative lock {guard.Track} [{guard.Start},{guard.End})");
            foreach (var key in tracks[guard.Track])
            {
                int f = key.Frame, target = Map(map, guard.Track, f);
                Require((f >= guard.Start && f < guard.End) == (target >= start && target < end),
                    $"relative lock membership changed {guard.Track}@{f}");
            }
            return guard with { Start = start, End = end };
        }
        return scope with
        {
            Start = Map(map, "selection", scope.Start), End = Map(map, "selection", scope.End),
            Locks = scope.Locks.Select(Move).ToArray(), Cuts = scope.Cuts?.Select(map.At).ToArray()
        };
    }
}
