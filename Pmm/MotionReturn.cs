using System.Text;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

static class MotionReturn
{
    sealed record Pick(string Track, int Frame, string Action);
    sealed record Request(string Revision, string SourceSha256, int Actor, string ModelSha256,
        int Start, int End, Pick[] Take,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Extended = null);
    sealed record Source(string Kind, string Name, int Frame, Dictionary<string, double[]> Fields);

    // The importer has checked every byte, including records outside the selection.
    static IEnumerable<Source> Records(VmdMotion motion, bool extended)
    {
        foreach (var k in motion.BoneKeyframes)
        {
            var c = k.Interpolation;
            var fields = new Dictionary<string, double[]>
            {
                ["x"] = [Plan.CanonicalScalar(k.Translation.X)],
                ["curveX"] = [c[0], c[4], c[8], c[12]]
            };
            if (extended)
            {
                fields["y"] = [Plan.CanonicalScalar(k.Translation.Y)];
                fields["z"] = [Plan.CanonicalScalar(k.Translation.Z)];
                fields["localQuaternion"] =
                [
                    Plan.CanonicalScalar(k.Rotation.X),
                    Plan.CanonicalScalar(k.Rotation.Y),
                    Plan.CanonicalScalar(k.Rotation.Z),
                    Plan.CanonicalScalar(k.Rotation.W)
                ];
                fields["curveY"] = [c[16], c[20], c[24], c[28]];
                fields["curveZ"] = [c[32], c[36], c[40], c[44]];
                fields["curveRotation"] = [c[48], c[52], c[56], c[60]];
            }
            yield return new("bone", k.BoneName, checked((int)k.Frame), fields);
        }
        foreach (var k in motion.MorphKeyframes)
            yield return new("morph", k.MorphName, checked((int)k.Frame),
                new() { ["weight"] = [Plan.CanonicalScalar(k.Weight)] });
        foreach (var k in motion.CameraKeyframes)
        {
            var fields = new Dictionary<string, double[]>
            {
                ["distance"] = [Plan.CanonicalScalar(k.Distance)]
            };
            if (extended)
            {
                var c = k.Interpolation;
                fields["lookX"] = [Plan.CanonicalScalar(k.Interest.X)];
                fields["lookY"] = [Plan.CanonicalScalar(k.Interest.Y)];
                fields["lookZ"] = [Plan.CanonicalScalar(k.Interest.Z)];
                fields["rotX"] = [Plan.CanonicalScalar(k.Rotation.X)];
                fields["rotY"] = [Plan.CanonicalScalar(k.Rotation.Y)];
                fields["rotZ"] = [Plan.CanonicalScalar(k.Rotation.Z)];
                fields["fov"] = [k.ViewAngle];
                fields["perspective"] = [k.Perspective ? 1 : 0];
                fields["easeX"] = [c[0], c[2], c[1], c[3]];
                fields["easeY"] = [c[4], c[6], c[5], c[7]];
                fields["easeZ"] = [c[8], c[10], c[9], c[11]];
                fields["easeRotation"] = [c[12], c[14], c[13], c[15]];
                fields["easeDistance"] = [c[16], c[18], c[17], c[19]];
                fields["easeFov"] = [c[20], c[22], c[21], c[23]];
            }
            yield return new("camera", "camera", checked((int)k.Frame), fields);
        }
    }

