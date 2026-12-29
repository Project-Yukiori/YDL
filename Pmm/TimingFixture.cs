using System.Numerics;
using Yukiori.Formats;
using static Fixture;

static class TimingFixture
{
    // Deliberately sparse object numbers. Links, not file offsets, identify neighbors.
    static T[] Chain<T>(int[] frames, int first, int initial, Func<int, T> create) where T : PmmKeyframe =>
        frames.Select((frame, i) =>
        {
            var key = create(frame);
            key.Frame = frame;
            key.ObjectIndex = first + 2 * i;
            key.PreviousIndex = i == 0 ? initial : key.ObjectIndex - 2;
            key.NextIndex = i + 1 == frames.Length ? 0 : key.ObjectIndex + 2;
            return key;
        }).ToArray();

    static PmmModel Twin(byte number)
    {
        bool lead = number == 7;
        var m = Actor(number, lead ? -2.7f : 2.7f);
        var start = m.InitialBoneKeyframes.Append(new PmmBoneKeyframe
        {
            ObjectIndex = 6, Rotation = Quaternion.Identity, Interpolation = Curves(4)
        }).ToArray();
        foreach (var key in start) key.NextIndex = 0;
        start[1].NextIndex = 10;
        PmmModelKeyframe State(int frame) => new()
        {
            Visible = true, ConstraintEnabled = [frame != 432],
            OutsideParents = [frame == 432 && lead ? new(0, 19, 1) : new(0, -1, -1)]
        };
        var initial = State(0);
        initial.NextIndex = 12;
        return new()
        {
            Index = number, Name = m.Name, EnglishName = m.EnglishName, Path = m.Path,
            BoneNames = [.. m.BoneNames, S("WristIK")], MorphNames = [S("笑い"), S("Blink")],
            Visible = true, SelectedMorphIndices = m.SelectedMorphIndices,
            DrawOrderIndex = m.DrawOrderIndex, LastFrame = 600,
            InitialBoneKeyframes = start, BoneStates = [.. m.BoneStates, new(0, default, Quaternion.Identity, false, false, 0)],
            BoneKeyframes = Chain([420, 432, 450, 456, 480, 600], 10, 1, f => new PmmBoneKeyframe
            {
                Interpolation = Curves(4), PhysicsDisabled = f is 432 or 450,
                Rotation = Director.Rotation((lead ? 1 : -1) * (f - 420) / 4.0)
            }),
            InitialMorphKeyframes = [new() { NextIndex = 50 }, new() { ObjectIndex = 1, NextIndex = 70 }],
            MorphKeyframes = [
                .. Chain([420, 432, 456, 480, 540], 50, 0, f => new PmmMorphKeyframe { Weight = f is 432 or 456 ? .8f : 0 }),
                .. Chain([438, 444, 450], 70, 1, f => new PmmMorphKeyframe { Weight = f == 444 ? 1 : 0 })
            ],
            MorphStates = [new(0, 0), new(0, 0)],
            ConstraintBoneIndices = [6], ConstraintStates = [new(0, true)],
            OutsideParentSubjectBoneIndices = [3],
            OutsideParentStates = [new(0, 432, 456, lead ? new(0, 19, 1) : new(0, -1, -1))],
            InitialModelKeyframe = initial, ModelKeyframes = Chain([432, 456], 12, 0, State)
        };
    }

    public static byte[] Create(bool baked)
    {
        int[] camera = baked ? [420, .. Enumerable.Range(444, 9), 480, 600] : [420, 449, 450, 480, 600];
        PmmCameraKeyframe Shot(int f) => new()
        {
            Distance = baked ? -26 + f / 100f : f < 450 ? -26 : -18, Perspective = true, Fov = 35,
            LookAt = new(0, 12, 0), ParentModelIndex = -1, ParentBoneIndex = -1, Interpolation = Curves(6)
        };
        var initial = Shot(0);
        initial.NextIndex = 2;
        return PmmWriter.ToBytes(new PmmDocument
        {
            AnsiCodePage = 932, OutputWidth = 800, OutputHeight = 600, TimelineWidth = 400,
            CameraFov = 35, PanelStates = new byte[7], SelectedModelIndex = 7,
            Models = [Twin(7), Twin(19)], CurrentFrame = 444,
            Camera = new() { InitialKeyframe = initial, Keyframes = Chain(camera, 2, 0, Shot), Perspective = true },
            Light = new()
            {
                InitialKeyframe = new() { NextIndex = 4, Direction = -Vector3.UnitY },
                Keyframes = Chain(baked ? [432, 456] : [432, 449, 456], 4, 0, f => new PmmLightKeyframe { Color = new(f / 600f), Direction = -Vector3.UnitY })
            },
            AccessoryNames = [S("marker")],
            Accessories = [new()
            {
                Name = S("marker"), Path = S("marker.x"), Scale = 1, ParentModelIndex = -1, ParentBoneIndex = -1,
                InitialKeyframe = new() { NextIndex = 2, Scale = 1, ParentModelIndex = -1, ParentBoneIndex = -1 },
                Keyframes = Chain([432, 456], 2, 0, f => new PmmAccessoryKeyframe
                {
                    Scale = 1, ParentModelIndex = f == 432 ? 7 : -1, ParentBoneIndex = f == 432 ? 3 : -1,
                    OpacityAndVisibility = (byte)(f == 432 ? 1 : 0)
                })
            }],
            Gravity = new()
            {
                InitialKeyframe = new() { NextIndex = 2, Direction = -Vector3.UnitY },
                Keyframes = Chain([456], 2, 0, _ => new PmmGravityKeyframe { Acceleration = 9, Direction = -Vector3.UnitY })
            },
            SelfShadow = new()
            {
                InitialKeyframe = new() { NextIndex = 2 },
                Keyframes = Chain([432], 2, 0, _ => new PmmSelfShadowKeyframe { Mode = 1, Distance = .01f })
            },
            Settings = new()
            {
                AudioEnabled = true, AudioPath = S("cues.wav"),
                PreferredFps = 30, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64],
                CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1, PhysicsGroundEnabled = true,
                BeginFrameEnabled = true, EndFrameEnabled = true, BeginFrame = 432, EndFrame = 540,
                CurrentFrameText = 444, SelectionTrailerFlag = 0
            },
            UnknownTail = [0x59, 0x44, 0x4c, 0x21]
        });
    }
}
