using System.Text.Json;

// One invocation, no process-wide output interception. Only explicit projections may enter the wire format.
sealed class CliReport(string tool)
{
    const string Schema = "ydl-cli/1";
    string? command;
    string stage = "arguments";
    int prefix;
    int? argument;
    int? line;
    bool json;

    public static CliReport? Take(ref string[] args, string tool)
    {
        if (args is not ["--report-v1", ..]) return null;
        args = args[1..];
        return new(tool);
    }

    public void Select(string[] args, params string[] allowed)
    {
        if (args.Length == 0 || !allowed.Contains(args[0], StringComparer.Ordinal))
            throw new ArgumentException("unsupported report command");
        command = args[0];
        At("arguments");
    }

    public void Bound(int words = 4) => prefix += words;

    public void BindingFailure(int word)
    {
        At("binding");
        argument = word + 2;
    }

    // Zero-based command-relative index in code. The public position counts all CLI words from one.
    public void At(string step, int? index = null, bool jsonInput = false)
    {
        stage = step;
        argument = index + prefix + 2;
        line = null;
        json = jsonInput;
    }

    public void ScriptLine(int number) => line = number;

    public void Success(object? result = null)
    {
        JsonSerializer.Serialize(Console.OpenStandardOutput(), new
        {
            schema = Schema, tool, command, ok = true, exitCode = 0, stage = "complete", result, error = (object?)null
        });
    }

    public int Fail(Exception ex)
    {
        var syntax = json ? ex as JsonException : null;
        string code = stage switch
        {
            "arguments" => "invalidArguments",
            "approval" => "approvalRejected",
            _ when syntax != null => "invalidJson",
            _ when ex is IOException or UnauthorizedAccessException => "ioFailure",
            _ => "rejected"
        };
        var error = new { code, argument, line = syntax?.LineNumber + 1 ?? line,
            byteInLine = syntax?.BytePositionInLine };
        JsonSerializer.Serialize(Console.OpenStandardError(), new
        {
            schema = Schema, tool, command, ok = false, exitCode = 1, stage, result = (object?)null, error
        });
        return 1;
    }
}
