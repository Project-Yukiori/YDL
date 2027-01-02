using System.Numerics;
using Yukiori.Formats;

static class Fixture
{
    internal static PmmString S(string value) => new(0, value, []);
    internal static byte[] Curves(int count) => Plan.LinearControls(count);

    internal static PmmModel Actor(byte index, float x, bool support = false, string? portrait = null)
    {
        string[] names = ["根", "右腕", "右ひじ", "右手首", "右人指１", "頭"];
        var initial = new List<PmmBoneKeyframe>();
        var extra = new List<PmmBoneKeyframe>();
        void Track(int bone, int first, params (int Frame, double Angle)[] values)
        {
            for (int j = 0; j <= values.Length; j++)
            {
                var q = j == 0 ? Quaternion.Identity : Director.Rotation(values[j - 1].Angle);
                var k = new PmmBoneKeyframe
                {
                    Frame = j == 0 ? 0 : values[j - 1].Frame,
                    Rotation = q,
                    Translation = bone == 0 ? new(x, 0, 0) : default,
                    ObjectIndex = j == 0 ? bone : first + j - 1,
                    PreviousIndex = j == 0 ? 0 : j == 1 ? bone : first + j - 2,
                    NextIndex = j == values.Length ? 0 : first + j,
                    Interpolation = Curves(4),
                    PhysicsDisabled = bone == 4
                };
                (j == 0 ? initial : extra).Add(k);
            }
        }
        Track(0, 0);
        Track(1, 10, (20, -8), (25, -10), (30, index == 7 ? -21 : -11), (35, -12), (40, index == 7 ? -24 : -13),
            (45, -14), (50, -16), (51, -16), (52, -16), (53, -16), (54, -16), (55, -16), (56, -16), (57, -16), (58, -16), (59, -32), (65, -32), (75, -25));
        Track(2, 0); Track(3, 0); Track(4, 40, (20, 8), (32, 26), (42, -10), (58, 8), (75, 0)); Track(5, 0);
        if (support)
        {
            names = [..names,"Foot"];
            Track(6,70,(29,0),(30,0));
        }
        int hide = portrait == "visibility" ? (index == 7 ? 29 : 39) : 0;
        int order = index == 7 ? 0 : 1;
        int[] frames = [20, 24, 34, 44, 70];
        return new()
        {
            Index = index,
            Name = S("Twin"),
            EnglishName = S("Twin"),
            Path = S(index == 19 && portrait == "distinct" ? "other.pmx" : "actor.pmx"),
            BoneNames = names.Select(S).ToArray(),
            MorphNames = [S("笑い")],
            Visible = true,
            SelectedMorphIndices = [-1, -1, -1, -1],
            LastFrame = 75,
            DrawOrderIndex = (byte)(portrait == "reverse" ? 1 - order : order),
            InitialBoneKeyframes = initial,
            BoneKeyframes = extra,
            InitialMorphKeyframes = [new() { NextIndex = 50 }],
            MorphKeyframes = frames.Select((f, i) => new PmmMorphKeyframe
            {
                ObjectIndex = 50 + i,
                Frame = f,
                PreviousIndex = i == 0 ? 0 : 49 + i,
                NextIndex = i == frames.Length - 1 ? 0 : 51 + i,
                Weight = f == 34 ? (index == 7 ? .85f : .2f) : 0
            }).ToArray(),
            InitialModelKeyframe = new() { Visible = true, NextIndex = hide == 0 ? 0 : 1 },
            ModelKeyframes = hide == 0 ? [] : [
                new() { Frame = hide, ObjectIndex = 1, NextIndex = 2, Visible = false },
                new() { Frame = hide + 5, ObjectIndex = 2, PreviousIndex = 1, Visible = true }
            ],
            BoneStates = initial.Select(k => new PmmBoneState(0, k.Translation, k.Rotation, false, k.PhysicsDisabled, 0)).ToArray(),
            MorphStates = [new(0, 0)],
            SelfShadowEnabled = true,
            EdgeWidth = 1
        };
    }

