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

    internal static bool TryLocalBasis(PmxBone bone, out Vector3 x, out Vector3 y, out Vector3 z)
    {
        if (!bone.Flags.HasFlag(PmxBoneFlags.LocalAxis))
        {
            x = Vector3.UnitX;
            y = Vector3.UnitY;
            z = Vector3.UnitZ;
            return true;
        }
        x = y = z = default;
        if (!float.IsFinite(bone.LocalXAxis.LengthSquared()) || bone.LocalXAxis.LengthSquared() <= 0 ||
            !float.IsFinite(bone.LocalZAxis.LengthSquared()) || bone.LocalZAxis.LengthSquared() <= 0)
            return false;
        var lx = Vector3.Normalize(bone.LocalXAxis);
        var lzRaw = Vector3.Normalize(bone.LocalZAxis);
        if (Math.Abs(Vector3.Dot(lx, lzRaw)) > 1e-3)
            return false;
        var lyRaw = Vector3.Cross(lzRaw, lx);
        if (!float.IsFinite(lyRaw.LengthSquared()) || lyRaw.LengthSquared() <= 1e-12f)
            return false;
        var ly = Vector3.Normalize(lyRaw);
        var lzCross = Vector3.Cross(lx, ly);
        if (!float.IsFinite(lzCross.LengthSquared()) || lzCross.LengthSquared() <= 1e-12f)
            return false;
        x = lx;
        y = ly;
        z = Vector3.Normalize(lzCross);
        return true;
    }

    internal static (Vector3 X, Vector3 Y, Vector3 Z) LocalBasis(PmxBone bone, string id)
    {
        if (!bone.Flags.HasFlag(PmxBoneFlags.LocalAxis))
            return (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        var x = Unit(bone.LocalXAxis);
        var zRaw = Unit(bone.LocalZAxis);
        Require(Math.Abs(Vector3.Dot(x, zRaw)) <= 1e-3, "nonorthogonal PMX axes " + id);
        var yRaw = Vector3.Cross(zRaw, x);
        Require(float.IsFinite(yRaw.LengthSquared()) && yRaw.LengthSquared() > 1e-12f, "nonorthogonal PMX axes " + id);
        var y = Vector3.Normalize(yRaw);
        var zCross = Vector3.Cross(x, y);
        Require(float.IsFinite(zCross.LengthSquared()) && zCross.LengthSquared() > 1e-12f, "nonorthogonal PMX axes " + id);
        var z = Vector3.Normalize(zCross);
        return (x, y, z);
    }

    public static Vector3 Axis(Template scene, string id, string axis)
    {
        var actor = scene.Doc.Models.Single(m => id.StartsWith($"m{m.Index}/b", StringComparison.Ordinal));
        var bone = scene.Models[actor.Index].Model.Bones[scene.Bound(id).PmxIndex];
        Require(bone.Flags.HasFlag(PmxBoneFlags.AllowRotate), "rotation disabled " + id);
        var (x, y, z) = LocalBasis(bone, id);
        var direction = axis switch
        {
            "X" => x, "Y" => y, "Z" => z,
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

    internal static void ValidateUnitKey(Quaternion q)
    {
        Require(float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W) &&
            Math.Abs(q.LengthSquared() - 1) < 1e-6, "requires normalized single-axis FK keys");
    }

    internal static double ProjectedNeighborAngle(Quaternion q, Vector3 axis, double referenceDegrees,
        JointLimit? limits = null)
    {
        ValidateUnitKey(q);
        var qRef = Rotation(axis, referenceDegrees);
        float dot = Quaternion.Dot(q, qRef);
        Require(MathF.Abs(dot) > MultiAxis.HalfTurnDot, "ambiguous rotation arc");
        if (dot < 0) q = -q;
        var v = new Vector3(q.X, q.Y, q.Z);
        if (q.W > 0 && EncodedOnAxis(v, axis))
            return SampleAngle(q, axis, limits);
        double s = (double)q.X * axis.X + (double)q.Y * axis.Y + (double)q.Z * axis.Z;
        double w = q.W;
        Require(s * s + w * w > 1e-12, "ambiguous rotation arc");
        double twist = Math.Atan2(s, w) * 360.0 / Math.PI;
        while (twist - referenceDegrees > 180.0) twist -= 360.0;
        while (twist - referenceDegrees < -180.0) twist += 360.0;
        return twist;
    }
}

// Absolute factorized local Euler composition/decomposition for 2 or 3 orthogonal
// local axes on a single free bone: q = Q(u_{m-1}, a_{m-1}) * ... * Q(u_0, a_0).
static class MultiAxis
{
    public const float HalfTurnDot = 1e-5f;

    readonly record struct QuatD(double X, double Y, double Z, double W);

    static QuatD AxisQuat(Vector3 axis, double degrees)
    {
        Require(double.IsFinite(degrees) && degrees is > -180 and < 180, "invalid hinge angle");
        double ax = axis.X, ay = axis.Y, az = axis.Z;
        double len = Math.Sqrt(ax * ax + ay * ay + az * az);
        Require(double.IsFinite(len) && len > 0.0, "degenerate PMX axis");
        double half = degrees * Math.PI / 360.0;
        double s = Math.Sin(half) / len, c = Math.Cos(half);
        return new(ax * s, ay * s, az * s, c);
    }

    static QuatD Mul(QuatD a, QuatD b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    static QuatD Conj(QuatD q) => new(-q.X, -q.Y, -q.Z, q.W);

    static (double X, double Y, double Z) RotateDouble(QuatD q, Vector3 v)
    {
        var r = Mul(Mul(q, new(v.X, v.Y, v.Z, 0.0)), Conj(q));
        return (r.X, r.Y, r.Z);
    }

    static double Dot((double X, double Y, double Z) a, Vector3 b) =>
        a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    static double Wrap180(double degrees)
    {
        double w = Math.IEEERemainder(degrees, 360.0);
        if (w <= -180.0) w += 360.0;
        if (w > 180.0) w -= 360.0;
        return w;
    }

    static double ChordDistance(Quaternion a, Quaternion b)
    {
        double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y, dz = (double)a.Z - b.Z, dw = (double)a.W - b.W;
        double d1 = Math.Sqrt(dx * dx + dy * dy + dz * dz + dw * dw);
        double sx = (double)a.X + b.X, sy = (double)a.Y + b.Y, sz = (double)a.Z + b.Z, sw = (double)a.W + b.W;
        double d2 = Math.Sqrt(sx * sx + sy * sy + sz * sz + sw * sw);
        return Math.Min(d1, d2);
    }

    static bool InLimits(double[] angles, JointLimit[] limits)
    {
        for (int i = 0; i < angles.Length; i++)
            if (angles[i] < limits[i].Min || angles[i] > limits[i].Max) return false;
        return true;
    }

    static double[] SnapEndpoints(Quaternion q, Vector3[] axes, double[] angles, JointLimit[]? limits)
    {
        if (limits == null) return angles;
        var clamped = (double[])angles.Clone();
        bool changed = false;
        for (int i = 0; i < angles.Length; i++)
        {
            if (angles[i] < limits[i].Min && limits[i].Min - angles[i] <= 1e-4)
            {
                clamped[i] = limits[i].Min;
                changed = true;
            }
            else if (angles[i] > limits[i].Max && angles[i] - limits[i].Max <= 1e-4)
            {
                clamped[i] = limits[i].Max;
                changed = true;
            }
        }
        if (!changed || !clamped.All(a => double.IsFinite(a) && a is > -180 and < 180)) return angles;
        var recomposed = Compose(axes, clamped, q);
        return ChordDistance(recomposed, q) <= 2e-6 ? clamped : angles;
    }

    static QuatD NormalizeInput(Quaternion q, bool strict)
    {
        Require(float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W),
            "requires normalized multi-axis FK keys");
        double lenSq = (double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W;
        Require(double.IsFinite(lenSq) && Math.Abs(lenSq - 1.0) < 1e-6, "requires normalized multi-axis FK keys");
        if (strict) Require(Math.Abs(q.W) > HalfTurnDot, "requires normalized multi-axis FK keys");
        double len = Math.Sqrt(lenSq);
        return new(q.X / len, q.Y / len, q.Z / len, q.W / len);
    }

    public static Vector3[] Axes(Template scene, int actor, string track, string[] names)
    {
        Require(names.Length is 2 or 3, "invalid multi-axis group " + track);
        int index = scene.Bound(track).PmxIndex;
        var bone = scene.Models[actor].Model.Bones[index];
        const PmxBoneFlags required = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowControl;
        const PmxBoneFlags unsupported = PmxBoneFlags.FixedAxis | PmxBoneFlags.Ik |
            PmxBoneFlags.DeformOuterParent | PmxBoneFlags.DeformAfterPhysics;
        Require((bone.Flags & required) == required && (bone.Flags & unsupported) == 0 &&
            !FkSolve.HasActiveAppend(bone, index),
            "unsupported local rotation controls " + track);
        var (lx, ly, lz) = Hinge.LocalBasis(bone, track);
        var axes = new Vector3[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            axes[i] = names[i] switch
            {
                "X" => lx,
                "Y" => ly,
                "Z" => lz,
                _ => throw new InvalidDataException("unknown hinge axis")
            };
        }
        return axes;
    }

    public static Quaternion Compose(Vector3[] axes, double[] degrees, Quaternion reference)
    {
        Require(axes.Length is 2 or 3 && degrees.Length == axes.Length, "invalid multi-axis composition");
        var acc = new QuatD(0.0, 0.0, 0.0, 1.0);
        for (int i = axes.Length - 1; i >= 0; i--)
            acc = Mul(acc, AxisQuat(axes[i], degrees[i]));
        double len = Math.Sqrt(acc.X * acc.X + acc.Y * acc.Y + acc.Z * acc.Z + acc.W * acc.W);
        Require(double.IsFinite(len) && len > 0.0, "invalid multi-axis rotation");
        var q = Quaternion.Normalize(new Quaternion((float)(acc.X / len), (float)(acc.Y / len), (float)(acc.Z / len), (float)(acc.W / len)));
        if (Quaternion.Dot(reference, q) < 0f) q = -q;
        return q;
    }

    static double[] Decode(Quaternion q, Vector3[] axes, JointLimit[]? limits, bool strict)
    {
        Require(axes.Length is 2 or 3, "invalid multi-axis decomposition");
        var qd = NormalizeInput(q, strict);
        double[] chosen;
        if (axes.Length == 2)
        {
            var u0 = axes[0];
            var u1 = axes[1];
            var u2 = Vector3.Normalize(Vector3.Cross(u1, u0));
            var v = (qd.X, qd.Y, qd.Z);
            double q0 = Dot(v, u0), q1 = Dot(v, u1), q2 = Dot(v, u2), qw = qd.W;
            if (strict)
                Require(Math.Abs(qw * q2 - q0 * q1) <= 1e-4, "requires normalized multi-axis FK keys");
            double t0 = Math.Atan2(2.0 * (qw * q0 + q1 * q2), qw * qw - q0 * q0 + q1 * q1 - q2 * q2) * 180.0 / Math.PI;
            double t1 = Math.Atan2(2.0 * (qw * q1 + q0 * q2), qw * qw + q0 * q0 - q1 * q1 - q2 * q2) * 180.0 / Math.PI;
            chosen = SnapEndpoints(q, axes, [t0, t1], limits);
        }
        else
        {
            double s = Vector3.Dot(Vector3.Cross(axes[0], axes[1]), axes[2]) >= 0 ? 1.0 : -1.0;
            var r0 = RotateDouble(qd, axes[0]);
            var r1 = RotateDouble(qd, axes[1]);
            var r2 = RotateDouble(qd, axes[2]);
            double r00 = Dot(r0, axes[0]), r01 = Dot(r0, axes[1]), r02 = Dot(r0, axes[2]);
            double r12 = Dot(r1, axes[2]), r22 = Dot(r2, axes[2]);
            double cos1 = Math.Sqrt(r00 * r00 + r01 * r01);
            if (cos1 <= 1e-3) throw new SolveFailure("gimbal singularity", new { cos1 });
            double t1 = Math.Atan2(-s * r02, cos1) * 180.0 / Math.PI;
            double t2 = Math.Atan2(s * r01, r00) * 180.0 / Math.PI;
            double t0 = Math.Atan2(s * r12, r22) * 180.0 / Math.PI;
            chosen = SnapEndpoints(q, axes, [t0, t1, t2], limits);
            if (limits != null && !InLimits(chosen, limits))
            {
                double[] alt = SnapEndpoints(q, axes, [Wrap180(t0 + 180.0), Wrap180(180.0 - t1), Wrap180(t2 + 180.0)], limits);
                if (InLimits(alt, limits)) chosen = alt;
            }
        }
        if (strict)
        {
            Require(chosen.All(a => double.IsFinite(a) && a is > -180 and < 180), "requires normalized multi-axis FK keys");
            var recomposed = Compose(axes, chosen, q);
            Require(ChordDistance(recomposed, q) <= 1e-4, "requires normalized multi-axis FK keys");
        }
        return chosen;
    }

    public static double[] Angles(Quaternion q, Vector3[] axes, JointLimit[]? limits = null) =>
        Decode(q, axes, limits, strict: true);

    public static double[] SampleAngles(Quaternion q, Vector3[] axes, JointLimit[]? limits = null) =>
        Decode(q, axes, limits, strict: false);

    public static Vector3[] WorldAxes(Matrix4x4 world, Quaternion storedQuat, Vector3[] axes, double[] origAngles)
    {
        var rotMat = world;
        rotMat.Translation = Vector3.Zero;
        var qWorld = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rotMat));
        var qOrig = Quaternion.Normalize(storedQuat);
        var qWorldD = new QuatD(qWorld.X, qWorld.Y, qWorld.Z, qWorld.W);
        var qOrigD = new QuatD(qOrig.X, qOrig.Y, qOrig.Z, qOrig.W);
        var qParent = Mul(qWorldD, Conj(qOrigD));
        double pLen = Math.Sqrt(qParent.X * qParent.X + qParent.Y * qParent.Y + qParent.Z * qParent.Z + qParent.W * qParent.W);
        qParent = new(qParent.X / pLen, qParent.Y / pLen, qParent.Z / pLen, qParent.W / pLen);

        var result = new Vector3[axes.Length];
        for (int k = 0; k < axes.Length; k++)
        {
            var qAbove = new QuatD(0.0, 0.0, 0.0, 1.0);
            for (int j = axes.Length - 1; j > k; j--)
                qAbove = Mul(qAbove, AxisQuat(axes[j], origAngles[j]));
            var frame = Mul(qParent, qAbove);
            var w = RotateDouble(frame, axes[k]);
            result[k] = Vector3.Normalize(new Vector3((float)w.X, (float)w.Y, (float)w.Z));
        }
        return result;
    }
}
