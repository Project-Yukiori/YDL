using System.Globalization;
using Yukiori.Formats;
using static Template;

// Only PMM 0002 time fields. All offsets point at a little-endian signed frame.
static class Clock
{
    public sealed record Marker(string Track, int Frame, long Offset, bool Active = true);

    public static bool TryParseStateTrack(string id, out int actor)
    {
        actor = -1;
        if (string.IsNullOrEmpty(id) || id.Length < 8 || id[0] != 'm' || !id.EndsWith("/state", StringComparison.Ordinal))
            return false;
        return int.TryParse(id.AsSpan(1, id.Length - 7), NumberStyles.None, CultureInfo.InvariantCulture, out actor)
            && id == $"m{actor}/state";
    }

    public static bool TryParseActorTrack(string id, out int actor)
    {
        actor = -1;
        if (string.IsNullOrEmpty(id) || id[0] != 'm') return false;
        int slash = id.IndexOf('/');
        if (slash <= 1 || slash + 1 >= id.Length) return false;
        return int.TryParse(id.AsSpan(1, slash - 1), NumberStyles.None, CultureInfo.InvariantCulture, out actor)
            && id.AsSpan(0, slash + 1).SequenceEqual($"m{actor}/");
    }

    public static bool TryGetTrack(Template source, string id, out PmmKeyframe[] keys)
    {
        if (source.Tracks.TryGetValue(id, out var found))
        {
            keys = found;
            return true;
        }
        if (TryParseStateTrack(id, out int actor))
        {
            var model = source.Doc.Models.FirstOrDefault(m => m.Index == actor);
            if (model != null)
            {
                keys = model.ModelKeyframes.Prepend(model.InitialModelKeyframe)
                    .OrderBy(k => k.Frame).Cast<PmmKeyframe>().ToArray();
                return true;
            }
        }
        keys = [];
        return false;
    }

    public static Dictionary<string, PmmKeyframe[]> Tracks(Template source) =>
        Tracks(source.Doc, new(source.Tracks));

    public static Dictionary<string, PmmKeyframe[]> Tracks(PmmDocument doc)
    {
        var tracks = new Dictionary<string, PmmKeyframe[]>();
        foreach (var m in doc.Models) AddModelTracks(tracks, m);
        AddCameraTrack(tracks, doc);
        return Tracks(doc, tracks);
    }

    static Dictionary<string, PmmKeyframe[]> Tracks(PmmDocument doc, Dictionary<string, PmmKeyframe[]> tracks)
    {
        void Add(string name, PmmKeyframe initial, IEnumerable<PmmKeyframe> extra) =>
            tracks.Add(name, extra.Prepend(initial).OrderBy(k => k.Frame).ToArray());

        foreach (var model in doc.Models)
            Add($"m{model.Index}/state", model.InitialModelKeyframe, model.ModelKeyframes);
        foreach (var a in doc.Accessories)
            Add($"accessory/{a.Index}", a.InitialKeyframe, a.Keyframes);
        Add("light", doc.Light.InitialKeyframe, doc.Light.Keyframes);
        Add("gravity", doc.Gravity.InitialKeyframe, doc.Gravity.Keyframes);
        Add("shadow", doc.SelfShadow.InitialKeyframe, doc.SelfShadow.Keyframes);
        return tracks;
    }

    public static IEnumerable<Marker> Markers(PmmDocument doc)
    {
        foreach (var m in doc.Models)
        {
            // LastFrame precedes the initial bones. Each empty section has one count.
            long first = m.InitialBoneKeyframes.FirstOrDefault()?.Offset
                ?? m.InitialMorphKeyframes.FirstOrDefault()?.Offset - 4
                ?? m.InitialModelKeyframe.Offset - 8;
            yield return new($"m{m.Index}/last", m.LastFrame, first - 4);
            for (int i = 0; i < m.OutsideParentStates.Count; i++)
            {
                var state = m.OutsideParentStates[i];
                string id = $"m{m.Index}/op/{m.OutsideParentSubjectBoneIndices[i]}";
                yield return new(id + "/begin", state.BeginFrame, state.Offset);
                yield return new(id + "/end", state.EndFrame, state.Offset + 4);
            }
        }

        var settings = doc.Settings;
        yield return new("cursor", doc.CurrentFrame, settings.Offset - 4);
        yield return new("play/begin", settings.BeginFrame, settings.Offset + 16, settings.BeginFrameEnabled);
        yield return new("play/end", settings.EndFrame, settings.Offset + 20, settings.EndFrameEnabled);
        long trailer = (settings.SelectionTrailerFlag.HasValue ? 1 : 0) + 5L * settings.ModelSelections.Count;
        yield return new("cursorText", settings.CurrentFrameText, doc.ParsedLength - trailer - 4);
    }

    public static int Last(PmmDocument doc, Dictionary<string, PmmKeyframe[]> tracks) =>
        Math.Max(doc.Models.Select(m => m.LastFrame).DefaultIfEmpty().Max(), tracks.Values.Max(keys => keys[^1].Frame));

    public static int ValidateLinks(Template t)
    {
        var tracks=Clock.Tracks(t);
        foreach (var (id,keys) in tracks)
        {
            Require(keys[0].Frame==0,"initial frame "+id);
            for (int i=0;i<keys.Length;i++)
            {
                var k=keys[i];
                // The PMM reader validates root previous ids but never follows them.
                Require((i==0 || keys[i-1].Frame<k.Frame && k.PreviousIndex==keys[i-1].ObjectIndex) &&
                    k.NextIndex==(i+1==keys.Length ? 0 : keys[i+1].ObjectIndex),"broken splice chain "+id);
            }
        }
        return Clock.Last(t.Doc,tracks);
    }

    public static object? Event(PmmKeyframe key) => key switch
    {
        PmmModelKeyframe state => new
        {
            state.Visible, ik = state.ConstraintEnabled,
            parents = state.OutsideParents.Select(p => new { p.ModelIndex, p.BoneIndex })
        },
        PmmBoneKeyframe bone => new { bone.PhysicsDisabled },
        PmmMorphKeyframe face => new { face.Weight },
        PmmAccessoryKeyframe item => new { item.ParentModelIndex, item.ParentBoneIndex, item.Visible },
        PmmCameraKeyframe camera => new { camera.Distance, camera.ParentModelIndex, camera.ParentBoneIndex },
        _ => null
    };

    public static object Inventory(Template source)
    {
        var tracks = Tracks(source);
        return new
        {
            lastFrame = Last(source.Doc, tracks), markers = Markers(source.Doc),
            models = source.Doc.Models.Select(m => new { m.Index, m.ConstraintBoneIndices, m.OutsideParentSubjectBoneIndices }),
            tracks = tracks.Select(pair => new
            {
                track = pair.Key,
                keys = pair.Value.Select(k => new
                {
                    k.Frame, k.ObjectIndex, k.PreviousIndex, k.NextIndex, k.Offset, state = Event(k)
                })
            })
        };
    }
}