    public static byte[] Impact()
    {
        PmmAccessoryKeyframe Key(int index, int frame, int actor) => new()
        {
            ObjectIndex = index, Frame = frame, PreviousIndex = Math.Max(0,index-1), NextIndex = index == 2 ? 0 : index+1,
            ParentModelIndex = actor, ParentBoneIndex = actor < 0 ? -1 : 3,
            Translation = new(1,0,0), Scale = .15f, OpacityAndVisibility = 1
        };
        return Scene([Actor(7,-2.7f), Actor(19,2.7f)], true,
            [new() { Index = 8, Name = S("marker"), Path = S("marker.x"), Scale = .15f,
                ParentModelIndex = 7, ParentBoneIndex = 3, Translation = new(1,0,0),
                InitialKeyframe = Key(0,0,7), Keyframes = [Key(1,32,19), Key(2,34,-1)] }]);
    }

    public static byte[] Portraits(string layout)
    {
        Template.Require(layout is "solo" or "twins" or "reverse" or "visibility" or "distinct", "unknown portrait layout");
        var left = Actor(7, -2.7f, portrait: layout);
        return Scene(layout == "solo" ? [left] : [left, Actor(19, 2.7f, portrait: layout)], false, []);
    }

    public static byte[] Create(PmmModel? solo = null, bool support = false) =>
        Scene(solo == null ? [Actor(7, -2.7f,support), Actor(19, 2.7f,support)] : [solo], solo == null,
            [new(){Name=S("marker"),Path=S("marker.x"),Scale=1,
                ParentModelIndex=-1,ParentBoneIndex=-1,InitialKeyframe=new(){Scale=1,ParentModelIndex=-1,ParentBoneIndex=-1}}]);

    internal static byte[] Scene(PmmModel[] actors, bool animated, PmmAccessory[] props)
    {
        PmmCameraKeyframe Camera(int id, int frame, int previous, int next, float distance) => new()
        {
            ObjectIndex = id,
            Frame = frame,
            PreviousIndex = previous,
            NextIndex = next,
            Distance = distance,
            LookAt = new(0, 12.4f, 0),
            ParentModelIndex = -1,
            ParentBoneIndex = -1,
            Interpolation = Curves(6),
            Perspective = true,
            Fov = 35
        };
        var document = new PmmDocument
        {
            AnsiCodePage = 932,
            OutputWidth = 800,
            OutputHeight = 600,
            TimelineWidth = 400,
            CameraFov = 35,
            PanelStates = new byte[7],
            SelectedModelIndex = 7,
            Models = actors,
            Camera = new()
            {
                InitialKeyframe = Camera(0, 0, 0, animated ? 2 : 0, -26),
                Keyframes = !animated ? [] : [Camera(2, 19, 0, 5, -26), Camera(5, 20, 2, 8, -18), Camera(8, 52, 5, 14, -17), Camera(14, 75, 8, 0, -16)],
                LookAt = new(0, 12.4f, 0),
                Position = new(0, 0, -24),
                Perspective = true
            },
            Light = new() { InitialKeyframe = new() { Color = new(.6f), Direction = new(.5f, -1, 1) }, Color = new(.6f), Direction = new(.5f, -1, 1) },
            AccessoryNames = props.Select(p => p.Name).ToArray(),
            Accessories = props,
            Gravity = new() { Acceleration = 9.8f, Direction = -Vector3.UnitY, InitialKeyframe = new() { Acceleration = 9.8f, Direction = -Vector3.UnitY } },
            SelfShadow = new() { Enabled = true, Distance = .01f, InitialKeyframe = new() { Mode = 1, Distance = .01f } },
            Settings = new()
            {
                PreferredFps = 30,
                EdgeColorRgb = [0, 0, 0],
                UnknownMatrix = new byte[64],
                CameraLookAtModelIndex = -1,
                CameraLookAtBoneIndex = -1,
                PhysicsGroundEnabled = true,
                SelectionTrailerFlag = 0
            },
            UnknownTail = [0x59, 0x44, 0x4c, 0x21]
        };
        return PmmWriter.ToBytes(document);
    }
}
