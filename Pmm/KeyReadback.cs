using System.Text.Json;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static ModelProfile;

static class KeyReadback
{
    sealed record Query(int? Actor = null, string[]? Tracks = null, int? Frame = null,
        int? Start = null, int? End = null, bool Neighbors = false);

    static int[][] Curves(IReadOnlyList<byte> bytes) =>
        bytes.Select(x => (int)x).Chunk(4).ToArray();

    static object Record(PmmKeyframe key) => new
    {
        key.Frame, key.ObjectIndex, key.Offset, key.PreviousIndex, key.NextIndex, key.Selected,
        value = Value(key)
    };

    static object Value(PmmKeyframe key) => key switch
    {
        PmmBoneKeyframe b => new
        {
            translation = V(b.Translation), localQuaternion = LocalRotation.Components(b.Rotation),
            interpolation = Curves(b.Interpolation), b.PhysicsDisabled
        },
        PmmCameraKeyframe c => new
        {
            lookAt = V(c.LookAt), angle = V(c.Angle), c.Distance, c.Fov, c.Perspective,
            c.ParentModelIndex, c.ParentBoneIndex, interpolation = Curves(c.Interpolation)
        },
        PmmAccessoryKeyframe a => new
        {
            translation = V(a.Translation), rotation = V(a.Rotation), a.Scale, a.ShadowEnabled,
            a.ParentModelIndex, a.ParentBoneIndex, a.OpacityAndVisibility, a.Visible
        },
        PmmLightKeyframe l => new { color = V(l.Color), direction = V(l.Direction) },
        PmmGravityKeyframe g => new { direction = V(g.Direction), g.Acceleration, g.NoiseEnabled, g.Noise },
        PmmSelfShadowKeyframe s => new { s.Mode, s.Distance },
        _ => Clock.Event(key) ?? throw new InvalidDataException("unsupported key")
    };

    public static void Run(string[] args, int? page, ExternalPmx? selection, CliReport? cli)
    {
        PmmDocument doc;
        Dictionary<string, PmmKeyframe[]> tracks;
        string? revision = null;
        byte[] bytes;
        PmmText encoding;
        if (args.Length == 4)
        {
            Require(selection == null, "native keys does not load PMX");
            cli?.At("open", 1);
            var path = Path.GetFullPath(args[1]);
            AssetPathSafety.RejectReparsePoints(path);
            bytes = File.ReadAllBytes(path);
            (doc, encoding) = PmmText.Read(bytes, page);
            tracks = Clock.Tracks(doc);
        }
        else
        {
            var project = Workspace.Open(args[1], selection, cli);
            doc = project.Current.Doc;
            tracks = Clock.Tracks(project.Current);
            revision = project.Revision;
            bytes = project.Current.Bytes;
            encoding = project.Current.TextEvidence;
        }

        cli?.At("request", args.Length - 1, jsonInput: true);
        var q = Workspace.Load<Query>(args[^1]);
        Require(q.Frame == null || (q.Start == null && q.End == null), "choose frame or range");
        long start = q.Frame ?? q.Start ?? 0;
        long end = q.Frame != null ? start + 1 : q.End ?? (long)int.MaxValue + 1;
        Require(start >= 0 && end > start, "invalid key window");
        var model = q.Actor == null ? null : doc.Models.SingleOrDefault(m => m.Index == q.Actor)
            ?? throw new InvalidDataException("unknown actor");
        var ids = q.Tracks ?? tracks.Keys.Where(id => model == null || id.StartsWith($"m{model.Index}/",
            StringComparison.Ordinal)).ToArray();
        Require(ids.Length > 0 && ids.Distinct().Count() == ids.Length && ids.All(id =>
            id != null && tracks.ContainsKey(id) &&
            (model == null || !Clock.TryParseActorTrack(id, out int owner) || owner == model.Index)),
            "invalid key tracks");

        object Row(string id)
        {
            var keys = tracks[id];
            var previous = q.Neighbors ? keys.LastOrDefault(k => k.Frame < start) : null;
            var next = q.Neighbors ? keys.FirstOrDefault(k => k.Frame >= end) : null;
            return new
            {
                track = id, previous = previous == null ? null : Record(previous),
                keys = keys.Where(k => k.Frame >= start && k.Frame < end).Select(Record).ToArray(),
                next = next == null ? null : Record(next)
            };
        }

        var report = new
        {
            revision, sha256 = Hash(bytes), doc.AnsiCodePage, encoding,
            start, end, q.Neighbors, fps = 30,
            units = "PMM stored keys [start,end), no sampling. Local bone translation xyz in model units, quaternion xyzw as stored. Morph weight linear. Camera lookAt xyz and signed distance in model units, angles xyz radians, FOV degrees. Accessory rotation radians.",
            interpolation = "Incoming raw Bezier [x1,y1,x2,y2] / 127. Bone XYZ rotation. Camera XYZ rotation distance FOV.",
            states = doc.Models.Where(m => ids.Contains($"m{m.Index}/state"))
                .Select(m => new { m.Index, m.ConstraintBoneIndices, m.OutsideParentSubjectBoneIndices }),
            tracks = ids.Select(Row).ToArray()
        };
        if (cli == null) Workspace.Print(report);
        else cli.Success(JsonSerializer.SerializeToElement(report, JsonSerializerOptions.Web));
    }
}
