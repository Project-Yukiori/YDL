using System.Numerics;
using static Template;
using static ModelProfile;
using static Workspace;

record JointStep(float[] Velocity, float[] Spin);
record PlantResult(Plant Request, int? FirstDrift, int PeakFrame, double Peak, double Path);
record ReplayCheck(int Frame, string FromZero, string Direct, string Preroll)
{
    public bool DirectMatches => Direct==FromZero;
    public bool PrerollMatches => Preroll==FromZero;
}
record ReplayEvidence(ReplayCheck Head, ReplayCheck Tail, int PrerollStart)
{
    public bool Consistent => Head.DirectMatches && Head.PrerollMatches && Tail.DirectMatches && Tail.PrerollMatches;
    public int? PhysicsPreroll => null;
}
record ShotSnapshot(Shot Request, Scope Scope, object Identity, ShotFrame Head, ShotFrame Tail,
    Dictionary<string,JointStep>? EntryStep, Dictionary<string,JointStep>? ExitStep,
    PlantResult[] Holds, ReplayEvidence Replay, object Evidence)
{
    public string Digest() => Hash(Encode(this));
    public object Summary() => new { format = "YDL-Shot/1", digest = Digest(), snapshot = this };

    public static Dictionary<string,JointStep> Steps(ShotFrame a, ShotFrame b)
    {
        Matrix4x4 Matrix(float[] q) => Matrix4x4.CreateFromQuaternion(new(q[0],q[1],q[2],q[3]));
        return a.World.ToDictionary(p=>p.Key,p=>
        {
            var next = b.World[p.Key];
            var v = new Vector3(next.Position)-new Vector3(p.Value.Position);
            var spin = MotionTrace.AngularStep(Matrix(p.Value.Rotation),Matrix(next.Rotation));
            return new JointStep(V(v),V(spin));
        });
    }

    internal sealed class SupportTrace(Plant p)
    {
        Vector3 initial, previous;
        int? first;
        double peak, path;
        int index = p.Start;
        public void Add(int f, Vector3 position)
        {
            if (f==p.Start) initial = previous = position;
            double drift = Vector3.Distance(initial,position);
            if (drift>p.Tolerance) first ??= f;
            if (drift>peak) { index = f; peak = drift; }
            path += Vector3.Distance(previous,position);
            previous = position;
        }
        public PlantResult Result() => new(p,first,index,peak,path);
    }

    public static ShotSnapshot Capture(Template scene, Scope scope, string revision, Shot q)
    {
        Require(q.Revision==revision,"stale shot revision");
        Require(!string.IsNullOrWhiteSpace(q.Scene) && !string.IsNullOrWhiteSpace(q.Name) &&
            !string.IsNullOrWhiteSpace(q.Summary) && q.Pending.All(s=>!string.IsNullOrWhiteSpace(s)),"missing context");
        Require(q.PrerollStart>=0 && q.PrerollStart<=q.Start && q.Start<q.End,"invalid shot window");
        var state = new ShotState(scene,q);
        var doc = Observation.ForPlayback(scene.Doc);
        int tail = q.End-1;
        var samples = new Dictionary<int,ShotFrame>();
        var holds = q.Plants.Select(p=>new SupportTrace(p)).ToArray();
        using (var play = scene.Playback(doc,bonesOnly:true))
        {
            Require(tail<=play.DurationFrames,"shot exceeds playback");
            play.Seek(0);
            for (int f=0;f<=tail;f++)
            {
                if (f!=0) play.Advance(f,1d/30);
                if (f<q.Start) continue;
                if (f<=q.Start+1 || f>=tail-1) samples.Add(f,state.Sample(play));
                for (int i=0;i<holds.Length;i++)
                {
                    var p = q.Plants[i];
                    if (p.Start<=f && f<p.End) holds[i].Add(f,state.Position(play,p.Track));
                }
            }
        }
        var head = samples[q.Start];
        var end = samples[tail];
        ReplayCheck Verify(ShotFrame target)
        {
            using var fresh = scene.Playback(doc,bonesOnly:true);
            fresh.Seek(target.Frame);
            string reference = Hash(Encode(target));
            string direct = Hash(Encode(state.Sample(fresh)));
            using var warm = scene.Playback(doc,bonesOnly:true);
            warm.Seek(q.PrerollStart);
            for (int i=q.PrerollStart+1;i<=target.Frame;i++) warm.Advance(i,1d/30);
            string preroll = Hash(Encode(state.Sample(warm)));
            return new(target.Frame,reference,direct,preroll);
        }
        var identity = new
        {
            roles = q.Cast.OrderBy(c=>c.Actor).Select(c=>new { c.Actor, c.Id, c.ModelSha256,
                tracks = scene.Tracks.Keys.Where(k=>k.StartsWith($"m{c.Actor}/",StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal).Select(scene.Bound).ToArray() }).ToArray(),
            props = scene.Doc.Accessories.OrderBy(a=>a.Index).Select(a=>new { a.Index,a.Name.Value,
                digest = scene.Files[Path.GetRelativePath(Path.GetDirectoryName(scene.FileName)!,
                    Yukiori.Application.ModelTexturePath.Resolve(Path.GetDirectoryName(scene.FileName)!,a.Path.Value)!)] }).ToArray()
        };
        return new(q,scope,identity,head,end,
            tail==q.Start ? null : Steps(head,samples[q.Start+1]),
            tail==q.Start ? null : Steps(samples[tail-1],end),
            holds.Select(p=>p.Result()).ToArray(),
            new(Verify(head),Verify(end),q.PrerollStart),
            new
            {
                recoverableCheckpoint = false, fps = 30, units = "PMX units/frame, angular degrees/frame, quaternion xyzw",
                measured = "PMM-bound world poses, linear and angular steps, morph weights, camera and accessory sampling",
                proxy = "authored center bone, local +Z gaze, planted bone and optional contact probes",
                unknown = new[] {"mass center","ground force","intent beyond annotations","hair, cloth and prop physics","rendering"},
                warning = doc==scene.Doc ? null : Observation.StartupLightWarning
            });
    }
}
