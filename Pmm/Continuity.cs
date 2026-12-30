using System.Numerics;
using System.Text.Json;
using static Template;
using static Workspace;

record Seam(string From, string To, string Mode, string Reason,
    double Position, double Angle, double Velocity, double Spin, double Weight);

static class Continuity
{
    internal static ShotSnapshot Verify(string path, Template scene, Scope scope, string revision)
    {
        var file = Load<JsonElement>(path);
        var query = Decode<Shot>(file.GetProperty("snapshot").GetProperty("request"));
        var fresh = ShotSnapshot.Capture(scene,scope,revision,query);
        using var expected = JsonDocument.Parse(Encode(fresh.Summary()));
        Require(JsonElement.DeepEquals(file,expected.RootElement),"stale or modified snapshot");
        return fresh;
    }

    public static void Run(string[] args, ExternalPmx? selection = null)
    {
        var (book,scene,scope,revision) = Open(args[1], selection);
        if (args[0]=="snapshot")
        {
            Print(ShotSnapshot.Capture(scene,scope,revision,Load<Shot>(args[2])).Summary());
            return;
        }
        var left = Verify(args[2],scene,scope,revision);
        if (args[0]=="continuity")
        {
            var next = Open(args[3], selection);
            var right = Verify(args[4],next.Current,next.Scope,next.Revision);
            Print(Compare(left,right,Load<Seam>(args[5])));
        }
        else ShotPatch.Run(args,book,scene,left);
    }

    static object Compare(ShotSnapshot a, ShotSnapshot b, Seam q)
    {
        Require(q.From==a.Digest() && q.To==b.Digest(),"stale seam");
        Require(q.Mode is "continue" or "loop" or "jump" && (q.Mode!="jump" || !string.IsNullOrWhiteSpace(q.Reason)),
            "declare seam intent");
        Require(q.Mode=="loop" ? q.From==q.To : a.Request.Scene==b.Request.Scene && a.Request.Name!=b.Request.Name,
            "invalid shot pair");
        Require(new[]{q.Position,q.Angle,q.Velocity,q.Spin,q.Weight}.All(n=>double.IsFinite(n) && n>=0),"invalid budgets");
        bool Equal(object x,object y) => Encode(x).SequenceEqual(Encode(y));
        Require(Equal(a.Identity,b.Identity),"role, track or accessory identity mismatch");
        var bridge = ShotSnapshot.Steps(a.Tail,b.Head);
        var violations = new List<string>();
        var changes = new List<object>();
        foreach (var (track,step) in bridge)
        {
            double position = new Vector3(step.Velocity).Length();
            double angle = new Vector3(step.Spin).Length();
            double? Error(Func<JointStep,float[]> select)
            {
                if (a.ExitStep==null || b.EntryStep==null) return null;
                var seam = new Vector3(select(step));
                return Math.Max(Vector3.Distance(seam,new(select(a.ExitStep[track]))),
                    Vector3.Distance(seam,new(select(b.EntryStep[track]))));
            }
            double? velocity = Error(s=>s.Velocity), spin = Error(s=>s.Spin);
            if (position>q.Position || angle>q.Angle || velocity>q.Velocity || spin>q.Spin) violations.Add(track);
            changes.Add(new { track,position,angle,velocity,spin });
        }
        var expressions = a.Tail.Expressions.Select(p=>
        {
            double delta = Math.Abs(p.Value.Weight-b.Head.Expressions[p.Key].Weight);
            if (delta>q.Weight) violations.Add(p.Key);
            return new { track = p.Key, delta };
        }).ToArray();
        foreach (var (id,at) in a.Tail.Bindings)
            if (!Equal(at,b.Head.Bindings[id])) violations.Add("binding:"+id);
        if (!Equal(a.Tail.Camera,b.Head.Camera)) violations.Add("camera lens");
        bool incomplete = a.ExitStep==null || b.EntryStep==null || !a.Replay.Consistent || !b.Replay.Consistent;
        return new
        {
            seam = q, changes, expressions, violations, incomplete,
            result = q.Mode=="jump" ? "intentional jump" : violations.Count>0 ? "review" : incomplete ? "unknown" : "within budgets",
            previous = new { a.Request.Scene,a.Request.Name,a.Request.Pending,a.Scope.Locks,a.Tail.Proxies,a.Holds },
            next = new { b.Request.Scene,b.Request.Name,b.Request.Pending,b.Scope.Locks,b.Head.Proxies,b.Holds },
            unknown = new[]{"physical continuation","unobserved contacts","narrative intent"}
        };
    }
}
