using System.Globalization;
using System.Numerics;
using Yukiori.Animation;
using Yukiori.Formats;
using static Template;

record BakeTrack(string Track, int[] Frames);
record BakeKeys(string Revision, int Actor, string ModelSha256, BakeTrack[] Tracks);
record BakeStep(BakeKeys Bake, Edit[] Edits, string Output);

sealed class SpliceBake
{
    sealed record Gap(int Left, int Right, int[] Inserted, bool Constant, bool Linear);
    sealed record Tail(int LastFrame, int MaxFrame);

    readonly SpliceCurve original;
    readonly Gap[] gaps;
    readonly Tail? tail;

    public string Track { get; }
    public PmmKeyframe[] Before { get; }
    public PmmKeyframe[] After { get; }
    public int[] InsertedFrames { get; }

    SpliceBake(string track, PmmKeyframe[] before, PmmKeyframe[] after, int[] insertedFrames,
        SpliceCurve original, Gap[] gaps, Tail? tail)
    {
        Track = track;
        Before = before;
        After = after;
        InsertedFrames = insertedFrames;
        this.original = original;
        this.gaps = gaps;
        this.tail = tail;
    }

    static bool SameQuaternion(Quaternion a, Quaternion b) =>
        a == b || (a.X == -b.X && a.Y == -b.Y && a.Z == -b.Z && a.W == -b.W);

