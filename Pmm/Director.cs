using System.Numerics;
using Yukiori.Formats;
using static Template;

record Intent(string Arm, int Start, int End, double OutlierDegrees, string Smile, int[] SmileKeys,
    int DelayFrames, int PushFrame, double DistanceDelta);

static class Director
{
    public static Quaternion Rotation(double degrees)
    {
        double half = degrees * Math.PI / 360;
        return new(0, 0, (float)Math.Sin(half), (float)Math.Cos(half));
    }
    public static byte[] Bytes(double degrees) => Bytes(Rotation(degrees));
    public static byte[] Bytes(Quaternion q)
    {
        return [.. BitConverter.GetBytes(q.X), .. BitConverter.GetBytes(q.Y), .. BitConverter.GetBytes(q.Z), .. BitConverter.GetBytes(q.W)];
    }
    public static double Angle(PmmBoneKeyframe key)
    {
        var q = key.Rotation;
        Require(q.X == 0 && q.Y == 0 && q.W > 0 && Math.Abs(q.LengthSquared() - 1) < 1e-6, "requires normalized planar Z rotation");
        return Math.Atan2(q.Z, q.W) * 360 / Math.PI;
    }
    public sealed record Advice(string Version, int Actor, string Space, string Review, Edit[] Proposal, object[] Observations);
    public static Advice Advise(Template t, Scope scope, Intent intent)
    {
        Require(scope.Tracks.Contains(intent.Arm) && scope.Tracks.Contains(intent.Smile) && scope.Tracks.Contains("camera"), "outside selection");
        Require(intent.OutlierDegrees > 0 && intent.Start < intent.End, "invalid intent");
        var observations = new List<object>();
        var edits = new List<Edit>();
        var keys = t.Tracks[intent.Arm].Cast<PmmBoneKeyframe>().ToArray();
        var first = keys.Single(k => k.Frame == intent.Start);
        var last = keys.Single(k => k.Frame == intent.End);
        var angle = keys.Select(Angle).ToArray();
        for (int i = 1; i < keys.Length; i++)
        {
            var key = keys[i];
            int f = key.Frame, dt = f - keys[i - 1].Frame;
            if (f < scope.Start || f >= scope.End) continue;
            double velocity = (angle[i] - angle[i - 1]) / dt;
            string reason = "ordinary";
            double? residual = null;
            double? target = null;
            if (velocity == 0) reason = "hold";
            else if (dt == 1) reason = "one-frame accent";
            else if (f > intent.Start && f < intent.End && i + 1 < keys.Length)
            {
                double trend = Angle(first) + (Angle(last) - Angle(first)) * (f - first.Frame) / (last.Frame - first.Frame);
                residual = angle[i] - trend;
                if (Math.Abs(residual.Value) >= intent.OutlierDegrees && velocity * (angle[i + 1] - angle[i]) < 0)
                {
                    reason = "reversal outside authored trend";
                    target = Math.Round(angle[i - 1] + (angle[i + 1] - angle[i - 1]) * dt / (keys[i + 1].Frame - keys[i - 1].Frame), 4);
                    edits.Add(new(intent.Arm, f, "turnZ", [target.Value]));
                }
            }
            observations.Add(new
            {
                track = intent.Arm,
                frame = f,
                previous = keys[i - 1].Frame,
                angleDeg = angle[i],
                degreesPerFrame = velocity,
                residualDeg = residual,
                suggestedDeg = target,
                reason,
                review = reason != "ordinary",
                locked = scope.Locks.Any(l => l.Track == intent.Arm && f >= l.Start && f < l.End)
            });
        }
        foreach (int frame in intent.SmileKeys)
            edits.Add(new(intent.Smile, frame, "move", [checked(frame + intent.DelayFrames)]));
        var camera = (PmmCameraKeyframe)t.Tracks["camera"].Single(k => k.Frame == intent.PushFrame);
        var distance = Plan.CanonicalScalar((float)(camera.Distance + intent.DistanceDelta));
        edits.Add(new("camera", camera.Frame, "distance", [distance]));
        Plan.Apply(t, scope, edits.ToArray());
        return new("YDL-ARM/1", scope.Actor, "PMM local Z degrees, 30 fps; camera distance in model units",
            "Check planned accents, finger world movement, framing of both actors and smile timing before approval.",
            edits.ToArray(), observations.ToArray());
    }
}
