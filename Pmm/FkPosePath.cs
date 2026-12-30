using Candidate = FkPoseSearch.Candidate;

// Input rows contain only proposals eligible for that frame. The two window
// endpoints and any available neighbors are fixed, never proposed edits.
static class FkPosePath
{
    sealed record State(State? Prior, double[] Angles, Candidate? Choice, int ChangedBones, int Changes, double Travel, double Margin)
    {
        public bool BetterThan(State other) =>
            ChangedBones != other.ChangedBones ? ChangedBones < other.ChangedBones :
            Changes != other.Changes ? Changes < other.Changes :
            Travel != other.Travel ? Travel < other.Travel :
            Margin > other.Margin;
    }

    static bool Connect(State from, double[] to, double? step, double acceleration)
    {
        for (int i = 0; i < to.Length; i++)
        {
            double velocity = to[i]-from.Angles[i];
            if (!double.IsFinite(velocity) || step is double bound && (Math.Abs(velocity) >= 180 || Math.Abs(velocity) > bound)) return false;
            if (from.Prior is not null &&
                Math.Abs(velocity-(from.Angles[i]-from.Prior.Angles[i])) > acceleration) return false;
        }
        return true;
    }

    public static Candidate[]? Select(Candidate[][] rows, double[] first, double[] last,
        double maxStep, double maxAcceleration, double[]? before = null, double[]? after = null)
    {
        static State Guard(State? prior, double[] angles) => new(prior,angles,null,0,0,0,double.PositiveInfinity);
        State start = Guard(before == null ? null : Guard(null,before),first);
        IEnumerable<State> frontier = [start];
        foreach (var row in rows)
        {
            // Future acceleration depends on two consecutive poses. Paths with
            // the same pair have identical remaining options.
            var next = new Dictionary<(Candidate?,Candidate),State>();
            foreach (var previous in frontier)
            foreach (var candidate in row)
            {
                if (!Connect(previous,candidate.Angles,maxStep,maxAcceleration)) continue;
                var key = (previous.Choice,candidate);
                var state = new State(previous,candidate.Angles,candidate,
                    previous.ChangedBones+(candidate.ChangedBones ?? candidate.Changed),
                    previous.Changes+candidate.Changed, previous.Travel+candidate.Travel,
                    Math.Min(previous.Margin,candidate.Margin));
                if (!next.TryGetValue(key,out var old) || state.BetterThan(old)) next[key] = state;
            }
            if (next.Count == 0) return null;
            frontier = next.Values;
        }

        State? best = null;
        foreach (var end in frontier)
        {
            if (!Connect(end,last,maxStep,maxAcceleration)) continue;
            // The old step outside the window is fixed. Only its acceleration
            // relative to our last edited step is part of the solve budget.
            if (after != null && !Connect(Guard(end,last),after,null,maxAcceleration)) continue;
            if (best == null || end.BetterThan(best)) best = end;
        }
        if (best == null) return null;
        var choices = new Candidate[rows.Length];
        for (int i = rows.Length-1; i >= 0; i--)
        {
            choices[i] = best!.Choice!;
            best = best.Prior;
        }
        return choices;
    }
}
