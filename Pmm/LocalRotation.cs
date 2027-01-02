using System.Numerics;
using Yukiori.Formats;
using static Template;

static class LocalRotation
{
    const float HalfTurnDot = 1e-5f;

    public static float[] Components(Quaternion q) => [q.X, q.Y, q.Z, q.W];

    static Quaternion Unit(Quaternion q)
    {
        Require(MathF.Abs(q.LengthSquared() - 1) < 1e-6f, "expected finite unit quaternion XYZW");
        return Quaternion.Normalize(q);
    }

    public static Quaternion Target(Template scene, int actor, string track, Quaternion current, double[] values,
        int winStart = 0, int winEnd = int.MaxValue)
    {
        var model = scene.Models[actor].Model;
        int index = scene.Bound(track).PmxIndex;
        var bone = model.Bones[index];
        const PmxBoneFlags required = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowControl;
        const PmxBoneFlags unsupported = PmxBoneFlags.FixedAxis | PmxBoneFlags.Ik |
            PmxBoneFlags.DeformAfterPhysics | PmxBoneFlags.DeformOuterParent;
        Require((bone.Flags & required) == required && (bone.Flags & unsupported) == 0 &&
            !FkSolve.HasActiveAppend(bone, index) &&
            scene.Doc.Settings.PhysicsSimulationMode == 0, "unsupported local rotation controls " + track);
        if (bone.Flags.HasFlag(PmxBoneFlags.LocalAxis))
            Hinge.LocalBasis(bone, track);
        Require(!model.Bones.Any(b => b.IkLinks.Any(link => link.BoneIndex == index) ||
            (b.Flags.HasFlag(PmxBoneFlags.Ik) && b.IkTargetBoneIndex == index)), "IK controlled bone " + track);
        Require(!FkSolve.HasActiveBoneMorph(scene, actor, new HashSet<int> { index }, winStart, winEnd),
            "bone morph " + track);

        var original = Unit(current);
        var next = Unit(new((float)values[0], (float)values[1], (float)values[2], (float)values[3]));
        float dot = Quaternion.Dot(original, next);
        Require(MathF.Abs(dot) > HalfTurnDot && MathF.Abs(next.W) > HalfTurnDot, "ambiguous half turn");
        if (dot < 0) next = -next;
        Require((next - original).LengthSquared() > 1e-12f, "unchanged rotation");
        return next;
    }

    // Offsets survive in-place edits. Check both ends after all neighbouring edits, independent of order.
    public static void CheckArcs(PmmModel actor, List<(PmmBoneKeyframe Left, PmmBoneKeyframe Right)> arcs)
    {
        var final = actor.InitialBoneKeyframes.Concat(actor.BoneKeyframes).ToDictionary(k => k.Offset, k => k.Rotation);
        foreach (var (left, right) in arcs)
        {
            float before = Quaternion.Dot(Unit(left.Rotation), Unit(right.Rotation));
            float after = Quaternion.Dot(Unit(final[left.Offset]), Unit(final[right.Offset]));
            Require(MathF.Abs(before) > HalfTurnDot && MathF.Abs(after) > HalfTurnDot &&
                MathF.Sign(before) == MathF.Sign(after), "ambiguous rotation arc");
        }
    }
}