    static Quaternion NormalizeAligned(Quaternion q, Quaternion reference)
    {
        double lenSq = (double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W;
        Require(double.IsFinite(lenSq) && lenSq > 0, "nonfinite local curve");
        double len = Math.Sqrt(lenSq);
        var unit = new Quaternion((float)(q.X / len), (float)(q.Y / len), (float)(q.Z / len), (float)(q.W / len));
        if (Quaternion.Dot(unit, reference) < 0f) unit = -unit;
        return unit;
    }

    static bool IsLinearChannel(IReadOnlyList<byte> p, int i) =>
        p[i] == p[i + 1] && p[i + 2] == p[i + 3];

    static bool IsLinear(IReadOnlyList<byte> p) =>
        IsLinearChannel(p, 0) && IsLinearChannel(p, 4) && IsLinearChannel(p, 8) && IsLinearChannel(p, 12);

    static PmmBoneKeyframe CloneWithInterpolation(PmmBoneKeyframe key, byte[] interpolation) => new()
    {
        Offset = key.Offset,
        RecordIndex = key.RecordIndex,
        ObjectIndex = key.ObjectIndex,
        Frame = key.Frame,
        PreviousIndex = key.PreviousIndex,
        NextIndex = key.NextIndex,
        Selected = key.Selected,
        Interpolation = interpolation,
        Translation = key.Translation,
        Rotation = key.Rotation,
        PhysicsDisabled = key.PhysicsDisabled
    };

    static double Cubic(double u, double p1, double p2)
    {
        double inv = 1.0 - u;
        return 3.0 * inv * inv * u * p1 + 3.0 * inv * u * u * p2 + u * u * u;
    }

    static double SolveX(double x1, double x2, double target)
    {
        if (target <= 0.0) return 0.0;
        if (target >= 1.0) return 1.0;
        double lo = 0.0, hi = 1.0;
        for (int i = 0; i < 60; i++)
        {
            double mid = (lo + hi) * 0.5;
            if (Cubic(mid, x1, x2) < target) lo = mid;
            else hi = mid;
        }
        return (lo + hi) * 0.5;
    }

    static (double C0, double C1, double C2, double C3) Subdivide1D(double p1, double p2, double ua, double ub)
    {
        // Restrict [0, 1] -> [0, ub] via De Casteljau.
        double a0 = 0.0;
        double a1 = ub * p1;
        double q12 = p1 + ub * (p2 - p1);
        double q23 = p2 + ub * (1.0 - p2);
        double a2 = a1 + ub * (q12 - a1);
        double q123 = q12 + ub * (q23 - q12);
        double a3 = a2 + ub * (q123 - a2);

        // Restrict [0, ub] -> [ua, ub] by taking the right portion from s = ua / ub.
        double s = ub > 0.0 ? ua / ub : 0.0;
        double r01 = a0 + s * (a1 - a0);
        double r12 = a1 + s * (a2 - a1);
        double r23 = a2 + s * (a3 - a2);
        double r012 = r01 + s * (r12 - r01);
        double r123 = r12 + s * (r23 - r12);
        double r0123 = r012 + s * (r123 - r012);
        return (r0123, r123, r23, a3);
    }

    static (byte X1, byte Y1, byte X2, byte Y2) SubdivideChannel(
        byte x1b, byte y1b, byte x2b, byte y2b, double ta, double tb, bool isRight)
    {
        if (x1b == y1b && x2b == y2b)
            return isRight ? (x1b, y1b, x2b, y2b) : ((byte)20, (byte)20, (byte)107, (byte)107);
        double x1 = x1b / 127f, y1 = y1b / 127f, x2 = x2b / 127f, y2 = y2b / 127f;
        double ua = ta <= 0.0 ? 0.0 : SolveX(x1, x2, ta);
        double ub = tb >= 1.0 ? 1.0 : SolveX(x1, x2, tb);
        if (ub <= ua) return (20, 20, 107, 107);
        var (sx0, sx1, sx2, sx3) = Subdivide1D(x1, x2, ua, ub);
        var (sy0, sy1, sy2, sy3) = Subdivide1D(y1, y2, ua, ub);
        double dx = sx3 - sx0, dy = sy3 - sy0;
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || dx <= 1e-9 || dy <= 1e-9)
            return (20, 20, 107, 107);
        var orig = new BezierCurve(x1b / 127f, y1b / 127f, x2b / 127f, y2b / 127f);
        double wa = orig.Evaluate(ta), wb = orig.Evaluate(tb), dw = wb - wa;
        if (!double.IsFinite(dw) || dw <= 1e-9)
            return (20, 20, 107, 107);
        double nx1 = Math.Clamp((sx1 - sx0) / dx, 0.0, 1.0) * 127.0;
        double ny1 = Math.Clamp((sy1 - sy0) / dy, 0.0, 1.0) * 127.0;
        double nx2 = Math.Clamp((sx2 - sx0) / dx, 0.0, 1.0) * 127.0;
        double ny2 = Math.Clamp((sy2 - sy0) / dy, 0.0, 1.0) * 127.0;
        ReadOnlySpan<double> samples = [0.1, 0.25, 0.4, 0.5, 0.6, 0.75, 0.9];
        Span<double> targets = stackalloc double[samples.Length];
        for (int i = 0; i < samples.Length; i++)
            targets[i] = Math.Clamp((orig.Evaluate(ta + (tb - ta) * samples[i]) - wa) / dw, 0.0, 1.0);
        static (byte Lo, byte Hi, bool Same) Bounds(double v)
        {
            byte lo = (byte)Math.Clamp((int)Math.Floor(v), 0, 127);
            byte hi = (byte)Math.Clamp((int)Math.Ceiling(v), 0, 127);
            return (lo, hi, lo == hi);
        }
        var rx1 = Bounds(nx1); var ry1 = Bounds(ny1); var rx2 = Bounds(nx2); var ry2 = Bounds(ny2);
        var best = ((byte)20, (byte)20, (byte)107, (byte)107);
        double bestErr = double.PositiveInfinity;
        for (int ix1 = 0; ix1 < (rx1.Same ? 1 : 2); ix1++)
        {
            byte cx1 = ix1 == 0 ? rx1.Lo : rx1.Hi;
            for (int iy1 = 0; iy1 < (ry1.Same ? 1 : 2); iy1++)
            {
                byte cy1 = iy1 == 0 ? ry1.Lo : ry1.Hi;
                for (int ix2 = 0; ix2 < (rx2.Same ? 1 : 2); ix2++)
                {
                    byte cx2 = ix2 == 0 ? rx2.Lo : rx2.Hi;
                    for (int iy2 = 0; iy2 < (ry2.Same ? 1 : 2); iy2++)
                    {
                        byte cy2 = iy2 == 0 ? ry2.Lo : ry2.Hi;
                        var cand = new BezierCurve(cx1 / 127f, cy1 / 127f, cx2 / 127f, cy2 / 127f);
                        double err = 0;
                        for (int s = 0; s < samples.Length; s++)
                            err = Math.Max(err, Math.Abs(cand.Evaluate(samples[s]) - targets[s]));
                        if (err < bestErr) { bestErr = err; best = (cx1, cy1, cx2, cy2); }
                    }
                }
            }
        }
        return best;
    }

