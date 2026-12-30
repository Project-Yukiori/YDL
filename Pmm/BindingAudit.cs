using Yukiori.Application;
using Yukiori.Formats;

static class BindingAudit
{
    internal sealed record Target(string Name, int Index);
    internal sealed record Row(string Id, PmmString Raw, IReadOnlyList<PmmNameCandidate> Meanings,
        Target[] Candidates, string? Previous)
    {
        public string RawHex => Convert.ToHexString(Raw.RawBytes.ToArray());
        public object Readings => Meanings.Select(c => new { page = c.AnsiCodePage, name = c.Value });
        public Template.Binding? Binding { get; } = Candidates is [var match] && Previous == null
            ? new(Id, Raw.Value, match.Index, match.Name) : null;

        // The first-error CLI contract predates the full report.
        public object Failure(int actor) => new
        {
            actor, id = Id, name = Raw.Value, rawHex = RawHex, readings = Readings,
            candidates = Candidates.Select(c => new { name = c.Name, index = c.Index }), previous = Previous
        };
    }

    // Lazy so import still stops at the first invalid track, in PMM order.
    internal static IEnumerable<Row> Match(int actor, string kind, IReadOnlyList<PmmString> names, IEnumerable<string> targets)
    {
        var byName = targets.Select((name, index) => new Target(name, index))
            .ToLookup(item => item.Name, StringComparer.Ordinal);
        var claimed = new Dictionary<int, string>();
        for (int i = 0; i < names.Count; i++)
        {
            var raw = names[i];
            var id = $"m{actor}/{kind}{i}";
            var meanings = PmmNameResolver.DecodeCandidates(raw);
            var matches = meanings.Select(c => c.Value).Distinct(StringComparer.Ordinal)
                .SelectMany(name => byName[name]).OrderBy(m => m.Index).ToArray();
            string? previous = null;
            if (matches is [var target] && !claimed.TryAdd(target.Index, id))
                previous = claimed[target.Index];
            yield return new(id, raw, meanings, matches, previous);
        }
    }

    static object Describe(PmxModel model, string kind, Target target)
    {
        if (kind == "b")
        {
            var b = model.Bones[target.Index];
            return new { target.Index, target.Name, b.EnglishName, b.ParentIndex, b.DeformDepth, flags = (int)b.Flags };
        }
        var f = model.Morphs[target.Index];
        return new { target.Index, target.Name, f.EnglishName, f.ControlPanel, type = f.Type.ToString() };
    }

    static object[] Table(int actor, string kind, IReadOnlyList<PmmString> names, PmxModel? model,
        IEnumerable<string>? targets, out bool unique)
    {
        var rows = Match(actor, kind, names, targets ?? []).ToArray();
        var conflicts = rows.Where(r => r.Previous != null).Select(r => r.Previous!).ToHashSet();
        unique = model != null && rows.All(r => r.Binding != null);
        return rows.Select(row =>
        {
            var issues = new List<string>();
            if (model == null) issues.Add("unchecked");
            else if (row.Candidates.Length == 0) issues.Add("unmatched");
            else if (row.Candidates.Length > 1)
            {
                int distinct = row.Candidates.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count();
                if (distinct < row.Candidates.Length) issues.Add("duplicate-name");
                if (distinct > 1) issues.Add("ambiguous-encoding");
            }
            else if (row.Previous != null || conflicts.Contains(row.Id)) issues.Add("shared-target");
            return new
            {
                row.Id, name = row.Raw.Value, row.RawHex, row.Readings, issues, row.Previous,
                binding = issues.Count == 0 ? row.Binding : null,
                candidates = model == null ? Array.Empty<object>() : row.Candidates.Select(c => Describe(model, kind, c)).ToArray()
            };
        }).ToArray();
    }

    public static object Report(string input, int page, ExternalPmx? selection)
    {
        var (doc, folder) = ExternalPmx.OpenTemplate(input, page, selection);
        var actors = doc.Models.OrderBy(m => m.Index).ThenBy(ExternalPmx.Record, StringComparer.Ordinal).Select(m =>
        {
            string? chosen = selection?.FileFor(m);
            var (status, sha256, pmx) = ExternalPmx.ReadCandidate(chosen ?? ModelTexturePath.Resolve(folder, m.Path.Value));
            var bones = Table(m.Index, "b", m.BoneNames, pmx, pmx?.Bones.Select(b => b.Name), out bool bonesOk);
            var morphs = Table(m.Index, "f", m.MorphNames, pmx, pmx?.Morphs.Select(f => f.Name), out bool morphsOk);
            return new
            {
                m.Index, name = m.Name.Value, record = ExternalPmx.Record(m), external = chosen != null,
                status, sha256, modelName = pmx?.Name, unique = bonesOk && morphsOk, bones, morphs
            };
        }).ToArray();
        return new { doc.AnsiCodePage, unique = actors.All(a => a.unique), actors, notice = ExternalPmx.Notice };
    }
}
