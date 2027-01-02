using System.IO.Compression;
using System.Text.Json;
using Yukiori.Formats;

namespace Yukiori.Application;

// The pinned store is compiled into YDL. Reuse its manifest, digest and size
// checks without creating an extraction cache or loading models for a prompt.
public static partial class PmaProjectStore
{
    internal static int ReadTimelineDuration(string path)
    {
        var limits = new PmaLoadOptions();
        using var input = File.OpenRead(path);
        if (input.Length > limits.MaxPackageBytes) throw new InvalidDataException();
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var manifest = ValidateArchive(zip, limits, default, PmaPackageKind.Modern);
        var files = manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        using var stream = zip.GetEntry("blobs/" + files[manifest.ProjectPath].Sha256)!.Open();
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        int version = root.GetProperty("version").GetInt32();
        if (version > manifest.ProjectSchema ||
            manifest.ProjectSchema >= SceneAnimationProjectStore.DefaultRigidBackendVersion && version != manifest.ProjectSchema)
            throw new InvalidDataException();
        SceneAnimationProjectStore.ValidatePackageDocument(root, Path.Combine(Path.GetDirectoryName(path)!, manifest.ProjectPath));

        long total = 0;
        var durations = new Dictionary<(string Hash, bool Scene), uint>();
        uint MotionDuration(JsonElement resource, bool scene)
        {
            var file = files[resource.GetProperty("assetPath").GetString()!];
            if (file.Sha256 != resource.GetProperty("sha256").GetString()) throw new InvalidDataException();
            var key = (file.Sha256, scene);
            if (durations.TryGetValue(key, out uint cached)) return cached;
            total += file.Length;
            if (file.Length > SceneMotionAsset.MaxBytes || total > SceneAnimationProjectStore.MaxAssetBytes)
                throw new InvalidDataException();
            using var data = zip.GetEntry("blobs/" + file.Sha256)!.Open();
            byte[] bytes = new byte[checked((int)file.Length)];
            data.ReadExactly(bytes);
            var options = new VmdReadOptions
            {
                AnsiCodePage = resource.TryGetProperty("ansiCodePage", out var page) && page.ValueKind != JsonValueKind.Null
                    ? page.GetInt32() : 932
            };
            // Names and binding profiles do not affect frame numbers.
            using var memory = new MemoryStream(bytes, writable: false);
            var motion = !scene && ProjectMotionNames.IsNative(bytes)
                ? ProjectMotionNames.Read(bytes, options) : VmdReader.Read(memory, options);
            return durations[key] = scene ? new VmdSceneTracks(motion).DurationFrames :
                motion.BoneKeyframes.Select(k => k.Frame).Concat(motion.MorphKeyframes.Select(k => k.Frame))
                    .Concat(motion.IkKeyframes.Select(k => k.Frame)).DefaultIfEmpty(0u).Max();
        }

        uint end = 0;
        foreach (var actor in root.GetProperty("motions").EnumerateArray())
            end = Math.Max(end, MotionDuration(actor, false));
        if (root.TryGetProperty("sceneMotion", out var scene) && scene.ValueKind != JsonValueKind.Null)
            end = Math.Max(end, MotionDuration(scene, true));
        if (root.TryGetProperty("pmmControls", out var controls) && controls.ValueKind != JsonValueKind.Null)
        {
            var doc = ScenePmmControlState.Read(controls.GetProperty("documentBytes").GetBytesFromBase64(),
                controls.GetProperty("ansiCodePage").GetInt32());
            // Match ScenePmmControlState. Morph timing belongs to the active VMD.
            end = Math.Max(end, new PmmPhysicsControlTracks(doc).DurationFrames);
            end = Math.Max(end, new PmmSceneTracks(doc).DurationFrames);
            foreach (var m in doc.Models)
                end = Math.Max(end, (uint)m.ModelKeyframes.Prepend(m.InitialModelKeyframe).Max(k => k.Frame));
            foreach (var a in doc.Accessories)
                end = Math.Max(end, (uint)a.Keyframes.Prepend(a.InitialKeyframe).Max(k => k.Frame));
        }
        return (int)Math.Min(end, int.MaxValue);
    }
}
