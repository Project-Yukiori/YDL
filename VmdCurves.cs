using System.Globalization;
using System.Text.Json;
using J = System.Text.Json.JsonElement;

static partial class Scene
{
    sealed record CurveChange(string Channel, int[] Previous, int[] Controls, int[] StoredBefore, int[] StoredAfter);

    // Slice s is the row-major 4 x 4 control table shifted left by s bytes.
    // Playback reads the selected channel from its own slice. Positions 2 and
    // 3 in slice zero are reserved and cannot be used as duplicate evidence.
    static int[] BoneCurve(J curve, byte[] tail, int channel, int[] controls)
    {
        int[] previous = new int[4];
        for (int p=0; p<4; p++)
        {
            int flat = 4*p + channel;
            int value = channel == 0 ? curve[p].GetInt32() : tail[16*(channel-1)+4*p];
            Require(value <= 127, "invalid bone slice control");
            previous[p] = value;
            if (flat is not (2 or 3))
                Require(curve[p].GetInt32() == value, "inconsistent bone curve copies");
            for (int s=1; s<=Math.Min(flat,3); s++)
            {
                int index = 16*(s-1) + flat-s;
                Require(tail[index] == value, "inconsistent bone curve copies");
                tail[index] = (byte)controls[p];
            }
        }
        return previous;
    }

    sealed class CurvePlan
    {
        readonly Dictionary<string,byte[]> tails = [];
        readonly Dictionary<string,List<CurveChange>> edits = [];

        public void Add(Moment target, string kind, string channel, string[] words, Dictionary<J,byte[]> fields)
        {
            string[] channels = kind switch
            {
                "bone" => ["x","y","z","rotation"],
                "camera" => ["x","y","z","rotation","distance","fov"],
                _ => throw new InvalidDataException("curve requires bone or camera")
            };
            int index = Array.IndexOf(channels, channel);
            Require(index >= 0, "invalid "+kind+" curve channel "+channel);
            int[] controls = words.Select(w =>
            {
                Require(int.TryParse(w,NumberStyles.None,CultureInfo.InvariantCulture,out int n) && n <= 127,
                    "expected integer curve control in [0,127]");
                return n;
            }).ToArray();
            var key = target.Key;
            var curves = key.GetProperty("curves");
            Require(curves.GetArrayLength() == channels.Length, target.Id+": missing explicit curves");
            var curve = curves[index];
            if (!edits.TryGetValue(target.Id,out var changed)) edits.Add(target.Id,changed=[]);
            Require(!changed.Any(c => c.Channel == channel), target.Id+": duplicate curve "+channel);
            int[] stored = curve.EnumerateArray().Select(v => v.GetInt32()).ToArray();
            int[] previous;
            if (kind == "bone")
            {
                if (!tails.TryGetValue(target.Id,out var tail))
                    tails.Add(target.Id,tail=key.GetProperty("tail").GetBytesFromBase64());
                previous = BoneCurve(curve,tail,index,controls);
            }
            else previous = stored;
            Require(!previous.SequenceEqual(controls), target.Id+": unchanged curve "+channel);
            int[] updated = [..stored];
            for (int i=0; i<4; i++)
            {
                if (kind == "bone" && index >= 2 && i == 0) continue;
                updated[i] = controls[i];
                if (controls[i] != previous[i])
                    fields.Add(curve[i],JsonSerializer.SerializeToUtf8Bytes(controls[i]));
            }
            changed.Add(new(channel,previous,controls,stored,updated));
        }

        public void Finish(View view, Dictionary<J,byte[]> fields)
        {
            foreach (var (id,bytes) in tails)
            {
                var tail = view.Keys[id].Key.GetProperty("tail");
                if (!tail.GetBytesFromBase64().AsSpan().SequenceEqual(bytes))
                    fields.Add(tail,JsonSerializer.SerializeToUtf8Bytes(bytes));
            }
        }

        public List<CurveChange>? Changes(string id) => edits.GetValueOrDefault(id);
    }
}
