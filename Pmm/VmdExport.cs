using System.Numerics;
using System.Text.Json;
using Yukiori.Formats;
using J = System.Text.Json.JsonElement;

static partial class Scene
{
    internal static byte[] CheckName(string name, int width, string field, int codePage = 932)
    {
        Require(codePage is 932 or 936, "expected codePage 932 or 936");
        var encoding = LegacyAnsiEncoding.Create(codePage);
        Require(!name.Contains('\0'), field + ": embedded NUL");
        byte[] bytes;
        try { bytes = encoding.GetBytes(name); }
        catch (System.Text.EncoderFallbackException)
        {
            throw new InvalidDataException($"{field}: unencodable CP{codePage} name {name}");
        }
        Require(bytes.Length <= width, $"{field}: CP{codePage} {bytes.Length} exceeds {width} bytes");
        Require(encoding.GetString(bytes) == name, $"{field}: CP{codePage} name collision");
        return bytes;
    }

    static byte[] Interpolation(J key, bool camera)
    {
        var result = new byte[camera ? 24 : 64];
        int channel = 0;
        foreach (var curve in key.List("curves"))
        {
            if (camera)
            {
                int i = channel * 4;
                result[i] = curve[0].GetByte();
                result[i + 1] = curve[2].GetByte();
                result[i + 2] = curve[1].GetByte();
                result[i + 3] = curve[3].GetByte();
            }
            else
                for (int j = 0; j < 4; j++) result[channel + 4 * j] = curve[j].GetByte();
            channel++;
        }
        Require(channel != 0, key.S("id") + ": explicit VMD curves required");
        if (!camera) key.GetProperty("tail").GetBytesFromBase64().CopyTo(result, 16);
        return result;
    }

    public static byte[] ExportMotion(byte[] data, bool motionOnly)
    {
        Require(data.Length <= Package.MetadataLimit, "source exceeds budget");
        Validate(data);
        int skip = data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        using var doc = JsonDocument.Parse(data.AsMemory(skip));
        var root = doc.RootElement;
        Require(root.N("version") == 2, "YDL v1 lacks model header, record order, raw interpolation and perspective; use v2");
        Require(root.N("fps") == 30, "VMD requires 30 fps; resampling unsupported");
        if (!motionOnly)
        {
            Require(!root.List("locks").Any(), "locks cannot be represented in VMD");
            Require(!root.List("resources").Any(), "resources cannot be represented in VMD");
        }
        Require(root.List("actors").Count() <= 1, "multiple actors require separate VMDs");
        string model = root.GetProperty("vmd").GetProperty("model").GetString()!;
        CheckName(model, 20, "model");
        var names = new Dictionary<(string, string), string>();
        var beats = Index(root, "beats");
        var spans = Resolve(beats);
        int? FirstFrame(string track)
        {
            return (from pair in beats
                    from write in pair.Value.List("write")
                    where write.S("track") == track
                    from key in write.List("keys")
                    select (int?)(key.N("frame") + (write.S("time") == "beat" ? spans[pair.Key].Start : 0))).Min();
        }
        var tracks = Index(root, "tracks");
        foreach (var (id, t) in tracks)
        {
            string kind = t.S("kind"), name = t.GetProperty("name").GetString()!;
            Require(kind != "ik", id + ": unsupported IK/visibility");
            if (kind != "camera") CheckName(name, 15, id);
            var target = (kind, kind == "camera" ? "" : name);
            if (!names.TryAdd(target, id))
            {
                string other = names[target];
                int size = LegacyAnsiEncoding.Create(932).GetByteCount(target.Item2);
                throw new InvalidDataException($"{kind} track name collision {name} ({size} bytes): {other}@{FirstFrame(other)}, {id}@{FirstFrame(id)}");
            }
        }
        var bones = new SortedDictionary<int, VmdBoneKeyframe>();
        var morphs = new SortedDictionary<int, VmdMorphKeyframe>();
        var cameras = new SortedDictionary<int, VmdCameraKeyframe>();
        var written = new HashSet<string>();
        foreach (var (beat, b) in beats)
        {
            Require(!b.List("solve").Any() && !b.List("keep").Any(), beat + ": solve/keep needs explicit baking");
            foreach (var w in b.List("write"))
            {
                var t = tracks[w.S("track")];
                string name = t.GetProperty("name").GetString()!;
                foreach (var k in w.List("keys"))
                {
                    written.Add(w.S("track"));
                    string id = k.S("id");
                    uint frame = (uint)(k.N("frame") + (w.S("time") == "beat" ? spans[beat].Start : 0));
                    int order = k.N("order");
                    var v = k.GetProperty("value");
                    float F(int i) => Single(v[i], id);
                    Vector3 V(int i) => new(F(i), F(i + 1), F(i + 2));
                    string error = id + ": duplicate section order " + order;
                    switch (t.S("kind"))
                    {
                        case "bone":
                            Require(bones.TryAdd(order, new()
                            {
                                BoneName = name,
                                Frame = frame,
                                Translation = V(0),
                                Rotation = new(F(3), F(4), F(5), F(6)),
                                Interpolation = Interpolation(k, false)
                            }), error);
                            break;
                        case "morph":
                            Require(morphs.TryAdd(order, new() { MorphName = name, Frame = frame, Weight = Single(v, id) }), error);
                            break;
                        case "camera":
                            Require(v[7].TryGetUInt32(out uint angle), id + ": FOV requires integer degrees");
                            Require(cameras.TryAdd(order, new()
                            {
                                Frame = frame,
                                Interest = V(0),
                                Rotation = V(3),
                                Distance = F(6),
                                ViewAngle = angle,
                                Perspective = k.GetProperty("perspective").GetBoolean(),
                                Interpolation = Interpolation(k, true)
                            }), error);
                            break;
                    }
                }
            }
        }
        Require(written.Count != 0 && written.Count == tracks.Count, "empty or unused tracks");
        int omitted = root.GetProperty("vmd").N("omittedCounts");
        Require(omitted <= (cameras.Count > 0 ? 3 : morphs.Count > 0 ? 4 : 5), "cannot omit populated section");
        var bytes = VmdWriter.ToBytes(new VmdMotion
        {
            ModelName = model,
            BoneKeyframes = bones.Values.ToArray(),
            MorphKeyframes = morphs.Values.ToArray(),
            CameraKeyframes = cameras.Values.ToArray()
        });
        return omitted == 0 ? bytes : bytes[..^(omitted * 4)];
    }
}
