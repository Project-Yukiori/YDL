using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

static class MotionCopy
{
    internal const string Native = "Keep the .ydlp, PMM template and dependencies. Use export for a native PMM copy.";
    sealed record Request(
        string Revision,
        int? Actor,
        string[] Tracks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelHeader = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CodePage = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SkipUnencodableTracks = null);
    sealed record SkippedTrack(string Id, string Kind, string Reason);
    sealed record TrackSummary(string Id, int Count, int First, int Last);
    sealed record CopyReport(
        string Revision,
        int? Actor,
        string Version,
        int CodePage,
        int Fps,
        float SourcePreferredFps,
        string? ModelSha256,
        TrackSummary[] Tracks,
        object[] Names,
        string Sha256,
        int Size,
        int Locks,
        int[]? Cuts,
        int Accessories,
        string Native,
        string[] Losses,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelHeader = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SkippedTrack[]? SkippedTracks = null);
    sealed record CliSummary(
        [property: JsonPropertyName("revision")] string Revision,
        [property: JsonPropertyName("token")] string Token,
        [property: JsonPropertyName("actor")] int? Actor,
        [property: JsonPropertyName("camera")] bool Camera,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("codePage")] int CodePage,
        [property: JsonPropertyName("fps")] int Fps,
        [property: JsonPropertyName("sha256")] string Sha256,
        [property: JsonPropertyName("size")] int Size,
        [property: JsonPropertyName("trackCount")] int TrackCount,
        [property: JsonPropertyName("keyCount")] long KeyCount,
        [property: JsonPropertyName("locks")] int Locks,
        [property: JsonPropertyName("accessories")] int Accessories,
        [property: JsonPropertyName("modelHeaderOverridden")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ModelHeaderOverridden = null,
        [property: JsonPropertyName("skippedTrackCount")][property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SkippedTrackCount = null);
    internal record Issue(string[] Tracks, string Reason);
    internal sealed class Conflict(Issue[] issues) : Exception("VMD name conflict")
    {
        public Issue[] Issues { get; } = issues;
    }

    static bool IsKnownOption(string arg) =>
        arg is "--model-header" or "--codepage" or "--skip-unencodable-tracks" or "--accept-loss";

    static bool TryEncodeName(string name, int width, int codePage, out byte[] bytes, out string skipReason)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(name))
        {
            skipReason = "empty VMD name";
            return false;
        }
        if (name.Contains('\0'))
        {
            skipReason = "embedded NUL";
            return false;
        }
        var encoding = LegacyAnsiEncoding.Create(codePage);
        byte[] encoded;
        try { encoded = encoding.GetBytes(name); }
        catch (EncoderFallbackException)
        {
            skipReason = $"unencodable in CP{codePage}";
            return false;
        }
        if (encoded.Length > width)
        {
            skipReason = $"CP{codePage} {encoded.Length} exceeds {width} bytes";
            return false;
        }
        if (encoding.GetString(encoded) != name)
        {
            skipReason = $"CP{codePage} name collision";
            return false;
        }
        bytes = encoded;
        skipReason = "";
        return true;
    }

    // A normalization key detects risky aliases only. Never write it to the file.
    static (object[] Rows, string[] KeptIds, SkippedTrack[] Skipped) Names(
        Template scene, string header, string[] ids, int codePage, bool skipUnencodableTracks)
    {
        var issues = new List<Issue>();
        var rows = new List<object>();
        var kept = new List<string>();
        var skipped = new List<SkippedTrack>();
        var aliases = new Dictionary<(string Kind, string Alias), List<string>>();

        object Row(string id, string kind, string name, byte[] bytes, int width, Binding? binding)
        {
            string hex = Convert.ToHexString(bytes);
            bool trailingSpace = name.TrimEnd() != name;
            if (codePage == 932)
                return new { id, kind, name, cp932 = hex, width, trailingSpace, binding };
            return new { id, kind, name, cp936 = hex, width, trailingSpace, binding };
        }

        void Inspect(string id, string kind, string name, int width, Binding? binding, bool canSkip)
        {
            if (canSkip)
            {
                if (!TryEncodeName(name, width, codePage, out byte[] bytes, out string skipReason))
                {
                    skipped.Add(new(id, kind, skipReason));
                    return;
                }
                kept.Add(id);
                rows.Add(Row(id, kind, name, bytes, width, binding));
                var skipKey = (kind, name.Normalize(NormalizationForm.FormKC).TrimEnd());
                if (!aliases.TryGetValue(skipKey, out var skipGroup)) aliases.Add(skipKey, skipGroup = []);
                skipGroup.Add(id);
                return;
            }
            if (string.IsNullOrWhiteSpace(name))
                issues.Add(new([id], "empty VMD name"));
            try
            {
                byte[] bytes = Scene.CheckName(name, width, id, codePage);
                rows.Add(Row(id, kind, name, bytes, width, binding));
            }
            catch (InvalidDataException ex) { issues.Add(new([id], ex.Message)); }
            if (id != "header") kept.Add(id);
            var key = (kind, name.Normalize(NormalizationForm.FormKC).TrimEnd());
            if (!aliases.TryGetValue(key, out var group)) aliases.Add(key, group = []);
            group.Add(id);
        }

        Inspect("header", "model", header, 20, null, canSkip: false);
        foreach (var id in ids)
        {
            if (id == "camera")
            {
                kept.Add(id);
                continue;
            }
            var binding = scene.Bound(id);
            string kind = scene.Tracks[id][0] is PmmBoneKeyframe ? "bone" : "morph";
            Inspect(id, kind, binding.PmxName, 15, binding, canSkip: skipUnencodableTracks);
        }
        foreach (var group in aliases.Values.Where(g => g.Count > 1))
            issues.Add(new(group.ToArray(), "name collision after width normalization or trimming"));
        if (issues.Count != 0) throw new Conflict(issues.ToArray());
        return (rows.ToArray(), kept.ToArray(), skipped.ToArray());
    }

    static VmdMotion ActorMotion(Template scene, string header, string[] tracks)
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
        return new() { ModelName = header, BoneKeyframes = bones, MorphKeyframes = morphs };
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
        bool isCopy = args[0] == "vmd-copy";
        string usage = isCopy
            ? "usage: vmd-copy project request.json token --accept-loss new.vmd [--model-header shortName] [--codepage 932|936] [--skip-unencodable-tracks]"
            : "usage: vmd-preview project request.json [--model-header shortName] [--codepage 932|936] [--skip-unencodable-tracks]";

        string? cliModelHeader = null;
        int? cliCodePage = null;
        bool? cliSkip = null;
        bool seenAcceptLoss = false;
        var positional = new List<(string Value, int Index)>();

        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--model-header":
                    cli?.At("arguments", i);
                    Require(cliModelHeader is null, "duplicate --model-header option");
                    Require(i + 1 < args.Length && !IsKnownOption(args[i + 1]), "missing value for --model-header");
                    i++;
                    cli?.At("arguments", i);
                    Require(!string.IsNullOrWhiteSpace(args[i]), "empty --model-header value");
                    cliModelHeader = args[i];
                    break;
                case "--codepage":
                    cli?.At("arguments", i);
                    Require(!cliCodePage.HasValue, "duplicate --codepage option");
                    Require(i + 1 < args.Length && !IsKnownOption(args[i + 1]), "missing value for --codepage");
                    i++;
                    cli?.At("arguments", i);
                    Require(int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedCp)
                        && parsedCp is 932 or 936, "expected --codepage 932 or 936");
                    cliCodePage = parsedCp;
                    break;
                case "--skip-unencodable-tracks":
                    cli?.At("arguments", i);
                    Require(!cliSkip.HasValue, "duplicate --skip-unencodable-tracks option");
                    cliSkip = true;
                    break;
                case "--accept-loss" when isCopy:
                    cli?.At("arguments", i);
                    Require(!seenAcceptLoss, "duplicate --accept-loss option");
                    seenAcceptLoss = true;
                    positional.Add((arg, i));
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                    {
                        cli?.At("arguments", i);
                        throw new InvalidDataException($"unknown option for {args[0]}");
                    }
                    positional.Add((arg, i));
                    break;
            }
        }

        string projectPath;
        int projectIndex;
        string requestPath;
        int requestIndex;
        string? approvalToken = null;
        int tokenIndex = 0;
        string? outputPath = null;
        int outputIndex = 0;

        if (!isCopy)
        {
            if (positional.Count != 2)
            {
                cli?.At("arguments", positional.Count > 2 ? positional[2].Index : args.Length);
                throw new InvalidDataException(usage);
            }
            projectPath = positional[0].Value;
            projectIndex = positional[0].Index;
            requestPath = positional[1].Value;
            requestIndex = positional[1].Index;
        }
        else
        {
            if (positional.Count != 5 || positional[3].Value != "--accept-loss")
            {
                int badArg = positional.Count > 5
                    ? positional[5].Index
                    : positional.Count >= 4 && positional[3].Value != "--accept-loss"
                        ? positional[3].Index
                        : args.Length;
                cli?.At("arguments", badArg);
                throw new InvalidDataException(usage);
            }
            projectPath = positional[0].Value;
            projectIndex = positional[0].Index;
            requestPath = positional[1].Value;
            requestIndex = positional[1].Index;
            approvalToken = positional[2].Value;
            tokenIndex = positional[2].Index;
            outputPath = positional[4].Value;
            outputIndex = positional[4].Index;
        }

        var (_, scene, scope, revision) = Open(projectPath, selection, cli, projectArgIndex: projectIndex);
        cli?.At("request", requestIndex, jsonInput: true);
        var request = Load<Request>(requestPath);
        cli?.At("request", requestIndex);

        if (request.ModelHeader is not null)
            Require(!string.IsNullOrWhiteSpace(request.ModelHeader), "empty modelHeader");
        if (request.CodePage is int reqCp)
            Require(reqCp is 932 or 936, "expected codePage 932 or 936");
        if (cliModelHeader is not null && request.ModelHeader is not null)
            Require(string.Equals(cliModelHeader, request.ModelHeader, StringComparison.Ordinal),
                "conflicting modelHeader between CLI flag and request");
        if (cliCodePage is int cCp && request.CodePage is int rCp)
            Require(cCp == rCp, "conflicting codePage between CLI flag and request");
        if (cliSkip is true && request.SkipUnencodableTracks is false)
            throw new InvalidDataException("conflicting skipUnencodableTracks between CLI flag and request");

        string? modelHeader = cliModelHeader ?? request.ModelHeader;
        int codePage = cliCodePage ?? request.CodePage ?? 932;
        bool skipUnencodableTracks = cliSkip ?? request.SkipUnencodableTracks ?? false;
        bool camera = request.Actor == null;

        if (camera)
        {
            Require(modelHeader is null, "camera VMD header cannot be overridden");
            Require(!skipUnencodableTracks, "camera VMD does not support skipUnencodableTracks");
            Require(codePage == 932, "camera VMD requires codePage 932");
        }

        cli?.At("encode", requestIndex);
        Require(request.Revision == revision, "stale motion revision");
        var ids = request.Tracks;
        if (ids is null) throw new InvalidDataException("expected unique authorized tracks");
        Require(ids.Length > 0 && ids.All(id => id is not null) && ids.Distinct().Count() == ids.Length &&
            ids.All(id => scope.Tracks.Contains(id)), "expected unique authorized tracks");
        Require(camera ? ids is ["camera"] : scope.AllowsActor(request.Actor!.Value) &&
            ids.All(id => id.StartsWith($"m{request.Actor.Value}/", StringComparison.Ordinal) && scene.Tracks.ContainsKey(id)),
            "select one scoped actor or the independent camera");

        VmdMotion motion;
        object[] names;
        string[] keptIds;
        SkippedTrack[] skippedTracks;
        long keyCount;

        if (camera)
        {
            keyCount = ids.Sum(id => scene.Tracks[id].LongLength);
            Exchange.CheckRecordCount(keyCount);
            motion = CameraMotion(scene);
            (names, keptIds, skippedTracks) = Names(scene, motion.ModelName, ids, codePage, skipUnencodableTracks: false);
        }
        else
        {
            int actor = request.Actor!.Value;
            string effectiveHeader = modelHeader ?? scene.Models[actor].Model.Name;
            (names, keptIds, skippedTracks) = Names(scene, effectiveHeader, ids, codePage, skipUnencodableTracks);
            Require(keptIds.Length > 0, "no encodable tracks remain");
            keyCount = keptIds.Sum(id => scene.Tracks[id].LongLength);
            Exchange.CheckRecordCount(keyCount);
            motion = ActorMotion(scene, effectiveHeader, keptIds);
        }

        var bytes = codePage == 932
            ? VmdWriter.ToBytes(motion)
            : VmdWriter.ToBytes(motion, new VmdWriteOptions { AnsiCodePage = codePage });
        if (codePage == 932) Exchange.VerifyCopy(bytes);
        else Exchange.VerifyCopy(bytes, codePage);
        string sha256 = Package.Hash(bytes);

        var losses = new List<string>
        {
            camera ? "Independent camera keys only. Cut pairs stay keyed but cut labels are lost."
                   : "Local bone and morph keys only. No world motion baking, IK switches, visibility, physics or outside parents.",
            "Copies the full selected tracks including keys outside the edit window. No saved pose, other tracks or actors.",
            $"CP{codePage} names only. No original name bytes, actor identity, PMX binding, key IDs, locks, edit history or resources.",
            "Float32 keys at original frames without resampling. Integer camera FOV. Control points repacked; player interpolation may differ.",
            "No accessories, lights, shadows, gravity, audio or backgrounds."
        };
        if (modelHeader is not null)
            losses.Add("Model header overridden for VMD export; original PMX model name is not preserved in the VMD header.");
        foreach (var skipped in skippedTracks)
            losses.Add($"Skipped unencodable {skipped.Kind} track {skipped.Id}: {skipped.Reason}.");

        var report = new CopyReport(
            Revision: revision,
            Actor: request.Actor,
            Version: "0002",
            CodePage: codePage,
            Fps: 30,
            SourcePreferredFps: scene.Doc.Settings.PreferredFps,
            ModelSha256: camera ? null : ModelProfile.ModelHash(scene, request.Actor!.Value),
            Tracks: keptIds.Select(id => new TrackSummary(id, scene.Tracks[id].Length,
                scene.Tracks[id][0].Frame, scene.Tracks[id][^1].Frame)).ToArray(),
            Names: names,
            Sha256: sha256,
            Size: bytes.Length,
            Locks: scope.Locks.Length,
            Cuts: scope.Cuts,
            Accessories: scene.Doc.Accessories.Count,
            Native: Native,
            Losses: losses.ToArray(),
            ModelHeader: modelHeader,
            SkippedTracks: skippedTracks.Length > 0 ? skippedTracks : null);
        string token = Hash(Encode(report));
        if (isCopy)
        {
            cli?.At("approval", tokenIndex);
            Require(approvalToken == token, "stale motion preview");
            cli?.At("save", outputIndex);
            SameFolder(projectPath, outputPath!, ".vmd");
            Publish(outputPath!, bytes);
        }
        if (cli == null) Print(new { token, report });
        else cli.Success(new CliSummary(
            Revision: revision,
            Token: token,
            Actor: request.Actor,
            Camera: camera,
            Version: "0002",
            CodePage: codePage,
            Fps: 30,
            Sha256: sha256,
            Size: bytes.Length,
            TrackCount: keptIds.Length,
            KeyCount: keyCount,
            Locks: scope.Locks.Length,
            Accessories: scene.Doc.Accessories.Count,
            ModelHeaderOverridden: modelHeader is not null ? (bool?)true : null,
            SkippedTrackCount: skippedTracks.Length > 0 ? (int?)skippedTracks.Length : null));
    }
}
