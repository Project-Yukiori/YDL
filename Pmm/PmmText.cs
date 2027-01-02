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

    static IEnumerable<PmmString> Fields(PmmDocument doc)
    {
        foreach (var m in doc.Models) yield return m.Path;
        foreach (var name in doc.AccessoryNames) yield return name;
        foreach (var a in doc.Accessories)
        {
            yield return a.Name;
            yield return a.Path;
        }
        yield return doc.Settings.AudioPath;
        yield return doc.Settings.VideoPath;
        yield return doc.Settings.ImagePath;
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
        public int Fallback932, Fallback936;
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
                if (a == null) { Invalid932 ??= field.Offset; Fallback932++; }
                if (b == null) { Invalid936 ??= field.Offset; Fallback936++; }
                if (a == null && b == null) Broken = true;
                if (a != null && b != null && a != b) Different ??= field.Offset;
            }
        }
    }

    internal static PmmText Analyze(PmmDocument doc, int? page)
    {
        var resources = new Probe(Fields(doc));
        var names = new Probe(doc.Models.SelectMany(m => new[] { m.Name, m.EnglishName }));
        var tracks = new Probe(doc.Models.SelectMany(m => m.BoneNames.Concat(m.MorphNames)));
        long? difference = resources.Different ?? names.Different ?? tracks.Different;
        PmmText Evidence(string status, int? selected, int fallbacks = 0) =>
            new(status, selected, resources.Invalid932 ?? names.Invalid932 ?? tracks.Invalid932,
                resources.Invalid936 ?? names.Invalid936 ?? tracks.Invalid936, difference, fallbacks);

        if (resources.Mixed || names.Broken || tracks.Broken) return Evidence("invalid", null);

        // A name cannot disambiguate two different resource paths. Never open either on auto.
        bool ambiguous = resources.Unique == null && resources.Different != null;
        int? required = resources.Unique ?? (ambiguous ? null : names.Unique);
        int? selected = required ?? page;
        bool mixed = names.Mixed || tracks.Mixed;
        if (required == null && !ambiguous)
        {
            ambiguous = names.Different != null || (tracks.Unique == null && tracks.Different != null);
            if (!ambiguous && !mixed) selected ??= tracks.Unique;
        }
        int fallbacks = selected switch
        {
            936 => names.Fallback936 + tracks.Fallback936,
            932 => names.Fallback932 + tracks.Fallback932,
            _ => 0
        };
        string status = ambiguous ? "ambiguous" : mixed || fallbacks > 0 ? "mixed"
            : required != null || tracks.Unique != null ? "unique" : "equivalent";
        return Evidence(status, selected, fallbacks);
    }
}
