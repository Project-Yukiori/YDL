using Yukiori.Application;
using Yukiori.Formats;
using static Template;

static class BindingAudit
{
    public sealed record Target(string Name, int Index);
    public sealed record Row(string Id, PmmString Raw, IReadOnlyList<PmmNameCandidate> Meanings,
        Target[] Candidates, string? Previous, LocalAxisBasis? LocalAxis = null)
    {
        public string DisplayName => Meanings is [var only] ? only.Value : Raw.Value;
        public string RawHex => Convert.ToHexString(Raw.RawBytes.ToArray());
        public object Readings => Meanings.Select(c => new { page = c.AnsiCodePage, name = c.Value });
        public Template.Binding? Binding => Candidates is [var match] && Previous == null
            ? new(Id, DisplayName, match.Index, match.Name, LocalAxis) : null;
        public int DistinctCandidateNames => Candidates.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count();
        public bool IsAmbiguousEncoding => Candidates.Length > 1 && DistinctCandidateNames > 1;
        public bool IsDuplicateOnly => Binding == null && Candidates.Length > 0 && DistinctCandidateNames == 1;

        // The first-error CLI contract predates the full report.
        public object Failure(int actor) => new
        {
            actor, id = Id, name = DisplayName, rawHex = RawHex, readings = Readings,
            candidates = Candidates.Select(c => new { name = c.Name, index = c.Index }), previous = Previous
        };
    }

    // Lazy so import still stops at the first invalid track, in PMM order.
    internal static IEnumerable<Row> Match(int actor, string kind, IReadOnlyList<PmmString> names,
        IEnumerable<string> targets, IReadOnlyList<PmxBone>? bones = null)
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
            LocalAxisBasis? localAxis = bones != null && matches is [var bound] && previous == null &&
                (uint)bound.Index < (uint)bones.Count
                ? LocalAxisOf(bones[bound.Index])
                : null;
            yield return new(id, raw, meanings, matches, previous, localAxis);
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
        IEnumerable<string>? targets, out bool unique, out int issueCount)
    {
        var rows = Match(actor, kind, names, targets ?? [], kind == "b" ? model?.Bones : null).ToArray();
        var conflicts = rows.Where(r => r.Previous != null).Select(r => r.Previous!).ToHashSet();
        unique = model != null && rows.All(r => r.Binding != null);
        int affected = 0;
        var table = rows.Select(row =>
        {
            var issues = new List<string>();
            if (model == null) issues.Add("unchecked");
            else if (row.Candidates.Length == 0) issues.Add("unmatched");
            else if (row.Candidates.Length > 1)
            {
                int distinct = row.DistinctCandidateNames;
                if (distinct < row.Candidates.Length) issues.Add("duplicate-name");
                if (distinct > 1) issues.Add("ambiguous-encoding");
            }
            else if (row.Previous != null || conflicts.Contains(row.Id)) issues.Add("shared-target");
            if (issues.Count > 0) affected++;
            return new
            {
                row.Id, name = row.DisplayName, row.RawHex, row.Readings, issues, row.Previous,
                binding = issues.Count == 0 ? row.Binding : null,
                candidates = model == null ? Array.Empty<object>() : row.Candidates.Select(c => Describe(model, kind, c)).ToArray()
            };
        }).ToArray();
        issueCount = affected;
        return table;
    }

    public static object Report(string input, int? page, ExternalPmx? selection, CliReport? cli = null)
    {
        var (doc, folder, encoding) = ExternalPmx.OpenInput(input, page, selection);
        var actors = doc.Models.OrderBy(m => m.Index).ThenBy(ExternalPmx.Record, StringComparer.Ordinal).Select(m =>
        {
            string? chosen = selection?.FileFor(m);
            var (status, sha256, pmx) = ExternalPmx.ReadCandidate(chosen ?? ModelTexturePath.Resolve(folder, m.Path.Value));
            var bones = Table(m.Index, "b", m.BoneNames, pmx, pmx?.Bones.Select(b => b.Name), out bool bonesOk, out int boneIssueCount);
            var morphs = Table(m.Index, "f", m.MorphNames, pmx, pmx?.Morphs.Select(f => f.Name), out bool morphsOk, out int morphIssueCount);
            return new
            {
                m.Index, name = PmmText.Display(m.Name), record = ExternalPmx.Record(m), external = chosen != null,
                status, sha256, modelName = pmx?.Name, unique = bonesOk && morphsOk, bones, morphs,
                boneCount = bones.Length, boneIssueCount, morphCount = morphs.Length, morphIssueCount
            };
        }).ToArray();
        if (cli != null)
            return new
            {
                encoding = encoding.Summary(), codePage = doc.AnsiCodePage,
                unique = actors.All(a => a.unique),
                actors = actors.Select(a => new
                {
                    index = a.Index, a.record, a.external, a.status, a.sha256, a.unique,
                    a.boneCount, a.boneIssueCount, a.morphCount, a.morphIssueCount
                }).ToArray()
            };
        return new
        {
            encoding, doc.AnsiCodePage,
            unique = actors.All(a => a.unique),
            actors = actors.Select(a => new
            {
                a.Index, a.name, a.record, a.external, a.status, a.sha256, a.modelName, a.unique, a.bones, a.morphs
            }).ToArray(),
            notice = ExternalPmx.Notice
        };
    }
}
