using System.Numerics;
using Yukiori.Core;
using static Template;

record SightHit(string Id, string Material, int Face, double Distance, bool Front, float? Alpha, string State);
record Sight(string Name, ContactPoint World, double Depth, double[]? Margins, string Framing,
    string Visibility, SightHit[] Hits);
record Obstacle(string Id, int Face, string Kind);
record ViewSample(double Frame, double? Angle, ContactPoint Eye, ContactPoint Forward, ContactPoint Up, double? Radius, float? Fov, float Height,
    float Near, float Far, string State, Sight[] Points, Obstacle[] Walls, string[] Missing);

sealed class CameraView
{
    readonly StageFrame stage;
    readonly SceneCamera camera;
    readonly IReadOnlySet<string>? ignoreIds;
    readonly Matrix4x4 projection;
    readonly ContactPoint eye, forward, right, up;
    readonly double halfWidth, halfHeight;

    public CameraView(StageFrame stage, SceneCamera camera, int width, int height,
        IReadOnlySet<string>? ignoreIds = null)
    {
        this.stage = stage;
        this.camera = camera;
        this.ignoreIds = ignoreIds;
        projection = camera.ViewProjection(width,height);
        Require(camera.LeftHanded && camera.ProjectionJitterPixels == Vector2.Zero,"unsupported projection");
        eye = ContactPoint.From(camera.Eye);
        forward = (ContactPoint.From(camera.Target)-eye).Unit();
        right = ContactPoint.From(camera.Up).Cross(forward).Unit();
        up = forward.Cross(right);
        halfHeight = camera.VerticalFovDegrees is float f ? camera.Near*Math.Tan(f*Math.PI/360) : camera.OrthographicHeight/2;
        halfWidth = halfHeight*width/height;
    }

    // Separating axes of the triangle and finite near rectangle (zero box depth).
    bool NearBox(ContactTriangle t, double halfDepth)
    {
        var center = eye+forward*(camera.Near-halfDepth);
        bool Apart(ContactPoint axis)
        {
            double r = halfWidth*Math.Abs(axis.Dot(right))+halfHeight*Math.Abs(axis.Dot(up))+halfDepth*Math.Abs(axis.Dot(forward));
            double x = axis.Dot(t.A-center), y = axis.Dot(t.B-center), z = axis.Dot(t.C-center);
            return x>r && y>r && z>r || x< -r && y< -r && z< -r;
        }
        bool Separates(ContactPoint e) => Apart(e.Cross(right)) || Apart(e.Cross(up)) || Apart(e.Cross(forward));
        return !Apart(forward) && !Apart(up) && !Apart(right) && !Apart(t.Normal()) &&
            !Separates(t.B-t.A) && !Separates(t.C-t.B) && !Separates(t.A-t.C);
    }

    static SightHit? Intersect(StageFace item, ContactPoint origin, ContactPoint target)
    {
        var t = item.Face;
        var a = t.B-t.A; var b = t.C-t.A; var d = origin-t.A;
        // Parameterize the finite segment to avoid treating its endpoint as a blocker.
        var ray = target-origin;
        if (t.Normal().Dot(target-t.A)==0) return null;
        var cross = ray.Cross(b);
        double det = a.Dot(cross);
        if (det == 0) return null;
        double u = d.Dot(cross)/det;
        double v = ray.Dot(d.Cross(a))/det;
        if (u<0 || v<0 || u+v>1) return null;
        double distance = b.Dot(d.Cross(a))/det;
        if (distance<0 || distance>=1) return null;
        var m = item.Material;
        var uv = item.A*(float)(1-u-v)+item.B*(float)u+item.C*(float)v;
        float alpha = m.Alpha(uv);
        string state = det<0 && !m.Both ? "back" : m.Uncertain ? "unknown" :
            alpha <= 0 || alpha < m.Cutoff ? "hole" : alpha < 1 ? "unknown" : "opaque";
        return new(m.Id,m.Name,t.Index,distance*ray.Length(),det>0,m.Uncertain ? null : alpha,state);
    }

    public Sight FramePoint(string name, Vector3 point, double margin)
    {
        var world = ContactPoint.From(point);
        var offset = world-eye;
        double depth = offset.Dot(forward);
        double[]? edges = null;
        if (depth>0)
        {
            var h = Vector4.Transform(new Vector4(point,1),projection);
            double x = .5+.5*h.X/h.W, y = .5-.5*h.Y/h.W;
            Require(double.IsFinite(x) && double.IsFinite(y),"invalid projection");
            edges = [x,y,1-x,1-y];
        }
        string framing = depth<=0 ? "behind" : depth<camera.Near ? "near" : depth>camera.Far ? "far" :
            edges!.Min()<0 ? "outside" : edges!.Min()<margin ? "margin" : "inside";
        return new(name,world,depth,edges,framing,"not cast",[]);
    }

    Sight Trace(string name, Vector3 point, double margin)
    {
        var projected = FramePoint(name,point,margin);
        if (projected.Framing is not ("inside" or "margin")) return projected;
        var world = projected.World;
        var offset = world-eye;
        var ray = camera.VerticalFovDegrees == null ? forward : offset.Unit();
        double length = (projected.Depth-camera.Near)/ray.Dot(forward);
        var start = world-ray*length;
        var hits = new List<SightHit>();
        foreach (var face in stage.Faces)
        {
            if (ignoreIds != null && ignoreIds.Contains(face.Material.Id)) continue;
            if (Intersect(face,start,world) is { } hit) hits.Add(hit);
        }
        string visibility = hits.Any(h=>h.State=="opaque") ? "blocked" :
            hits.Any(h=>h.State=="unknown") || stage.Missing.Count>0 ? "unknown" : "clear";
        return projected with { Visibility = visibility, Hits = hits.OrderBy(h=>h.Distance).ToArray() };
    }

    public ViewSample Sample(double frame, double? angle, double? radius, Dictionary<string,Vector3> points, double margin)
    {
        var walls = new List<Obstacle>();
        var missing = new List<string>(stage.Missing);
        foreach (var body in stage.Bodies)
            if (body.Inside(eye) is { } obstacle)
            {
                if (obstacle.Kind=="inside") walls.Add(obstacle);
                else missing.Add(obstacle.Id+" unknown interior");
            }
        foreach (var item in stage.Faces)
        {
            var face = item.Face;
            if (!NearBox(face,camera.Near/2)) continue;
            string kind = face.Closest(eye)==eye ? "eye" : NearBox(face,0) ? "near plane" : "near clearance";
            walls.Add(new(item.Material.Id,face.Index,kind));
        }
        var sights = points.Select(p=>Trace(p.Key,p.Value,margin)).ToArray();
        string state = walls.Count>0 || sights.Any(p=>p.Framing!="inside" || p.Visibility=="blocked") ? "blocked" :
            missing.Count>0 || sights.Any(p=>p.Visibility=="unknown") ? "unknown" : "available";
        return new(frame,angle,eye,forward,up,radius,camera.VerticalFovDegrees,camera.OrthographicHeight,
            camera.Near,camera.Far,state,sights,walls.ToArray(),missing.ToArray());
    }
}
