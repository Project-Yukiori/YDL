using System.Text;
using System.Text.Json;
using J = System.Text.Json.JsonElement;

static partial class Scene
{
    public static (byte[] Bytes, byte[] Report, Package.Usage ScriptBytes) Edit(byte[] source,string script,CliReport? cli = null,int input = 2)
    {
        cli?.At("script", input);
        using var file = Package.Input(script);
        var (data, scriptBytes) = ReadScript(file);
        string text = new UTF8Encoding(false,true).GetString(WithoutBom(data));
        cli?.At("project");
        var view = Expand(source);
        var tracks = Index(view.ProjectRoot,"tracks");
        var fields = new Dictionary<J,byte[]>();
        var curves = new CurvePlan();
        var shifted = new Dictionary<string,int>();
        cli?.At("script", input);
        var body = ScriptHeader.Body(text.Split('\n'), "shot", out int skippedLines, n => cli?.ScriptLine(n));
        int lineNumber = skippedLines;
        foreach (string line in body)
        {
            lineNumber++;
            cli?.ScriptLine(lineNumber);
            var tokens = line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) continue;
            Require(tokens.Length >= 2 && tracks.ContainsKey(tokens[1]),"unknown track or syntax: "+line);
            string id = tokens[1];
            var keys = view.Keys.Values.Where(k => k.Track == id).ToArray();
            Require(keys.Length != 0,"empty track "+id);
            Moment KeyAt(string at,string kind)
            {
                Require(tracks[id].S("kind")==kind && at.StartsWith('@'),id+": expected "+kind+" @frame");
                int target = int.Parse(at[1..],System.Globalization.CultureInfo.InvariantCulture);
                var key = keys.SingleOrDefault(k => checked(k.AbsoluteFrame+shifted.GetValueOrDefault(id)) == target);
                Require(key != null,"missing key "+id+at);
                return key!;
            }
            J At(string at,string kind) => KeyAt(at,kind).Key.GetProperty("value");
            switch (tokens)
            {
                case ["curve",_,var at,var channel,var x1,var y1,var x2,var y2]:
                    string kind = tracks[id].S("kind");
                    Require(view.ProjectRoot.N("version")==2 && at.Length>1 && at[1..].All(char.IsAsciiDigit),
                        "expected v2 curve track @frame channel x1 y1 x2 y2");
                    curves.Add(KeyAt(at,kind),kind,channel,[x1,y1,x2,y2],fields);
                    break;
                case ["shift",_,var offset]:
                    int delta = int.Parse(offset,System.Globalization.CultureInfo.InvariantCulture);
                    Require(delta != 0 && shifted.TryAdd(id,delta),"duplicate or zero shift "+id);
                    foreach (var k in keys)
                        fields.Add(k.Key.GetProperty("frame"),JsonSerializer.SerializeToUtf8Bytes(checked(k.Key.N("frame")+delta)));
                    break;
                case ["set",_,var at,var weight] when at.StartsWith('@'):
                    var morph = At(at,"morph");
                    J value = JsonSerializer.Deserialize<J>(weight);
                    Require(Single(value,id) is >=0 and <=1,"expected weight in [0,1]");
                    Require(fields.TryAdd(morph, Encoding.UTF8.GetBytes(weight)),
                        "duplicate set "+id+at);
                    break;
                case ["rotate",_,var frame,var axis,var degrees]:
                    Rotate(At(frame,"bone"),axis,degrees,fields);
                    break;
                case ["distance",_,var whenAt,var distance]:
                    var camera = At(whenAt,"camera");
                    var number = JsonSerializer.Deserialize<J>(distance);
                    Single(number,id);
                    Require(fields.TryAdd(camera[6],Encoding.UTF8.GetBytes(distance)),"duplicate distance "+id+whenAt);
                    break;
                default: throw new InvalidDataException("syntax: "+line);
            }
        }
        cli?.At("plan");
        curves.Finish(view,fields);
        byte[] result = Rewrite(source,view,fields);
        var next = Expand(result);
        return (result,Audit(view,next,curves),scriptBytes);
    }
}
