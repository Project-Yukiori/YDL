using static Template;

// Omit both endpoints for the entire project. Speed is playback numerator/denominator.
record RetimeRequest(int? Start = null, int? End = null, int[]? Speed = null,
    int? Length = null, int[]? AudioAnchors = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    TimingProtection? Protection = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    TimingSurface? Surface = null);

sealed class FrameMap
{
    public int Start { get; }
    public int End { get; }
    public int Length { get; }
    public int Shift => Length - (End - Start);
    readonly int scale;
    readonly int divisor;
    readonly HashSet<int> cuts;

    public FrameMap(RetimeRequest request, int last, int[] cuts)
    {
        Require(request.Start.HasValue == request.End.HasValue, "provide both range endpoints");
        Start = request.Start ?? 0;
        End = request.End ?? checked(last + 1);
        Require(Start >= 0 && Start < End && End <= (long)last + 1, $"invalid range for last frame {last}");
        if (request.Speed is [> 0, > 0] speed && request.Length == null)
            (scale, divisor) = (speed[1], speed[0]);
        else if (request.Speed == null && request.Length is > 0)
            (scale, divisor) = (request.Length.Value, End - Start);
        else throw new InvalidDataException("choose one positive speed [numerator, denominator] or length");
        Length = Round(End - Start);
        Require(Length > 0 && (long)Start + Length <= int.MaxValue, "target range empty or overflowing");
        this.cuts = cuts.ToHashSet();
        foreach (int a in cuts)
        {
            Require(Inside(a) == Inside(a + 1), $"partial hard cut camera {a}/{a + 1} in [{Start},{End})");
            int right = Unconstrained(a + 1);
            Require(a != 0 || right == 1, "cannot move initial hard cut camera 0/1");
            Require(!Inside(a) || right > Start && right < Start + Length,
                $"hard cut camera {a}/{a + 1} mapped outside [{Start},{Start + Length})");
        }
    }

    bool Inside(int frame) => frame >= Start && frame < End;

    int Round(int delta)
    {
        long rounded = ((long)delta * scale + divisor / 2) / divisor;
        Require(rounded <= int.MaxValue, $"overflow at frame {(long)Start + delta}");
        return (int)rounded;
    }

    int Unconstrained(int frame) => frame < Start ? frame :
        frame >= End ? checked(frame + Shift) : checked(Start + Round(frame - Start));

    public int At(int frame)
    {
        Require(TryAt(frame, out int target), $"frame {frame} mapped outside [{Start},{Start + Length})");
        return target;
    }

    // A non-event sample can round to the excluded end of a compressed interval.
    // Only this range check is optional for inventory. Invalid inputs and overflow still fail.
    public bool TryAt(int frame, out int target)
    {
        Require(frame >= 0, $"invalid frame {frame}");
        target = cuts.Contains(frame) ? checked(Unconstrained(frame + 1) - 1) : Unconstrained(frame);
        return !Inside(frame) || (target >= Start && target < Start + Length);
    }

    public object Error(int frame)
    {
        int rounded = Unconstrained(frame);
        long numerator = Inside(frame) ? (long)(rounded - Start) * divisor - (long)(frame - Start) * scale : 0;
        return new { numerator, denominator = divisor, cutAdjustment = At(frame) - rounded };
    }

    public object Summary => new
    {
        from = new[] { Start, End }, to = new[] { Start, Start + Length }, Shift,
        ratio = new[] { scale, divisor }, rounding = "nearest, ties later",
        durationError = new { numerator = (long)Length * divisor - (long)(End - Start) * scale, denominator = divisor }
    };
}
