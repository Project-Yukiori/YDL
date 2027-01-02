using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

record ContactRequest(string Source, float[] Point, float[] Axis,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float[]? TargetPoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Tolerance = null,
    string? TargetBone = null, int? Accessory = null, int? Vertex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double[]? TargetWorld = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SnapToSurface = null);

record ContactFrame(int Frame, ContactPoint Anchor, ContactPoint Target, ContactPoint Axis,
    ContactPoint Offset, ContactPoint LocalOffset, double Range, double? GazeDegrees,
    string Geometry, int Faces, int Degenerate, SurfaceHit? AnchorHit, ContactPoint? Vertex, SurfaceHit? VertexHit);

sealed class Contact
{
    readonly ObservationRequest window;
    readonly ContactRequest request;
    readonly Func<PmmProjectPlayback, Pose> source;
    readonly ContactGeometry geometry;
    readonly Vector3 point, axis, targetPoint;
    readonly double tolerance;
    readonly List<ContactFrame> frames = new(), selected = new();

    public Contact(Template scene, ObservationRequest window, ContactRequest request, bool gazeOnly = false,
        IReadOnlySet<int>? selfExcludedBones = null)
    {
        this.window = window;
        this.request = request;
        Require(request.SnapToSurface != true, "snapToSurface requires a contact mesh target");
        if (string.IsNullOrEmpty(request.Source) || !window.Tracks.Contains(request.Source) ||
            !scene.Tracks.TryGetValue(request.Source, out var sourceTrack) ||
            sourceTrack.Length == 0 || sourceTrack[0] is not PmmBoneKeyframe)
            throw new InvalidDataException("select contact source bone");
        source = Observation.Bone(scene, request.Source);
        Vector3 Vector(float[]? values)
        {
            if (values == null || values.Length != 3 || !values.All(float.IsFinite))
                throw new InvalidDataException("invalid contact vector");
            return new(values);
        }
        point = Vector(request.Point);
        axis = Vector(request.Axis);
        targetPoint = request.TargetWorld != null && request.TargetPoint == null
            ? Vector3.Zero
            : Vector(request.TargetPoint);
        Require(axis != Vector3.Zero && float.IsFinite(axis.LengthSquared()) && axis.LengthSquared() > 0,
            "invalid gaze axis");
        if (request.Tolerance is double tol)
        {
            Require(tol >= 0 && double.IsFinite(tol), "invalid contact tolerance");
            tolerance = tol;
        }
        else if (gazeOnly || request.TargetWorld != null)
        {
            tolerance = 0.0;
        }
        else
        {
            throw new InvalidDataException("missing contact tolerance");
        }
        if (request.Vertex is int index)
            Require((uint)index < scene.Models[window.Actor].Model.Vertices.Count, "invalid source vertex");
        geometry = new(scene, window, request, gazeOnly, selfExcludedBones);
    }

    public ContactFrame Sample(PmmProjectPlayback playback)
    {
        var world = source(playback).World!.Value;
        Require(Matrix4x4.Invert(world, out var inverse), "singular contact source");
        var (targetWorld, mesh) = geometry.Target(playback);
        var from = Vector3.Transform(point, world);
        var to = request.TargetWorld != null ? targetWorld.Translation : Vector3.Transform(targetPoint, targetWorld);
        var anchor = ContactPoint.From(from);
        var target = ContactPoint.From(to);
        var direction = ContactPoint.From(Vector3.TransformNormal(axis, world));
        Require(direction.Length() > 0, "invalid world gaze axis");
        var forward = direction.Unit();
        var offset = target-anchor;
        var local = ContactPoint.From(Vector3.TransformNormal(to-from, inverse));
        double range = offset.Length();
        double? angle = range == 0 ? null : Math.Atan2(forward.Cross(offset).Length(), forward.Dot(offset)) * 180 / Math.PI;
        var vertex = request.Vertex is int index ? ContactGeometry.Vertex(playback, window.Actor, index) : null;
        return new((int)playback.CurrentFrame, anchor, target, forward, offset, local, range, angle,
            mesh?.Evidence ?? "not published", mesh?.ValidFaces ?? 0, mesh?.Degenerate ?? 0,
            mesh?.Probe(anchor, tolerance), vertex, vertex == null ? null : mesh?.Probe(vertex.Value, tolerance));
    }

    public void Add(ContactFrame frame, bool verify)
    {
        frames.Add(frame);
        if (verify) selected.Add(frame);
    }

    object Summary(Func<ContactFrame, SurfaceHit?> hit)
    {
        var measured = frames.Where(f => hit(f) != null).ToArray();
        var inside = measured.Where(f => hit(f)!.Penetrating == true).ToArray();
        return new
        {
            measured = measured.Length,
            near = measured.Count(f => hit(f)!.NearSurface),
            penetrating = inside.Length,
            unknownInterior = frames.Count(f => hit(f)?.Penetrating == null),
            nearest = measured.MinBy(f => hit(f)!.Distance),
            farthest = measured.MaxBy(f => hit(f)!.Distance),
            deepest = inside.MaxBy(f => hit(f)!.Distance)
        };
    }

    public object Report() => new
    {
        stage = "Yukiori evaluated PMX and sampled .x transforms, model units, source-local offset, gaze in degrees",
        evidence = "anchor is a proxy; vertex is sampled on the published mesh; near is unsigned distance within tolerance",
        unknown = new[] { "visibility", "unsampled geometry contact", "physics", "external player parity" },
        count = frames.Count, anchor = Summary(f => f.AnchorHit),
        vertex = request.Vertex == null ? null : Summary(f => f.VertexHit),
        aligned = frames.Where(f => f.GazeDegrees.HasValue).MinBy(f => f.GazeDegrees),
        selected, samples = window.Detail ? frames : null
    };
}