    public static SpliceBake PlanTrack(Template source, PmmModel model, Scope scope, BakeTrack spec, int last)
    {
        if (spec == null || string.IsNullOrEmpty(spec.Track) || spec.Frames == null || spec.Frames.Length == 0)
            throw new InvalidDataException("empty bake track");
        string track = spec.Track;
        int actor = model.Index;
        Require(scope.Tracks.Contains(track), "outside splice selection");
        string prefix = $"m{actor}/b";
        if (!track.StartsWith(prefix, StringComparison.Ordinal) ||
            !source.Tracks.TryGetValue(track, out var raw) || raw.Length == 0 || raw[0] is not PmmBoneKeyframe ||
            !int.TryParse(track.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int slot) ||
            track != $"{prefix}{slot}" ||
            model.ConstraintBoneIndices.Contains(slot) ||
            model.OutsideParentSubjectBoneIndices.Contains(slot))
            throw new InvalidDataException("unsupported splice bone");
        var before = raw.Cast<PmmBoneKeyframe>().ToArray();
        Require(before.Length > 0 && before[0].Frame == 0 && before[0].ObjectIndex == slot, "unsupported initial key");

        var existingFrames = before.Select(k => k.Frame).ToHashSet();
        int minFrame = Math.Max(1, scope.Start);
        var missing = spec.Frames.ToArray();
        for (int i = 0; i < missing.Length; i++)
        {
            int f = missing[i];
            Require((i == 0 || f > missing[i - 1]) && f >= minFrame && f < scope.End, "invalid bake frames");
            Require(f <= last, "solve exceeds playback");
            Require(!existingFrames.Contains(f), "bake frame already exists");
        }

        int j = 0;
        var rawGaps = new List<(int LeftIndex, PmmBoneKeyframe LeftKey, PmmBoneKeyframe RightKey, List<int> Missing)>();
        var tailMissing = new List<int>();
        foreach (int m in missing)
        {
            while (j + 1 < before.Length && before[j + 1].Frame < m) j++;
            if (j + 1 < before.Length)
            {
                if (rawGaps.Count == 0 || rawGaps[^1].LeftIndex != j)
                    rawGaps.Add((j, before[j], before[j + 1], [m]));
                else
                    rawGaps[^1].Missing.Add(m);
            }
            else tailMissing.Add(m);
        }

        var curve = new SpliceCurve(track, raw);
        var byFrame = before.ToDictionary(k => k.Frame, k => (PmmKeyframe)k);
        var inserted = new List<PmmBoneKeyframe>(missing.Length);
        var plannedGaps = new List<Gap>(rawGaps.Count);

        foreach (var (_, leftKey, rightKey, gapMissing) in rawGaps)
        {
            Require(leftKey.PhysicsDisabled == rightKey.PhysicsDisabled, "physics transition in splice");
            Require(rightKey.Interpolation.Count == 16 && rightKey.Interpolation.All(b => b <= 127), "invalid interpolation");
            bool constant = leftKey.Translation == rightKey.Translation &&
                SameQuaternion(leftKey.Rotation, rightKey.Rotation);
            if (!constant)
            {
                Require(leftKey.Frame >= scope.Start && rightKey.Frame <= scope.End, "influence outside splice selection");
                Require(scope.Locks.All(g => g.Track != track || g.End <= leftKey.Frame || g.Start > rightKey.Frame),
                    "manual lock in splice neighborhood");
            }
            else
            {
                foreach (int m in gapMissing)
                    Require(scope.Locks.All(g => g.Track != track || m < g.Start || m >= g.End),
                        "manual lock in splice neighborhood");
            }

            bool linear = constant || IsLinear(rightKey.Interpolation);
            plannedGaps.Add(new Gap(leftKey.Frame, rightKey.Frame, gapMissing.ToArray(), constant, linear));

            if (constant)
            {
                foreach (int m in gapMissing)
                {
                    inserted.Add(new PmmBoneKeyframe
                    {
                        Frame = m,
                        ObjectIndex = -1,
                        Offset = 0,
                        Translation = leftKey.Translation,
                        Rotation = leftKey.Rotation,
                        PhysicsDisabled = leftKey.PhysicsDisabled,
                        Interpolation = Plan.LinearControls(4)
                    });
                }
                continue;
            }

            double span = rightKey.Frame - leftKey.Frame;
            Quaternion prevRot = leftKey.Rotation;
            var origInterp = rightKey.Interpolation;
            for (int idx = 0; idx < gapMissing.Count; idx++)
            {
                int m = gapMissing[idx];
                var sampled = curve.Read(m);
                Require(float.IsFinite(sampled.Position.X) && float.IsFinite(sampled.Position.Y) &&
                    float.IsFinite(sampled.Position.Z), "nonfinite local curve");
                var rot = NormalizeAligned(sampled.Rotation, prevRot);
                prevRot = rot;
                byte[] interp;
                if (linear)
                {
                    interp = Plan.LinearControls(4);
                }
                else
                {
                    int segStart = idx == 0 ? leftKey.Frame : gapMissing[idx - 1];
                    double ta = (segStart - leftKey.Frame) / span;
                    double tb = (m - leftKey.Frame) / span;
                    interp = new byte[16];
                    for (int ch = 0; ch < 16; ch += 4)
                    {
                        var (cx1, cy1, cx2, cy2) = SubdivideChannel(
                            origInterp[ch], origInterp[ch + 1], origInterp[ch + 2], origInterp[ch + 3],
                            ta, tb, isRight: false);
                        interp[ch] = cx1; interp[ch + 1] = cy1; interp[ch + 2] = cx2; interp[ch + 3] = cy2;
                    }
                }
                inserted.Add(new PmmBoneKeyframe
                {
                    Frame = m,
                    ObjectIndex = -1,
                    Offset = 0,
                    Translation = sampled.Position,
                    Rotation = rot,
                    PhysicsDisabled = leftKey.PhysicsDisabled,
                    Interpolation = interp
                });
            }

            if (!linear)
            {
                int lastMissing = gapMissing[^1];
                double ta = (lastMissing - leftKey.Frame) / span;
                var rightInterp = new byte[16];
                for (int ch = 0; ch < 16; ch += 4)
                {
                    var (cx1, cy1, cx2, cy2) = SubdivideChannel(
                        origInterp[ch], origInterp[ch + 1], origInterp[ch + 2], origInterp[ch + 3],
                        ta, 1.0, isRight: true);
                    rightInterp[ch] = cx1; rightInterp[ch + 1] = cy1; rightInterp[ch + 2] = cx2; rightInterp[ch + 3] = cy2;
                }
                if (!rightInterp.SequenceEqual(origInterp))
                    byFrame[rightKey.Frame] = CloneWithInterpolation(rightKey, rightInterp);
            }
        }

        Tail? plannedTail = null;
        if (tailMissing.Count > 0)
        {
            var lastKey = before[^1];
            foreach (int m in tailMissing)
            {
                Require(scope.Locks.All(g => g.Track != track || m < g.Start || m >= g.End),
                    "manual lock in splice neighborhood");
                inserted.Add(new PmmBoneKeyframe
                {
                    Frame = m,
                    ObjectIndex = -1,
                    Offset = 0,
                    Translation = lastKey.Translation,
                    Rotation = lastKey.Rotation,
                    PhysicsDisabled = lastKey.PhysicsDisabled,
                    Interpolation = Plan.LinearControls(4)
                });
            }
            plannedTail = new Tail(lastKey.Frame, tailMissing[^1]);
        }

        var after = byFrame.Values.Concat(inserted).OrderBy(k => k.Frame).ToArray();
        return new SpliceBake(track, raw, after, missing, curve, plannedGaps.ToArray(), plannedTail);
    }

