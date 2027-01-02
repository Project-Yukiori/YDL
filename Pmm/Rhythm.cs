using System.Numerics;
using Yukiori.Formats;
using static Template;

record Leg(string Hip, string Knee, string Foot);
record Support(string Side, int Start, int End, bool Landing = true);
record GaitRequest(string Pelvis, Leg Left, Leg Right, Support[] Supports, double? SlideBudget = null);
record RhythmRequest(GaitRequest? Gait = null, Effort[]? Efforts = null);

// Event labels and windows are authored. Sample only the selected actor's evaluated bones.
sealed class Rhythm
{
    readonly ObservationRequest window;
    readonly Dictionary<string, int> bones;
    readonly List<Pose[]> frames = new();
    readonly Gait? gait;
    readonly Effort[] efforts;

    public Rhythm(Template scene, ObservationRequest window, RhythmRequest request)
    {
        this.window = window;
        bones = window.Tracks.Select((track, i) => (track, i))
            .Where(k => scene.Tracks[k.track][0] is PmmBoneKeyframe)
            .ToDictionary(k => k.track, k => k.i);
        efforts = request.Efforts ?? [];
        Require(request.Gait != null || efforts.Length > 0, "missing rhythm evidence");
        if (request.Gait != null) gait = new Gait(scene, this, request.Gait);
        var labels = new HashSet<string>();
        int previous = window.Start;
        foreach (var effort in efforts)
        {
            if (effort == null || effort.Label == null || effort.Signals == null)
                throw new InvalidDataException("invalid effort");
            foreach (var s in effort.Signals)
                if (s == null) throw new InvalidDataException("invalid effort signal");
            if (effort.Pauses != null)
                foreach (var p in effort.Pauses)
                    if (p == null) throw new InvalidDataException("invalid pause");
            Require(labels.Add(effort.Label) && effort.Start >= previous, "duplicate or overlapping effort");
            effort.Validate(this);
            previous = effort.End;
        }
    }

    public void CheckBone(string id)
    {
        if (id == null) throw new InvalidDataException("select actor bone");
        Require(bones.ContainsKey(id), "select actor bone " + id);
    }
    public void CheckWindow(int start, int end) =>
        Require(start >= window.Start && end <= window.End && end > start, "event outside observation window");
    public int Actor => window.Actor;
    public int Start => window.Start;
    public int End => window.End;
    public bool Detail => window.Detail;
    public void Add(Pose[] poses) => frames.Add(poses);
    public Pose At(string id, int f) => frames[f - Start][bones[id]];
    public Vector3 Position(string id, int f) => At(id, f).World!.Value.Translation;

    public object Report() => new
    {
        evidence = new
        {
            measured = "evaluated joint transforms, rest lengths, discrete differences",
            authored = "support intervals and landings, event windows, targets, budgets, intended holds",
            proxy = "pelvis for mass transfer, ankle for foot, local channel for effort and attention",
            unknown = new[] { "floor contact", "ground reaction force", "mass distribution", "actual gaze", "style" }
        },
        gait = gait?.Report(),
        efforts = efforts.Length == 0 ? null : efforts.Select((e, i) => e.Measure(this, i == 0 ? null : e.Start - efforts[i-1].Start))
    };
}
