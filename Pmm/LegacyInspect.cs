using System.Text;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

static class LegacyInspect
{
    sealed record Track(int Index, string Name);
    sealed record Model(int Position, byte Index, string Record, Track[] Bones, Track[] Morphs, int[] Constraints);
    sealed record Manifest(string Sha256, Model[] Models);
    sealed record Reference(int Position, byte Index, string Record);

    static IEnumerable<string> Names(Track[] tracks)
    {
        for (int i = 0; i < tracks.Length; i++)
        {
            Require(tracks[i].Index == i && !string.IsNullOrWhiteSpace(tracks[i].Name), "invalid ordered tracks");
            yield return tracks[i].Name;
        }
    }

    static object Key(PmmKeyframe k) =>
        new { k.Offset, k.RecordIndex, k.ObjectIndex, k.Frame, k.PreviousIndex, k.NextIndex };

    sealed record ParsedSummary(object Report, int ActorCount, bool WriterAccepted, bool ByteExact,
        int UnknownTailLength, bool UnknownTailPreserved);

    // No raw strings from the file or manifest are displayed, including names in misaligned data.
    static ParsedSummary Summary(PmmDocument doc, byte[] original)
    {
        byte[]? rewritten;
        try { rewritten = PmmWriter.ToBytes(doc); }
        catch (PmmFormatException) { rewritten = null; }
        var tail = doc.UnknownTail.ToArray();
        bool writerAccepted = rewritten != null;
        bool byteExact = rewritten != null && rewritten.AsSpan().SequenceEqual(original);
        bool tailPreserved = rewritten != null && rewritten.AsSpan().EndsWith(tail);
        static object Tracks(IReadOnlyList<PmmString> names) =>
            names.Select((n, index) => new { index, nameSha256 = Hash(Encoding.UTF8.GetBytes(n.Value)) });
        var report = new
        {
            doc.CurrentFrame,
            writerAccepted,
            byteExact,
            unknownTail = new
            {
                length = tail.Length, sha256 = Hash(tail),
                preserved = tailPreserved
            },
            actors = doc.Models.Select((m, position) => new
            {
                position, m.Index, m.Offset, record = ExternalPmx.Record(m.Index, m.Path),
                bones = Tracks(m.BoneNames), morphs = Tracks(m.MorphNames), constraints = m.ConstraintBoneIndices,
                boneKeys = m.InitialBoneKeyframes.Concat(m.BoneKeyframes).Select(k => new
                {
                    key = Key(k), translation = new[] { k.Translation.X, k.Translation.Y, k.Translation.Z }
                }),
                morphKeys = m.InitialMorphKeyframes.Concat(m.MorphKeyframes).Select(k => new { key = Key(k), k.Weight }),
                modelKeys = m.ModelKeyframes.Prepend(m.InitialModelKeyframe)
                    .Select(k => new { key = Key(k), k.Visible, k.ConstraintEnabled })
            }),
            camera = doc.Camera.Keyframes.Prepend(doc.Camera.InitialKeyframe).Select(k => new
            {
                key = Key(k), k.Distance, k.Fov, k.Perspective, lookAt = new[] { k.LookAt.X, k.LookAt.Y, k.LookAt.Z }
            })
        };
        return new(report, doc.Models.Count, writerAccepted, byteExact, tail.Length, tailPreserved);
    }

