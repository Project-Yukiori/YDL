using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

// Offsets and axes are expressed in the named reference frame, never inferred from a mesh.
record PoseReference(string Frame, float[] Point, string? Sha256 = null, float[]? Axis = null)
{
    internal static Vector3 Vector(float[] v)
    {
        Require(v.Length == 3 && v.All(float.IsFinite), "invalid pose vector");
        return new(v);
    }

    internal static Vector3? Unit(float[]? v)
    {
        if (v == null) return null;
        var axis = Vector(v);
        Require(axis.LengthSquared() > 0 && float.IsFinite(axis.LengthSquared()), "invalid pose axis");
        return Vector3.Normalize(axis);
    }

    public Func<PmmProjectPlayback, Matrix4x4?> Bind(Template scene)
    {
        if (Frame is "camera" or "world")
        {
            Require(Sha256 == null, "unexpected pose digest");
            return p => Frame == "world" ? Matrix4x4.Identity : Observation.Camera(p).World;
        }
        if (scene.Tracks.TryGetValue(Frame, out var keys) && keys[0] is PmmBoneKeyframe)
        {
            var actor = scene.Doc.Models.Single(m => Frame.StartsWith($"m{m.Index}/b", StringComparison.Ordinal));
            Require(Sha256 == ModelProfile.ModelHash(scene, actor.Index), "stale reference model");
            var bone = Observation.Bone(scene, Frame);
            return p => ContactGeometry.Slice(p, actor.Index) == null ? null : bone(p).World;
        }
        var prop = scene.Doc.Accessories.SingleOrDefault(a => Frame == $"a{a.Index}")
            ?? throw new InvalidDataException("unknown pose reference");
        ContactGeometry.ReadAccessory(scene, prop.Index, out string path);
        Require(scene.Files[Path.GetRelativePath(Path.GetDirectoryName(scene.FileName)!,path)] == Sha256,
            "stale reference accessory");
        return p =>
        {
            var (world, pose) = ContactGeometry.AccessoryWorld(scene, prop.Index, p);
            return pose.Visible && pose.Opacity > 0 && pose.Scale > 0 ? world : null;
        };
    }
}

record PoseLimits(double? Position = null, double? FacingDegrees = null, double? BendDegrees = null,
    double? AbsoluteTwistDegrees = null, double? JointStepDegrees = null, double? WorldStepDegrees = null,
    double? Travel = null, bool ClearRays = false);

record PoseIntentRequest(string Revision, string ModelSha256, string Source, float[] Point,
    PoseReference Target, PoseReference Facing, float[]? Axis = null, float[]? TwistAxis = null,
    int[]? Vertices = null, string? Intent = null, PoseLimits? Limits = null);
