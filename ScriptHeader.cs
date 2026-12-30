// The caller retains its own line splitting, comments and approval semantics.
static class ScriptHeader
{
    public static IEnumerable<string> Body(string[] lines, string purpose) =>
        Body(lines, purpose, out _);

    public static IEnumerable<string> Body(string[] lines, string purpose, out int skippedLines, Action<int>? onLine = null)
    {
        bool declared = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].AsSpan().TrimStart();
            if (!line.StartsWith("ydl", StringComparison.Ordinal) ||
                line.Length > 3 && !char.IsWhiteSpace(line[3])) continue;
            var words = lines[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string? problem = i != 0 ? (declared ? "duplicate declaration" : "misplaced declaration") :
                words.Length != 3 ? "expected version and purpose" :
                words[1] != "1" ? "unsupported version" :
                words[2] != purpose ? "wrong purpose" : null;
            if (problem != null)
            {
                onLine?.Invoke(i + 1);
                throw new InvalidDataException($"line {i+1}: {problem}. Check compatibility before editing. This command expects 'ydl 1 {purpose}' only on line 1. " +
                    "shot: YDLP1 preview, layers: YDL-PMM/1 layers-preview, handoff: YDL-PMM/1 handoff-preview.");
            }
            declared = true;
        }
        if (!declared)
        {
            skippedLines = 0;
            return lines;
        }
        if (lines.Skip(1).All(string.IsNullOrWhiteSpace))
        {
            onLine?.Invoke(2);
            throw new InvalidDataException($"line 2: add a {purpose} command after the declaration");
        }
        skippedLines = 1;
        return lines.Skip(1);
    }
}
