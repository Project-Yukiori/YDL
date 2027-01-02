using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;
using static ModelProfile;

record CastMember(string Id, int Actor, string ModelSha256, string? Center = null, string? Gaze = null,
    string[]? EyeTracks = null, string? BlinkTrack = null, ContactRequest[]? Contacts = null);
record Plant(string Track, int Start, int End, double Tolerance);
record Shot(string Revision, string Scene, string Name, string Summary, int Start, int End, int PrerollStart,
    CastMember[] Cast, string[] Pending, Plant[] Plants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ShotAuditRequest? Audit = null);
record WorldPose(float[] Position, float[] Rotation);
record FaceValue(float Weight, int Previous, int? Next, int? HoldFrom, int? HoldThrough);
record ShotFrame(int Frame, Dictionary<string,WorldPose> World, Dictionary<string,FaceValue> Expressions,
    Dictionary<string,object> Bindings, Dictionary<string,object> Proxies, object Camera);

sealed class ShotState
{
    internal sealed record FrameExtras(
        Dictionary<int, float[]?> Gaze,
        Dictionary<int, ContactFrame[]> Contacts,
        Dictionary<int, PmmModelKeyframe> ModelStates,
        Dictionary<int, PmmAccessoryPose> Accessories);

    readonly Template scene;
    readonly Shot shot;
    readonly Dictionary<string,Func<PmmProjectPlayback,Pose>> bones = new();
    readonly Dictionary<string,(PmmMorphKeyframe[] Keys,MmdMorphMotionAdapter Read)> faces = new();
    readonly Dictionary<int,Contact[]> probes = new();

    readonly Dictionary<int, string> accessoryNames;
    public string AccessoryName(int index) => accessoryNames[index];

    public ShotState(Template scene, Shot shot, bool legacyNames)
    {
        accessoryNames = scene.Doc.Accessories.ToDictionary(a => (int)a.Index,
            a => legacyNames ? a.Name.Value : PmmText.Display(a.Name));
        this.scene = scene;
        this.shot = shot;
        Require(shot.Cast != null && shot.Cast.All(c => c != null), "incomplete or duplicate cast");
        var cast = shot.Cast!;
        Require(cast.Length==scene.Doc.Models.Count && cast.Select(c=>c.Id).Distinct().Count()==cast.Length &&
            cast.Select(c=>c.Actor).Distinct().Count()==cast.Length,"incomplete or duplicate cast");
        foreach (var c in cast)
        {
            Require(!string.IsNullOrWhiteSpace(c.Id) && scene.Models.ContainsKey(c.Actor),"invalid role");
            Require(ModelProfile.ModelHash(scene,c.Actor)==c.ModelSha256,"stale role model");
            string prefix = $"m{c.Actor}/";
            var tracks = scene.Tracks.Keys.Where(k=>k.StartsWith(prefix,StringComparison.Ordinal)).ToArray();
            foreach (string track in tracks)
            {
                var keys = scene.Tracks[track];
                if (keys[0] is PmmBoneKeyframe) bones.Add(track,Observation.Bone(scene,track));
                else if (!scene.IsAmbiguousMorph(track)) faces.Add(track,(keys.Cast<PmmMorphKeyframe>().ToArray(),MorphTiming.Evaluator(track,keys)));
            }
            foreach (var track in new[]{c.Center,c.Gaze})
                Require(track==null || tracks.Contains(track) && bones.ContainsKey(track),"invalid proxy");
            var eyes = c.EyeTracks ?? [];
            Require(eyes.All(k => k != null) && (c.BlinkTrack==null || eyes.Contains(c.BlinkTrack)) &&
                eyes.Distinct().Count()==eyes.Length,
                "invalid eye tracks");
            if (c.BlinkTrack != null)
                Require(!scene.IsAmbiguousMorph(c.BlinkTrack), "ambiguous PMX binding");
            foreach (var eye in eyes)
            {
                Require(!scene.IsAmbiguousMorph(eye), "ambiguous PMX binding");
                Require(tracks.Contains(eye) && faces.ContainsKey(eye), "invalid eye tracks");
            }
            var contacts = c.Contacts ?? [];
            foreach (var cq in contacts)
                Require(cq != null && cq.Source != null && cq.Point != null && cq.Axis != null && cq.TargetPoint != null,
                    "invalid arguments");
            var window = new ObservationRequest(c.Actor,tracks,shot.Start,shot.End);
            probes.Add(c.Actor,contacts.Select(q=>new Contact(scene,window,q)).ToArray());
        }
        Require(shot.Plants != null, "invalid planting window");
        foreach (var p in shot.Plants!)
            Require(p != null && p.Track != null && bones.ContainsKey(p.Track) && p.Start>=shot.Start && p.End>p.Start && p.End<=shot.End &&
                double.IsFinite(p.Tolerance) && p.Tolerance>=0,"invalid planting window");
    }

