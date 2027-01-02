using System.Globalization;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

internal sealed record ResolvedVideoPreset(
    string? PresetId,
    bool IsAskMode,
    int Width,
    int Height,
    int Fps,
    string Encoder,
    int Quality,
    string Speed,
    string Antialiasing,
    int ShadowResolution,
    string[]? PresetOverrides);

internal sealed record VideoPresetSpec(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("recommended")] bool Recommended,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("fps")] int Fps,
    [property: JsonPropertyName("encoder")] string Encoder,
    [property: JsonPropertyName("container")] string Container,
    [property: JsonPropertyName("quality")] int Quality,
    [property: JsonPropertyName("speed")] string Speed,
    [property: JsonPropertyName("antialiasing")] string Antialiasing,
    [property: JsonPropertyName("shadowResolution")] int ShadowResolution,
    [property: JsonPropertyName("estimatedFrames")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? EstimatedFrames = null,
    [property: JsonPropertyName("estimatedDurationSeconds")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? EstimatedDurationSeconds = null);

internal sealed record VideoExportPromptOption(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("recommended")] bool Recommended,
    [property: JsonPropertyName("qualityPreset")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? QualityPreset = null);

internal sealed record VideoExportUserPrompt(
    [property: JsonPropertyName("askUser")] bool AskUser,
    [property: JsonPropertyName("actionRequired")] string ActionRequired,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("agentInstruction")] string AgentInstruction,
    [property: JsonPropertyName("recommendedPreset")] string RecommendedPreset,
    [property: JsonPropertyName("defaultSelection")] string DefaultSelection,
    [property: JsonPropertyName("sceneDurationFrames")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SceneDurationFrames,
    [property: JsonPropertyName("startFrame")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? StartFrame,
    [property: JsonPropertyName("endFrame")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? EndFrame,
    [property: JsonPropertyName("options")] VideoExportPromptOption[] Options);

internal sealed record VideoPresetsCatalogResult(
    [property: JsonPropertyName("actionRequired")] string ActionRequired,
    [property: JsonPropertyName("defaultPreset")] string DefaultPreset,
    [property: JsonPropertyName("presetCount")] int PresetCount,
    [property: JsonPropertyName("sceneDurationFrames")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SceneDurationFrames,
    [property: JsonPropertyName("startFrame")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? StartFrame,
    [property: JsonPropertyName("endFrame")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? EndFrame,
    [property: JsonPropertyName("presets")] VideoPresetSpec[] Presets,
    [property: JsonPropertyName("userPrompt")] VideoExportUserPrompt UserPrompt);

internal sealed record RenderVideoPromptOnlyResult(
    [property: JsonPropertyName("exported")] bool Exported,
    [property: JsonPropertyName("actionRequired")] string ActionRequired,
    [property: JsonPropertyName("requestedPreset")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RequestedPreset,
    [property: JsonPropertyName("startFrame")] int StartFrame,
    [property: JsonPropertyName("endFrame")] int EndFrame,
    [property: JsonPropertyName("sceneDurationFrames")] int SceneDurationFrames,
    [property: JsonPropertyName("presets")] VideoPresetSpec[] Presets,
    [property: JsonPropertyName("userPrompt")] VideoExportUserPrompt UserPrompt);

internal sealed record RenderVideoValidationResult(
    [property: JsonPropertyName("codec")] string Codec,
    [property: JsonPropertyName("pixelFormat")] string PixelFormat,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("frames")] long Frames,
    [property: JsonPropertyName("frameRate")] string FrameRate,
    [property: JsonPropertyName("durationSeconds")] double DurationSeconds,
    [property: JsonPropertyName("decoded")] bool Decoded);

internal sealed record RenderVideoContactSheetResult(
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("frameCount")] int FrameCount,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes);

internal sealed record RenderVideoResult(
    [property: JsonPropertyName("backend")] string Backend,
    [property: JsonPropertyName("adapter")] string? Adapter,
    [property: JsonPropertyName("modernV2")] bool ModernV2,
    [property: JsonPropertyName("physicsBackend")] string PhysicsBackend,
    [property: JsonPropertyName("style")] string Style,
    [property: JsonPropertyName("encoder")] string Encoder,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("fps")] int Fps,
    [property: JsonPropertyName("quality")] int Quality,
    [property: JsonPropertyName("speed")] string Speed,
    [property: JsonPropertyName("antialiasing")] string Antialiasing,
    [property: JsonPropertyName("shadowResolution")] int ShadowResolution,
    [property: JsonPropertyName("startFrame")] int StartFrame,
    [property: JsonPropertyName("endFrame")] int EndFrame,
    [property: JsonPropertyName("completedFrames")] long CompletedFrames,
    [property: JsonPropertyName("simulationTicks")] long SimulationTicks,
    [property: JsonPropertyName("indoorLightsAdded")] int IndoorLightsAdded,
    [property: JsonPropertyName("elapsedSeconds")] double ElapsedSeconds,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("validation")] RenderVideoValidationResult Validation,
    [property: JsonPropertyName("contactSheet")] RenderVideoContactSheetResult? ContactSheet,
    [property: JsonPropertyName("qualityPreset")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? QualityPreset = null,
    [property: JsonPropertyName("presetOverrides")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string[]? PresetOverrides = null);

internal static class VideoExportPresets
{
    public const string DefaultRecommendedPreset = "standard";

    private const string StaticQuestion =
        "是否需要导出视频？如需导出，请选择画质预设（推荐：standard 标准发布 1080p 30fps）：";

    private const string StaticAgentInstruction =
        "Ask the user whether they want to export a video and which quality preset to use (skip, draft, standard, high, or master; recommended: standard). Do not start video export without the user's explicit selection; once selected, call render-video with qualityPreset set to the chosen preset id.";

    private static readonly VideoPresetSpec Draft = new(
        Id: "draft",
        Label: "草稿预览 (720p 30fps)",
        Summary: "1280x720, 30fps, H.264 (.mp4), CRF 24, fast, FXAA, 1024 shadow",
        Recommended: false,
        Width: 1280,
        Height: 720,
        Fps: 30,
        Encoder: "h264",
        Container: "mp4",
        Quality: 24,
        Speed: "fast",
        Antialiasing: "fxaa",
        ShadowResolution: 1024);

    private static readonly VideoPresetSpec Standard = new(
        Id: "standard",
        Label: "标准发布 (1080p 30fps)",
        Summary: "1920x1080, 30fps, H.264 (.mp4), CRF 18, balanced, SMAA, 2048 shadow",
        Recommended: true,
        Width: 1920,
        Height: 1080,
        Fps: 30,
        Encoder: "h264",
        Container: "mp4",
        Quality: 18,
        Speed: "balanced",
        Antialiasing: "smaa",
        ShadowResolution: 2048);

    private static readonly VideoPresetSpec High = new(
        Id: "high",
        Label: "高清流畅 (1080p 60fps)",
        Summary: "1920x1080, 60fps, H.264 (.mp4), CRF 15, slow, SMAA, 4096 shadow",
        Recommended: false,
        Width: 1920,
        Height: 1080,
        Fps: 60,
        Encoder: "h264",
        Container: "mp4",
        Quality: 15,
        Speed: "slow",
        Antialiasing: "smaa",
        ShadowResolution: 4096);

    private static readonly VideoPresetSpec Master = new(
        Id: "master",
        Label: "4K 母带 (2160p 60fps)",
        Summary: "3840x2160, 60fps, HEVC (.mp4), CRF 14, slow, SMAA, 4096 shadow",
        Recommended: false,
        Width: 3840,
        Height: 2160,
        Fps: 60,
        Encoder: "hevc",
        Container: "mp4",
        Quality: 14,
        Speed: "slow",
        Antialiasing: "smaa",
        ShadowResolution: 4096);

    private static readonly VideoPresetSpec[] BasePresets = [Draft, Standard, High, Master];

    private static readonly VideoExportPromptOption[] StaticPromptOptions =
    [
        new(
            Id: "skip",
            Label: "暂不导出视频 (仅保留帧检查图)",
            Summary: "Skip video export for now and keep rendered inspection frames only",
            Recommended: false,
            QualityPreset: null),
        new(
            Id: Draft.Id,
            Label: Draft.Label,
            Summary: Draft.Summary,
            Recommended: Draft.Recommended,
            QualityPreset: Draft.Id),
        new(
            Id: Standard.Id,
            Label: Standard.Label,
            Summary: Standard.Summary,
            Recommended: Standard.Recommended,
            QualityPreset: Standard.Id),
        new(
            Id: High.Id,
            Label: High.Label,
            Summary: High.Summary,
            Recommended: High.Recommended,
            QualityPreset: High.Id),
        new(
            Id: Master.Id,
            Label: Master.Label,
            Summary: Master.Summary,
            Recommended: Master.Recommended,
            QualityPreset: Master.Id),
    ];

    public static ResolvedVideoPreset Resolve(RenderVideoRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);

        if (req.QualityPreset == null)
        {
            return new ResolvedVideoPreset(
                PresetId: null,
                IsAskMode: false,
                Width: req.Width ?? 1280,
                Height: req.Height ?? 720,
                Fps: req.Fps ?? 30,
                Encoder: (req.Encoder ?? "h264").ToLowerInvariant(),
                Quality: req.Quality ?? 18,
                Speed: (req.Speed ?? "fast").ToLowerInvariant(),
                Antialiasing: req.Antialiasing ?? "smaa",
                ShadowResolution: req.ShadowResolution ?? 2048,
                PresetOverrides: null);
        }

        string raw = req.QualityPreset;
        if (string.IsNullOrEmpty(raw) || raw.Trim().Length != raw.Length)
            throw new InvalidDataException("qualityPreset must be draft, standard, high, master or ask");

        string key = raw.ToLowerInvariant();
        if (key == "ask")
        {
            Require(req.PromptOnly != false, "qualityPreset ask cannot be combined with promptOnly false");
            var baseline = Standard;
            return new ResolvedVideoPreset(
                PresetId: null,
                IsAskMode: true,
                Width: req.Width ?? baseline.Width,
                Height: req.Height ?? baseline.Height,
                Fps: req.Fps ?? baseline.Fps,
                Encoder: (req.Encoder ?? baseline.Encoder).ToLowerInvariant(),
                Quality: req.Quality ?? baseline.Quality,
                Speed: (req.Speed ?? baseline.Speed).ToLowerInvariant(),
                Antialiasing: req.Antialiasing ?? baseline.Antialiasing,
                ShadowResolution: req.ShadowResolution ?? baseline.ShadowResolution,
                PresetOverrides: null);
        }

        VideoPresetSpec preset = key switch
        {
            "draft" => Draft,
            "standard" => Standard,
            "high" => High,
            "master" => Master,
            _ => throw new InvalidDataException("qualityPreset must be draft, standard, high, master or ask")
        };

        var overrides = new List<string>(8);

        int width = req.Width ?? preset.Width;
        if (req.Width.HasValue && req.Width.Value != preset.Width)
            overrides.Add("width");

        int height = req.Height ?? preset.Height;
        if (req.Height.HasValue && req.Height.Value != preset.Height)
            overrides.Add("height");

        int fps = req.Fps ?? preset.Fps;
        if (req.Fps.HasValue && req.Fps.Value != preset.Fps)
            overrides.Add("fps");

        string encoder = (req.Encoder ?? preset.Encoder).ToLowerInvariant();
        if (req.Encoder != null && !string.Equals(req.Encoder, preset.Encoder, StringComparison.OrdinalIgnoreCase))
            overrides.Add("encoder");

        int quality = req.Quality ?? preset.Quality;
        if (req.Quality.HasValue && req.Quality.Value != preset.Quality)
            overrides.Add("quality");

        string speed = (req.Speed ?? preset.Speed).ToLowerInvariant();
        if (req.Speed != null && !string.Equals(req.Speed, preset.Speed, StringComparison.OrdinalIgnoreCase))
            overrides.Add("speed");

        string antialiasing = req.Antialiasing ?? preset.Antialiasing;
        if (req.Antialiasing != null && !string.Equals(req.Antialiasing, preset.Antialiasing, StringComparison.OrdinalIgnoreCase))
            overrides.Add("antialiasing");

        int shadowResolution = req.ShadowResolution ?? preset.ShadowResolution;
        if (req.ShadowResolution.HasValue && req.ShadowResolution.Value != preset.ShadowResolution)
            overrides.Add("shadowResolution");

        return new ResolvedVideoPreset(
            PresetId: preset.Id,
            IsAskMode: false,
            Width: width,
            Height: height,
            Fps: fps,
            Encoder: encoder,
            Quality: quality,
            Speed: speed,
            Antialiasing: antialiasing,
            ShadowResolution: shadowResolution,
            PresetOverrides: overrides.Count > 0 ? overrides.ToArray() : null);
    }

    public static VideoPresetSpec[] BuildPresetSpecs(int? startFrame = null, int? endFrame = null)
    {
        if (startFrame is not int start || endFrame is not int end)
            return [.. BasePresets];

        Require(start >= 0 && end >= start, "invalid frame range");

        var specs = new VideoPresetSpec[BasePresets.Length];
        for (int i = 0; i < BasePresets.Length; i++)
        {
            var spec = BasePresets[i];
            OfflineFramePlan plan;
            try
            {
                plan = new OfflineFramePlan(
                    spec.Width,
                    spec.Height,
                    new OfflineFrameRate(spec.Fps),
                    (uint)start,
                    (uint)end,
                    0,
                    includeEndFrame: true);
            }
            catch (ArgumentOutOfRangeException)
            {
                throw new InvalidDataException("frame range exceeds offline export budget");
            }

            specs[i] = spec with
            {
                EstimatedFrames = plan.FrameCount,
                EstimatedDurationSeconds = Math.Round(plan.FrameCount / (double)spec.Fps, 3)
            };
        }
        return specs;
    }

    public static VideoExportUserPrompt BuildUserPrompt(
        int? sceneDurationFrames = null,
        int? startFrame = null,
        int? endFrame = null)
    {
        string question = startFrame is int start && endFrame is int end
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"是否需要导出视频（帧范围 {start}..{end}）？如需导出，请选择画质预设（推荐：standard 标准发布 1080p 30fps）：")
            : StaticQuestion;

        return new VideoExportUserPrompt(
            AskUser: true,
            ActionRequired: "ask_user",
            Question: question,
            AgentInstruction: StaticAgentInstruction,
            RecommendedPreset: DefaultRecommendedPreset,
            DefaultSelection: DefaultRecommendedPreset,
            SceneDurationFrames: sceneDurationFrames,
            StartFrame: startFrame,
            EndFrame: endFrame,
            Options: [.. StaticPromptOptions]);
    }

    public static VideoPresetsCatalogResult BuildCatalog(
        int? sceneDurationFrames = null,
        int? startFrame = null,
        int? endFrame = null)
    {
        var presets = BuildPresetSpecs(startFrame, endFrame);
        var userPrompt = BuildUserPrompt(sceneDurationFrames, startFrame, endFrame);
        return new VideoPresetsCatalogResult(
            ActionRequired: "ask_user",
            DefaultPreset: DefaultRecommendedPreset,
            PresetCount: presets.Length,
            SceneDurationFrames: sceneDurationFrames,
            StartFrame: startFrame,
            EndFrame: endFrame,
            Presets: presets,
            UserPrompt: userPrompt);
    }

    public static int ComputePmmDurationFrames(PmmDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        int maxFrame = 0;
        void Consider(int frame)
        {
            if (frame > maxFrame)
                maxFrame = frame;
        }

        if (doc.Camera != null)
        {
            Consider(doc.Camera.InitialKeyframe.Frame);
            foreach (var k in doc.Camera.Keyframes)
                Consider(k.Frame);
        }

        if (doc.Light != null)
        {
            Consider(doc.Light.InitialKeyframe.Frame);
            foreach (var k in doc.Light.Keyframes)
                Consider(k.Frame);
        }

        if (doc.SelfShadow != null)
        {
            Consider(doc.SelfShadow.InitialKeyframe.Frame);
            foreach (var k in doc.SelfShadow.Keyframes)
                Consider(k.Frame);
        }

        if (doc.Gravity != null)
        {
            Consider(doc.Gravity.InitialKeyframe.Frame);
            foreach (var k in doc.Gravity.Keyframes)
                Consider(k.Frame);
        }

        foreach (var model in doc.Models)
        {
            foreach (var k in model.InitialBoneKeyframes)
                Consider(k.Frame);
            foreach (var k in model.BoneKeyframes)
                Consider(k.Frame);
            foreach (var k in model.InitialMorphKeyframes)
                Consider(k.Frame);
            foreach (var k in model.MorphKeyframes)
                Consider(k.Frame);
            Consider(model.InitialModelKeyframe.Frame);
            foreach (var k in model.ModelKeyframes)
                Consider(k.Frame);
        }

        foreach (var accessory in doc.Accessories)
        {
            Consider(accessory.InitialKeyframe.Frame);
            foreach (var k in accessory.Keyframes)
                Consider(k.Frame);
        }

        return maxFrame;
    }
}
