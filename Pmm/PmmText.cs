using System.Text;
using Yukiori.Formats;
using static Template;

// The writer preserves raw fields, so a byte-exact round trip alone cannot certify decoded names.
sealed record PmmText(string Status, int? CodePage, long? Invalid932, long? Invalid936, long? FirstDifference,
    int NameFallbacks = 0)
{
    public int? SinglePageCandidate => (Invalid932, Invalid936) switch
    {
        (null, not null) => 932,
        (not null, null) => 936,
        _ => null
    };

    public string? Warning => Status switch
    {
        "ambiguous" when SinglePageCandidate is int candidate =>
            $"Only {candidate} decodes all names without fallback. Text readings differ. Verify filenames before import.",
        "ambiguous" => "Different valid text readings. Verify names and filenames before import.",
        "mixed" => "Mixed name encodings. Check exact PMX matches with bindings before import.",
        _ => null
    };

    public object Summary() => new
    {
        status = Status, codePage = CodePage, invalid932 = Invalid932, invalid936 = Invalid936,
        firstDifference = FirstDifference, nameFallbacks = NameFallbacks,
        singlePageCandidate = SinglePageCandidate, warning = Warning
    };

    internal sealed class Failure(string message, PmmText detail) : Exception(message)
    {
        public PmmText Detail => detail;
    }

    static IEnumerable<PmmString> Paths(PmmDocument doc) =>
        doc.Models.Select(m => m.Path).Concat(doc.Accessories.Select(a => a.Path))
            .Concat([doc.Settings.AudioPath, doc.Settings.VideoPath, doc.Settings.ImagePath]);

    static IEnumerable<PmmString> Names(PmmDocument doc)
    {
        foreach (var m in doc.Models)
        {
            yield return m.Name;
            yield return m.EnglishName;
            foreach (var field in m.BoneNames.Concat(m.MorphNames)) yield return field;
        }
        foreach (var name in doc.AccessoryNames) yield return name;
        foreach (var a in doc.Accessories) yield return a.Name;
    }

    static string? Decode(Encoding encoding, byte[] bytes)
    {
        try { return encoding.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    public static (PmmDocument Doc, PmmText Encoding) Read(byte[] bytes, int? page)
    {
        Require(page is null or 932 or 936, "expected auto, 932 or 936");
        var doc = Parse(bytes, page ?? 932);
        var evidence = Analyze(doc, page);
        if (evidence.Status == "invalid")
            throw new Failure("invalid PMM text or inconsistent resource encoding", evidence);
        if (evidence.CodePage == null && evidence.Status != "equivalent")
            throw new Failure("ambiguous PMM text, verify the source and specify 932 or 936", evidence);
        int selected = evidence.CodePage ?? 932;
        if (page != null && page != selected)
            throw new Failure($"invalid PMM text for {page}, check {selected} before continuing", evidence);
        return (doc.AnsiCodePage == selected ? doc : Parse(bytes, selected), evidence with { CodePage = selected });
    }

    // A display alias or a track may be stored in the alternate page by init-pmm.
    // The displayed text is separate from the writer's byte-preserving PmmString.
    internal static string Display(PmmString field)
    {
        var candidates = Yukiori.Application.PmmNameResolver.DecodeCandidates(field);
        return candidates is [var only] ? only.Value : field.Value;
    }

    sealed class Probe
    {
        public long? Invalid932, Invalid936, Different;
        int fallback932, fallback936;
        public int Fallbacks(int? page) => page switch { 932 => fallback932, 936 => fallback936, _ => 0 };
        public bool Broken;
        public bool Mixed => Invalid932 != null && Invalid936 != null;
        public int? Unique => Mixed ? null : Invalid932 != null ? 936 : Invalid936 != null ? 932 : null;

        public Probe(IEnumerable<PmmString> fields)
        {
            var jp = LegacyAnsiEncoding.Create(932);
            var cn = LegacyAnsiEncoding.Create(936);
            foreach (var field in fields)
            {
                var raw = field.RawBytes.TakeWhile(b => b != 0).ToArray();
                var a = Decode(jp, raw);
                var b = Decode(cn, raw);
                if (a == null) { Invalid932 ??= field.Offset; fallback932++; }
                if (b == null) { Invalid936 ??= field.Offset; fallback936++; }
                if (a == null && b == null) Broken = true;
                if (a != null && b != null && a != b) Different ??= field.Offset;
            }
        }
    }

    internal static PmmText Analyze(PmmDocument doc, int? page)
    {
        var paths = new Probe(Paths(doc));
        var names = new Probe(Names(doc));
        PmmText Evidence(string status, int? selected, int fallbacks = 0) =>
            new(status, selected, paths.Invalid932 ?? names.Invalid932, paths.Invalid936 ?? names.Invalid936,
                paths.Different ?? names.Different, fallbacks);

        if (paths.Mixed || names.Broken) return Evidence("invalid", null);

        // Only paths constrain an explicit page. Display and track names can fall back independently.
        // On auto, a name must never choose between two distinct resource paths.
        if (paths.Unique == null && paths.Different != null)
            return Evidence("ambiguous", page, names.Fallbacks(page));
        int? selected = paths.Unique ?? page ?? names.Unique;
        int fallbacks = names.Fallbacks(selected);
        if (paths.Unique == null && names.Unique == null && names.Different != null)
            return Evidence("ambiguous", selected, fallbacks);
        if (names.Mixed || fallbacks > 0) return Evidence("mixed", selected, fallbacks);
        return Evidence(paths.Unique == null && names.Unique == null ? "equivalent" : "unique", selected);
    }
}
