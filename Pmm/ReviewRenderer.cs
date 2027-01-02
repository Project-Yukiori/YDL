using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;

sealed class BackendUnavailable(string reason) : Exception(reason);

sealed class ReviewRenderer : IDisposable
{
    readonly D3D12FrameRenderer? gpu;
    readonly List<object> samples = [];
    readonly string requested;
    readonly string? reason;
    readonly string? adapter;

    public ReviewRenderer(string mode, string? fallback = null)
    {
        requested = mode;
        reason = fallback;
        if (mode == "cpu" || fallback != null) return;
        if (mode is not ("auto" or "modern-v2")) throw new InvalidDataException("unknown YDL_RENDERER");
        ConfigureCompiler();
        try
        {
            gpu = new D3D12FrameRenderer();
            adapter = gpu.AdapterName;
            if (gpu.IsWarp) throw new BackendUnavailable("WARP adapter");
            var caps = gpu.QueryModernV2Capabilities();
            if (!caps.Supported) throw new BackendUnavailable(caps.DxcAvailable
                ? $"unsupported D3D12 capabilities (SM {caps.ShaderModelNumber}, {caps.ResourceBindingTier}, {caps.HighestRootSignatureVersion})"
                : "DXC unavailable");
        }
        catch (Exception e)
        {
            gpu?.Dispose();
            if (DeviceError(e) || e is InvalidOperationException { Message: "D3D12 WARP device unavailable." })
                throw new BackendUnavailable("D3D12 device unavailable");
            throw;
        }
    }

    internal static bool DeviceError(Exception e) => e is DllNotFoundException or EntryPointNotFoundException
        or PlatformNotSupportedException or SharpGen.Runtime.SharpGenException;

    internal static void ConfigureCompiler()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "dxc");
        string manifest = Path.Combine(root, "manifest.json");
        if (!File.Exists(manifest)) throw new BackendUnavailable("missing DXC manifest");
        using var data = JsonDocument.Parse(File.ReadAllBytes(manifest));
        foreach (var item in data.RootElement.GetProperty("files").EnumerateArray())
        {
            string name = item.GetProperty("path").GetString()!;
            if (!name.StartsWith("bin/", StringComparison.Ordinal)) continue;
            string path = Path.Combine(root, name);
            if (!File.Exists(path)) throw new BackendUnavailable("missing DXC component");
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(item.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new BackendUnavailable("DXC digest mismatch");
        }
        Environment.SetEnvironmentVariable("MMD_DXC_PATH", Path.Combine(root, "bin/x64/dxc.exe"));
        Environment.SetEnvironmentVariable("MMD_DXC_CACHE", Path.Combine(root, "cache"));
    }

    public byte[] Draw(OriginalFrameScene scene, SceneCamera camera, string path)
    {
        if (gpu == null) return Raster.Draw(scene, camera, path, 2);
        var options = (scene.Options ?? new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)) with
        {
            CameraOverride = camera, Antialiasing = FrameAntialiasing.Msaa4X,
            BackgroundColor = new Vector4(.89f,.92f,.94f,1), PipelineMode = RenderPipelineMode.ModernV2
        };
        var frame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, options,
            scene.Materials, scene.Lighting, scene.EditorOverlay);
        RenderedFrame result;
        try { result = gpu.Render(frame, Raster.Width, Raster.Height); }
        catch (Exception e) when (DeviceError(e)) { throw new BackendUnavailable("D3D12 render failed"); }
        if (gpu.ModernV2Statistics is not { Active: true, FallbackReason: null } stats)
            throw new BackendUnavailable("Modern V2 inactive or pipeline fallback");
        samples.Add(new { image = Path.GetFileName(path), result.Backend, stats.PcsmActive, stats.HairDepthPrePassActive,
            stats.EyeOverHairStencilActive, stats.ContactShadowActive, stats.SceneDrawCalls });
        var pixels = result.Rgba;
        if (result.Width != Raster.Width || result.Height != Raster.Height || pixels.Length != Raster.Width * Raster.Height * 4)
            throw new InvalidDataException("unexpected D3D12 frame dimensions");
        for (int i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i+2]) = (pixels[i+2], pixels[i]);
        return Raster.Save(path, pixels);
    }

    public object Report => new { requested, backend = gpu == null ? "cpu" : "d3d12", adapter,
        modernV2 = gpu != null, reason, samples };
    public void Dispose() => gpu?.Dispose();
}
