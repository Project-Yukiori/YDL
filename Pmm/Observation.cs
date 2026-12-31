using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

record ObservationRequest(int Actor, string[] Tracks, int Start, int End, bool Detail = false,
    string? RelativeTo = null, double? RapidDegreesPerFrame = null, int[]? VerifyFrames = null,
    Region[]? Regions = null, Correction[]? Corrections = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    RhythmRequest? Rhythm = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ContactRequest? Contact = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    PoseIntentRequest? PoseIntent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    MorphSafetyRequest? MorphSafety = null);

static class Observation
{
    // Playback addresses PMM slots. A PMX parent may have no PMM binding.
    internal static Func<PmmProjectPlayback, Pose> Bone(Template scene, string id) =>
        Bone(scene,id,out _);

    internal static Func<PmmProjectPlayback, Pose> Bone(Template scene, string id,out int? parentSlot)
    {
        var model = scene.Doc.Models.Single(m => id.StartsWith($"m{m.Index}/b", StringComparison.Ordinal));
        int index = int.Parse(id.AsSpan(id.IndexOf('b') + 1));
        int actor = model.Index;
        int parent = scene.Models[actor].Model.Bones[scene.Bound(id).PmxIndex].ParentIndex;
        int? slot = parent < 0 ? null : Enumerable.Range(0, model.BoneNames.Count)
            .Where(i => scene.Bound($"m{actor}/b{i}").PmxIndex == parent).Cast<int?>().SingleOrDefault();
        parentSlot=slot;
        return p =>
        {
            var world = p.GetBoneWorldTransform(actor, index);
            Matrix4x4? local = parent < 0 ? world : null;
            if (slot is int s && Matrix4x4.Invert(p.GetBoneWorldTransform(actor, s), out var inverse))
                local = world * inverse;
            return new(world, local);
        };
    }

    internal static Pose Camera(PmmProjectPlayback playback)
    {
        var view = playback.Camera;
        var lens = playback.CameraPose;
        return new(Matrix4x4.CreateWorld(view.Eye, view.Eye - view.Target, view.Up),
            Distance: lens.Distance, Fov: lens.Fov, Perspective: lens.Perspective);
    }

    static Func<PmmProjectPlayback, Pose> Reader(Template scene, string id)
    {
        if (id == "camera") return Camera;
        var keys = scene.Tracks[id];
        if (keys[0] is PmmBoneKeyframe) return Bone(scene, id);
        var morph = MorphTiming.Evaluator(id, keys);
        return p => new(Weight: morph.Evaluate(p.CurrentFrame)[0]);
    }

    internal const string StartupLightWarning =
        "Zero saved light direction replaced in memory by initial light key for playback startup only. Lighting unverified.";

    // Saved editor lighting is consumed once by the constructor, before the first Seek.
    // Supply a valid initial direction only for this unused view. Keep all light keys intact.
    internal static PmmDocument ForPlayback(PmmDocument doc)
    {
        if (doc.Light.Direction != Vector3.Zero) return doc;
        float length2 = doc.Light.InitialKeyframe.Direction.LengthSquared();
        Require(float.IsFinite(length2) && length2 >= 1e-12f, "invalid initial light direction");
        return WithInitialLight(doc);
    }

    static PmmDocument WithInitialLight(PmmDocument doc) => new()
    {
        AnsiCodePage = doc.AnsiCodePage, Models = doc.Models, Camera = doc.Camera, CameraFov = doc.CameraFov,
        OutputWidth = doc.OutputWidth, OutputHeight = doc.OutputHeight, CurrentFrame = doc.CurrentFrame,
        Accessories = doc.Accessories, Gravity = doc.Gravity, SelfShadow = doc.SelfShadow, Settings = doc.Settings,
        Light = new()
        {
            InitialKeyframe = doc.Light.InitialKeyframe, Keyframes = doc.Light.Keyframes,
            Color = doc.Light.Color, Direction = doc.Light.InitialKeyframe.Direction
        }
    };

    static object States(PmmModel actor, ObservationRequest request)
    {
        var first = PmmMotionAdapter.EvaluateDiscreteKeyframe(actor.InitialModelKeyframe,
            actor.ModelKeyframes, (uint)request.Start);
        var changes = actor.ModelKeyframes.Where(k => k.Frame > request.Start && k.Frame < request.End)
            .OrderBy(k => k.Frame).Prepend(first);
        return new
        {
            actor.ConstraintBoneIndices, actor.OutsideParentSubjectBoneIndices,
            keys = changes.Select(k => new { k.Frame, state = Clock.Event(k) })
        };
    }

    internal sealed record Outcome(object Report, object Summary);

    public static object Read(Template scene, Scope scope, string revision, ObservationRequest request) =>
        ReadDetailed(scene, scope, revision, request).Report;

