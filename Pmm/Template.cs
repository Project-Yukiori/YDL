using System.Numerics;
using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;

sealed class BindingFailure(string reason, object detail) : Exception(reason)
{
    public object Detail { get; } = detail;
}

sealed class Template
{
    public string FileName { get; }
    public byte[] Bytes { get; }
    public PmmDocument Doc { get; }
    public Dictionary<string, string> Files { get; } = new();
    public Dictionary<int, (PmxModel Model, string Path)> Models { get; } = new();
    public Dictionary<string, PmmKeyframe[]> Tracks { get; } = new();

    public static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
    public static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }

    public static PmmDocument Parse(byte[] data, int page)
    {
        Require(data.AsSpan().StartsWith("Polygon Movie maker 0002"u8), "requires PMM 0002, v1 needs external track metadata");
        var doc = PmmReader.Read(new MemoryStream(data, false), new() { AnsiCodePage = page });
        Require(PmmWriter.ToBytes(doc).AsSpan().SequenceEqual(data), "lossy PMM reader/writer roundtrip");
        return doc;
    }

    static string Local(string directory, string token) => ModelTexturePath.Resolve(directory, token)
        ?? throw new InvalidDataException("asset path outside project");

    readonly ExternalPmx? selection;
    readonly Dictionary<(int Actor, string Token), string> externalTextures = new();
    public Dictionary<int, string> ModelHashes { get; } = new();

    public Template Rebuild(byte[] data) => new(FileName, Doc.AnsiCodePage, data, selection, Files);

    public Template(string path, int page, byte[]? data = null, ExternalPmx? selection = null,
        Dictionary<string, string>? expected = null)
    {
        FileName = Path.GetFullPath(path);
        AssetPathSafety.RejectReparsePoints(FileName);
        Bytes = data ?? File.ReadAllBytes(FileName);
        Doc = Parse(Bytes, page);
        string folder = Path.GetDirectoryName(FileName)!;
        this.selection = selection;
        selection?.Validate(Doc, folder);

        string Digest(string key, Stream stream)
        {
            string hash = Convert.ToHexString(SHA256.HashData(stream));
            Require(!Files.TryGetValue(key, out var prior) || prior == hash, "conflicting dependency");
            Require(expected == null || expected.GetValueOrDefault(key) == hash, "changed dependency");
            Files[key] = hash;
            return hash;
        }

        void TrackFile(string full, string key)
        {
            AssetPathSafety.RejectReparsePoints(full);
            Require(File.Exists(full), "missing dependency " + key);
            using var asset = File.OpenRead(full);
            Digest(key, asset);
        }

        void TrackLocal(string token)
        {
            var full = Local(folder, token);
            TrackFile(full, Path.GetRelativePath(folder, full));
        }

        (PmxModel, string) LoadModel(PmmModel m)
        {
            string key = ExternalPmx.Key(m.Index);
            var chosen = selection?.FileFor(m);
            Require(chosen != null || expected?.ContainsKey(key) != true, "explicit PMX selection required");
            var asset = chosen ?? Local(folder, m.Path.Value);
            AssetPathSafety.RejectReparsePoints(asset);
            Require(File.Exists(asset), "missing dependency " + (chosen == null ? Path.GetFileName(asset) : key));
            // Legacy projects keep relative keys. Project the old names without opening the original paths.
            bool opaque = chosen != null && (expected == null || expected.ContainsKey(key));
            string logical = opaque ? key : Path.GetRelativePath(folder, chosen == null ? asset : Local(folder, m.Path.Value));
            Require(Path.GetExtension(asset).Equals(".pmx", StringComparison.OrdinalIgnoreCase), "requires PMX model");
            using var stream = File.OpenRead(asset);
            ModelHashes.Add(m.Index, Digest(logical, stream));
            stream.Position = 0;
            var model = PmxReader.Read(stream);
            string directory = Path.GetDirectoryName(asset)!;
            int slot = 0;
            foreach (string token in PmxOriginalStyleAdapter.RequestedTextures(model))
            {
                string texture = chosen == null ? Local(directory, token) : ExternalPmx.Texture(directory, token);
                string textureKey = opaque ? $"{key}/{slot++}" : Path.Combine(
                    Path.GetDirectoryName(logical)!, Path.GetRelativePath(directory, texture));
                TrackFile(texture, textureKey);
                if (chosen != null) externalTextures[(m.Index, token)] = Files[textureKey];
            }
            return (model, asset);
        }

        foreach (var m in Doc.Models)
        {
            var (model, asset) = LoadModel(m);
            Bind(m.Index, "b", m.BoneNames, model.Bones.Select(b => b.Name));
            Bind(m.Index, "f", m.MorphNames, model.Morphs.Select(f => f.Name));
            Models.Add(m.Index, (model, asset));
            foreach (var group in PmmMotionAdapter.ResolveTracks(m.InitialBoneKeyframes, m.BoneKeyframes, m.BoneNames.Count, "bone").GroupBy(x => x.Track))
                Add($"m{m.Index}/b{group.Key}", group.Select(x => x.Key));
            foreach (var group in PmmMotionAdapter.ResolveTracks(m.InitialMorphKeyframes, m.MorphKeyframes, m.MorphNames.Count, "morph").GroupBy(x => x.Track))
                Add($"m{m.Index}/f{group.Key}", group.Select(x => x.Key));
        }
        Add("camera", Doc.Camera.Keyframes.Prepend(Doc.Camera.InitialKeyframe));
        foreach (var accessory in Doc.Accessories) TrackLocal(accessory.Path.Value);
        foreach (var media in new[] { Doc.Settings.AudioPath, Doc.Settings.VideoPath, Doc.Settings.ImagePath })
            if (media.Value.Length != 0) TrackLocal(media.Value);
        if (expected != null)
            Require(Files.Count == expected.Count, "changed dependency");
    }

    public record Binding(string Id, string Name, int PmxIndex, string PmxName);
    readonly Dictionary<string, Binding> bindings = new();
    public Binding Bound(string track) => bindings[track];

    // Use the same raw-byte interpretations as playback, retaining every PMX index for review.
    void Bind(int actor, string kind, IReadOnlyList<PmmString> names, IEnumerable<string> targets)
    {
        var byName = targets.Select((name, index) => new { name, index })
            .ToLookup(item => item.name, StringComparer.Ordinal);
        var claimed = new Dictionary<int, string>();
        for (int i = 0; i < names.Count; i++)
        {
            var raw = names[i];
            var id = $"m{actor}/{kind}{i}";
            var meanings = PmmNameResolver.DecodeCandidates(raw);
            var matches = meanings.Select(c => c.Value).Distinct(StringComparer.Ordinal)
                .SelectMany(name => byName[name]).OrderBy(m => m.index).ToArray();
            string? previous = null;
            if (matches.Length == 1) claimed.TryGetValue(matches[0].index, out previous);
            if (matches.Length != 1 || previous != null)
            {
                var detail = new
                {
                    actor, id, name = raw.Value, rawHex = Convert.ToHexString(raw.RawBytes.ToArray()),
                    readings = meanings.Select(c => new { page = c.AnsiCodePage, name = c.Value }),
                    candidates = matches, previous
                };
                throw new BindingFailure(matches.Length == 0 ? "unmatched PMX track" : "ambiguous PMX binding", detail);
            }
            var match = matches[0];
            claimed.Add(match.index, id);
            bindings.Add(id, new(id, raw.Value, match.index, match.name));
        }
    }

    void Add(string id, IEnumerable<PmmKeyframe> keys)
    {
        var ordered = keys.OrderBy(k => k.Frame).ToArray();
        Require(ordered.Select(k => k.Frame).Distinct().Count() == ordered.Length, "duplicate frame " + id);
        Tracks.Add(id, ordered);
    }

    public object Inspect() => new
    {
        Doc.Version,
        externalNotice = selection == null ? null : ExternalPmx.Notice,
        Doc.AnsiCodePage,
        sha256 = Hash(Bytes),
        dependencies = Files,
        actors = Doc.Models.Select(m => new
        {
            m.Index,
            name = m.Name.Value,
            bones = m.BoneNames.Select((n, i) => bindings[$"m{m.Index}/b{i}"]),
            morphs = m.MorphNames.Select((n, i) => bindings[$"m{m.Index}/f{i}"]),
            ikKeys = m.ModelKeyframes.Count + 1,
            physicsOff = m.BoneKeyframes.Count(k => k.PhysicsDisabled)
        }),
        cameraKeys = Tracks["camera"].Select(k => k.Frame),
        accessories = Doc.Accessories.Count,
        Doc.Settings.PhysicsSimulationMode,
        unknownTail = Doc.UnknownTail.Count,
        timeline = Tracks.Select(pair => new { track = pair.Key, keys = pair.Value.Select(k => new { k.Frame, k.ObjectIndex }) }),
        visibleAccessory = Doc.Accessories.Any(a => a.Visible || a.InitialKeyframe.Visible || a.Keyframes.Any(k => k.Visible)),
        audio = Doc.Settings.AudioEnabled,
        background = Doc.Settings.ImageEnabled,
        video = Doc.Settings.VideoEnabledRaw,
        savedFrame = Doc.CurrentFrame,
        timing = Clock.Inventory(this),
        Doc.Diagnostics,
        limits = new[]{"Ordinary edits require interior keys. Use splice for insertion, deletion or resampling of scoped bone and morph records.",
            "Retain the PMM template, all resources and this sidecar together.",
            "No editing or rendering accessory geometry, media, effects or physical simulation.",
            "Saved poses, IK flags, physics flags, light, gravity, shadow and unknown data preserved without editing."}
    };

    public PmmProjectPlayback Playback(PmmDocument doc, bool bonesOnly = false)
    {
        Require(bonesOnly || !doc.Settings.ImageEnabled && doc.Settings.VideoEnabledRaw == 0, "background media not rendered");
        Require(doc.Settings.PhysicsSimulationMode == 0, "preview does not simulate physics");
        Require(bonesOnly || !doc.Accessories.Any(a => a.Visible || a.InitialKeyframe.Visible || a.Keyframes.Any(k => k.Visible)), "visible accessory not rendered");
        var entries = new List<PreparedPmmModel>();
        var rest = new Dictionary<int, OriginalFrameScene>();
        foreach (var m in doc.Models)
        {
            var (model, path) = Models[m.Index];
            entries.Add(new(m, path, model, PmmMotionAdapter.Convert(m, model), PmmMotionAdapter.ConvertSavedPose(m, model)));
            string directory = Path.GetDirectoryName(path)!;
            var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model, token =>
            {
                if (selection?.FileFor(m) == null) return Raster.Texture(directory, token);
                if (!externalTextures.TryGetValue((m.Index, token), out var digest))
                    throw new InvalidDataException("untracked external texture");
                return Raster.Texture(directory, token, digest);
            });
            var options = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, new(0, 15, -24), 35, 1);
            rest.Add(m.Index, new(surface, outline, options, materials: PmxOriginalFrameAdapter.FromMaterials(model)));
        }
        var plan = new PmmProjectImportPlan(doc, FileName, entries, [], []);
        return new(plan, rest, (_, _) => throw new NotSupportedException("physics"));
    }
}