    bool InsideAnyModifiedRegion(double f)
    {
        foreach (var g in gaps)
            if (f > g.Left && f < g.Right) return true;
        if (tail is { } t && f > t.LastFrame && f <= t.MaxFrame) return true;
        return false;
    }

    public object Check(Template scene, int last)
    {
        var actual = scene.Tracks[Track];
        Require(actual.Select(k => (k.Frame, k.ObjectIndex)).SequenceEqual(After.Select(k => (k.Frame, k.ObjectIndex))),
            "bake track readback mismatch");
        var afterCurve = new SpliceCurve(Track, actual);

        // 1. Outside every modified gap: require bit-exact equality.
        var boundaryPoints = new HashSet<double>();
        foreach (var g in gaps)
        {
            boundaryPoints.Add(g.Left - 0.5);
            boundaryPoints.Add(g.Left);
            boundaryPoints.Add(g.Right);
            boundaryPoints.Add(g.Right + 0.5);
        }
        if (tail is { } tl)
        {
            boundaryPoints.Add(tl.LastFrame - 0.5);
            boundaryPoints.Add(tl.LastFrame);
            boundaryPoints.Add(tl.MaxFrame + 0.5);
        }
        foreach (double f in boundaryPoints)
        {
            if (f < 0 || f > last || InsideAnyModifiedRegion(f)) continue;
            Require(original.Read(f) == afterCurve.Read(f), "outside interpolation changed");
        }

