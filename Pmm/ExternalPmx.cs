using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

// Constructed only by the CLI. Neither a PMM path nor a saved digest is read authority.
sealed class ExternalPmx
{
    readonly CliReport? report;
    private ExternalPmx(CliReport? report) => this.report = report;

    readonly Dictionary<byte, (string Record, string File, int Word)> selected = new();
    public const string Notice = "External PMX selection is valid for this command only. The native PMM keeps " +
        "its original references. Check them before opening separately and reselect the models if needed.";

    public static ExternalPmx? Read(ref string[] args, CliReport? cli = null)
    {
        if (args is not ["--pmx", ..]) return null;
        var result = new ExternalPmx(cli);
        while (args is ["--pmx", ..])
        {
            cli?.At("binding", 0);
            Require(args.Length >= 4, "expected --pmx actor record absolute-file.pmx");
            cli?.At("binding", 3);
            var path = args[3];
            Require(AssetPathSafety.TryValidatePath(path, false, out _) && Path.IsPathFullyQualified(path) &&
                Path.GetExtension(path).Equals(".pmx", StringComparison.OrdinalIgnoreCase), "invalid external PMX path");
            cli?.At("binding", 1);
            Require(byte.TryParse(args[1], out var actor) && result.selected.TryAdd(actor, (args[2], Path.GetFullPath(path), result.selected.Count * 4)),
                "invalid or duplicate external PMX actor");
            args = args[4..];
            cli?.Bound();
        }
        cli?.At("arguments");
        Require(args is ["assets" or "bindings" or "inspect" or "import" or "info" or "seam" or "diagnose" or "observe" or "blend" or "advise" or
            "retime-preview" or "retime-expression" or "retime-compare" or "retime-apply" or "splice-preview" or "splice-apply" or "preview" or "impact" or "compare" or "apply" or "undo" or "export", _, ..], "external PMX not supported by this command");
        if (args is ["advise", _, _, var proposal]) Workspace.SameFolder(args[1], proposal, ".json");
        if (args is ["compare" or "retime-compare", _, _, _, var output, _])
            Require(Path.GetDirectoryName(Path.GetFullPath(output)) == Path.GetDirectoryName(Path.GetFullPath(args[1])),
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
                report?.BindingFailure(choice.Word + (model == null ? 1 : 2));
                throw new InvalidDataException("unknown actor or stale PMM record");
            }
            string library = Path.GetDirectoryName(choice.File)!;
            if (AssetPathSafety.IsPathWithinDirectory(project, library))
            {
                report?.BindingFailure(choice.Word + 3);
                throw new InvalidDataException("keep the project outside the model directory");
            }
        }
    }

    public static string Texture(string directory, string token)
    {
        Require(AssetPathSafety.TryValidatePath(token, false, out _) &&
            Path.GetExtension(token).ToLowerInvariant() is ".png" or ".bmp" or ".jpg" or ".jpeg" or ".tga" or
                ".gif" or ".tif" or ".tiff" or ".sph" or ".spa" or ".dds", "unsafe external texture");
        return ModelTexturePath.Resolve(directory, token) ?? throw new InvalidDataException("unsafe external texture");
    }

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
                try { state = Status(external ? Texture(directory, token) : ModelTexturePath.Resolve(directory, token)); }
                catch (InvalidDataException) { state = "unsafe external texture"; }
                return new { file = Path.GetFileName(token), status = state };
            }).ToArray();
            return new { status, sha256, pmx.Name, textures };
        }
        catch (Exception) { return new { status = "invalid or unreadable PMX" }; }
    }

    // Missing parts do not stop preflight. Never search for alternatives.
    internal static (PmmDocument Doc, string Folder) OpenTemplate(string input, int page, ExternalPmx? selection)
    {
        var path = Path.GetFullPath(input);
        Require(Path.GetExtension(path).Equals(".pmm", StringComparison.OrdinalIgnoreCase), "expected PMM template");
        AssetPathSafety.RejectReparsePoints(path);
        var folder = Path.GetDirectoryName(path)!;
        var doc = Parse(File.ReadAllBytes(path), page);
        selection?.Validate(doc, folder);
        return (doc, folder);
    }

    public static object Inventory(string input, int page, ExternalPmx? selection, bool summary = false)
    {
        var (doc, folder) = OpenTemplate(input, page, selection);
        var actors = doc.Models.Select(m =>
        {
            string? chosen = selection?.FileFor(m);
            var native = ModelTexturePath.Resolve(folder, m.Path.Value);
            return new { m.Index, name = m.Name.Value, record = Record(m), file = Path.GetFileName(m.Path.Value),
                native = Status(native), external = chosen != null, candidate = Candidate(chosen ?? native, chosen != null) };
        }).ToArray();
        if (summary) return new { actors = actors.Select(a => new { index = a.Index, a.record, a.native, a.external }) };
        var other = doc.Accessories.Select(a => a.Path)
            .Concat([doc.Settings.AudioPath, doc.Settings.VideoPath, doc.Settings.ImagePath])
            .Where(p => p.Value.Length != 0)
            .Select(p => new { file = Path.GetFileName(p.Value), status = Status(ModelTexturePath.Resolve(folder, p.Value)) });
        return new { actors, other, notice = Notice };
    }
}
