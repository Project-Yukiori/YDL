using System.Text;
using System.Text.Json;
using J = System.Text.Json.JsonElement;

static partial class Scene
{
    static readonly JsonSerializerOptions ViewJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    sealed record Moment(string Id, string Track, string Beat, string Time, int AbsoluteFrame, J Key);
    sealed record Region(string Id, string Track, string Pin, int Start, int End);
    sealed record SpanInfo(string Id, int Start, int End, J Source);
    sealed record View([property:System.Text.Json.Serialization.JsonIgnore] J ProjectRoot, string SourceSha256, J Project, J Fps, J Actors, J Tracks,
        Dictionary<string,SpanInfo> Beats, Dictionary<string,Moment> Keys, List<Region> Protected);

    static byte[] ReadLimited(FileStream input)
    {
        Require(input.Length <= Package.MetadataLimit, "input exceeds 4 MiB");
        var data = new byte[input.Length];
        input.ReadExactly(data);
        return data;
    }

    static View Expand(byte[] data)
    {
        Validate(data);
        var root = JsonSerializer.Deserialize<J>(WithoutBom(data));
        var beats = Index(root,"beats");
        var spans = Resolve(beats);
        var info = new Dictionary<string,SpanInfo>();
        var keys = new Dictionary<string,Moment>();
        var regions = new List<Region>();
        foreach (var (beat,b) in beats)
        {
            var (start,end) = spans[beat];
            info.Add(beat,new(beat,start,end,b));
            foreach (var track in b.List("keep"))
                regions.Add(new(beat,track.Text(),"keep",start,end));
            foreach (var solve in b.List("solve"))
                regions.Add(new(beat,solve.S("track"),"solve",start,end));
            foreach (var w in b.List("write"))
            {
                string time = w.S("time");
                foreach (var key in w.List("keys"))
                {
                    string id = key.S("id");
                    int frame = key.N("frame") + (time == "beat" ? start : 0);
                    keys.Add(id,new(id,w.S("track"),beat,time,frame,key));
                }
            }
        }
        foreach (var l in root.List("locks"))
        {
            int offset = l.S("pin") == "beat" ? spans[l.S("beat")].Start : 0;
            var (start,end) = Interval(l.GetProperty("frames"),l.S("id"));
            regions.Add(new(l.S("id"),l.S("track"),l.S("pin"),start+offset,end+offset));
        }
        return new(root,Package.Hash(data),root.GetProperty("id"),root.GetProperty("fps"),
            root.GetProperty("actors"),root.GetProperty("tracks"),info,keys,regions);
    }

    static ReadOnlySpan<byte> WithoutBom(byte[] data) =>
        data.AsSpan().StartsWith("\uFEFF"u8) ? data.AsSpan(3) : data;

    // Walk the original token stream in the same order as the parsed document.
    // A replacement is keyed by the actual element, never by matching text.
    static byte[] Rewrite(byte[] bytes, View view, Dictionary<J,byte[]> changes)
    {
        var data = WithoutBom(bytes);
        var reader = new Utf8JsonReader(data);
        using var output = new MemoryStream();
        output.Write(bytes.AsSpan(0,bytes.Length-data.Length));
        int copied = 0;
        reader.Read();
        Visit(ref reader,view.ProjectRoot,data,changes,output,ref copied);
        Require(changes.Count == 0, "unresolved source token");
        output.Write(data[copied..]);
        Require(output.Length <= Package.MetadataLimit, "result exceeds 4 MiB");
        return output.ToArray();
    }

    static void Visit(ref Utf8JsonReader reader, J node, ReadOnlySpan<byte> data,
        Dictionary<J,byte[]> changes, MemoryStream output, ref int copied)
    {
        if (changes.Remove(node,out var replacement))
        {
            int start = checked((int)reader.TokenStartIndex);
            output.Write(data[copied..start]);
            reader.Skip();
            copied = checked((int)reader.BytesConsumed);
            output.Write(replacement);
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in node.EnumerateObject())
            {
                reader.Read();
                reader.Read();
                Visit(ref reader,p.Value,data,changes,output,ref copied);
            }
            reader.Read();
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                reader.Read();
                Visit(ref reader,item,data,changes,output,ref copied);
            }
            reader.Read();
        }
    }
}