    internal static Outcome ReadDetailed(Template scene, Scope scope, string revision, ObservationRequest request)
    {
        var actor = scene.Doc.Models.SingleOrDefault(m => m.Index == request.Actor)
            ?? throw new InvalidDataException("unknown actor");
        var ids = request.Tracks;
        if (ids is null) throw new InvalidDataException("invalid observation tracks");
        Require(ids.Length > 0 && ids.Distinct().Count() == ids.Length && ids.All(id =>
            id == "camera" || id is not null && id.StartsWith($"m{actor.Index}/", StringComparison.Ordinal) &&
            scene.Tracks.ContainsKey(id)), "invalid observation tracks");
        Require(request.Start >= 0 && request.End > request.Start, "invalid observation window");
        var checks = request.VerifyFrames ?? [];
        Require(checks.Distinct().Count() == checks.Length && checks.All(f => f >= request.Start &&
            f < request.End), "invalid verification frame");
        if (request.RapidDegreesPerFrame is double rate)
            Require(double.IsFinite(rate) && rate > 0, "invalid rapid threshold");
        if (request.RelativeTo is string target)
            Require(scene.Tracks.TryGetValue(target, out var track) && track[0] is PmmBoneKeyframe,
                "invalid reference bone");
        if (request.MorphSafety != null)
            MorphSafety.ValidateRequest(request.MorphSafety);

        var profile = ModelProfile.Measure(scene, actor, request);
        var doc = ForPlayback(scene.Doc);
        using var playback = scene.Playback(doc, bonesOnly: true);
        Require(request.End - 1 <= playback.DurationFrames, "window exceeds playback");
        var reference = request.RelativeTo == null ? null : Bone(scene, request.RelativeTo);
        var rhythm = request.Rhythm == null ? null : new Rhythm(scene, request, request.Rhythm);
        var contact = request.Contact == null ? null : new Contact(scene, request, request.Contact);
        var intent = request.PoseIntent == null ? null : new PoseIntent(scene, revision, request, request.PoseIntent);
        var readers = ids.Select(id => Reader(scene, id)).ToArray();
        var traces = ids.Select(id => new MotionTrace(id, request)).ToArray();
        var cuts = (scope.Cuts ?? []).ToHashSet();
        var verified = new List<object>();
        bool verifiedAllEqual = true;
        var verify = checks.ToHashSet();
        for (int f = request.Start; f < request.End; f++)
        {
            if (f == request.Start) playback.Seek(f);
            else playback.Advance(f, 1.0 / 30);
            var origin = reference?.Invoke(playback);
            var poses = readers.Select(read => read(playback)).ToArray();
            rhythm?.Add(poses);
            var measurement = contact?.Sample(playback);
            if (measurement != null) contact!.Add(measurement, verify.Contains(f));
            var sample = intent?.Sample(playback);
            if (sample != null) intent!.Add(sample, cuts.Contains(f - 1));
            if (verify.Contains(f))
            {
                using var fresh = scene.Playback(doc, bonesOnly: true);
                fresh.Seek(f);
                bool equal = origin == reference?.Invoke(fresh) && poses.SequenceEqual(readers.Select(read => read(fresh)));
                if (contact != null) equal &= measurement == contact.Sample(fresh);
                if (intent != null)
                {
                    var independent = intent.Sample(fresh);
                    equal &= sample!.Pose == independent.Pose &&
                        Workspace.Encode(sample).AsSpan().SequenceEqual(Workspace.Encode(independent));
                }
                verifiedAllEqual &= equal;
                verified.Add(new { frame = f, equal });
            }
            for (int i = 0; i < ids.Length; i++)
                traces[i].Add(f, poses[i], origin?.World?.Translation, ids[i] == "camera" && cuts.Contains(f - 1));
        }
        bool substitutedSavedLight = doc != scene.Doc;
        object? morphSafety = request.MorphSafety == null
            ? null
            : MorphSafety.AuditTimeline(scene, actor, request.Start, request.End, request.MorphSafety);
        var report = new
        {
            revision, request, profile, verified, locks = scope.Locks, states = States(actor, request),
            partialCuts = ids.Contains("camera") ? cuts.Where(f => f == request.Start - 1 || f == request.End - 1) : [],
            substitutedSavedLight,
            warning = substitutedSavedLight ? StartupLightWarning : null,
            doc.Settings.PhysicsSimulationMode,
            time = new { fps = 30, window = "[start,end)", sampling = "integer Seek(start) then Advance; verifyFrames use independent Seek" },
            coordinates = "MMD left-handed Y up, PMX units; world xyz and quaternion xyzw, camera +Z forward; local relative to PMX parent",
            units = "per frame, PMX units, degrees, morph weights; acceleration per frame squared",
            stage = "Yukiori playback including IK and outside parents; morph weights sampled before deformation",
            unknown = new[] { contact == null ? "contact" : "unprobed contact", "physics", "lighting", "visibility and occlusion", "audio alignment", "intent" },
            traces = traces.Select(t => t.Report()).ToArray()
        };
        object full = morphSafety == null
            ? intent != null
                ? new { observation = report, poseIntent = intent.Report(), contact = contact?.Report(), rhythm = rhythm?.Report() }
                : contact != null
                    ? new { observation = report, contact = contact.Report(), rhythm = rhythm?.Report() }
                    : rhythm == null ? report : new { observation = report, rhythm = rhythm.Report() }
            : intent != null
                ? new { observation = report, poseIntent = intent.Report(), contact = contact?.Report(), rhythm = rhythm?.Report(), morphSafety }
                : contact != null
                    ? new { observation = report, contact = contact.Report(), rhythm = rhythm?.Report(), morphSafety }
                    : rhythm != null
                        ? new { observation = report, rhythm = rhythm.Report(), morphSafety }
                        : new { observation = report, morphSafety };
        object summary = morphSafety == null
            ? new
            {
                revision, actor = request.Actor, start = request.Start, end = request.End,
                frameCount = request.End - request.Start, trackCount = ids.Length,
                verifiedCount = verified.Count, verifiedAllEqual,
                substitutedSavedLight, physicsSimulationMode = doc.Settings.PhysicsSimulationMode,
                hasRhythm = rhythm != null, hasContact = contact != null, hasPoseIntent = intent != null
            }
            : new
            {
                revision, actor = request.Actor, start = request.Start, end = request.End,
                frameCount = request.End - request.Start, trackCount = ids.Length,
                verifiedCount = verified.Count, verifiedAllEqual,
                substitutedSavedLight, physicsSimulationMode = doc.Settings.PhysicsSimulationMode,
                hasRhythm = rhythm != null, hasContact = contact != null, hasPoseIntent = intent != null,
                hasMorphSafety = true
            };
        return new(full, summary);
    }
}