        double peakOutsideDegrees = 0;
        double peakOutsidePosition = 0;

        // 2. Interior gaps.
        foreach (var g in gaps)
        {
            if (g.Constant)
            {
                long hStart = g.Left * 2L;
                long hEnd = Math.Min(g.Right, last) * 2L;
                for (long h = hStart; h <= hEnd; h++)
                {
                    double f = h * 0.5;
                    var bv = original.Read(f);
                    var av = afterCurve.Read(f);
                    if (bv != av)
                    {
                        var d = bv.Difference(av);
                        Require(bv.Position == av.Position && bv.Weight == av.Weight &&
                            double.IsFinite(d.Degrees) && d.Degrees <= 1e-4,
                            "bake sparse would alter outside curve");
                        peakOutsideDegrees = Math.Max(peakOutsideDegrees, d.Degrees);
                    }
                }
                continue;
            }

            double gapDeg = 0, gapPos = 0;
            void Measure(double f)
            {
                if (f < 0 || f > last) return;
                var d = original.Read(f).Difference(afterCurve.Read(f));
                Require(double.IsFinite(d.Degrees + d.Position + d.Weight), "nonfinite local curve");
                gapDeg = Math.Max(gapDeg, d.Degrees);
                gapPos = Math.Max(gapPos, d.Position);
            }
            for (long h = g.Left * 2L; h <= g.Inserted[0] * 2L; h++) Measure(h * 0.5);
            for (long h = g.Inserted[^1] * 2L; h <= g.Right * 2L; h++) Measure(h * 0.5);
            foreach (int f in g.Inserted) Measure(f);

            double maxDeg = g.Linear ? 0.01 : 0.5;
            double maxPos = g.Linear ? 1e-4 : 1e-3;
            if (gapDeg > maxDeg || gapPos > maxPos)
                throw new InvalidDataException("bake sparse would alter outside curve");
            peakOutsideDegrees = Math.Max(peakOutsideDegrees, gapDeg);
            peakOutsidePosition = Math.Max(peakOutsidePosition, gapPos);
        }

        // 3. Append tail.
        if (tail is { } t)
        {
            long hStart = t.LastFrame * 2L;
            long hEnd = Math.Min(last * 2L, t.MaxFrame * 2L + 1);
            for (long h = hStart; h <= hEnd; h++)
            {
                double f = h * 0.5;
                var bv = original.Read(f);
                var av = afterCurve.Read(f);
                if (bv != av)
                {
                    var d = bv.Difference(av);
                    Require(bv.Position == av.Position && bv.Weight == av.Weight &&
                        double.IsFinite(d.Degrees) && d.Degrees <= 1e-4,
                        "bake sparse would alter outside curve");
                    peakOutsideDegrees = Math.Max(peakOutsideDegrees, d.Degrees);
                }
            }
        }

        return new
        {
            track = Track,
            insertedFrames = InsertedFrames,
            peakOutsideDegrees,
            peakOutsidePosition
        };
    }
}
