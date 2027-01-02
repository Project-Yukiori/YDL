using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;

sealed record LocalAxisBasis(float[] X, float[] Y, float[] Z);

sealed class BindingFailure(string reason, object detail) : Exception(reason)
{
    public object Detail { get; } = detail;
}

sealed class Template
{
    public const string MissingDependencySentinel = "MISSING";
    public string FileName { get; }
    public byte[] Bytes { get; }
    public PmmDocument Doc { get; }
    public bool AllowMissingDependencies { get; }
    public int MissingTextureCount { get; private set; }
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
    readonly HashSet<(int Actor, string Token)> missingTextures = new();
    public Dictionary<int, string> ModelHashes { get; } = new();

    public Template Rebuild(byte[] data) => new(FileName, Doc.AnsiCodePage, data, selection, Files, AllowMissingDependencies);

    readonly PmmText? inputText;
    public PmmText TextEvidence => inputText ?? (PmmText.Analyze(Doc, Doc.AnsiCodePage) with { CodePage = Doc.AnsiCodePage });

    public Template(string path, int? page, byte[]? data = null, ExternalPmx? selection = null,
        Dictionary<string, string>? expected = null, bool allowMissingDependencies = false)
    {
        FileName = Path.GetFullPath(path);
        AssetPathSafety.RejectReparsePoints(FileName);
        Bytes = data ?? File.ReadAllBytes(FileName);
        if (data == null && expected == null)
            (Doc, inputText) = PmmText.Read(Bytes, page);
        else
            Doc = Parse(Bytes, page ?? throw new InvalidDataException("expected saved code page"));
        AllowMissingDependencies = allowMissingDependencies;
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
                string texture = ExternalPmx.ValidateModelTexture(directory, token, external: chosen != null);
                string textureKey = opaque ? $"{key}/{slot++}" : Path.Combine(
                    Path.GetDirectoryName(logical)!, Path.GetRelativePath(directory, texture));
                AssetPathSafety.RejectReparsePoints(texture);
                if (File.Exists(texture))
                {
                    TrackFile(texture, textureKey);
                    if (chosen != null) externalTextures[(m.Index, token)] = Files[textureKey];
                }
                else if (allowMissingDependencies && !Directory.Exists(texture))
                {
                    bool existed = Files.TryGetValue(textureKey, out var prior);
                    Require(!existed || prior == MissingDependencySentinel, "conflicting dependency");
                    Require(expected == null || expected.GetValueOrDefault(textureKey) == MissingDependencySentinel, "changed dependency");
                    Files[textureKey] = MissingDependencySentinel;
                    if (!existed) MissingTextureCount++;
                    missingTextures.Add((m.Index, token));
                }
                else
                {
                    throw new InvalidDataException("missing dependency " + textureKey);
                }
            }
            return (model, asset);
        }

        foreach (var m in Doc.Models)
        {
            var (model, asset) = LoadModel(m);
            Bind(m.Index, "b", m.BoneNames, model.Bones.Select(b => b.Name), model.Bones);
            Models.Add(m.Index, (model, asset));
            AddModelTracks(Tracks, m);
            BindMorphs(m, model.Morphs.Select(f => f.Name));
        }
        AddCameraTrack(Tracks, Doc);
        foreach (var accessory in Doc.Accessories) TrackLocal(accessory.Path.Value);
        foreach (var media in new[] { Doc.Settings.AudioPath, Doc.Settings.VideoPath, Doc.Settings.ImagePath })
            if (media.Value.Length != 0) TrackLocal(media.Value);
        if (expected != null)
            Require(Files.Count == expected.Count, "changed dependency");
    }

    public sealed record Binding(string Id, string Name, int PmxIndex, string PmxName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalAxisBasis? LocalAxis = null);
    readonly Dictionary<string, Binding> bindings = new();
    readonly Dictionary<string, (int Actor, BindingAudit.Row Row)> ambiguousBindings = new();
    public IReadOnlyDictionary<string, (int Actor, BindingAudit.Row Row)> AmbiguousBindings => ambiguousBindings;

    public bool TryBound(string track, [NotNullWhen(true)] out Binding? binding) => bindings.TryGetValue(track, out binding);
    public bool IsAmbiguousMorph(string track) => ambiguousBindings.ContainsKey(track);

    public Binding Bound(string track)
    {
        if (bindings.TryGetValue(track, out var binding)) return binding;
        if (ambiguousBindings.TryGetValue(track, out var ambiguous))
            throw new BindingFailure("ambiguous PMX binding", ambiguous.Row.Failure(ambiguous.Actor));
        return bindings[track];
    }

    internal object InspectMorphRow(int actor, int slot)
    {
        string id = $"m{actor}/f{slot}";
        if (bindings.TryGetValue(id, out var binding)) return binding;
        if (ambiguousBindings.TryGetValue(id, out var ambiguous))
        {
            var row = ambiguous.Row;
            return new
            {
                id,
                name = row.DisplayName,
                ambiguous = true,
                candidates = row.Candidates.Select(c => new { name = c.Name, index = c.Index }).ToArray()
            };
        }
        return bindings[id];
    }

    internal static LocalAxisBasis? LocalAxisOf(PmxBone bone) =>
        bone.Flags.HasFlag(PmxBoneFlags.LocalAxis) && Hinge.TryLocalBasis(bone, out var x, out var y, out var z)
            ? new LocalAxisBasis(ModelProfile.V(x), ModelProfile.V(y), ModelProfile.V(z))
            : null;

    // Use the same raw-byte interpretations as playback, retaining every PMX index for review.
    void Bind(int actor, string kind, IReadOnlyList<PmmString> names, IEnumerable<string> targets,
        IReadOnlyList<PmxBone>? bones = null)
    {
        foreach (var row in BindingAudit.Match(actor, kind, names, targets, bones))
        {
            if (row.Binding == null)
                throw new BindingFailure(row.Candidates.Length == 0 ? "unmatched PMX track" : "ambiguous PMX binding",
                    row.Failure(actor));
            bindings.Add(row.Id, row.Binding);
        }
    }

    bool IsMorphTrackUnused(PmmModel m, int slot, string id) =>
        Tracks.TryGetValue(id, out var keys)
        && keys.All(k => k is PmmMorphKeyframe mk && mk.Weight == 0f)
        && (slot >= m.MorphStates.Count || m.MorphStates[slot].Weight == 0f);

    void BindMorphs(PmmModel m, IEnumerable<string> targets)
    {
        int actor = m.Index;
        var uniqueRows = new Dictionary<string, (int Slot, BindingAudit.Row Row)>();
        int slot = 0;
        foreach (var row in BindingAudit.Match(actor, "f", m.MorphNames, targets))
        {
            if (row.Binding != null)
            {
                bindings.Add(row.Id, row.Binding);
                uniqueRows.Add(row.Id, (slot, row));
                slot++;
                continue;
            }
            if (row.Candidates.Length == 0)
                throw new BindingFailure("unmatched PMX track", row.Failure(actor));
            if (row.IsAmbiguousEncoding || !row.IsDuplicateOnly || !IsMorphTrackUnused(m, slot, row.Id))
                throw new BindingFailure("ambiguous PMX binding", row.Failure(actor));
            if (row.Previous != null && uniqueRows.TryGetValue(row.Previous, out var prev))
            {
                if (!IsMorphTrackUnused(m, prev.Slot, row.Previous))
                    throw new BindingFailure("ambiguous PMX binding", row.Failure(actor));
                bindings.Remove(row.Previous);
                ambiguousBindings.TryAdd(row.Previous, (actor, prev.Row));
            }
            ambiguousBindings.Add(row.Id, (actor, row));
            slot++;
        }
    }

    internal static void AddCameraTrack(Dictionary<string, PmmKeyframe[]> tracks, PmmDocument doc) =>
        Add(tracks, "camera", doc.Camera.Keyframes.Prepend(doc.Camera.InitialKeyframe));

    internal static void AddModelTracks(Dictionary<string, PmmKeyframe[]> tracks, PmmModel m)
    {
        foreach (var group in PmmMotionAdapter.ResolveTracks(m.InitialBoneKeyframes, m.BoneKeyframes, m.BoneNames.Count, "bone").GroupBy(x => x.Track))
            Add(tracks, $"m{m.Index}/b{group.Key}", group.Select(x => x.Key));
        foreach (var group in PmmMotionAdapter.ResolveTracks(m.InitialMorphKeyframes, m.MorphKeyframes, m.MorphNames.Count, "morph").GroupBy(x => x.Track))
            Add(tracks, $"m{m.Index}/f{group.Key}", group.Select(x => x.Key));
    }

    static void Add(Dictionary<string, PmmKeyframe[]> tracks, string id, IEnumerable<PmmKeyframe> keys)
    {
        var ordered = keys.OrderBy(k => k.Frame).ToArray();
        Require(ordered.Select(k => k.Frame).Distinct().Count() == ordered.Length, "duplicate frame " + id);
        tracks.Add(id, ordered);
    }

    sealed record InspectionReport(
        int Version,
        string? ExternalNotice,
        int AnsiCodePage,
        PmmText Encoding,
        string Sha256,
        Dictionary<string, string> Dependencies,
        IEnumerable<object> Actors,
        IEnumerable<int> CameraKeys,
        int Accessories,
        byte PhysicsSimulationMode,
        int UnknownTail,
        IEnumerable<object> Timeline,
        bool VisibleAccessory,
        bool Audio,
        bool Background,
        int Video,
        int SavedFrame,
        object Timing,
        IReadOnlyList<string> Diagnostics,
        string[] Limits,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MissingDependencies = null);

    public object Inspect() => new InspectionReport(
        Doc.Version,
        selection == null ? null : ExternalPmx.Notice,
        Doc.AnsiCodePage,
        TextEvidence,
        Hash(Bytes),
        Files,
        Doc.Models.Select(m => (object)new
        {
            m.Index,
            name = PmmText.Display(m.Name),
            bones = m.BoneNames.Select((n, i) => bindings[$"m{m.Index}/b{i}"]),
            morphs = m.MorphNames.Select((n, i) => InspectMorphRow(m.Index, i)),
            ikKeys = m.ModelKeyframes.Count + 1,
            physicsOff = m.BoneKeyframes.Count(k => k.PhysicsDisabled)
        }),
        Tracks["camera"].Select(k => k.Frame),
        Doc.Accessories.Count,
        Doc.Settings.PhysicsSimulationMode,
        Doc.UnknownTail.Count,
        Tracks.Select(pair => (object)new { track = pair.Key, keys = pair.Value.Select(k => new { k.Frame, k.ObjectIndex }) }),
        Doc.Accessories.Any(a => a.Visible || a.InitialKeyframe.Visible || a.Keyframes.Any(k => k.Visible)),
        Doc.Settings.AudioEnabled,
        Doc.Settings.ImageEnabled,
        Doc.Settings.VideoEnabledRaw,
        Doc.CurrentFrame,
        Clock.Inventory(this),
        Doc.Diagnostics,
        [
            "Ordinary edits require interior keys. Use splice for insertion, deletion or resampling of scoped bone and morph records.",
            "Retain the PMM template, all resources and this sidecar together.",
            "No editing or rendering accessory geometry, media, effects or physical simulation.",
            "Saved poses, IK flags, physics flags, light, gravity, shadow and unknown data preserved without editing."
        ],
        MissingTextureCount > 0 ? MissingTextureCount : (int?)null);

    internal PmmDocument SanitizeAmbiguousMorphsForPlayback(PmmDocument doc)
    {
        if (ambiguousBindings.Count == 0) return doc;
        PmmModel[]? models = null;
        for (int mi = 0; mi < doc.Models.Count; mi++)
        {
            var m = doc.Models[mi];
            PmmString[]? morphNames = null;
            for (int slot = 0; slot < m.MorphNames.Count; slot++)
            {
                if (!ambiguousBindings.ContainsKey($"m{m.Index}/f{slot}")) continue;
                morphNames ??= m.MorphNames.ToArray();
                morphNames[slot] = new PmmString(0, "", []);
            }
            if (morphNames == null) continue;
            models ??= doc.Models.ToArray();
            models[mi] = new PmmModel
            {
                Offset = m.Offset,
                Index = m.Index,
                Name = m.Name,
                EnglishName = m.EnglishName,
                Path = m.Path,
                FixedTrackCount = m.FixedTrackCount,
                BoneNames = m.BoneNames,
                MorphNames = morphNames,
                ConstraintBoneIndices = m.ConstraintBoneIndices,
                OutsideParentSubjectBoneIndices = m.OutsideParentSubjectBoneIndices,
                DrawOrderIndex = m.DrawOrderIndex,
                Visible = m.Visible,
                SelectedBoneIndex = m.SelectedBoneIndex,
                SelectedMorphIndices = m.SelectedMorphIndices,
                ExpansionStates = m.ExpansionStates,
                VerticalScroll = m.VerticalScroll,
                LastFrame = m.LastFrame,
                InitialBoneKeyframes = m.InitialBoneKeyframes,
                BoneKeyframes = m.BoneKeyframes,
                InitialMorphKeyframes = m.InitialMorphKeyframes,
                MorphKeyframes = m.MorphKeyframes,
                InitialModelKeyframe = m.InitialModelKeyframe,
                ModelKeyframes = m.ModelKeyframes,
                BoneStates = m.BoneStates,
                MorphStates = m.MorphStates,
                ConstraintStates = m.ConstraintStates,
                OutsideParentStates = m.OutsideParentStates,
                BlendEnabled = m.BlendEnabled,
                EdgeWidth = m.EdgeWidth,
                SelfShadowEnabled = m.SelfShadowEnabled,
                TransformOrderIndex = m.TransformOrderIndex
            };
        }
        if (models == null) return doc;
        return new PmmDocument
        {
            Version = doc.Version,
            AnsiCodePage = doc.AnsiCodePage,
            HeaderBytes = doc.HeaderBytes,
            OutputWidth = doc.OutputWidth,
            OutputHeight = doc.OutputHeight,
            TimelineWidth = doc.TimelineWidth,
            CameraFov = doc.CameraFov,
            PanelStates = doc.PanelStates,
            SelectedModelIndex = doc.SelectedModelIndex,
            Models = models,
            V1ModelNames = doc.V1ModelNames,
            Camera = doc.Camera,
            Light = doc.Light,
            SelectedAccessoryIndex = doc.SelectedAccessoryIndex,
            AccessoryHorizontalScroll = doc.AccessoryHorizontalScroll,
            AccessoryNames = doc.AccessoryNames,
            Accessories = doc.Accessories,
            CurrentFrame = doc.CurrentFrame,
            Settings = doc.Settings,
            Gravity = doc.Gravity,
            SelfShadow = doc.SelfShadow,
            ParsedLength = doc.ParsedLength,
            BytesConsumed = doc.BytesConsumed,
            UnknownTail = doc.UnknownTail,
            Diagnostics = doc.Diagnostics
        };
    }

    (PmmProjectImportPlan Plan, Dictionary<int, OriginalFrameScene> RestScenes) PreparePlayback(PmmDocument doc)
    {
        var playbackDoc = SanitizeAmbiguousMorphsForPlayback(doc);
        var entries = new List<PreparedPmmModel>();
        var rest = new Dictionary<int, OriginalFrameScene>();
        foreach (var m in playbackDoc.Models)
        {
            var (model, path) = Models[m.Index];
            entries.Add(new(m, path, model, PmmMotionAdapter.Convert(m, model), PmmMotionAdapter.ConvertSavedPose(m, model)));
            string directory = Path.GetDirectoryName(path)!;
            var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model, token =>
            {
                if (missingTextures.Contains((m.Index, token)))
                {
                    string resolved = ExternalPmx.ValidateModelTexture(directory, token, external: selection?.FileFor(m) != null);
                    AssetPathSafety.RejectReparsePoints(resolved);
                    Require(!File.Exists(resolved), "changed dependency");
                    return null;
                }
                if (selection?.FileFor(m) == null) return Raster.Texture(directory, token);
                if (!externalTextures.TryGetValue((m.Index, token), out var digest))
                    throw new InvalidDataException("untracked external texture");
                return Raster.Texture(directory, token, digest);
            });
            var options = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, new(0, 15, -24), 35, 1);
            rest.Add(m.Index, new(surface, outline, options, materials: PmxOriginalFrameAdapter.FromMaterials(model)));
        }
        var plan = new PmmProjectImportPlan(doc, FileName, entries, [], []);
        return (plan, rest);
    }

    public PmmProjectPlayback Playback(PmmDocument doc, bool bonesOnly = false)
    {
        Require(bonesOnly || !doc.Settings.ImageEnabled && doc.Settings.VideoEnabledRaw == 0, "background media not rendered");
        Require(doc.Settings.PhysicsSimulationMode == 0, "preview does not simulate physics");
        Require(bonesOnly || !doc.Accessories.Any(a => a.Visible || a.InitialKeyframe.Visible || a.Keyframes.Any(k => k.Visible)), "visible accessory not rendered");
        var (plan, rest) = PreparePlayback(doc);
        return new(plan, rest, (_, _) => throw new NotSupportedException("physics"));
    }

    internal PmmProjectPlayback PlaybackWithPhysics(
        PmmDocument doc,
        Func<Vector3, float?, ICharacterPhysicsBackend> physicsFactory,
        bool sharedPhysicsWorld = false)
    {
        ArgumentNullException.ThrowIfNull(physicsFactory);
        var (plan, rest) = PreparePlayback(doc);
        return new PmmProjectPlayback(plan, rest, physicsFactory, sharedPhysicsWorld);
    }
}
