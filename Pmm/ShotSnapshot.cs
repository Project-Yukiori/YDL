using System.Numerics;
using System.Text.Json.Serialization;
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
    PlantResult[] Holds, ReplayEvidence Replay, object Evidence,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? DeterministicState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? PhysicsSummary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? StartupPop = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? LoopSeam = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? HoldAudits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? BlinkAudit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? PlaybackAudit = null)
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

    public static ShotSnapshot Capture(Template scene, Scope scope, string revision, Shot q, bool legacyNames = false)
    {
        Require(q.Revision==revision,"stale shot revision");
        Require(!string.IsNullOrWhiteSpace(q.Scene) && !string.IsNullOrWhiteSpace(q.Name) &&
            !string.IsNullOrWhiteSpace(q.Summary) && q.Pending != null && q.Pending.All(s=>!string.IsNullOrWhiteSpace(s)),"missing context");
        Require(q.PrerollStart>=0 && q.PrerollStart<=q.Start && q.Start<q.End,"invalid shot window");
        var state = new ShotState(scene,q,legacyNames);
        ShotAudit.Validate(q);
        var audit = q.Audit;
        bool kinematicFallback = scene.Doc.Settings.PhysicsSimulationMode != 0 &&
            audit?.AllowKinematicWithoutPhysics == true;
        var baseDoc = kinematicFallback ? ShotState.KinematicCopy(scene.Doc) : scene.Doc;
        var doc = Observation.ForPlayback(baseDoc);
        bool substitutedLight = doc != baseDoc;
        int tail = q.End-1;
        bool needStartPlus2 = audit?.StartupPop != null && q.Start + 2 <= tail;
        var samples = new Dictionary<int,ShotFrame>();
        ShotState.FrameExtras? headExtras = null, tailExtras = null;
        var holds = q.Plants.Select(p=>new SupportTrace(p)).ToArray();
        var holdTraces = audit?.IncludeHoldDiagnostics == true
            ? q.Plants.Select(p => new HoldDiagnosticTrace(p)).ToArray()
            : null;
        using (var play = scene.Playback(doc,bonesOnly:true))
        {
            Require(tail<=play.DurationFrames,"shot exceeds playback");
            play.Seek(0);
            for (int f=0;f<=tail;f++)
            {
                if (f!=0) play.Advance(f,1d/30);
                if (f<q.Start) continue;
                if (f<=q.Start+1 || (needStartPlus2 && f==q.Start+2) || f>=tail-1)
                {
                    if (audit != null && (f == q.Start || f == tail))
                    {
                        var (frame, extras) = state.SampleDetailed(play);
                        samples.Add(f, frame);
                        if (f == q.Start) headExtras = extras;
                        if (f == tail) tailExtras = extras;
                    }
                    else
                    {
                        samples.Add(f, state.Sample(play));
                    }
                }
                for (int i=0;i<holds.Length;i++)
                {
                    var p = q.Plants[i];
                    if (p.Start<=f && f<p.End)
                    {
                        var world = state.WorldMatrix(play,p.Track);
                        holds[i].Add(f,world.Translation);
                        holdTraces?[i].Add(f,world);
                    }
                }
            }
        }
        var head = samples[q.Start];
        var end = samples[tail];
        (ReplayCheck Check, ShotFrame Direct, ShotFrame Preroll) Verify(ShotFrame target)
        {
            using var fresh = scene.Playback(doc,bonesOnly:true);
            fresh.Seek(target.Frame);
            var directFrame = state.Sample(fresh);
            string reference = Hash(Encode(target));
            string direct = Hash(Encode(directFrame));
            using var warm = scene.Playback(doc,bonesOnly:true);
            warm.Seek(q.PrerollStart);
            for (int i=q.PrerollStart+1;i<=target.Frame;i++) warm.Advance(i,1d/30);
            var prerollFrame = state.Sample(warm);
            string preroll = Hash(Encode(prerollFrame));
            return (new(target.Frame,reference,direct,preroll), directFrame, prerollFrame);
        }
        var headVerify = Verify(head);
        var tailVerify = Verify(end);
        var entryStep = tail==q.Start ? null : Steps(head,samples[q.Start+1]);
        var exitStep = tail==q.Start ? null : Steps(samples[tail-1],end);
        var holdResults = holds.Select(p=>p.Result()).ToArray();
        // Older YDL-Shot/1 digests include the reader's single-page track and accessory labels.
        var legacyLabels = new Dictionary<string, string>();
        if (legacyNames)
        {
            foreach (var model in scene.Doc.Models)
            {
                for (int i = 0; i < model.BoneNames.Count; i++)
                    legacyLabels[$"m{model.Index}/b{i}"] = model.BoneNames[i].Value;
                for (int i = 0; i < model.MorphNames.Count; i++)
                    legacyLabels[$"m{model.Index}/f{i}"] = model.MorphNames[i].Value;
            }
        }
        Binding Label(string id) => legacyNames ? scene.Bound(id) with { Name = legacyLabels[id] } : scene.Bound(id);
        var identity = new
        {
            roles = q.Cast.OrderBy(c=>c.Actor).Select(c=>new { c.Actor, c.Id, c.ModelSha256,
                tracks = scene.Tracks.Keys.Where(k => k.StartsWith($"m{c.Actor}/", StringComparison.Ordinal) && !scene.IsAmbiguousMorph(k))
                    .Order(StringComparer.Ordinal).Select(Label).ToArray() }).ToArray(),
            props = scene.Doc.Accessories.OrderBy(a=>a.Index).Select(a=>new { a.Index, value = state.AccessoryName(a.Index),
                digest = scene.Files[Path.GetRelativePath(Path.GetDirectoryName(scene.FileName)!,
                    Yukiori.Application.ModelTexturePath.Resolve(Path.GetDirectoryName(scene.FileName)!,a.Path.Value)!)] }).ToArray()
        };
        string? warning = (substitutedLight, kinematicFallback) switch
        {
            (false, false) => null,
            (true, false) => Observation.StartupLightWarning,
            (false, true) => ShotAudit.KinematicPhysicsWarning,
            (true, true) => Observation.StartupLightWarning + " " + ShotAudit.KinematicPhysicsWarning
        };
        var physicsInfo = audit != null && (audit.IncludePhysicsSummary || audit.IncludePlaybackAudit)
            ? ShotAudit.InspectPhysics(scene, q, kinematicFallback)
            : null;
        object? deterministicState = audit?.IncludeStateSummary == true
            ? ShotAudit.BuildDeterministicState(scene, scope, q, head, headExtras!, end, tailExtras!, entryStep, exitStep, holdResults)
            : null;
        object? physicsSummary = audit?.IncludePhysicsSummary == true
            ? physicsInfo!.Summary
            : null;
        object? startupPop = audit?.StartupPop is { } sp
            ? ShotAudit.BuildStartupPop(q, sp, head, tail == q.Start ? null : samples[q.Start + 1],
                entryStep, needStartPlus2 ? Steps(samples[q.Start + 1], samples[q.Start + 2]) : null)
            : null;
        object? loopSeam = audit?.LoopSeam is { } ls
            ? ShotAudit.BuildLoopSeam(q, ls, head, end, entryStep, exitStep)
            : null;
        object? holdAudits = audit?.IncludeHoldDiagnostics == true
            ? ShotAudit.BuildHoldAudits(scene, holdTraces!)
            : null;
        object? blinkAudit = audit?.BlinkCandidates != null
            ? ShotAudit.BuildBlinkAudit(scene, q)
            : null;
        object? playbackAudit = audit?.IncludePlaybackAudit == true
            ? ShotAudit.BuildPlaybackAudit(q, head, headVerify.Direct, headVerify.Preroll,
                end, tailVerify.Direct, tailVerify.Preroll, physicsInfo!)
            : null;
        return new(q,scope,identity,head,end,
            entryStep,
            exitStep,
            holdResults,
            new(headVerify.Check,tailVerify.Check,q.PrerollStart),
            new
            {
                recoverableCheckpoint = false, fps = 30, units = "PMX units/frame, angular degrees/frame, quaternion xyzw",
                measured = "PMM-bound world poses, linear and angular steps, morph weights, camera and accessory sampling",
                proxy = "authored center bone, local +Z gaze, planted bone and optional contact probes",
                unknown = new[] {"mass center","ground force","intent beyond annotations","hair, cloth and prop physics","rendering"},
                warning
            },
            deterministicState,
            physicsSummary,
            startupPop,
            loopSeam,
            holdAudits,
            blinkAudit,
            playbackAudit);
    }
}