    public static object Read(string path, int page, string? metadata, CliReport? cli = null)
    {
        cli?.At("arguments", 2);
        Require(page is 932 or 936, "expected 932 or 936");
        cli?.At("open", 1);
        Require(AssetPathSafety.TryValidatePath(path, false, out _) &&
            Path.GetExtension(path).Equals(".pmm", StringComparison.OrdinalIgnoreCase), "invalid local PMM path");
        AssetPathSafety.RejectReparsePoints(Path.GetFullPath(path));
        using var file = Package.Input(path);
        Require(file.Length <= new PmmReadOptions().MaxInputBytes, "PMM exceeds reader limit");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        string sha256 = Hash(bytes);
        int version = bytes.AsSpan().StartsWith("Polygon Movie maker 0001"u8) ? 1 :
            bytes.AsSpan().StartsWith("Polygon Movie maker 0002"u8) ? 2 : 0;
        var encountered = new List<Reference>();
        Reference? missing = null;
        Manifest? manifest = null;
        Model[]? manifestModels = null;
        if (metadata != null)
        {
            cli?.At("metadata", 3);
            Require(version == 1 && AssetPathSafety.TryValidatePath(metadata, false, out _), "expected local v1 metadata");
            Workspace.SameFolder(path, metadata, ".json");
            cli?.At("metadata", 3, jsonInput: true);
            manifest = Workspace.Load<Manifest>(metadata);
            cli?.At("metadata", 3);
            Require(manifest.Sha256 == sha256, "wrong PMM digest");
            manifestModels = manifest.Models ?? throw new InvalidDataException("invalid metadata models");
        }

        PmmV1ModelMetadata? Resolve(PmmV1ModelReference m)
        {
            var identity = new Reference(m.ModelPosition, m.StoredModelIndex, ExternalPmx.Record(m.StoredModelIndex, m.Path));
            encountered.Add(identity);
            if (manifestModels == null || m.ModelPosition >= manifestModels.Length)
            {
                missing = identity;
                return null;
            }
            var row = manifestModels[m.ModelPosition] ?? throw new InvalidDataException("metadata model mismatch");
            Require(row.Position == identity.Position && row.Index == identity.Index && row.Record == identity.Record,
                "metadata model mismatch");
            if (row.Bones is null || row.Morphs is null || row.Constraints is null)
                throw new InvalidDataException("invalid ordered tracks");
            try { return new(Names(row.Bones), Names(row.Morphs), row.Constraints); }
            catch (ArgumentException) { throw new InvalidDataException("invalid track names or constraint indices"); }
        }

        object Result(string status, ParsedSummary? parsed = null, PmmFormatException? failure = null)
        {
            string trackSource = version == 2 && parsed != null ? "embedded" : manifest == null ? "none" : "explicit manifest";
            if (cli != null)
                return new
                {
                    status,
                    headerVersion = version,
                    sha256,
                    codePage = page,
                    trackSource,
                    modelListComplete = parsed != null,
                    encounteredCount = encountered.Count,
                    nextRequired = missing == null ? null : new { position = missing.Position, index = missing.Index, record = missing.Record },
                    actorCount = parsed?.ActorCount,
                    writerAccepted = parsed?.WriterAccepted,
                    byteExact = parsed?.ByteExact,
                    unknownTailLength = parsed?.UnknownTailLength,
                    unknownTailPreserved = parsed?.UnknownTailPreserved,
                    failureOffset = failure?.Offset
                };
            return new
            {
                status, headerVersion = version, sha256, page, readOnly = true,
                trackSource,
                modelListComplete = parsed != null,
                originalModelsVerified = false, referencedAssetsOpened = false,
                encountered, nextRequired = missing,
                requiredFields = missing == null ? Array.Empty<string>() :
                    new[] { "sha256", "models[].position", "index", "record", "bones[index,name]", "morphs[index,name]", "constraints" },
                unknown = new[] { "original model identity", "original track order and names", "opaque tail meaning" },
                parsed = parsed?.Report,
                failure = failure == null ? null : new { failure.Field, failure.Offset }
            };
        }
        if (version == 0) return Result("unrecognized");
        if (bytes.Length <= 30) return Result("header-only");
        PmmDocument doc;
        try
        {
            doc = PmmReader.Read(new MemoryStream(bytes, false), new() { AnsiCodePage = page, V1ModelMetadataResolver = Resolve });
        }
        catch (PmmFormatException e)
        {
            return missing == null ? Result("invalid-layout", failure: e) : Result("needs-metadata");
        }
        Require(manifestModels == null || manifestModels.Length == doc.Models.Count, "extra metadata models");
        return Result("parsed", Summary(doc, bytes));
    }
}
