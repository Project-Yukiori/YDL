using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

sealed record PmxMapEntry(int Actor, string Record, string File);
sealed record PmxMapManifest(PmxMapEntry[] Actors);

// Constructed only by the CLI. Neither a PMM path nor a saved digest is read authority.
sealed class ExternalPmx
{
    readonly CliReport? report;
    private ExternalPmx(CliReport? report) => this.report = report;

    readonly Dictionary<byte, (string Record, string File, int ActorWord, int RecordWord, int FileWord)> selected = new();
    public const string Notice = "External PMX selection is valid for this command only. The native PMM keeps " +
        "its original references. Check them before opening separately and reselect the models if needed.";

    public static ExternalPmx? Read(ref string[] args, CliReport? cli = null)
    {
        if (args is not ["--pmx" or "--pmx-map", ..]) return null;
        var result = new ExternalPmx(cli);
        int offset = 0;
        while (args is ["--pmx" or "--pmx-map", ..])
        {
            if (args[0] == "--pmx")
            {
                cli?.At("binding", 0);
                Require(args.Length >= 4, "expected --pmx actor record absolute-file.pmx");
                cli?.At("binding", 3);
                var path = args[3];
                Require(AssetPathSafety.TryValidatePath(path, false, out _) && Path.IsPathFullyQualified(path) &&
                    Path.GetExtension(path).Equals(".pmx", StringComparison.OrdinalIgnoreCase), "invalid external PMX path");
                cli?.At("binding", 1);
                Require(byte.TryParse(args[1], out var actor) &&
                    result.selected.TryAdd(actor, (args[2], Path.GetFullPath(path), offset + 1, offset + 2, offset + 3)),
                    "invalid or duplicate external PMX actor");
                args = args[4..];
                offset += 4;
                cli?.Bound(4);
            }
            else
            {
                cli?.At("binding", 0);
                Require(args.Length >= 2, "expected --pmx-map manifest.json");
                cli?.At("binding", 1);
                var mapPath = args[1];
                Require(AssetPathSafety.TryValidatePath(mapPath, false, out _) &&
                    Path.GetExtension(mapPath).Equals(".json", StringComparison.OrdinalIgnoreCase), "invalid external PMX map path");
                var fullMap = Path.GetFullPath(mapPath);
                AssetPathSafety.RejectReparsePoints(fullMap);
                Require(new FileInfo(fullMap).Length <= Package.MetadataLimit, "external PMX map exceeds 4 MiB");
                cli?.At("binding", 1, jsonInput: true);
                var manifest = Workspace.Load<PmxMapManifest>(fullMap, "empty external PMX map");
                cli?.At("binding", 1);
                if (manifest is not { Actors: { Length: > 0 } actors })
                    throw new InvalidDataException("empty external PMX map");
                foreach (var entry in actors)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Record))
                        throw new InvalidDataException("invalid external PMX record");
                    if (string.IsNullOrWhiteSpace(entry.File) ||
                        !AssetPathSafety.TryValidatePath(entry.File, false, out _) ||
                        !Path.IsPathFullyQualified(entry.File) ||
                        !Path.GetExtension(entry.File).Equals(".pmx", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("invalid external PMX path");
                    Require(entry.Actor is >= 0 and <= 255 &&
                        result.selected.TryAdd((byte)entry.Actor, (entry.Record, Path.GetFullPath(entry.File), offset + 1, offset + 1, offset + 1)),
                        "invalid or duplicate external PMX actor");
                }
                args = args[2..];
                offset += 2;
                cli?.Bound(2);
            }
        }
        cli?.At("arguments");
        Require(args is ["video-presets", ..] or ["keys" or "assets" or "bindings" or "inspect" or "import" or "info" or "seam" or "diagnose" or "observe" or "blend" or "advise" or
            "retime-preview" or "retime-expression" or "retime-compare" or "retime-apply" or "splice-preview" or "splice-apply" or
            "pipeline-preview" or "pipeline-apply" or "preview" or "impact" or "compare" or "apply" or "undo" or "export" or
            "pma-classify" or "export-pma" or "render-frames" or "render-video" or "render-morph-sheet" or
            "camera" or "solve-preview" or "solve-apply" or "layers-preview" or "layers-apply" or
            "snapshot" or "continuity" or "shot-preview" or "shot-apply" or
            "vmd-draft" or "vmd-preview" or "vmd-copy" or "detach-preview" or "detach-apply" or "grip-preview" or "grip-apply" or
            "handoff-preview" or "handoff-apply" or "clip-extract" or "clip-preview" or "clip-apply" or
            "feedback" or "mcp", _, ..], "external PMX not supported by this command");
        if (args is ["advise", _, _, var proposal]) Workspace.SameFolder(args[1], proposal, ".json");
        if (args is ["compare" or "retime-compare", _, _, _, var output, _])
            Require(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(output))) == Path.GetDirectoryName(Path.GetFullPath(args[1])),
                "save review in template directory");
        if (args is ["clip-extract", var clipProject, _, var clipOut]) Workspace.SameFolder(clipProject, clipOut, ".ydlm");
        if (args is ["feedback", "preview", var fbBook, _, _, "--frames", var fbFrames])
            Require(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fbFrames))) == Path.GetDirectoryName(Path.GetFullPath(fbBook)),
                "save review in template directory");
        return result;
    }

    internal static string Record(byte index, PmmString path) => Hash([index, .. path.RawBytes]);
    internal static string Record(PmmModel m) => Record(m.Index, m.Path);
    public string? FileFor(PmmModel m) => selected.TryGetValue(m.Index, out var choice) ? choice.File : null;
    public static string Key(int actor) => $":pmx/{actor}";

    public void Validate(PmmDocument doc, string project)
    {
        foreach (var (index, choice) in selected)
        {
            var model = doc.Models.SingleOrDefault(m => m.Index == index);
            if (model == null || Record(model) != choice.Record)
            {
                report?.BindingFailure(model == null ? choice.ActorWord : choice.RecordWord);
                throw new InvalidDataException("unknown actor or stale PMM record");
            }
            string library = Path.GetDirectoryName(choice.File)!;
            if (AssetPathSafety.IsPathWithinDirectory(project, library))
            {
                report?.BindingFailure(choice.FileWord);
                throw new InvalidDataException("keep the project outside the model directory");
            }
        }
    }

    internal static bool IsAllowedTextureExtension(string token) =>
        Path.GetExtension(token).ToLowerInvariant() is ".png" or ".bmp" or ".jpg" or ".jpeg" or ".tga" or
            ".gif" or ".tif" or ".tiff" or ".sph" or ".spa" or ".dds";

    static bool HasUnsafeTextureSegment(string token)
    {
        if (string.IsNullOrEmpty(token)) return true;
        if (token[0] is '/' or '\\' || token[^1] is '/' or '\\') return true;
        int segStart = 0;
        for (int i = 0; i <= token.Length; i++)
        {
            if (i < token.Length && token[i] is not ('/' or '\\')) continue;
            ReadOnlySpan<char> segment = token.AsSpan(segStart, i - segStart);
            segStart = i + 1;
            if (segment.IsEmpty) continue;
            if (segment.SequenceEqual(".") && i < token.Length) continue;
            if (segment.SequenceEqual("..")) return true;
            if (segment[^1] is '.' or ' ') return true;
        }
        return false;
    }

    internal static bool IsExtensionlessMissingLeftover(string directory, string token)
    {
        if (HasUnsafeTextureSegment(token)) return false;
        if (!AssetPathSafety.TryValidatePath(token, false, out _)) return false;
        if (!string.IsNullOrEmpty(Path.GetExtension(token))) return false;
        string? resolved = ModelTexturePath.Resolve(directory, token);
        if (resolved == null || Path.EndsInDirectorySeparator(resolved)) return false;
        string fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string trimmedResolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
        if (AssetPathSafety.PathComparer.Equals(trimmedResolved, fullDir)) return false;
        if (AssetPathSafety.CheckReparsePoints(resolved).Status != ReparsePointCheckStatus.Safe) return false;
        return !File.Exists(resolved) && !Directory.Exists(resolved);
    }

    public static string ValidateModelTexture(string directory, string token, bool external)
    {
        string error = external ? "unsafe external texture" : "unsafe texture path";
        Require(!HasUnsafeTextureSegment(token) && AssetPathSafety.TryValidatePath(token, false, out _), error);
        string resolved = ModelTexturePath.Resolve(directory, token)
            ?? throw new InvalidDataException(error);
        Require(!Directory.Exists(resolved), error);
        if (IsAllowedTextureExtension(token)) return resolved;
        if (IsExtensionlessMissingLeftover(directory, token)) return resolved;
        throw new InvalidDataException(error);
    }

    public static string Texture(string directory, string token) => ValidateModelTexture(directory, token, external: true);

    static string Status(string? path)
    {
        if (path == null) return "outside project";
        if (AssetPathSafety.CheckReparsePoints(path).Status != ReparsePointCheckStatus.Safe) return "unsafe or inaccessible";
        return File.Exists(path) ? "present" : "missing";
    }

    internal static (string Status, string? Hash, PmxModel? Model) ReadCandidate(string? file)
    {
        string status = Status(file);
        if (file == null || status != "present") return (status, null, null);
        if (!Path.GetExtension(file).Equals(".pmx", StringComparison.OrdinalIgnoreCase)) return ("requires PMX", null, null);
        try
        {
            using var stream = File.OpenRead(file);
            var sha256 = Convert.ToHexString(SHA256.HashData(stream));
            stream.Position = 0;
            return (status, sha256, PmxReader.Read(stream));
        }
        catch (Exception) { return ("invalid or unreadable PMX", null, null); }
    }

    static object Candidate(string? file, bool external)
    {
        var (status, sha256, pmx) = ReadCandidate(file);
        if (file == null || pmx == null) return new { status };
        try
        {
            var directory = Path.GetDirectoryName(file)!;
            var textures = PmxOriginalStyleAdapter.RequestedTextures(pmx).Select(token =>
            {
                string state;
                try { state = Status(ValidateModelTexture(directory, token, external)); }
                catch (InvalidDataException) { state = external ? "unsafe external texture" : "unsafe texture path"; }
                return new { file = Path.GetFileName(token), status = state };
            }).ToArray();
            return new { status, sha256, pmx.Name, textures };
        }
        catch (Exception) { return new { status = "invalid or unreadable PMX" }; }
    }

    // Missing parts do not stop preflight. Never search for alternatives.
    internal static (PmmDocument Doc, string Folder) OpenTemplate(string input, int page, ExternalPmx? selection)
    {
        var (doc, folder, _) = OpenInput(input, page, selection);
        return (doc, folder);
    }

    internal static (PmmDocument Doc, string Folder, PmmText Encoding) OpenInput(string input, int? page, ExternalPmx? selection)
    {
        var path = Path.GetFullPath(input);
        Require(Path.GetExtension(path).Equals(".pmm", StringComparison.OrdinalIgnoreCase), "expected PMM template");
        AssetPathSafety.RejectReparsePoints(path);
        var folder = Path.GetDirectoryName(path)!;
        var (doc, encoding) = PmmText.Read(File.ReadAllBytes(path), page);
        selection?.Validate(doc, folder);
        return (doc, folder, encoding);
    }

    public static object Inventory(string input, int? page, ExternalPmx? selection, bool summary = false)
    {
        var (doc, folder, encoding) = OpenInput(input, page, selection);
        var actors = doc.Models.Select(m =>
        {
            string? chosen = selection?.FileFor(m);
            var native = ModelTexturePath.Resolve(folder, m.Path.Value);
            return new { m.Index, name = PmmText.Display(m.Name), record = Record(m), file = Path.GetFileName(m.Path.Value),
                native = Status(native), external = chosen != null, candidate = Candidate(chosen ?? native, chosen != null) };
        }).ToArray();
        if (summary) return new { encoding = encoding.Summary(), actors = actors.Select(a => new { index = a.Index, a.record, a.native, a.external }) };
        var other = doc.Accessories.Select(a => a.Path)
            .Concat([doc.Settings.AudioPath, doc.Settings.VideoPath, doc.Settings.ImagePath])
            .Where(p => p.Value.Length != 0)
            .Select(p => new { file = Path.GetFileName(p.Value), status = Status(ModelTexturePath.Resolve(folder, p.Value)) });
        return new { encoding, actors, other, notice = Notice };
    }
}