    public Vector3 Position(PmmProjectPlayback play, string track) => bones[track](play).World!.Value.Translation;
    internal Matrix4x4 WorldMatrix(PmmProjectPlayback play, string track) => bones[track](play).World!.Value;

    internal static PmmDocument KinematicCopy(PmmDocument doc) => new()
    {
        Version = doc.Version,
        AnsiCodePage = doc.AnsiCodePage,
        HeaderBytes = doc.HeaderBytes,
        OutputWidth = doc.OutputWidth,
        OutputHeight = doc.OutputHeight,
        TimelineWidth = doc.TimelineWidth,
        CameraFov = doc.CameraFov,
        PanelStates = doc.PanelStates,
        SelectedModelIndex = doc.SelectedModelIndex,
        Models = doc.Models,
        V1ModelNames = doc.V1ModelNames,
        Camera = doc.Camera,
        Light = doc.Light,
        SelectedAccessoryIndex = doc.SelectedAccessoryIndex,
        AccessoryHorizontalScroll = doc.AccessoryHorizontalScroll,
        AccessoryNames = doc.AccessoryNames,
        Accessories = doc.Accessories,
        CurrentFrame = doc.CurrentFrame,
        Settings = new()
        {
            Offset = doc.Settings.Offset,
            HorizontalScroll = doc.Settings.HorizontalScroll,
            HorizontalScrollThumb = doc.Settings.HorizontalScrollThumb,
            EditingMode = doc.Settings.EditingMode,
            CameraLookMode = doc.Settings.CameraLookMode,
            LoopEnabled = doc.Settings.LoopEnabled,
            BeginFrameEnabled = doc.Settings.BeginFrameEnabled,
            EndFrameEnabled = doc.Settings.EndFrameEnabled,
            BeginFrame = doc.Settings.BeginFrame,
            EndFrame = doc.Settings.EndFrame,
            AudioEnabled = doc.Settings.AudioEnabled,
            AudioPath = doc.Settings.AudioPath,
            VideoOffsetX = doc.Settings.VideoOffsetX,
            VideoOffsetY = doc.Settings.VideoOffsetY,
            VideoScale = doc.Settings.VideoScale,
            VideoPath = doc.Settings.VideoPath,
            VideoEnabledRaw = doc.Settings.VideoEnabledRaw,
            ImageOffsetX = doc.Settings.ImageOffsetX,
            ImageOffsetY = doc.Settings.ImageOffsetY,
            ImageScale = doc.Settings.ImageScale,
            ImagePath = doc.Settings.ImagePath,
            ImageEnabled = doc.Settings.ImageEnabled,
            InformationShown = doc.Settings.InformationShown,
            GridAndAxisShown = doc.Settings.GridAndAxisShown,
            GroundShadowShown = doc.Settings.GroundShadowShown,
            PreferredFps = doc.Settings.PreferredFps,
            ScreenCaptureMode = doc.Settings.ScreenCaptureMode,
            AccessoryIndexAfterModels = doc.Settings.AccessoryIndexAfterModels,
            GroundShadowBrightness = doc.Settings.GroundShadowBrightness,
            TranslucentGroundShadowEnabled = doc.Settings.TranslucentGroundShadowEnabled,
            PhysicsSimulationMode = 0,
            EdgeColorRgb = doc.Settings.EdgeColorRgb,
            BlackBackgroundEnabled = doc.Settings.BlackBackgroundEnabled,
            CameraLookAtModelIndex = doc.Settings.CameraLookAtModelIndex,
            CameraLookAtBoneIndex = doc.Settings.CameraLookAtBoneIndex,
            UnknownMatrix = doc.Settings.UnknownMatrix,
            FollowingLookAtRaw = doc.Settings.FollowingLookAtRaw,
            UnknownBooleanRaw = doc.Settings.UnknownBooleanRaw,
            PhysicsGroundEnabled = doc.Settings.PhysicsGroundEnabled,
            CurrentFrameText = doc.Settings.CurrentFrameText,
            SelectionTrailerFlag = doc.Settings.SelectionTrailerFlag,
            ModelSelections = doc.Settings.ModelSelections,
        },
        Gravity = doc.Gravity,
        SelfShadow = doc.SelfShadow,
        ParsedLength = doc.ParsedLength,
        BytesConsumed = doc.BytesConsumed,
        UnknownTail = doc.UnknownTail,
        Diagnostics = doc.Diagnostics,
    };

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

