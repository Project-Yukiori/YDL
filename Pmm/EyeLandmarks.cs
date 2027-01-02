using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static ModelProfile;

// PMM slots and PMX indices are separate address spaces. A named eye can be PMX-only.
sealed class EyeLandmarks
{
    sealed record Source(string Status, int[] Candidates, int? AnchorIndex = null, int? AnchorSlot = null,
        Vector3? RestOffset = null)
    {
        public Vector3? Position(PmmProjectPlayback playback, int actor)
        {
            if (AnchorSlot is not int slot) return null;
            var world = playback.GetBoneWorldTransform(actor, slot);
            return RestOffset is Vector3 offset ? Vector3.Transform(offset, world) : world.Translation;
        }
    }

    internal readonly record struct Points(Vector3? Left, Vector3? Right, Vector3? Control)
    {
        public Vector3? Midpoint => (Left + Right) * 0.5f;
    }

    readonly int actor;
    readonly string digest;
    readonly IReadOnlyList<PmxBone> bones;
    readonly Dictionary<int, int> slots;
    readonly Source left, right, control;
    readonly List<object> frames = [];

    public EyeLandmarks(Template scene, PmmModel model)
    {
        actor = model.Index;
        digest = ModelHash(scene, actor);
        bones = scene.Models[actor].Model.Bones;
        slots = Enumerable.Range(0, model.BoneNames.Count)
            .ToDictionary(slot => scene.Bound($"m{actor}/b{slot}").PmxIndex);
        var names = bones.Select(b => (Local: RigRoles.LandmarkRole(b.Name),
            English: RigRoles.LandmarkRole(b.EnglishName))).ToArray();

        Source Resolve(string role)
        {
            var matches = Enumerable.Range(0, bones.Count)
                .Where(i => names[i].Local == role || names[i].English == role).ToArray();
            if (matches.Length == 0) return new("missing", matches);
            if (matches.Length != 1) return new("ambiguous", matches);
            int index = matches[0];
            var (local, english) = names[index];
            if (local != null && english != null && local != english) return new("ambiguous", matches);
            if (slots.TryGetValue(index, out int slot)) return new("bound", matches, index, slot);

            // Rigid rest offset only. No invented PMM slots or substitution of the control for an eye.
            var visited = new HashSet<int> { index };
            int parent = bones[index].ParentIndex;
            while ((uint)parent < (uint)bones.Count && visited.Add(parent))
            {
                if (slots.TryGetValue(parent, out slot))
                    return new("estimated", matches, parent, slot, bones[index].Position - bones[parent].Position);
                parent = bones[parent].ParentIndex;
            }
            return new("unanchored", matches);
        }

        left = Resolve("leftEye");
        right = Resolve("rightEye");
        control = Resolve("eyes");
    }

    internal Points Sample(PmmProjectPlayback playback) =>
        new(left.Position(playback, actor), right.Position(playback, actor), control.Position(playback, actor));

    static float[]? Coordinates(Vector3? point) => point is Vector3 v ? V(v) : null;

    internal void Add(int frame, Points points) => frames.Add(new
    {
        frame, leftEye = Coordinates(points.Left), rightEye = Coordinates(points.Right),
        eyeMidpoint = Coordinates(points.Midpoint), eyeControl = Coordinates(points.Control)
    });

    string? Track(int? slot) => slot is int s ? $"m{actor}/b{s}" : null;

    object Evidence(Source source) => new
    {
        source.Status,
        candidates = source.Candidates.Select(i => new
        {
            pmxIndex = i, bones[i].Name, bones[i].EnglishName, bones[i].ParentIndex,
            track = slots.TryGetValue(i, out int slot) ? Track(slot) : null
        }),
        source.AnchorIndex, anchorTrack = Track(source.AnchorSlot), restOffset = Coordinates(source.RestOffset)
    };

    string MidpointStatus => left.AnchorSlot == null || right.AnchorSlot == null ? "unavailable"
        : left.RestOffset != null || right.RestOffset != null ? "estimated" : "derived";

    public object Summary() => new
    {
        leftEye = left.Status, rightEye = right.Status, eyeControl = control.Status, eyeMidpoint = MidpointStatus
    };

    public object Report() => new
    {
        actor, modelSha256 = digest,
        method = "Exact PMX name aliases. Kinematic world xyz in model units, Y up. Bone centers only, no mesh, pixel or visibility inference. Estimated points follow a bound ancestor rigidly and ignore intermediate animation, IK and append effects.",
        leftEye = Evidence(left), rightEye = Evidence(right), eyeControl = Evidence(control),
        eyeMidpoint = new { status = MidpointStatus, method = "(leftEye + rightEye) / 2" },
        frames
    };
}
