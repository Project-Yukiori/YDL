using System.Globalization;
using Yukiori.Application;
using static Template;

record Cue(int Frame,string Action,double[] Values,bool Manual=false);
record Layer(string Name,bool On,string Track,int Start,int End,double Weight,List<Cue> Keys);
record ScreenBox(int Frame,string Name,double Left,double Top,double Right,double Bottom);
record LayerScript(string TextDigest,string Revision,int Start,int End,double Margin,Landmark[] Points,ScreenBox[] Boxes,Layer[] Layers)
{
    public static LayerScript Read(string path)
    {
        AssetPathSafety.RejectReparsePoints(Path.GetFullPath(path));
        var text = File.ReadAllText(path,new System.Text.UTF8Encoding(false,true));
        var body = text.Split('\n').Select(s=>s.Split('#')[0]).ToArray();
        var lines = ScriptHeader.Body(body, "layers")
            .Where(s=>!string.IsNullOrWhiteSpace(s))
            .Select(s=>s.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).ToArray();
        int I(string s) => int.Parse(s,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture);
        double D(string s)
        {
            var n = double.Parse(s,NumberStyles.Float,CultureInfo.InvariantCulture);
            Require(double.IsFinite(n),"non-finite parameter");
            return n;
        }
        Require(lines.Length>=2 && lines[0] is ["revision",_] && lines[1] is ["shot",_,_,_],
            "expected revision and shot start end margin");
        int start = I(lines[1][1]), end = I(lines[1][2]);
        double margin = D(lines[1][3]);
        Require(start>=0 && end>start && margin is >=0 and <.5,"invalid shot");
        var points = new List<Landmark>();
        var boxes = new List<ScreenBox>();
        var layers = new Dictionary<string,Layer>();
        Layer? current = null;
        foreach (var row in lines.Skip(2))
        {
            switch (row)
            {
                case ["protect",var name,var bone,var x,var y,var z]:
                    points.Add(new(name,bone,[(float)D(x),(float)D(y),(float)D(z)]));
                    break;
                case ["box",var frame,var point,var left,var top,var right,var bottom]:
                    var box = new ScreenBox(I(frame),point,D(left),D(top),D(right),D(bottom));
                    Require(box.Frame>=start && box.Frame<end && box.Left>=0 && box.Top>=0 &&
                        box.Right<=1 && box.Bottom<=1 && box.Left<box.Right && box.Top<box.Bottom &&
                        !boxes.Any(b=>b.Frame==box.Frame && b.Name==point),"invalid or duplicate box");
                    boxes.Add(box);
                    break;
                case ["layer",var id,var state,var track,var from,var until,var mix]:
                    current = new(id,state=="on",track,I(from),I(until),D(mix),[]);
                    Require(state is "on" or "off" && current.Start>=start && current.End<=end &&
                        current.Start<current.End && current.Weight is >0 and <=1 && layers.TryAdd(id,current),
                        "invalid or duplicate layer "+id);
                    break;
                case ["key",var at,var action,..var values] when current!=null:
                    current.Keys.Add(new(I(at),action,values.Select(D).ToArray()));
                    break;
                case ["delay",var delta,..var frames] when current!=null && frames.Length>0:
                    foreach (var f in frames) current.Keys.Add(new(I(f),"move",[checked(I(f)+I(delta))]));
                    break;
                case ["override",var label,var at,var action,..var values]:
                    Require(layers.TryGetValue(label,out var owner),"unknown override layer");
                    int index = owner!.Keys.FindIndex(k=>k.Frame==I(at) && k.Action==action);
                    Require(index>=0 && !owner.Keys[index].Manual,"missing or duplicate override");
                    owner.Keys[index] = new(I(at),action,values.Select(D).ToArray(),true);
                    break;
                default: throw new InvalidDataException("unsupported directive "+row[0]);
            }
        }
        Require(points.Count>0 && boxes.All(b=>points.Any(p=>p.Name==b.Name)),"missing protected landmark");
        Require(layers.Count>0 && layers.Values.All(l=>l.Keys.Count>0),"empty layer");
        return new(Hash(System.Text.Encoding.UTF8.GetBytes(text)),lines[0][1],start,end,margin,points.ToArray(),boxes.ToArray(),layers.Values.ToArray());
    }
}
