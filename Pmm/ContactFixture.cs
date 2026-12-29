using System.Numerics;
using Yukiori.Formats;
using static Fixture;

static class ContactFixture
{
    public static byte[] Create(bool animatedCamera = false) => Scene([Twin(7), Twin(19)], animatedCamera, [
        new()
        {
            Index = 2, Name = S("Table"), Path = S("table.x"), Scale = .1f,
            ParentModelIndex = -1, ParentBoneIndex = -1,
            InitialKeyframe = new()
            {
                Scale = .1f, Translation = new(-2.205f, 9.04f, -.19f), OpacityAndVisibility = 1,
                ParentModelIndex = -1, ParentBoneIndex = -1
            }
        },
        new()
        {
            Index = 8, Name = S("Grip"), Path = S("grip.x"), Scale = .066f, DrawOrderIndex = 1,
            ParentModelIndex = -1, ParentBoneIndex = -1,
            InitialKeyframe = Grip(0, 0, 28, false),
            Keyframes = [Grip(28, 28, 42, true), Grip(42, 42, 0, false)]
        }
    ]);

    static PmmAccessoryKeyframe Grip(int id, int frame, int next, bool visible) => new()
    {
        Frame = frame, ObjectIndex = id, PreviousIndex = frame == 42 ? 28 : 0, NextIndex = next,
        Scale = .066f, ParentModelIndex = 7, ParentBoneIndex = 3,
        Translation = new(1, -.16f, -.19f), OpacityAndVisibility = (byte)(visible ? 1 : 0)
    };

    static PmmModel Twin(byte index)
    {
        bool first = index == 7;
        var actor = Actor(index, 0);
        var initial = new List<PmmBoneKeyframe>();
        var extra = new List<PmmBoneKeyframe>();
        int n = actor.BoneNames.Count;
        for (int f = 0; f <= 48; f++)
        for (int i = 0; i < n; i++)
        {
            var rotation = Quaternion.Identity;
            var translation = Vector3.Zero;
            if (i == 0)
            {
                translation.X = first ? -1 : 1;
                translation.Y = Math.Max(0, 4-Math.Abs(f-32)) / 8f;
                if (!first)
                {
                    // Round the authored translation toward zero so both skinned palm rims meet exactly.
                    translation.X -= MathF.BitDecrement(1.32f) * Math.Clamp(Math.Min(f-12, 28-f) / 4f, 0, 1);
                    rotation = Director.Rotation(-10 * Math.Max(0, 4-Math.Abs(f-24)) / 4.0);
                }
            }
            if (first && i == 3 && f <= 12)
                translation.Y = (Math.Abs(f-8)-4)/16f;
            if (first && i == 5)
                rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI/8 * Math.Max(0, 4-Math.Abs(f-40)));
            int id = f*n+i;
            (f == 0 ? initial : extra).Add(new()
            {
                Frame = f, ObjectIndex = id, PreviousIndex = f == 0 ? 0 : id-n, NextIndex = f == 48 ? 0 : id+n,
                Translation = translation, Rotation = rotation, Interpolation = Curves(4)
            });
        }
        return new()
        {
            Index = index, Name = actor.Name, EnglishName = actor.EnglishName, Path = actor.Path,
            BoneNames = actor.BoneNames, MorphNames = actor.MorphNames,
            SelectedMorphIndices = actor.SelectedMorphIndices, Visible = true, LastFrame = 48,
            DrawOrderIndex = (byte)(first ? 1 : 0), InitialBoneKeyframes = initial, BoneKeyframes = extra,
            InitialMorphKeyframes = [new() { NextIndex = 1 }],
            MorphKeyframes = [
                new() { Frame = 44, ObjectIndex = 1, NextIndex = 2 },
                new() { Frame = 48, ObjectIndex = 2, PreviousIndex = 1, Weight = first ? 0 : 1 }
            ],
            InitialModelKeyframe = new() { Visible = true, NextIndex = first ? 0 : 1 },
            ModelKeyframes = first ? [] : [
                new() { Frame = 13, ObjectIndex = 1, NextIndex = 2, Visible = false },
                new() { Frame = 16, ObjectIndex = 2, PreviousIndex = 1, Visible = true }
            ],
            BoneStates = initial.Select(k => new PmmBoneState(0, k.Translation, k.Rotation, false, false, 0)).ToArray(),
            MorphStates = [new(0,0)]
        };
    }
}
