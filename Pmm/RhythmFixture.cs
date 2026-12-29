using System.Numerics;
using Yukiori.Formats;
using static Fixture;

// Paired with the generated Walker rig in sample/rhythm.py. Keys are authored local transforms.
static class RhythmFixture
{
    static readonly string[] Names = ["Pelvis", "HipL", "KneeL", "FootL", "HipR", "KneeR", "FootR",
        "Trunk", "Shoulder", "Wrist", "Finger", "Head", "Eyes", "Chest"];
    const int Last = 124;

    public static byte[] Create(string version)
    {
        Template.Require(version is "natural" or "shuffle" or "slide", "unknown walk");
        var initial = new List<PmmBoneKeyframe>();
        var keys = new List<PmmBoneKeyframe>();
        for (int frame = 0; frame <= Last; frame++)
        {
            var pose = Sample(frame, version);
            for (int i = 0; i < Names.Length; i++)
            {
                int n = frame * Names.Length + i;
                (frame == 0 ? initial : keys).Add(new()
                {
                    Frame = frame, ObjectIndex = n, PreviousIndex = frame == 0 ? 0 : n - Names.Length,
                    NextIndex = frame == Last ? 0 : n + Names.Length, Interpolation = Curves(4),
                    Translation = pose[i].Position, Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, pose[i].Yaw)
                });
            }
        }
        return Fixture.Create(new()
        {
            Index = 7, Name = S("Walker"), EnglishName = S("Walker"), Path = S("walker.pmx"),
            BoneNames = Names.Select(S).ToArray(), Visible = true, SelectedMorphIndices = [-1,-1,-1,-1],
            LastFrame = Last, InitialBoneKeyframes = initial, BoneKeyframes = keys,
            InitialModelKeyframe = new() { Visible = true },
            BoneStates = initial.Select(k => new PmmBoneState(0, k.Translation, k.Rotation, false, false, 0)).ToArray()
        });
    }

    static (Vector3 Position, float Yaw)[] Sample(int frame, string version)
    {
        var pose = new (Vector3 Position, float Yaw)[Names.Length];
        int interval = version == "shuffle" ? 6 : 12;
        int overlap = interval / 3;
        int f = Math.Min(frame, 60);
        float travel = interval / 8f;
        float phase = Math.Min(1, (f % interval) / (float)(overlap-1));
        float side = (f / interval) % 2 == 0 ? -1 : 1;
        var pelvis = new Vector3(.24f * side * (2*phase-1), 4.55f + .15f*phase, f/8f - travel/2);
        pose[0].Position = pelvis - new Vector3(0, 4.7f, 0);

        void Leg(int hipIndex, float x, float length, int offset)
        {
            int elapsed = (f + 2*interval - offset) % (2*interval);
            float swing = Math.Max(0, (elapsed - interval - overlap) / (float)(interval-overlap));
            float z = (f-elapsed)/8f + 2*travel*swing;
            if (version == "slide" && hipIndex == 4)
                z += .5f * Math.Max(0, 1-Math.Abs(f-18)/5f);
            var ankle = new Vector3(x, 1.6f*swing*(1-swing), z);
            var hip = pelvis + new Vector3(x, 0, 0);
            var d = ankle-hip;
            var bend = Vector3.Normalize(Vector3.Cross(d, Vector3.UnitX));
            var knee = (hip+ankle)/2 + bend*MathF.Sqrt(length*length - d.LengthSquared()/4);
            var rest = new Vector3(0, -length, 0);
            pose[hipIndex+1].Position = knee-hip-rest;
            pose[hipIndex+2].Position = ankle-knee-rest;
        }
        Leg(1, -.65f, 2.55f, 0);
        Leg(4, .65f, 2.75f, interval);

        if (frame >= 65)
        {
            int t = (frame-65)%30;
            float Rise(int start, int duration) => Math.Clamp((t-start)/(float)duration, 0, 1);
            float Pulse(int start, int duration) => Rise(start, duration) - Rise(24, 5);
            pose[7].Position.Z = -.25f*Pulse(1, 6);
            pose[8].Position.Z = -.125f*Pulse(3, 5);
            pose[9].Position.Z = -.5f*(Pulse(5, 6) + .25f*(Rise(11, 2)-Rise(13, 3)));
            pose[10].Position.Y = -.0625f*Pulse(2, 4);
            pose[11].Yaw = .3f*Pulse(4, 5);
            pose[12].Yaw = .2f*Pulse(2, 4);
            pose[13].Position.Y = .125f*Pulse(0, 6);
        }
        return pose;
    }
}
