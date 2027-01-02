using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

record Landmark(string Name, string Bone, float[] Local);
record Orbit(string Pivot, double From, double To, int Segments, float? Radius = null);
record CameraQuery(int Actor, int Start, int End, Landmark[] Points,
    double Margin = 0, Orbit? Orbit = null, int[]? VerifyFrames = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? IgnoreActors = null,
    bool IgnoreSelfActor = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Step = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? Frames = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CameraCraftRequest? Craft = null);

static class CameraSafety
{
    public static int[] Cuts(Template t,Scope scope)
    {
        var camera = t.Tracks["camera"];
        return camera.Zip(camera.Skip(1)).Where(p=>p.Second.Frame-p.First.Frame==1)
            .Select(p=>p.First.Frame).Union(scope.Cuts??[]).Order().ToArray();
    }

    static IEnumerable<object> Ranges(ViewSample[] values, int[] cuts, int? point = null)
    {
        string State(ViewSample v) => point is int i ?
            v.Points[i].Framing+"/"+v.Points[i].Visibility : v.State;
        int first = 0;
        for (int i=1;i<=values.Length;i++)
        {
            var last = values[i-1];
            if (i<values.Length && State(last)==State(values[i]) &&
                (last.Frame==values[i].Frame ||
                 !cuts.Any(c => c >= (int)Math.Floor(last.Frame) && c < (int)Math.Ceiling(values[i].Frame)))) continue;
            var start = values[first];
            yield return new { start = start.Frame, end = i<values.Length && values[i].Frame!=last.Frame ? values[i].Frame : last.Frame+1, from = start.Angle, to = last.Angle,
                state = State(start), samples = i-first };
            first = i;
        }
    }

    internal sealed record Outcome(object Report, object Summary);

    public static object Read(Template scene, Scope scope, string revision, CameraQuery r, Action<ViewSample[]>? inspect = null) =>
        ReadDetailed(scene, scope, revision, r, inspect).Report;

