using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Template;

sealed class ContactGeometry
{
    readonly Template scene;
    readonly int? prop;
    readonly XTextDocument? mesh;
    readonly ContactPoint[]? original;
    readonly int target;
    readonly Func<PmmProjectPlayback, Pose>? bone;

    public ContactGeometry(Template scene, ObservationRequest window, ContactRequest request)
    {
        this.scene = scene;
        prop = request.Accessory;
        Require((request.TargetBone != null) != (prop != null), "select one contact target");
        if (request.TargetBone is string id)
        {
            Require(scene.Tracks.TryGetValue(id, out var keys) && keys[0] is PmmBoneKeyframe, "unknown target bone");
            target = scene.Doc.Models.Single(m => id.StartsWith($"m{m.Index}/", StringComparison.Ordinal)).Index;
            Require(target != window.Actor, "select a different target actor");
            bone = Observation.Bone(scene, id);
        }
        else
        {
            mesh = ReadAccessory(scene, prop!.Value, out _);
            original = mesh.Vertices.Select(v => ContactPoint.From(v.Position)).ToArray();
        }
    }

    internal static XTextDocument ReadAccessory(Template scene, int prop, out string path)
    {
        var accessory = scene.Doc.Accessories.SingleOrDefault(a => a.Index == prop)
            ?? throw new InvalidDataException("unknown target accessory");
        var directory = Path.GetDirectoryName(scene.FileName)!;
        path = ModelTexturePath.Resolve(directory, accessory.Path.Value)
            ?? throw new InvalidDataException("unknown accessory path");
        AssetPathSafety.RejectReparsePoints(path);
        Require(Path.GetExtension(path).Equals(".x", StringComparison.OrdinalIgnoreCase), "expected .x target");
        using var stream = File.OpenRead(path);
        Require(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) ==
            scene.Files[Path.GetRelativePath(directory, path)], "changed accessory");
        stream.Position = 0;
        var mesh = XTextReader.Read(stream, new() { AnsiCodePage = scene.Doc.AnsiCodePage });
        Require(!mesh.Diagnostics.Any(d => d.StartsWith("Ignored", StringComparison.Ordinal)), "incomplete .x target");
        return mesh;
    }

    // The published surface concatenates visible model vertices and triangles in draw order.
    // Recompute offsets after visibility changes, never falling back to a rest mesh.
    internal static (int Vertex, int Index, PmxModel Model)? Slice(PmmProjectPlayback p, int actor)
    {
        int v = 0, i = 0;
        (int, int, PmxModel)? result = null;
        foreach (var m in p.Plan.Models.Where(m => m.VisibleAt((uint)p.CurrentFrame)).OrderBy(m => m.Source.DrawOrderIndex))
        {
            if (m.Source.Index == actor) result = (v, i, m.Model);
            v = checked(v + m.Model.Vertices.Count);
            i = checked(i + 3*m.Model.Faces.Count);
        }
        var surface = p.Frame.Surface.Snapshot;
        Require(v == surface.VertexCount && i == surface.Indices.Length, "unexpected published mesh layout");
        return result;
    }

    public static ContactPoint? Vertex(PmmProjectPlayback p, int actor, int index)
    {
        if (Slice(p, actor) is not { } slice) return null;
        var surface = p.Frame.Surface.Snapshot;
        return ContactPoint.From(Vector3.Transform(surface.Vertices[slice.Vertex + index].Position, surface.World));
    }

    ContactMesh? Actor(PmmProjectPlayback p)
    {
        if (Slice(p, target) is not { } slice) return null;
        var surface = p.Frame.Surface.Snapshot;
        var vertices = new ContactPoint[slice.Model.Vertices.Count];
        for (int i = 0; i < vertices.Length; i++)
            vertices[i] = ContactPoint.From(Vector3.Transform(surface.Vertices[slice.Vertex+i].Position, surface.World));
        var indices = new int[3*slice.Model.Faces.Count];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = checked((int)surface.Indices[slice.Index+i] - slice.Vertex);
            Require((uint)indices[i] < vertices.Length, "triangle outside target");
        }
        return new(vertices, indices);
    }

    internal static (Matrix4x4 World, PmmAccessoryPose Pose) AccessoryWorld(Template scene, int id, PmmProjectPlayback p)
    {
        var pose = PmmTrackSampling.AccessoryAt(scene.Doc, id, p.CurrentFrame);
        var parent = pose.ParentModelIndex < 0 ? Matrix4x4.Identity :
            p.GetBoneWorldTransform(pose.ParentModelIndex, pose.ParentBoneIndex);
        var world = PmmAccessoryScene.WorldTransform(pose, parent);
        return (world, pose);
    }

    public (Matrix4x4 World, ContactMesh? Mesh) Target(PmmProjectPlayback p)
    {
        if (bone != null) return (bone(p).World!.Value, Actor(p));
        var (world, pose) = AccessoryWorld(scene, prop!.Value, p);
        if (!pose.Visible) return (world, null);
        var vertices = mesh!.Vertices.Select(v => ContactPoint.From(Vector3.Transform(v.Position, world))).ToArray();
        return (world, new(vertices, mesh.Indices.Select(i => (int)i).ToArray(), original));
    }
}
