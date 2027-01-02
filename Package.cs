using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using static Scene;

record Entry(Asset Asset, int Size, string Sha256);
record Header(int Version, string Mode, string SourceSha256, Entry[] Resources);

record Package(byte[] Source, Header Manifest, Dictionary<string,byte[]> Blobs)
{
    internal const int MetadataLimit = 4 << 20;
    const int CountLimit = 4096;
    const long ResourceLimit = int.MaxValue;
    // Magic, manifest length, ASCII digest and scene length.
    const int FramingBytes = 5 + sizeof(int) + 64 + sizeof(int);

    internal readonly record struct Usage(long Used, long Limit)
    {
        public long Remaining => Limit - Used;
    }

    internal static Usage Check(string field, long used, long limit = MetadataLimit)
    {
        if (used < 0 || used > limit)
            throw new InvalidDataException($"{field}: used={used}, limit={limit}");
        return new(used, limit);
    }

    static Usage ResourceBytes(Header header)
    {
        long total = 0;
        foreach (var entry in header.Resources)
        {
            Require(entry.Size >= 0, "negative resource size");
            total += entry.Size;
        }
        return Check("resourceBytes", total, ResourceLimit);
    }

    internal object Capacity() => Capacity(Metadata().Length);

    object Capacity(int metadataLength)
    {
        long stored = Blobs.Values.Sum(data => data.LongLength);
        return new
        {
            sceneBytes = Check("sceneBytes", Source.Length),
            manifestBytes = Check("manifestBytes", metadataLength),
            scriptLimitBytes = MetadataLimit,
            resourceCount = Check("resourceCount", Manifest.Resources.Length, CountLimit),
            resourceBytes = ResourceBytes(Manifest),
            storedResourceBytes = stored,
            packageBytes = FramingBytes + (long)metadataLength + Source.Length + stored
        };
    }

    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    // Resource names are metadata only. Never resolve them against the file system.
    public static void CheckLogical(string path)
    {
        Require(path.IsNormalized(), "noncanonical resource path");
        foreach (string part in path.Split('/'))
            Require(part.Length > 0 && !part.EndsWith('.') && part == part.Trim() &&
                !part.Any(char.IsControl) && part.IndexOfAny("<>:\"\\|?*~".ToCharArray()) < 0,
                "unsafe resource segment");
    }

    static string Local(string raw)
    {
        var path = Path.GetFullPath(raw);
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if (Path.Exists(part))
                Require(!File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint), "linked path");
        return path;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        [Out] uint[] info);

    internal static FileStream Input(string path)
    {
        var stream = File.OpenRead(Local(path));
        try
        {
            if (!OperatingSystem.IsWindows()) return stream;
            var info = new uint[13];
            Require(GetFileInformationByHandle(stream.SafeFileHandle, info) && info[10] == 1,
                "hard link or unknown link count");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    static byte[] Read(Stream input, int size)
    {
        Require(size >= 0 && size <= input.Length-input.Position, "truncated data");
        var data = new byte[size];
        input.ReadExactly(data);
        return data;
    }

    // Keep embedded content opaque. Check each manifest entry against the scene and payload.
    static Package Load(byte[] source, Header header, BinaryReader reader)
    {
        var assets = Validate(source);
        Require(header.Resources.Length == assets.Length, "wrong resource count");
        var blobs = new Dictionary<string,byte[]>();
        ResourceBytes(header);
        foreach (var (asset, entry) in assets.Zip(header.Resources))
        {
            Require(entry.Asset.Id == asset.Id && entry.Asset.Path == asset.Path &&
                entry.Asset.Requires.SequenceEqual(asset.Requires), "resource mapping mismatch");
            if (!blobs.TryGetValue(entry.Sha256, out var data))
            {
                data = Read(reader.BaseStream, entry.Size);
                Require(Hash(data) == entry.Sha256, "resource digest mismatch " + asset.Id);
                blobs.Add(entry.Sha256, data);
            }
            Require(entry.Size == data.Length, "resource length mismatch");
        }
        return new(source, header, blobs);
    }

    byte[] Metadata() => JsonSerializer.SerializeToUtf8Bytes(Manifest, Options);

    public void Save(string output)
    {
        string path = Local(output);
        Require(!Path.Exists(path), "destination exists");
        var metadata = Metadata();
        Capacity(metadata.Length);
        string temp = Temp(path);
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            using (var w = new BinaryWriter(file))
            {
                w.Write("YDLP1"u8);
                w.Write(metadata.Length);
                w.Write(Encoding.ASCII.GetBytes(Hash(metadata)));
                w.Write(metadata);
                w.Write(Source.Length);
                w.Write(Source);
                if (Manifest.Mode == "embedded")
                    foreach (string hash in Manifest.Resources.Select(e => e.Sha256).Distinct())
                        w.Write(Blobs[hash]);
                file.Flush(true);
            }
            File.Move(temp,path);
        }
        catch { File.Delete(temp); throw; }
    }

    public static Package Open(string path)
    {
        using var input = Input(path);
        using var reader = new BinaryReader(input);
        Require(reader.ReadBytes(5).AsSpan().SequenceEqual("YDLP1"u8), "expected YDLP1 embedded package at byte 0. For YDL-PMM/1 use Ydl.Pmm info with the original PMM and dependencies");
        int length = reader.ReadInt32();
        string hash = Encoding.ASCII.GetString(reader.ReadBytes(64));
        Check("manifestBytes", length);
        byte[] metadata = Read(input, length);
        Require(Hash(metadata) == hash, "manifest digest mismatch");
        var header = JsonSerializer.Deserialize<Header>(metadata, Options)!;
        Require(header.Version == 1, "unsupported manifest");
        Check("resourceCount", header.Resources.Length, CountLimit);
        Require(header.Mode == "embedded", "requires embedded resources");
        int sceneLength = reader.ReadInt32();
        Check("sceneBytes", sceneLength);
        byte[] source = Read(input, sceneLength);
        Require(Hash(source) == header.SourceSha256, "source digest mismatch");
        var result = Load(source, header, reader);
        Require(input.Position == input.Length && metadata.AsSpan().SequenceEqual(result.Metadata()),
            "noncanonical manifest, resource mismatch or trailing bytes");
        return result;
    }

    static string Temp(string path) => Path.Combine(Path.GetDirectoryName(path)!, ".ydl-" + Guid.NewGuid().ToString("N"));
}
