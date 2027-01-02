using System.Text;
using Yukiori.Formats;
using static Template;

// The writer preserves raw fields, so a byte-exact round trip alone cannot certify decoded names.
sealed record PmmText(string Status, int? CodePage, long? Invalid932, long? Invalid936, long? FirstDifference)
{
    public object Summary() => new
    {
        status = Status, codePage = CodePage, invalid932 = Invalid932, invalid936 = Invalid936,
        firstDifference = FirstDifference
    };

    internal sealed class Failure(string message, PmmText detail) : Exception(message)
    {
        public PmmText Detail => detail;
    }

    static IEnumerable<PmmString> Fields(PmmDocument doc)
    {
        foreach (var m in doc.Models)
        {
            yield return m.Name;
            yield return m.EnglishName;
            yield return m.Path;
            foreach (var field in m.BoneNames.Concat(m.MorphNames)) yield return field;
        }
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

    static string? Decode(Encoding encoding, byte[] bytes, int length, long offset, ref long? invalid)
    {
        if (invalid != null) return null;
        try { return encoding.GetString(bytes, 0, length); }
        catch (DecoderFallbackException)
        {
            invalid = offset;
            return null;
        }
    }

    public static (PmmDocument Doc, PmmText Encoding) Read(byte[] bytes, int? page)
    {
        Require(page is null or 932 or 936, "expected auto, 932 or 936");
        var doc = Parse(bytes, page ?? 932);
        var evidence = Analyze(doc);
        var status = evidence.Status;
        int? valid = evidence.CodePage;
        if (status == "invalid")
            throw new Failure("invalid or mixed PMM text, neither 932 nor 936 decodes every field", evidence);
        if (page == null && status == "ambiguous")
            throw new Failure("ambiguous PMM text, verify the source and specify 932 or 936", evidence);
        if (page != null && valid != null && page != valid)
            throw new Failure($"invalid PMM text for {page}, check {valid} before continuing", evidence);
        int selected = page ?? valid ?? 932;
        return (doc.AnsiCodePage == selected ? doc : Parse(bytes, selected), evidence with { CodePage = selected });
    }

    internal static PmmText Analyze(PmmDocument doc)
    {
        var jp = LegacyAnsiEncoding.Create(932);
        var cn = LegacyAnsiEncoding.Create(936);
        long? invalid932 = null, invalid936 = null, different = null;
        foreach (var field in Fields(doc))
        {
            var raw = field.RawBytes.ToArray();
            int nul = Array.IndexOf(raw, (byte)0);
            int length = nul < 0 ? raw.Length : nul;
            var a = Decode(jp, raw, length, field.Offset, ref invalid932);
            var b = Decode(cn, raw, length, field.Offset, ref invalid936);
            if (a != null && b != null && a != b) different ??= field.Offset;
            if (invalid932 != null && invalid936 != null) break;
        }

        string status = (invalid932, invalid936) switch
        {
            (null, null) => different == null ? "equivalent" : "ambiguous",
            (not null, not null) => "invalid",
            _ => "unique"
        };
        int? valid = status == "unique" ? (invalid932 == null ? 932 : 936) : null;
        return new(status, valid, invalid932, invalid936, different);
    }
}
