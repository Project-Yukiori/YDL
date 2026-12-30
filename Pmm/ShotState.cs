using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;
using static ModelProfile;

record CastMember(string Id, int Actor, string ModelSha256, string? Center = null, string? Gaze = null,
    string[]? EyeTracks = null, string? BlinkTrack = null, ContactRequest[]? Contacts = null);
record Plant(string Track, int Start, int End, double Tolerance);
record Shot(string Revision, string Scene, string Name, string Summary, int Start, int End, int PrerollStart,
    CastMember[] Cast, string[] Pending, Plant[] Plants);
record WorldPose(float[] Position, float[] Rotation);
record FaceValue(float Weight, int Previous, int? Next, int? HoldFrom, int? HoldThrough);
record ShotFrame(int Frame, Dictionary<string,WorldPose> World, Dictionary<string,FaceValue> Expressions,
    Dictionary<string,object> Bindings, Dictionary<string,object> Proxies, object Camera);

sealed class ShotState
{
    readonly Template scene;
    readonly Shot shot;
    readonly Dictionary<string,Func<PmmProjectPlayback,Pose>> bones = new();
    readonly Dictionary<string,(PmmMorphKeyframe[] Keys,MmdMorphMotionAdapter Read)> faces = new();
    readonly Dictionary<int,Contact[]> probes = new();

    public ShotState(Template scene, Shot shot)
    {
        this.scene = scene;
        this.shot = shot;
        var cast = shot.Cast;
        Require(cast.Length==scene.Doc.Models.Count && cast.Select(c=>c.Id).Distinct().Count()==cast.Length &&
            cast.Select(c=>c.Actor).Distinct().Count()==cast.Length,"incomplete or duplicate cast");
        foreach (var c in cast)
        {
            Require(!string.IsNullOrWhiteSpace(c.Id) && scene.Models.ContainsKey(c.Actor),"invalid role");
            var file = Path.GetRelativePath(Path.GetDirectoryName(scene.FileName)!,scene.Models[c.Actor].Path);
            Require(scene.Files[file]==c.ModelSha256,"stale role model");
            string prefix = $"m{c.Actor}/";
            var tracks = scene.Tracks.Keys.Where(k=>k.StartsWith(prefix,StringComparison.Ordinal)).ToArray();
            foreach (string track in tracks)
            {
                var keys = scene.Tracks[track];
                if (keys[0] is PmmBoneKeyframe) bones.Add(track,Observation.Bone(scene,track));
                else faces.Add(track,(keys.Cast<PmmMorphKeyframe>().ToArray(),MorphTiming.Evaluator(track,keys)));
            }
            foreach (var track in new[]{c.Center,c.Gaze})
                Require(track==null || tracks.Contains(track) && bones.ContainsKey(track),"invalid proxy");
            var eyes = c.EyeTracks ?? [];
            Require((c.BlinkTrack==null || eyes.Contains(c.BlinkTrack)) && eyes.Distinct().Count()==eyes.Length &&
                eyes.All(k=>tracks.Contains(k) && faces.ContainsKey(k)),
                "invalid eye tracks");
            var window = new ObservationRequest(c.Actor,tracks,shot.Start,shot.End);
            probes.Add(c.Actor,(c.Contacts ?? []).Select(q=>new Contact(scene,window,q)).ToArray());
        }
        foreach (var p in shot.Plants)
            Require(bones.ContainsKey(p.Track) && p.Start>=shot.Start && p.End>p.Start && p.End<=shot.End &&
                double.IsFinite(p.Tolerance) && p.Tolerance>=0,"invalid planting window");
    }

    public Vector3 Position(PmmProjectPlayback play, string track) => bones[track](play).World!.Value.Translation;

    FaceValue Expression(string track, int f)
    {
        var keys = faces[track].Keys;
        int i = Array.FindLastIndex(keys,k=>k.Frame<=f);
        float w = faces[track].Read.Evaluate(f)[0];
        int a = i, b = i;
        while (a>0 && keys[a-1].Weight==w) a--;
        while (b+1<keys.Length && keys[b+1].Weight==w) b++;
        bool constant = keys[i].Weight==w && (b>a || b==keys.Length-1);
        return new(w,keys[i].Frame,i+1<keys.Length ? keys[i+1].Frame : null,
            constant ? keys[a].Frame : null,constant && b<keys.Length-1 ? keys[b].Frame : null);
    }

    internal static WorldPose World(Matrix4x4 m)
    {
        Require(Matrix4x4.Decompose(m,out _,out var q,out var position),"invalid shot transform");
        q = Quaternion.Normalize(q);
        return new(V(position),[q.X,q.Y,q.Z,q.W]);
    }

    public ShotFrame Sample(PmmProjectPlayback play)
    {
        int f = (int)play.CurrentFrame;
        var world = bones.ToDictionary(k=>k.Key,k=>World(k.Value(play).World!.Value));
        var bindings = new Dictionary<string,object>();
        var proxies = new Dictionary<string,object>();
        foreach (var role in shot.Cast)
        {
            var m = scene.Doc.Models.Single(m=>m.Index==role.Actor);
            var active = PmmMotionAdapter.EvaluateDiscreteKeyframe(m.InitialModelKeyframe,m.ModelKeyframes,(uint)f);
            bindings[$"m{role.Actor}"] = new { m.ConstraintBoneIndices, m.OutsideParentSubjectBoneIndices,
                state = Clock.Event(active) };
            proxies[role.Id] = new
            {
                center = role.Center==null ? null : world[role.Center].Position,
                gaze = role.Gaze==null ? null : V(Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ,
                    bones[role.Gaze](play).World!.Value))),
                supports = shot.Plants.Where(p=>p.Track.StartsWith($"m{role.Actor}/",StringComparison.Ordinal) &&
                    p.Start<=f && f<p.End).Select(p=>p.Track).ToArray(),
                contacts = probes[role.Actor].Select(p=>p.Sample(play)).ToArray()
            };
        }
        foreach (var a in scene.Doc.Accessories)
        {
            string id = $"a{a.Index}";
            var pose = PmmTrackSampling.AccessoryAt(scene.Doc,a.Index,f);
            var parent = pose.ParentModelIndex<0 ? Matrix4x4.Identity :
                play.GetBoneWorldTransform(pose.ParentModelIndex,pose.ParentBoneIndex);
            world[id] = World(PmmAccessoryScene.WorldTransform(pose,parent));
            bindings[id] = new { a.Name.Value, pose.ParentModelIndex, pose.ParentBoneIndex,
                pose.Visible, pose.Opacity, pose.Scale, a.AddBlendEnabled };
        }
        world["camera"] = World(Observation.Camera(play).World!.Value);
        var camera = play.CameraPose;
        bindings["camera"] = new { camera.ParentModelIndex,camera.ParentBoneIndex,camera.IgnoreParentRotation };
        return new(f,world,faces.Keys.ToDictionary(k=>k,k=>Expression(k,f)),bindings,proxies,
            new { camera.Fov,camera.Distance,camera.Perspective,play.Camera.OrthographicHeight,
                play.Camera.Near,play.Camera.Far,play.Plan.OutputWidth,play.Plan.OutputHeight });
    }
}
