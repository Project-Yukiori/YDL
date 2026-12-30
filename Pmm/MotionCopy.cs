using System.Text;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

static class MotionCopy
{
    internal const string Native = "Keep the .ydlp, PMM template and dependencies. Use export for a native PMM copy.";
    sealed record Request(string Revision, int? Actor, string[] Tracks);
    internal record Issue(string[] Tracks, string Reason);
    internal sealed class Conflict(Issue[] issues) : Exception("VMD name conflict")
    {
        public Issue[] Issues { get; } = issues;
    }

    // A normalization key detects risky aliases only. Never write it to the file.
    static object[] Names(Template scene, string header, string[] ids)
    {
        var issues = new List<Issue>();
        var rows = new List<object>();
        var aliases = new Dictionary<(string Kind, string Alias), List<string>>();
        void Inspect(string id, string kind, string name, int width, Binding? binding)
        {
            if (string.IsNullOrWhiteSpace(name))
                issues.Add(new([id], "empty VMD name"));
            try
            {
                byte[] bytes = Scene.CheckName(name, width, id);
                rows.Add(new { id, kind, name, cp932 = Convert.ToHexString(bytes), width,
                    trailingSpace = name.TrimEnd() != name, binding });
            }
            catch (InvalidDataException ex) { issues.Add(new([id], ex.Message)); }
            var key = (kind, name.Normalize(NormalizationForm.FormKC).TrimEnd());
            if (!aliases.TryGetValue(key, out var group)) aliases.Add(key, group = []);
            group.Add(id);
        }
        Inspect("header", "model", header, 20, null);
        foreach (var id in ids)
        {
            if (id == "camera") continue;
            var binding = scene.Bound(id);
            string kind = scene.Tracks[id][0] is PmmBoneKeyframe ? "bone" : "morph";
            Inspect(id, kind, binding.PmxName, 15, binding);
        }
        foreach (var group in aliases.Values.Where(g => g.Count > 1))
            issues.Add(new(group.ToArray(), "name collision after width normalization or trimming"));
        if (issues.Count != 0) throw new Conflict(issues.ToArray());
        return rows.ToArray();
    }

    static VmdMotion ActorMotion(Template scene, int actor, string[] tracks)
    {
        var bones = new List<VmdBoneKeyframe>();
        var morphs = new List<VmdMorphKeyframe>();
        foreach (var id in tracks)
        {
            string name = scene.Bound(id).PmxName;
            foreach (var key in scene.Tracks[id])
            {
                uint frame = checked((uint)key.Frame);
                switch (key)
                {
                    case PmmBoneKeyframe b:
                        bones.Add(new() { BoneName = name, Frame = frame, Translation = b.Translation,
                            Rotation = b.Rotation, Interpolation = PmmMotionAdapter.ConvertBoneInterpolation(b.Interpolation) });
                        break;
                    case PmmMorphKeyframe m:
                        morphs.Add(new() { MorphName = name, Frame = frame, Weight = m.Weight });
                        break;
                    default: throw new InvalidDataException("unsupported track " + id);
                }
            }
        }
        return new() { ModelName = scene.Models[actor].Model.Name, BoneKeyframes = bones, MorphKeyframes = morphs };
    }

    static VmdMotion CameraMotion(Template scene)
    {
        foreach (var key in scene.Tracks["camera"].Cast<PmmCameraKeyframe>())
        {
            Require(key.ParentModelIndex < 0, $"camera@{key.Frame} requires a parent. " + Native);
            Require(key.Fov is > 0 and < 180, $"camera@{key.Frame} invalid FOV. " + Native);
        }
        var converted = PmmProjectImport.SceneMotionFromPmm(scene.Doc);
        return new() { ModelName = converted.ModelName, CameraKeyframes = converted.CameraKeyframes };
    }

    internal static void Run(string[] args, ExternalPmx? selection = null, CliReport? cli = null)
    {
        var (_, scene, scope, revision) = Open(args[1], selection, cli);
        cli?.At("request", 2, jsonInput: true);
        var request = Load<Request>(args[2]);
        cli?.At("encode", 2);
        Require(request.Revision == revision, "stale motion revision");
        var ids = request.Tracks;
        if (ids is null) throw new InvalidDataException("expected unique authorized tracks");
        Require(ids.Length > 0 && ids.All(id => id is not null) && ids.Distinct().Count() == ids.Length &&
            ids.All(id => scope.Tracks.Contains(id)), "expected unique authorized tracks");
        bool camera = request.Actor == null;
        Require(camera ? ids is ["camera"] : request.Actor == scope.Actor && !ids.Contains("camera"),
            "select one scoped actor or the independent camera");
        long keyCount = ids.Sum(id => scene.Tracks[id].LongLength);
        Exchange.CheckRecordCount(keyCount);
        var motion = camera ? CameraMotion(scene) : ActorMotion(scene, scope.Actor, ids);
        var names = Names(scene, motion.ModelName, ids);
        var bytes = VmdWriter.ToBytes(motion);
        Exchange.VerifyCopy(bytes);
        string sha256 = Package.Hash(bytes);
        var report = new
        {
            revision, request.Actor, version = "0002", codePage = 932, fps = 30,
            sourcePreferredFps = scene.Doc.Settings.PreferredFps,
            modelSha256 = camera ? null : ModelProfile.ModelHash(scene, scope.Actor),
            tracks = ids.Select(id => new { id, count = scene.Tracks[id].Length,
                first = scene.Tracks[id][0].Frame, last = scene.Tracks[id][^1].Frame }).ToArray(),
            names, sha256, size = bytes.Length,
            locks = scope.Locks.Length, cuts = scope.Cuts, accessories = scene.Doc.Accessories.Count,
            native = Native,
            losses = new[]
            {
                camera ? "Independent camera keys only. Cut pairs stay keyed but cut labels are lost."
                       : "Local bone and morph keys only. No world motion baking, IK switches, visibility, physics or outside parents.",
                "Copies the full selected tracks including keys outside the edit window. No saved pose, other tracks or actors.",
                "CP932 names only. No original name bytes, actor identity, PMX binding, key IDs, locks, edit history or resources.",
                "Float32 keys at original frames without resampling. Integer camera FOV. Control points repacked; player interpolation may differ.",
                "No accessories, lights, shadows, gravity, audio or backgrounds."
            }
        };
        string token = Hash(Encode(report));
        if (args[0] == "vmd-copy")
        {
            cli?.At("approval", 3);
            Require(args[3] == token, "stale motion preview");
            cli?.At("save", 5);
            SameFolder(args[1], args[5], ".vmd");
            Publish(args[5], bytes);
        }
        if (cli == null) Print(new { token, report });
        else cli.Success(new
        {
            revision, token, actor = request.Actor, camera,
            version = "0002", codePage = 932, fps = 30, sha256, size = bytes.Length,
            trackCount = ids.Length, keyCount, locks = scope.Locks.Length,
            accessories = scene.Doc.Accessories.Count
        });
    }
}
