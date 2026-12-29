using System.Numerics;
using Yukiori.Formats;
using static Template;

// One signed axis per joint. Reject unsupported swing instead of projecting it away.
static class Hinge
{
    static Vector3 Unit(Vector3 a)
    {
        Require(float.IsFinite(a.LengthSquared()) && a.LengthSquared() > 0, "degenerate PMX axis");
        return Vector3.Normalize(a);
    }

    public static Vector3 Axis(Template scene, string id, string axis)
    {
        var actor = scene.Doc.Models.Single(m => id.StartsWith($"m{m.Index}/b", StringComparison.Ordinal));
        var bone = scene.Models[actor.Index].Model.Bones[scene.Bound(id).PmxIndex];
        Require(bone.Flags.HasFlag(PmxBoneFlags.AllowRotate), "rotation disabled " + id);
        var x = Vector3.UnitX;
        var z = Vector3.UnitZ;
        if (bone.Flags.HasFlag(PmxBoneFlags.LocalAxis))
        {
            x = Unit(bone.LocalXAxis);
            z = Unit(bone.LocalZAxis);
            Require(Math.Abs(Vector3.Dot(x,z)) <= 1e-6, "nonorthogonal PMX axes " + id);
        }
        var direction = axis switch
        {
            "X" => x, "Y" => Unit(Vector3.Cross(z,x)), "Z" => z,
            _ => throw new InvalidDataException("unknown hinge axis")
        };
        if (bone.Flags.HasFlag(PmxBoneFlags.FixedAxis))
            Require(Vector3.Cross(direction, Unit(bone.FixedAxis)).Length() <= 1e-6, "fixed axis conflict " + id);
        return direction;
    }

    public static Quaternion Rotation(Vector3 axis, double degrees)
    {
        Require(degrees is > -180 and < 180, "invalid hinge angle");
        var q = Director.Rotation(degrees);
        return new(axis*q.Z, q.W);
    }

    // Match the writer's float32 axis * sin(half angle) exactly. Dividing
    // the largest component back can round to a neighboring float, so try
    // those scales too. Every candidate must reproduce all three components.
    static bool EncodedOnAxis(Vector3 v, Vector3 axis)
    {
        var a = Vector3.Abs(axis);
        int i = a.X >= a.Y && a.X >= a.Z ? 0 : a.Y >= a.Z ? 1 : 2;
        float scale = v[i] / axis[i];
        return axis * scale == v || axis * float.BitIncrement(scale) == v ||
            axis * float.BitDecrement(scale) == v;
    }

    public static double Angle(Quaternion q, Vector3 axis, JointLimit? limits = null)
    {
        Require(EncodedOnAxis(new(q.X,q.Y,q.Z), axis), "requires normalized single-axis FK keys");
        return SampleAngle(q, axis, limits);
    }

    // Only for local interpolation between validated native keys.
    public static double SampleAngle(Quaternion q, Vector3 axis, JointLimit? limits)
    {
        var v = new Vector3(q.X, q.Y, q.Z);
        Require(q.W > 0 && Math.Abs(q.LengthSquared()-1) < 1e-6, "requires normalized single-axis FK keys");
        double angle = Math.Atan2(Vector3.Dot(v,axis), q.W) * 360 / Math.PI;
        // PMM stores float32 components. Only the exact encoded endpoint may round
        // back across its inclusive limit. A neighboring quaternion gets no leeway.
        if (limits != null)
        {
            if (angle < limits.Min && q == Rotation(axis,limits.Min)) return limits.Min;
            if (angle > limits.Max && q == Rotation(axis,limits.Max)) return limits.Max;
        }
        return angle;
    }
}