    static void CheckNames(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in names.Distinct(StringComparer.Ordinal))
            Require(seen.Add(name.Normalize(NormalizationForm.FormKC).TrimEnd()), "ambiguous name aliases");
    }

    static void CheckCamera(Template scene, Scope scope, Pick[] picks)
    {
        Require(scene.Tracks["camera"].Cast<PmmCameraKeyframe>()
            .All(k => k.ParentModelIndex < 0 && k.ParentBoneIndex < 0), "parented camera");
        var frames = picks.Select(p => p.Frame).ToHashSet();
        foreach (int cut in CameraSafety.Cuts(scene, scope))
            Require(frames.Contains(cut) == frames.Contains(cut + 1), $"select both cut states {cut}/{cut + 1}");
    }

    public static void Draft(string project, string source, string request, string output,
        ExternalPmx? selection = null, CliReport? cli = null)
    {
        string[] paths = [project, source, request, output];
        for (int i = 0; i < paths.Length; i++)
        {
            cli?.At("arguments", i + 1);
            Require(AssetPathSafety.TryValidatePath(paths[i], false, out _), "invalid local draft path");
        }
        cli?.At("decode", 2);
        SameFolder(project, source, ".vmd");
        cli?.At("request", 3);
        SameFolder(project, request, ".json");
        cli?.At("save", 4);
        SameFolder(project, output, ".json");
        cli?.At("request", 3, jsonInput: true);
        var r = Load<Request>(request);
        cli?.At("request", 3);
        bool extended = r.Extended == true;
        var (_, scene, scope, revision) = Open(project, selection, cli);
        cli?.At("plan", 3);
        Require(r.Revision == revision, "stale revision");
        Require(scope.AllowsActor(r.Actor) && r.ModelSha256 == scene.ModelHashes[r.Actor], "wrong actor or model");
        Require(r.Start >= scope.Start && r.Start < r.End && r.End <= scope.End, "outside selection");
        if (r.Take is null) throw new InvalidDataException("empty selection");
        Require(r.Take.Length > 0 && r.Take.All(p => p is not null && p.Track is not null && p.Action is not null),
            "empty selection");
        cli?.At("decode", 2);
        var bytes = Exchange.ReadSource(source);
        Require(r.SourceSha256 == Hash(bytes), "changed VMD");
        var motion = Exchange.CheckedMotion(bytes);
        cli?.At("plan", 3);
        var model = scene.Models[r.Actor].Model;
        bool camera = r.Take[0].Track == "camera";
        Require(r.Take.All(p => (p.Track == "camera") == camera), "separate camera and actor drafts");
        Require(motion.ModelName == (camera ? "カメラ・照明" : model.Name), "wrong VMD model header");
        if (camera) CheckCamera(scene, scope, r.Take);
        var records = Records(motion, extended).ToDictionary(s => (s.Kind, s.Name, s.Frame));
        foreach (var group in records.Values.GroupBy(s => s.Kind))
            CheckNames(group.Select(s => s.Name));
        if (!camera)
        {
            CheckNames(model.Bones.Select(b => b.Name));
            CheckNames(model.Morphs.Select(m => m.Name));
        }

        var edits = new List<Edit>();
        var selected = new Dictionary<(Source, string), string>();
        string actorPrefix = $"m{r.Actor}/";
        foreach (var pick in r.Take)
        {
            Require(scope.Tracks.Contains(pick.Track) && pick.Frame >= r.Start && pick.Frame < r.End &&
                (camera || (pick.Track.StartsWith(actorPrefix, StringComparison.Ordinal) && scene.Tracks.ContainsKey(pick.Track))),
                "outside selection " + pick.Track);
            string kind = camera ? "camera" : scene.Tracks[pick.Track][0] is PmmBoneKeyframe ? "bone" : "morph";
            string name = camera ? "camera" : scene.Bound(pick.Track).PmxName;
            if (!records.TryGetValue((kind, name, pick.Frame), out var key))
                throw new InvalidDataException($"missing VMD {kind} {pick.Track}@{pick.Frame}");
            if (!key.Fields.TryGetValue(pick.Action, out var values))
                throw new InvalidDataException("unsupported VMD field " + pick.Action);
            Require(selected.TryAdd((key, pick.Action), pick.Track), "duplicate selection");
            edits.Add(new(pick.Track, pick.Frame, pick.Action, values));
        }

        // Reuse manual patch validation including the full interpolation neighbourhood.
        var result = Plan.Apply(scene, scope with { Start = r.Start, End = r.End }, edits.ToArray());
        var draft = Encode(edits);
        string draftSha256 = Hash(draft);
        if (cli != null)
        {
            cli.At("save", 4);
            Publish(output, draft);
            cli.Success(new
            {
                revision, actor = r.Actor, sourceSha256 = r.SourceSha256, draftSha256,
                start = r.Start, end = r.End, camera, extended,
                editCount = edits.Count, recordCount = records.Count, adoptedFieldCount = selected.Count
            });
            return;
        }
        var report = new
        {
            revision, r.Actor, r.ModelSha256, r.SourceSha256, motion.ModelName, r.Start, r.End,
            draftSha256, changes = result.Changes,
            records = records.Values.Select(s => new
            {
                s.Kind, s.Name, s.Frame,
                adopted = s.Fields.Keys.Where(f => selected.ContainsKey((s, f)))
                    .Select(f => new { action = f, track = selected[(s, f)] }),
                excluded = s.Fields.Keys.Where(f => !selected.ContainsKey((s, f)))
            }),
            unsupported = new
            {
                bone = extended
                    ? new[] { "tail" }
                    : new[] { "y", "z", "rotation", "curveY", "curveZ", "curveRotation", "tail" },
                camera = extended
                    ? Array.Empty<string>()
                    : new[] { "interest", "rotation", "curves", "viewAngle", "perspective" }
            },
            notice = "Detached local values only. Preview the JSON patch against the intended revision before applying."
        };
        var receipt = Encode(report);
        Publish(output, draft);
        Console.OpenStandardOutput().Write(receipt);
    }
}