    public ShotFrame Sample(PmmProjectPlayback play) => SampleDetailed(play).Frame;

    internal (ShotFrame Frame, FrameExtras Extras) SampleDetailed(PmmProjectPlayback play)
    {
        int f = (int)play.CurrentFrame;
        var world = bones.ToDictionary(k=>k.Key,k=>World(k.Value(play).World!.Value));
        var bindings = new Dictionary<string,object>();
        var proxies = new Dictionary<string,object>();
        var gazeMap = new Dictionary<int, float[]?>();
        var contactMap = new Dictionary<int, ContactFrame[]>();
        var modelStateMap = new Dictionary<int, PmmModelKeyframe>();
        var accessoryMap = new Dictionary<int, PmmAccessoryPose>();

        foreach (var role in shot.Cast)
        {
            var m = scene.Doc.Models.Single(m=>m.Index==role.Actor);
            var active = PmmMotionAdapter.EvaluateDiscreteKeyframe(m.InitialModelKeyframe,m.ModelKeyframes,(uint)f);
            modelStateMap[role.Actor] = active;
            bindings[$"m{role.Actor}"] = new { m.ConstraintBoneIndices, m.OutsideParentSubjectBoneIndices,
                state = Clock.Event(active) };
            float[]? gaze = role.Gaze==null ? null : V(Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ,
                bones[role.Gaze](play).World!.Value)));
            var contacts = probes[role.Actor].Select(p=>p.Sample(play)).ToArray();
            gazeMap[role.Actor] = gaze;
            contactMap[role.Actor] = contacts;
            proxies[role.Id] = new
            {
                center = role.Center==null ? null : world[role.Center].Position,
                gaze,
                supports = shot.Plants.Where(p=>p.Track.StartsWith($"m{role.Actor}/",StringComparison.Ordinal) &&
                    p.Start<=f && f<p.End).Select(p=>p.Track).ToArray(),
                contacts
            };
        }
        foreach (var a in scene.Doc.Accessories)
        {
            string id = $"a{a.Index}";
            var pose = PmmTrackSampling.AccessoryAt(scene.Doc,a.Index,f);
            accessoryMap[a.Index] = pose;
            var parent = pose.ParentModelIndex<0 ? Matrix4x4.Identity :
                play.GetBoneWorldTransform(pose.ParentModelIndex,pose.ParentBoneIndex);
            world[id] = World(PmmAccessoryScene.WorldTransform(pose,parent));
            bindings[id] = new { value = AccessoryName(a.Index), pose.ParentModelIndex, pose.ParentBoneIndex,
                pose.Visible, pose.Opacity, pose.Scale, a.AddBlendEnabled };
        }
        world["camera"] = World(Observation.Camera(play).World!.Value);
        var camera = play.CameraPose;
        bindings["camera"] = new { camera.ParentModelIndex,camera.ParentBoneIndex,camera.IgnoreParentRotation };
        var frame = new ShotFrame(f,world,faces.Keys.ToDictionary(k=>k,k=>Expression(k,f)),bindings,proxies,
            new { camera.Fov,camera.Distance,camera.Perspective,play.Camera.OrthographicHeight,
                play.Camera.Near,play.Camera.Far,play.Plan.OutputWidth,play.Plan.OutputHeight });
        return (frame, new(gazeMap, contactMap, modelStateMap, accessoryMap));
    }
}