    internal static Outcome ReadDetailed(Template scene, Scope scope, string revision, CameraQuery r, Action<ViewSample[]>? inspect = null)
    {
        Require(r.Start>=0 && r.End>r.Start && r.Margin>=0 && r.Margin<.5,"invalid window or margin");
        if (r.Points is null) throw new InvalidDataException("invalid subject or duplicate points");
        Require(scene.Models.ContainsKey(r.Actor) && r.Points.Length>0 &&
            r.Points.All(p=>p is not null) && r.Points.Select(p=>p.Name).Distinct().Count()==r.Points.Length,"invalid subject or duplicate points");
        var anchors = r.Points.Select(p =>
        {
            if (p is null || string.IsNullOrWhiteSpace(p.Name) || p.Bone is null || p.Local is null)
                throw new InvalidDataException("invalid landmark");
            Require(p.Bone.StartsWith($"m{r.Actor}/",StringComparison.Ordinal) &&
                scene.Tracks.TryGetValue(p.Bone,out var keys) && keys[0] is PmmBoneKeyframe &&
                p.Local.Length==3 && p.Local.All(float.IsFinite),"invalid landmark");
            return (p.Name, local:new Vector3(p.Local), read:Observation.Bone(scene,p.Bone));
        }).ToArray();
        if (r.IgnoreActors != null)
            Require(r.IgnoreActors.Distinct().Count() == r.IgnoreActors.Length &&
                r.IgnoreActors.All(a => scene.Models.ContainsKey(a)), "invalid ignored actor");
        Require(r.Step == null || r.Frames == null, "step and frames are mutually exclusive");
        if (r.Step is int step)
            Require(step >= 1, "invalid step");
        if (r.Frames is int[] frames)
            Require(frames.Length > 0 && frames.Distinct().Count() == frames.Length &&
                frames.All(f => f >= r.Start && f < r.End), "invalid frames");
        bool subsampled = (r.Step is > 1) || r.Frames != null;
        var verify = r.VerifyFrames ?? [];
        if (r.Frames != null)
        {
            var sampledSet = new HashSet<int>(r.Frames);
            Require(verify.Distinct().Count() == verify.Length && verify.All(sampledSet.Contains), "invalid verification frame");
        }
        else if (r.Step is int stepValue && stepValue > 1)
        {
            Require(verify.Distinct().Count() == verify.Length &&
                verify.All(f => f >= r.Start && f < r.End && ((long)f - r.Start) % stepValue == 0), "invalid verification frame");
        }
        else
        {
            Require(verify.Distinct().Count() == verify.Length && verify.All(f => f >= r.Start && f < r.End), "invalid verification frame");
        }
        if (r.Orbit is { } o)
            Require(anchors.Any(p=>p.Name==o.Pivot) && o.From is >= -360 and <=360 && o.To is >= -360 and <=360 &&
                o.From!=o.To && o.Segments is >=2 and <=3600 && (o.Radius==null || o.Radius>0 && float.IsFinite(o.Radius.Value)),
                "invalid orbit");
        if (r.Craft != null)
            CameraCraftAudit.ValidateRequest(r.Craft);
        var doc = Observation.ForPlayback(scene.Doc);
        using var play = scene.Playback(doc,bonesOnly:true);
        Require(r.End-1<=play.DurationFrames,"window exceeds playback");
        int width = play.Plan.OutputWidth, height = play.Plan.OutputHeight;
        var stage = new Stage(scene);
        var cuts = scope.Cuts ?? [];
        HashSet<string>? ignoreIds = null;
        if (r.IgnoreSelfActor || (r.IgnoreActors is { Length: > 0 }))
        {
            ignoreIds = new HashSet<string>(StringComparer.Ordinal);
            if (r.IgnoreSelfActor) ignoreIds.Add($"m{r.Actor}");
            if (r.IgnoreActors != null)
                foreach (int actorId in r.IgnoreActors) ignoreIds.Add($"m{actorId}");
        }
        var current = new List<ViewSample>();
        var midpoints = new List<ViewSample>();
        var candidates = new List<ViewSample[]>();
        var craftSamples = r.Craft == null ? null : new List<CameraCraftFrameSample>();
        static (Vector3? Min, Vector3? Max) ComputeActorWorldAabb(PmmProjectPlayback p, int actor)
        {
            if (ContactGeometry.Slice(p, actor) is not { } slice)
                return (null, null);
            int vertexCount = slice.Model.Vertices.Count;
            if (vertexCount == 0)
                return (null, null);
            var surface = p.Frame.Surface.Snapshot;
            var world = surface.World;
            var min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            bool any = false;
            for (int i = 0; i < vertexCount; i++)
            {
                var pos = Vector3.Transform(surface.Vertices[slice.Vertex + i].Position, world);
                if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z))
                    continue;
                min = Vector3.Min(min, pos);
                max = Vector3.Max(max, pos);
                any = true;
            }
            return any ? (min, max) : (null, null);
        }
        ViewSample[] At(PmmProjectPlayback p, double f)
        {
            var geometry = stage.Sample(p);
            Require(ContactGeometry.Slice(p,r.Actor)!=null,"subject hidden");
            var points = anchors.ToDictionary(a=>a.Name,a=>Vector3.Transform(a.local,a.read(p).World!.Value));
            var cam = p.Camera;
            var views = new List<ViewSample>
            {
                new CameraView(geometry,cam,width,height,ignoreIds).Sample(f,null,p.CameraPose.ParentModelIndex<0 ? Math.Abs(p.CameraPose.Distance) : null,points,r.Margin)
            };
            if (double.IsInteger(f) && r.Orbit is { } orbit)
            {
                var center = points[orbit.Pivot];
                var delta = cam.Eye-center;
                Require(float.IsFinite(delta.LengthSquared()) && delta.LengthSquared()>0,"eye equals orbit pivot");
                if (orbit.Radius is float radius) delta = Vector3.Normalize(delta)*radius;
                for (int i=0;i<=orbit.Segments;i++)
                {
                    double angle = i==orbit.Segments ? orbit.To : orbit.From+(orbit.To-orbit.From)*i/orbit.Segments;
                    var turn = Matrix4x4.CreateRotationY((float)(angle*Math.PI/180));
                    var candidate = cam with { Eye = center+Vector3.TransformNormal(delta,turn),
                        Target = center, Up = Vector3.TransformNormal(cam.Up,turn) };
                    views.Add(new CameraView(geometry,candidate,width,height,ignoreIds).Sample(f,angle,delta.Length(),points,r.Margin));
                }
            }
            return views.ToArray();
        }
        var verifySet = verify.Length > 0 ? new HashSet<int>(verify) : null;
        if (subsampled)
        {
            int[] sampledFrames = r.Frames != null
                ? r.Frames.Order().ToArray()
                : Enumerable.Range(0, (int)(((long)r.End - r.Start + r.Step!.Value - 1) / r.Step!.Value))
                    .Select(i => (int)(r.Start + (long)i * r.Step!.Value)).ToArray();
            foreach (int f in sampledFrames)
            {
                play.Seek(f);
                var samples = At(play, f);
                if (craftSamples != null)
                {
                    var (aabbMin, aabbMax) = ComputeActorWorldAabb(play, r.Actor);
                    craftSamples.Add(new CameraCraftFrameSample(f, play.Camera, play.CameraPose, aabbMin, aabbMax));
                }
                if (verifySet != null && verifySet.Contains(f))
                {
                    using var fresh = scene.Playback(doc, bonesOnly: true);
                    fresh.Seek(f);
                    Require(Encode(samples).SequenceEqual(Encode(At(fresh, f))), "seek disagrees with advance");
                }
                current.Add(samples[0]);
                if (samples.Length > 1) candidates.Add(samples[1..]);
            }
        }
        else
        {
            for (int f=r.Start;f<r.End;f++)
            {
                if (f==r.Start) play.Seek(f);
                else if (cuts.Contains(f-1)) play.Advance(f,1d/30);
                else
                {
                    play.Advance(f-.5,1d/60);
                    midpoints.Add(At(play,f-.5).Single());
                    play.Advance(f,1d/60);
                }
                var samples = At(play,f);
                if (craftSamples != null)
                {
                    var (aabbMin, aabbMax) = ComputeActorWorldAabb(play, r.Actor);
                    craftSamples.Add(new CameraCraftFrameSample(f, play.Camera, play.CameraPose, aabbMin, aabbMax));
                }
                if (verifySet != null && verifySet.Contains(f))
                {
                    using var fresh = scene.Playback(doc,bonesOnly:true);
                    fresh.Seek(f);
                    Require(Encode(samples).SequenceEqual(Encode(At(fresh,f))),"seek disagrees with advance");
                }
                current.Add(samples[0]);
                if (samples.Length>1) candidates.Add(samples[1..]);
            }
        }
        CameraCraftOutcome? craftOutcome = r.Craft == null
            ? null
            : CameraCraftAudit.Evaluate(scene, scope, r.Actor, r.Start, r.End, craftSamples!, width, height, Cuts(scene, scope), r.Craft);
        var actual = current.ToArray();
        var pathSamples = current.Concat(midpoints).OrderBy(v=>v.Frame).ToArray();
        inspect?.Invoke(pathSamples);
        var all = pathSamples.Concat(candidates.SelectMany(c=>c)).ToArray();
        var rays = all.SelectMany(v=>v.Points).ToArray();
        string selfId = $"m{r.Actor}";
        bool IsSelfBlocked(Sight s) => s.Hits.Any(h => h.State == "opaque" && h.Id == selfId);
        bool IsEnvironmentBlocked(Sight s) => s.Hits.Any(h => h.State == "opaque" && h.Id != selfId);
        int wallViews = all.Count(v=>v.Walls.Length>0);
        int rayCast = rays.Count(p=>p.Visibility!="not cast");
        int rayBlocked = rays.Count(p=>p.Visibility=="blocked");
        int raySelfBlocked = rays.Count(IsSelfBlocked);
        int rayEnvironmentBlocked = rays.Count(IsEnvironmentBlocked);
        int rayUncertain = rays.Count(p=>p.Visibility=="unknown");
        int rayClipped = rays.Count(p=>p.Visibility=="not cast");
        bool substitutedSavedLight = doc!=scene.Doc;
        var sampling = new
        {
            fps = 30,
            frameStep = r.Frames != null ? (int?)null : (r.Step ?? 1),
            midpointStep = subsampled ? (double?)null : 0.5,
            angleStep = r.Orbit is { } path ? (path.To - path.From) / path.Segments : (double?)null
        };
        const string units = "PMX world units, left-handed +Z camera, vertical degrees, fractional margins left top right bottom";
        var unknown = new[] {"between samples","unproven mesh interiors","physics","effects, lighting and final pixels"};
        var counts = new
        {
            views = all.Length, wallViews,
            cast = rayCast, blocked = rayBlocked,
            uncertain = rayUncertain, clipped = rayClipped
        };
        var ranges = Ranges(pathSamples,cuts);
        var pointRanges = anchors.Select((p, i) =>
        {
            var ptRays = actual.Select(v => v.Points[i]).ToArray();
            return new
            {
                p.Name,
                blocked = ptRays.Count(s => s.Visibility == "blocked"),
                selfBlocked = ptRays.Count(IsSelfBlocked),
                environmentBlocked = ptRays.Count(IsEnvironmentBlocked),
                ranges = Ranges(actual, cuts, i)
            };
        });
        var orbits = candidates.Select(views=>new { frame = views[0].Frame, ranges = Ranges(views,cuts), views });
        int availableViews = all.Count(v=>v.State=="available");
        int blockedViews = all.Count(v=>v.State=="blocked");
        int unknownViews = all.Count(v=>v.State=="unknown");
        object report = craftOutcome == null
            ? new
            {
                revision, request = r, width, height, cuts, verified = verify,
                substitutedSavedLight, warning = substitutedSavedLight ? Observation.StartupLightWarning : null,
                sampling, units, unknown, counts,
                selfBlocked = raySelfBlocked, environmentBlocked = rayEnvironmentBlocked,
                ranges, current, midpoints, pointRanges, orbits
            }
            : new
            {
                revision, request = r, width, height, cuts, verified = verify,
                substitutedSavedLight, warning = substitutedSavedLight ? Observation.StartupLightWarning : null,
                sampling, units, unknown, counts,
                selfBlocked = raySelfBlocked, environmentBlocked = rayEnvironmentBlocked,
                ranges, current, midpoints, pointRanges, orbits,
                craft = craftOutcome.Report
            };
        object summary = craftOutcome == null
            ? new
            {
                revision, actor = r.Actor, start = r.Start, end = r.End, width, height,
                pointCount = anchors.Length, viewCount = all.Length,
                availableViews, blockedViews, unknownViews,
                wallViews, rayCast, rayBlocked, rayUncertain, rayClipped,
                orbitFrameCount = candidates.Count, verifiedCount = verify.Length,
                substitutedSavedLight
            }
            : new
            {
                revision, actor = r.Actor, start = r.Start, end = r.End, width, height,
                pointCount = anchors.Length, viewCount = all.Length,
                availableViews, blockedViews, unknownViews,
                wallViews, rayCast, rayBlocked, rayUncertain, rayClipped,
                orbitFrameCount = candidates.Count, verifiedCount = verify.Length,
                substitutedSavedLight,
                hasCraft = true,
                craftSummary = craftOutcome.Summary
            };
        return new(report, summary);
    }
}
