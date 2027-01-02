using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Template;
using static Workspace;

record Seam(string From, string To, string Mode, string Reason,
    double Position, double Angle, double Velocity, double Spin, double Weight,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IncludeDiagnostics = null);

static class Continuity
{
    internal static ShotSnapshot Verify(string path, Template scene, Scope scope, string revision)
    {
        var file = Load<JsonElement>(path);
        if (file.ValueKind != JsonValueKind.Object
            || !file.TryGetProperty("snapshot", out var snapEl) || snapEl.ValueKind != JsonValueKind.Object
            || !snapEl.TryGetProperty("request", out var reqEl) || reqEl.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("stale or modified snapshot");
        Shot? query;
        try { query = Decode<Shot>(reqEl); }
        catch (JsonException) { throw new InvalidDataException("stale or modified snapshot"); }
        if (query is null) throw new InvalidDataException("stale or modified snapshot");
        bool Matches(ShotSnapshot snapshot)
        {
            using var expected = JsonDocument.Parse(Encode(snapshot.Summary()));
            return JsonElement.DeepEquals(file, expected.RootElement);
        }

        var fresh = ShotSnapshot.Capture(scene, scope, revision, query);
        if (Matches(fresh)) return fresh;
        // Recompute every field and digest under the old label convention. Never trust file-supplied names.
        Require(scene.TextEvidence.NameFallbacks > 0, "stale or modified snapshot");
        var legacy = ShotSnapshot.Capture(scene, scope, revision, query, legacyNames: true);
        Require(Matches(legacy), "stale or modified snapshot");
        return legacy;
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
            Print(Compare(left,right,Load<Seam>(args[5]),scene,next.Current));
        }
        else ShotPatch.Run(args,book,scene,left);
    }

    static object Compare(ShotSnapshot a, ShotSnapshot b, Seam q, Template previousScene, Template nextScene)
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
        double peakPositionJump = 0, peakAngleJump = 0, peakWeightJump = 0;
        bool hasVelocitySteps = a.ExitStep != null && b.EntryStep != null;
        double? peakVelocityJump = hasVelocitySteps ? 0 : null;
        double? peakSpinJump = hasVelocitySteps ? 0 : null;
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
            if (position > peakPositionJump) peakPositionJump = position;
            if (angle > peakAngleJump) peakAngleJump = angle;
            if (velocity is double v && v > peakVelocityJump!.Value) peakVelocityJump = v;
            if (spin is double s && s > peakSpinJump!.Value) peakSpinJump = s;
            if (position>q.Position || angle>q.Angle || velocity>q.Velocity || spin>q.Spin) violations.Add(track);
            changes.Add(new { track,position,angle,velocity,spin });
        }
        var expressions = a.Tail.Expressions.Select(p=>
        {
            double delta = Math.Abs(p.Value.Weight-b.Head.Expressions[p.Key].Weight);
            if (delta > peakWeightJump) peakWeightJump = delta;
            if (delta>q.Weight) violations.Add(p.Key);
            return new { track = p.Key, delta };
        }).ToArray();
        foreach (var (id,at) in a.Tail.Bindings)
            if (!Equal(at,b.Head.Bindings[id])) violations.Add("binding:"+id);
        if (!Equal(a.Tail.Camera,b.Head.Camera)) violations.Add("camera lens");
        bool incomplete = a.ExitStep==null || b.EntryStep==null || !a.Replay.Consistent || !b.Replay.Consistent;
        string result = q.Mode=="jump" ? "intentional jump" : violations.Count>0 ? "review" : incomplete ? "unknown" : "within budgets";
        var previous = new { a.Request.Scene,a.Request.Name,a.Request.Pending,a.Scope.Locks,a.Tail.Proxies,a.Holds };
        var next = new { b.Request.Scene,b.Request.Name,b.Request.Pending,b.Scope.Locks,b.Head.Proxies,b.Holds };
        var unknown = new[]{"physical continuation","unobserved contacts","narrative intent"};
        if (q.IncludeDiagnostics != true)
        {
            return new
            {
                seam = q, changes, expressions, violations, incomplete,
                result, previous, next, unknown
            };
        }
        bool prevFallback = previousScene.Doc.Settings.PhysicsSimulationMode != 0 &&
                            a.Request.Audit?.AllowKinematicWithoutPhysics == true;
        bool nextFallback = nextScene.Doc.Settings.PhysicsSimulationMode != 0 &&
                            b.Request.Audit?.AllowKinematicWithoutPhysics == true;
        return new
        {
            seam = q, changes, expressions, violations, incomplete,
            result, previous, next, unknown,
            diagnostics = new
            {
                mode = q.Mode,
                intentionalJump = q.Mode == "jump",
                isLoop = q.Mode == "loop",
                cameraHardCut = (a.Scope.Cuts ?? []).Contains(a.Tail.Frame) || (b.Scope.Cuts ?? []).Contains(b.Head.Frame - 1),
                peakPositionJump,
                peakAngleJump,
                peakVelocityJump,
                peakSpinJump,
                peakWeightJump,
                physicsBoundary = new
                {
                    previous = ShotAudit.BuildPhysicsSummary(previousScene, a.Request, prevFallback),
                    next = ShotAudit.BuildPhysicsSummary(nextScene, b.Request, nextFallback),
                    recoverableCheckpoint = false,
                    note = "rigid-body/hair/skirt/cloth physics cannot be restored from static boundary snapshots without preroll simulation"
                },
                holdDriftCount = new
                {
                    previous = a.Holds.Count(h => h.FirstDrift != null),
                    next = b.Holds.Count(h => h.FirstDrift != null)
                }
            }
        };
    }
}
