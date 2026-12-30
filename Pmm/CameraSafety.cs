using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;
using static Workspace;

record Landmark(string Name, string Bone, float[] Local);
record Orbit(string Pivot, double From, double To, int Segments, float? Radius = null);
record CameraQuery(int Actor, int Start, int End, Landmark[] Points,
    double Margin = 0, Orbit? Orbit = null, int[]? VerifyFrames = null);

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
                (last.Frame==values[i].Frame || !cuts.Contains((int)last.Frame))) continue;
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
        var verify = r.VerifyFrames ?? [];
        Require(verify.Distinct().Count()==verify.Length && verify.All(f=>f>=r.Start && f<r.End),"invalid verification frame");
        if (r.Orbit is { } o)
            Require(anchors.Any(p=>p.Name==o.Pivot) && o.From is >= -360 and <=360 && o.To is >= -360 and <=360 &&
                o.From!=o.To && o.Segments is >=2 and <=3600 && (o.Radius==null || o.Radius>0 && float.IsFinite(o.Radius.Value)),
                "invalid orbit");
        var doc = Observation.ForPlayback(scene.Doc);
        using var play = scene.Playback(doc,bonesOnly:true);
        Require(r.End-1<=play.DurationFrames,"window exceeds playback");
        int width = play.Plan.OutputWidth, height = play.Plan.OutputHeight;
        var stage = new Stage(scene);
        var cuts = scope.Cuts ?? [];
        var current = new List<ViewSample>();
        var midpoints = new List<ViewSample>();
        var candidates = new List<ViewSample[]>();
        ViewSample[] At(PmmProjectPlayback p, double f)
        {
            var geometry = stage.Sample(p);
            Require(ContactGeometry.Slice(p,r.Actor)!=null,"subject hidden");
            var points = anchors.ToDictionary(a=>a.Name,a=>Vector3.Transform(a.local,a.read(p).World!.Value));
            var cam = p.Camera;
            var views = new List<ViewSample>
            {
                new CameraView(geometry,cam,width,height).Sample(f,null,p.CameraPose.ParentModelIndex<0 ? Math.Abs(p.CameraPose.Distance) : null,points,r.Margin)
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
                    views.Add(new CameraView(geometry,candidate,width,height).Sample(f,angle,delta.Length(),points,r.Margin));
                }
            }
            return views.ToArray();
        }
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
            if (verify.Contains(f))
            {
                using var fresh = scene.Playback(doc,bonesOnly:true);
                fresh.Seek(f);
                Require(Encode(samples).SequenceEqual(Encode(At(fresh,f))),"seek disagrees with advance");
            }
            current.Add(samples[0]);
            if (samples.Length>1) candidates.Add(samples[1..]);
        }
        var actual = current.ToArray();
        var pathSamples = current.Concat(midpoints).OrderBy(v=>v.Frame).ToArray();
        inspect?.Invoke(pathSamples);
        var all = pathSamples.Concat(candidates.SelectMany(c=>c)).ToArray();
        var rays = all.SelectMany(v=>v.Points).ToArray();
        int wallViews = all.Count(v=>v.Walls.Length>0);
        int rayCast = rays.Count(p=>p.Visibility!="not cast");
        int rayBlocked = rays.Count(p=>p.Visibility=="blocked");
        int rayUncertain = rays.Count(p=>p.Visibility=="unknown");
        int rayClipped = rays.Count(p=>p.Visibility=="not cast");
        bool substitutedSavedLight = doc!=scene.Doc;
        var report = new
        {
            revision, request = r, width, height, cuts, verified = verify,
            substitutedSavedLight, warning = substitutedSavedLight ? Observation.StartupLightWarning : null,
            sampling = new { fps = 30, frameStep = 1, midpointStep = .5, angleStep = r.Orbit is {} path ? (path.To-path.From)/path.Segments : (double?)null },
            units = "PMX world units, left-handed +Z camera, vertical degrees, fractional margins left top right bottom",
            unknown = new[] {"between samples","unproven mesh interiors","physics","effects, lighting and final pixels"},
            counts = new { views = all.Length, wallViews,
                cast = rayCast, blocked = rayBlocked,
                uncertain = rayUncertain, clipped = rayClipped },
            ranges = Ranges(pathSamples,cuts), current, midpoints,
            pointRanges = anchors.Select((p,i)=>new { p.Name, ranges = Ranges(actual,cuts,i) }),
            orbits = candidates.Select(views=>new { frame = views[0].Frame, ranges = Ranges(views,cuts), views })
        };
        var summary = new
        {
            revision, actor = r.Actor, start = r.Start, end = r.End, width, height,
            pointCount = anchors.Length, viewCount = all.Length,
            availableViews = all.Count(v=>v.State=="available"),
            blockedViews = all.Count(v=>v.State=="blocked"),
            unknownViews = all.Count(v=>v.State=="unknown"),
            wallViews, rayCast, rayBlocked, rayUncertain, rayClipped,
            orbitFrameCount = candidates.Count, verifiedCount = verify.Length,
            substitutedSavedLight
        };
        return new(report, summary);
    }
}
