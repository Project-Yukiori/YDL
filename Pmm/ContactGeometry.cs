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
    readonly Vector3? worldTarget;
    readonly bool gazeOnly;
    readonly bool selfTarget;
    readonly IReadOnlySet<int>? selfExcludedBones;

    public ContactGeometry(Template scene, ObservationRequest window, ContactRequest request, bool gazeOnly = false,
        IReadOnlySet<int>? selfExcludedBones = null)
    {
        this.scene = scene;
        this.gazeOnly = gazeOnly;
        prop = request.Accessory;
        int targetKinds = (request.TargetBone != null ? 1 : 0) + (prop != null ? 1 : 0) + (request.TargetWorld != null ? 1 : 0);
        Require(targetKinds == 1, "select one contact target");
        if (request.TargetWorld is { } tw)
        {
            Require(tw.Length == 3 && tw.All(v => double.IsFinite(v) && float.IsFinite((float)v)),
                "invalid contact vector");
            worldTarget = new Vector3((float)tw[0], (float)tw[1], (float)tw[2]);
        }
        else if (request.TargetBone is string id)
        {
            Require(scene.Tracks.TryGetValue(id, out var keys) && keys.Length > 0 && keys[0] is PmmBoneKeyframe,
                "unknown target bone");
            target = scene.Doc.Models.Single(m => id.StartsWith($"m{m.Index}/", StringComparison.Ordinal)).Index;
            if (target == window.Actor)
            {
                Require(selfExcludedBones != null, "select a different target actor");
                selfTarget = true;
                this.selfExcludedBones = selfExcludedBones;
            }
            bone = Observation.Bone(scene, id);
        }
        else
        {
            Require(scene.Doc.Accessories.Any(a => a.Index == prop!.Value), "unknown target accessory");
            if (!gazeOnly)
            {
                mesh = ReadAccessory(scene, prop!.Value, out _);
                original = mesh.Vertices.Select(v => ContactPoint.From(v.Position)).ToArray();
            }
            else
            {
                try
                {
                    mesh = ReadAccessory(scene, prop!.Value, out _);
                    original = mesh.Vertices.Select(v => ContactPoint.From(v.Position)).ToArray();
                }
                catch (InvalidDataException ex) when (ex.Message is not "changed accessory" and not "unknown accessory path")
                {
                    mesh = null;
                    original = null;
                }
                catch (Exception ex) when (ex is NotSupportedException or ArgumentException or FormatException)
                {
                    mesh = null;
                    original = null;
                }
            }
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

    static bool VertexUsesExcludedBone(PmxVertex vtx, int boneCount, IReadOnlySet<int> excluded)
    {
        int slots = vtx.WeightType switch
        {
            PmxVertexWeightType.Bdef1 => 1,
            PmxVertexWeightType.Bdef2 or PmxVertexWeightType.Sdef => 2,
            _ => 4
        };
        int count = Math.Min(slots, Math.Min(vtx.BoneIndices.Count, vtx.BoneWeights.Count));
        int firstValidBone = -1;
        bool anyNonZero = false;
        for (int s = 0; s < count; s++)
        {
            int bi = vtx.BoneIndices[s];
            if ((uint)bi < (uint)boneCount)
            {
                if (firstValidBone < 0) firstValidBone = bi;
                float bw = vtx.BoneWeights[s];
                if (!float.IsFinite(bw) || bw > 0f)
                {
                    anyNonZero = true;
                    if (excluded.Contains(bi))
                        return true;
                }
            }
        }
        if (!anyNonZero && boneCount > 0)
            return excluded.Contains(firstValidBone >= 0 ? firstValidBone : 0);
        return false;
    }

    ContactMesh? Actor(PmmProjectPlayback p)
    {
        if (Slice(p, target) is not { } slice) return null;
        var surface = p.Frame.Surface.Snapshot;
        var vertices = new ContactPoint[slice.Model.Vertices.Count];
        for (int i = 0; i < vertices.Length; i++)
            vertices[i] = ContactPoint.From(Vector3.Transform(surface.Vertices[slice.Vertex+i].Position, surface.World));
        int indexCount = 3 * slice.Model.Faces.Count;
        if (selfTarget && selfExcludedBones != null && selfExcludedBones.Count > 0)
        {
            int boneCount = slice.Model.Bones.Count;
            var modelVerts = slice.Model.Vertices;
            var excludedVertex = new bool[vertices.Length];
            for (int v = 0; v < vertices.Length; v++)
                excludedVertex[v] = VertexUsesExcludedBone(modelVerts[v], boneCount, selfExcludedBones);

            var filtered = new List<int>(indexCount);
            for (int f = 0; f < indexCount; f += 3)
            {
                int i = checked((int)surface.Indices[slice.Index + f] - slice.Vertex);
                int j = checked((int)surface.Indices[slice.Index + f + 1] - slice.Vertex);
                int k = checked((int)surface.Indices[slice.Index + f + 2] - slice.Vertex);
                Require((uint)i < vertices.Length && (uint)j < vertices.Length && (uint)k < vertices.Length,
                    "triangle outside target");
                if (excludedVertex[i] || excludedVertex[j] || excludedVertex[k])
                    continue;
                filtered.Add(i);
                filtered.Add(j);
                filtered.Add(k);
            }
            return new(vertices, filtered.ToArray());
        }
        var indices = new int[indexCount];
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
        if (worldTarget is Vector3 tw) return (Matrix4x4.CreateTranslation(tw), null);
        if (bone != null)
        {
            var world = bone(p).World!.Value;
            if (!gazeOnly) return (world, Actor(p));
            try { return (world, Actor(p)); }
            catch (InvalidDataException) { return (world, null); }
        }
        var (accWorld, pose) = AccessoryWorld(scene, prop!.Value, p);
        if (!pose.Visible || mesh == null) return (accWorld, null);
        if (!gazeOnly)
        {
            var vertices = mesh.Vertices.Select(v => ContactPoint.From(Vector3.Transform(v.Position, accWorld))).ToArray();
            return (accWorld, new(vertices, mesh.Indices.Select(i => (int)i).ToArray(), original));
        }
        try
        {
            var vertices = mesh.Vertices.Select(v => ContactPoint.From(Vector3.Transform(v.Position, accWorld))).ToArray();
            return (accWorld, new(vertices, mesh.Indices.Select(i => (int)i).ToArray(), original));
        }
        catch (InvalidDataException)
        {
            return (accWorld, null);
        }
    }
}
