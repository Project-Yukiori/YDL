using System.Numerics;
using System.Text;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

sealed record PmaRoleScores(double Character, double Environment, double Prop);

sealed record PmaClassifySignal(string Source, string Kind, string Target, double Weight, string Detail);

sealed record PmaActorClassification(
    int Index,
    string Record,
    string Status,
    string Role,
    bool? EnvironmentIndoor,
    bool PhysicalStage,
    string Confidence,
    PmaRoleScores Scores,
    PmaClassifySignal[] Signals,
    bool VmdHeaderFits20Bytes,
    bool SelfShadowEnabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

sealed record PmaClassifyResult(
    string InputKind,
    int CodePage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Revision,
    bool CanExport,
    int OrdinaryAccessoryCount,
    bool HasBackgroundTransform,
    int MediaCount,
    string[] Issues,
    PmaActorClassification[] Actors);

static class PmaClassifier
{
    private enum HumanoidGroup
    {
        Center,
        UpperBody,
        LowerBody,
        Neck,
        Head,
        LeftArm,
        RightArm,
        LeftElbow,
        RightElbow,
        LeftWrist,
        RightWrist,
        LeftLeg,
        RightLeg,
        LeftKnee,
        RightKnee,
        LeftAnkle,
        RightAnkle,
        LeftLegIk,
        RightLegIk,
    }

    private const int HumanoidGroupCount = 19;

    // Match PmmProjectImportPlan.IsMmeHelper exact established helper package/file pairs.
    private static readonly string[] MmeHelperSuffixes =
    [
        "ExcellentShadow2/ExcellentShadow.x",
        "SvSSAO/SvSSAO.x",
        "Diffusion7/Diffusion.x",
        "LightBloom/LightBloom.x",
        "AutoLuminous4/AutoLuminous.x",
    ];

    private static readonly Dictionary<string, HumanoidGroup> BoneGroupLookup = new(StringComparer.Ordinal)
    {
        // Center
        ["センター"] = HumanoidGroup.Center,
        ["グルーブ"] = HumanoidGroup.Center,
        ["center"] = HumanoidGroup.Center,
        ["groove"] = HumanoidGroup.Center,
        ["重心"] = HumanoidGroup.Center,
        ["中心"] = HumanoidGroup.Center,

        // UpperBody
        ["上半身"] = HumanoidGroup.UpperBody,
        ["上半身2"] = HumanoidGroup.UpperBody,
        ["upper body"] = HumanoidGroup.UpperBody,
        ["upper body2"] = HumanoidGroup.UpperBody,
        ["upper body 2"] = HumanoidGroup.UpperBody,
        ["upper_body"] = HumanoidGroup.UpperBody,
        ["upper_body2"] = HumanoidGroup.UpperBody,
        ["upper_body_2"] = HumanoidGroup.UpperBody,
        ["upperbody"] = HumanoidGroup.UpperBody,
        ["upperbody2"] = HumanoidGroup.UpperBody,
        ["chest"] = HumanoidGroup.UpperBody,
        ["spine"] = HumanoidGroup.UpperBody,
        ["腰"] = HumanoidGroup.UpperBody,
        ["waist"] = HumanoidGroup.UpperBody,
        ["胸"] = HumanoidGroup.UpperBody,

        // LowerBody
        ["下半身"] = HumanoidGroup.LowerBody,
        ["lower body"] = HumanoidGroup.LowerBody,
        ["lower_body"] = HumanoidGroup.LowerBody,
        ["lowerbody"] = HumanoidGroup.LowerBody,
        ["hips"] = HumanoidGroup.LowerBody,
        ["pelvis"] = HumanoidGroup.LowerBody,

        // Neck
        ["首"] = HumanoidGroup.Neck,
        ["neck"] = HumanoidGroup.Neck,
        ["脖子"] = HumanoidGroup.Neck,

        // Head
        ["頭"] = HumanoidGroup.Head,
        ["head"] = HumanoidGroup.Head,
        ["头"] = HumanoidGroup.Head,
        ["頭部"] = HumanoidGroup.Head,

        // LeftArm
        ["左腕"] = HumanoidGroup.LeftArm,
        ["左肩"] = HumanoidGroup.LeftArm,
        ["left arm"] = HumanoidGroup.LeftArm,
        ["left_arm"] = HumanoidGroup.LeftArm,
        ["arm_l"] = HumanoidGroup.LeftArm,
        ["l_arm"] = HumanoidGroup.LeftArm,
        ["left shoulder"] = HumanoidGroup.LeftArm,
        ["left_shoulder"] = HumanoidGroup.LeftArm,
        ["左臂"] = HumanoidGroup.LeftArm,

        // RightArm
        ["右腕"] = HumanoidGroup.RightArm,
        ["右肩"] = HumanoidGroup.RightArm,
        ["right arm"] = HumanoidGroup.RightArm,
        ["right_arm"] = HumanoidGroup.RightArm,
        ["arm_r"] = HumanoidGroup.RightArm,
        ["r_arm"] = HumanoidGroup.RightArm,
        ["right shoulder"] = HumanoidGroup.RightArm,
        ["right_shoulder"] = HumanoidGroup.RightArm,
        ["右臂"] = HumanoidGroup.RightArm,

        // LeftElbow
        ["左ひじ"] = HumanoidGroup.LeftElbow,
        ["左肘"] = HumanoidGroup.LeftElbow,
        ["left elbow"] = HumanoidGroup.LeftElbow,
        ["left_elbow"] = HumanoidGroup.LeftElbow,
        ["elbow_l"] = HumanoidGroup.LeftElbow,
        ["l_elbow"] = HumanoidGroup.LeftElbow,

        // RightElbow
        ["右ひじ"] = HumanoidGroup.RightElbow,
        ["右肘"] = HumanoidGroup.RightElbow,
        ["right elbow"] = HumanoidGroup.RightElbow,
        ["right_elbow"] = HumanoidGroup.RightElbow,
        ["elbow_r"] = HumanoidGroup.RightElbow,
        ["r_elbow"] = HumanoidGroup.RightElbow,

        // LeftWrist
        ["左手首"] = HumanoidGroup.LeftWrist,
        ["left wrist"] = HumanoidGroup.LeftWrist,
        ["left_wrist"] = HumanoidGroup.LeftWrist,
        ["wrist_l"] = HumanoidGroup.LeftWrist,
        ["l_wrist"] = HumanoidGroup.LeftWrist,
        ["左手腕"] = HumanoidGroup.LeftWrist,

        // RightWrist
        ["右手首"] = HumanoidGroup.RightWrist,
        ["right wrist"] = HumanoidGroup.RightWrist,
        ["right_wrist"] = HumanoidGroup.RightWrist,
        ["wrist_r"] = HumanoidGroup.RightWrist,
        ["r_wrist"] = HumanoidGroup.RightWrist,
        ["右手腕"] = HumanoidGroup.RightWrist,

        // LeftLeg
        ["左足"] = HumanoidGroup.LeftLeg,
        ["left leg"] = HumanoidGroup.LeftLeg,
        ["left_leg"] = HumanoidGroup.LeftLeg,
        ["leg_l"] = HumanoidGroup.LeftLeg,
        ["l_leg"] = HumanoidGroup.LeftLeg,
        ["左大腿"] = HumanoidGroup.LeftLeg,

        // RightLeg
        ["右足"] = HumanoidGroup.RightLeg,
        ["right leg"] = HumanoidGroup.RightLeg,
        ["right_leg"] = HumanoidGroup.RightLeg,
        ["leg_r"] = HumanoidGroup.RightLeg,
        ["r_leg"] = HumanoidGroup.RightLeg,
        ["右大腿"] = HumanoidGroup.RightLeg,

        // LeftKnee
        ["左ひざ"] = HumanoidGroup.LeftKnee,
        ["左膝"] = HumanoidGroup.LeftKnee,
        ["left knee"] = HumanoidGroup.LeftKnee,
        ["left_knee"] = HumanoidGroup.LeftKnee,
        ["knee_l"] = HumanoidGroup.LeftKnee,
        ["l_knee"] = HumanoidGroup.LeftKnee,

        // RightKnee
        ["右ひざ"] = HumanoidGroup.RightKnee,
        ["右膝"] = HumanoidGroup.RightKnee,
        ["right knee"] = HumanoidGroup.RightKnee,
        ["right_knee"] = HumanoidGroup.RightKnee,
        ["knee_r"] = HumanoidGroup.RightKnee,
        ["r_knee"] = HumanoidGroup.RightKnee,

        // LeftAnkle
        ["左足首"] = HumanoidGroup.LeftAnkle,
        ["left ankle"] = HumanoidGroup.LeftAnkle,
        ["left_ankle"] = HumanoidGroup.LeftAnkle,
        ["ankle_l"] = HumanoidGroup.LeftAnkle,
        ["l_ankle"] = HumanoidGroup.LeftAnkle,
        ["左脚踝"] = HumanoidGroup.LeftAnkle,
        ["左足踝"] = HumanoidGroup.LeftAnkle,

        // RightAnkle
        ["右足首"] = HumanoidGroup.RightAnkle,
        ["right ankle"] = HumanoidGroup.RightAnkle,
        ["right_ankle"] = HumanoidGroup.RightAnkle,
        ["ankle_r"] = HumanoidGroup.RightAnkle,
        ["r_ankle"] = HumanoidGroup.RightAnkle,
        ["右脚踝"] = HumanoidGroup.RightAnkle,
        ["右足踝"] = HumanoidGroup.RightAnkle,

        // LeftLegIk
        ["左足ik"] = HumanoidGroup.LeftLegIk,
        ["left leg ik"] = HumanoidGroup.LeftLegIk,
        ["left_leg_ik"] = HumanoidGroup.LeftLegIk,
        ["leg_ik_l"] = HumanoidGroup.LeftLegIk,

        // RightLegIk
        ["右足ik"] = HumanoidGroup.RightLegIk,
        ["right leg ik"] = HumanoidGroup.RightLegIk,
        ["right_leg_ik"] = HumanoidGroup.RightLegIk,
        ["leg_ik_r"] = HumanoidGroup.RightLegIk,
    };

    private static readonly HashSet<string> EnvAsciiKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "stage", "stages", "scene", "scenes", "room", "world", "env", "environment",
        "background", "bg", "skydome", "sky", "map", "venue", "hall", "street",
    };

    private static readonly string[] EnvCjkKeywords =
    [
        "舞台", "场景", "背景", "部屋", "ステージ",
    ];

    private static readonly HashSet<string> PropAsciiKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "prop", "props", "item", "items", "weapon", "weapons", "tool", "object",
        "acc", "accessory", "accessories", "furniture",
    };

    private static readonly string[] PropCjkKeywords =
    [
        "小道具", "道具", "武器", "物件", "アクセサリ",
    ];

    private static readonly HashSet<string> CharAsciiKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "char", "chars", "character", "characters", "actor", "actors",
        "avatar", "avatars", "girl", "boy", "hero",
    };

    private static readonly string[] CharCjkKeywords =
    [
        "角色", "人物", "キャラ",
    ];

    private static readonly HashSet<string> HostBodyAsciiTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "hand", "wrist", "arm", "elbow", "shoulder", "finger", "thumb", "grip",
        "palm", "head", "neck", "chest", "spine", "torso", "waist", "hips", "pelvis", "body",
    };

    private static readonly string[] HostBodyCjkSubstrings =
    [
        "手", "腕", "肩", "ひじ", "肘", "指", "頭", "头", "首",
        "上半身", "下半身", "胸", "腰", "右ダミー", "左ダミー",
    ];

    private static readonly char[] PathSeparators = ['/', '\\'];

    private static readonly char[] TokenDelimiters =
    [
        '/', '\\', '.', '_', '-', ' ', '\t', '\r', '\n', '\u3000',
        '(', ')', '[', ']', '{', '}', '【', '】', '（', '）',
    ];

    public static bool VmdHeaderFits20Bytes(string name, int codePage)
    {
        if (name is null || name.Contains('\0') || codePage is not (932 or 936))
            return false;
        try
        {
            Encoding encoding = LegacyAnsiEncoding.Create(codePage);
            if (encoding.GetByteCount(name) > 20)
                return false;
            Span<byte> buffer = stackalloc byte[20];
            _ = encoding.GetBytes(name.AsSpan(), buffer);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    public static int CountOrdinaryAccessories(PmmDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int count = 0;
        foreach (var accessory in doc.Accessories)
        {
            if (!IsMmeHelper(accessory))
                count++;
        }
        return count;
    }

    public static bool HasBackgroundTransform(PmmDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var s = doc.Settings;
        return s.VideoOffsetX != 0
            || s.VideoOffsetY != 0
            || s.VideoScale is not (0 or 1)
            || s.ImageOffsetX != 0
            || s.ImageOffsetY != 0
            || s.ImageScale is not (0 or 1);
    }

    public static int CountMediaReferences(PmmDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int count = 0;
        if (!string.IsNullOrWhiteSpace(doc.Settings.AudioPath.Value)) count++;
        if (!string.IsNullOrWhiteSpace(doc.Settings.VideoPath.Value)) count++;
        if (!string.IsNullOrWhiteSpace(doc.Settings.ImagePath.Value)) count++;
        return count;
    }

    public static (ModelPurpose Purpose, PmaActorClassification Classification) ClassifyActor(
        PmmDocument doc, PmmModel model, PmxModel? pmx, string? resolvedSourcePath, string status)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(model);

        string record = ExternalPmx.Record(model);
        string headerName = pmx?.Name ?? model.Name.Value;
        bool vmdHeaderFits = VmdHeaderFits20Bytes(headerName, doc.AnsiCodePage);

        if (status != "present" || pmx is null)
        {
            var unavailablePurpose = new ModelPurpose(ModelRole.Unspecified);
            SceneLightingEditor.ValidatePurpose("classify", unavailablePurpose.Role, unavailablePurpose.EnvironmentIndoor, unavailablePurpose.PhysicalStage);
            var unavailableClassification = new PmaActorClassification(
                Index: model.Index,
                Record: record,
                Status: status,
                Role: ModelRole.Unspecified.ToString(),
                EnvironmentIndoor: null,
                PhysicalStage: false,
                Confidence: "low",
                Scores: new PmaRoleScores(0, 0, 0),
                Signals: [new PmaClassifySignal("anatomy", "pmx-unavailable", "none", 0, "PMX model could not be loaded for classification")],
                VmdHeaderFits20Bytes: vmdHeaderFits,
                SelfShadowEnabled: model.SelfShadowEnabled,
                Note: "PMX unavailable; provide --pmx or --pmx-map");
            return (unavailablePurpose, unavailableClassification);
        }

        double charScore = 0;
        double envScore = 0;
        double propScore = 0;
        var signals = new List<PmaClassifySignal>();

        // ------------------------------------------------------------------
        // Signal 1: PMX Anatomy, Skeleton, Morphs & Physics Topology
        // ------------------------------------------------------------------
        var skeleton = AnalyzeSkeleton(pmx.Bones);
        bool skeletallyPlausibleHumanoid = skeleton.HasStrongHumanoidSkeleton
            || skeleton.VerifiedChainLinks >= 2
            || (skeleton.HasTorsoHead && pmx.Bones.Count >= 5);

        if (skeleton.HasStrongHumanoidSkeleton)
        {
            double weight = skeleton.HasSymmetricArms && skeleton.HasSymmetricLegs && skeleton.HasLegIkOrAnkles ? 7.5 : 6.5;
            charScore += weight;
            signals.Add(new PmaClassifySignal(
                "anatomy",
                "humanoid-skeleton",
                "character",
                weight,
                FormattableString.Invariant($"verified {skeleton.VerifiedChainLinks} humanoid bone chain links (depth {skeleton.MaxHierarchyDepth}, bones {pmx.Bones.Count})")));
        }
        else if (skeleton.VerifiedChainLinks >= 2 && (skeleton.HasTorsoHead || skeleton.HasSymmetricArms || skeleton.HasSymmetricLegs))
        {
            charScore += 3.5;
            signals.Add(new PmaClassifySignal(
                "anatomy",
                "partial-humanoid-skeleton",
                "character",
                3.5,
                FormattableString.Invariant($"verified {skeleton.VerifiedChainLinks} partial humanoid bone chain links (depth {skeleton.MaxHierarchyDepth}, bones {pmx.Bones.Count})")));
        }

        if (skeletallyPlausibleHumanoid)
        {
            int facialMorphCount = CountFacialVertexMorphs(pmx.Morphs);
            if (facialMorphCount >= 4)
            {
                charScore += 2.0;
                signals.Add(new PmaClassifySignal(
                    "anatomy",
                    "facial-morphs",
                    "character",
                    2.0,
                    FormattableString.Invariant($"{facialMorphCount} facial vertex morphs on brow/eye/lip panels")));
            }
            else if (facialMorphCount >= 1)
            {
                charScore += 0.8;
                signals.Add(new PmaClassifySignal(
                    "anatomy",
                    "facial-morphs",
                    "character",
                    0.8,
                    FormattableString.Invariant($"{facialMorphCount} facial vertex morph(s) on brow/eye/lip panels")));
            }
        }

        int dynamicBodies = 0;
        int staticBodies = 0;
        bool hasLargeStaticCollider = false;
        foreach (var rb in pmx.RigidBodies)
        {
            if (rb.Operation is PmxRigidBodyOperation.Dynamic or PmxRigidBodyOperation.DynamicAndBoneMerge)
            {
                dynamicBodies++;
            }
            else if (rb.Operation == PmxRigidBodyOperation.Static)
            {
                staticBodies++;
                if (IsFinite(rb.ShapeSize) && MathF.Max(rb.ShapeSize.X, MathF.Max(rb.ShapeSize.Y, rb.ShapeSize.Z)) >= 8f)
                    hasLargeStaticCollider = true;
            }
        }
        int joints = pmx.Joints.Count;
        if (dynamicBodies >= 6 && joints >= 4 && (pmx.Bones.Count >= 15 || skeleton.HasStrongHumanoidSkeleton || skeleton.VerifiedChainLinks >= 2))
        {
            charScore += 1.5;
            signals.Add(new PmaClassifySignal(
                "anatomy",
                "dynamic-physics",
                "character",
                1.5,
                FormattableString.Invariant($"{dynamicBodies} dynamic rigid bodies and {joints} joints")));
        }

        // ------------------------------------------------------------------
        // Signal 2: Frame-0 (Pre-Morph) 3D Geometry & AABB Structure
        // ------------------------------------------------------------------
        var restGeometry = ComputeGeometryBounds(pmx.Vertices);
        Vector3[]? deformedPositions = EvaluateFrame0MorphPositions(model, pmx);
        var geometry = deformedPositions is not null
            ? ComputeGeometryBounds(deformedPositions)
            : restGeometry;
        if (!geometry.HasFiniteVertices && deformedPositions is not null)
        {
            deformedPositions = null;
            geometry = restGeometry;
        }

        bool frame0MorphShrunk = deformedPositions is not null
            && restGeometry.HasFiniteVertices
            && geometry.HasFiniteVertices
            && geometry.MaxExtent <= 0.85f * restGeometry.MaxExtent;

        var (distinctAnimatedBones, effectiveAnimatedBoneKeyframes) = AnalyzeAnimatedBoneTracks(model);
        bool? precomputedIndoor = null;
        PmaClassifySignal? precomputedIndoorSignal = null;
        bool indoorEvaluated = false;

        bool animatedPropCandidate = geometry.HasFiniteVertices
            && !skeletallyPlausibleHumanoid
            && pmx.Bones.Count is >= 1 and <= 25
            && distinctAnimatedBones is >= 1 and < 4
            && effectiveAnimatedBoneKeyframes >= 2
            && geometry.HorizontalSpan < 40f
            && geometry.MaxExtent < 45f;
        if (animatedPropCandidate)
        {
            (precomputedIndoor, precomputedIndoorSignal) = ClassifyEnvironmentIndoor(pmx, deformedPositions, geometry);
            indoorEvaluated = true;
        }
        bool animatedArticulatedProp = animatedPropCandidate && precomputedIndoor != true;

        bool isThinFlatSmallSlab = geometry.HasFiniteVertices
            && geometry.Height < 2.0f
            && MathF.Min(geometry.Width, geometry.Depth) < 30f
            && geometry.HorizontalSpan < 55f;
        bool isArticulatedFlatProp = isThinFlatSmallSlab
            && !skeletallyPlausibleHumanoid
            && !skeleton.HasHumanoidBodyCore
            && staticBodies == 0
            && (pmx.Morphs.Count > 0 || pmx.Bones.Count >= 2);

        if (geometry.HasFiniteVertices && !skeleton.HasStrongHumanoidSkeleton)
        {
            bool envGeometryMatched = false;
            if (!isArticulatedFlatProp && (geometry.HorizontalSpan >= 60f || geometry.MaxExtent >= 70f))
            {
                envScore += 5.0;
                envGeometryMatched = true;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "large-stage-aabb",
                    "environment",
                    5.0,
                    FormattableString.Invariant($"rest-pose span {geometry.Width:F1}x{geometry.Height:F1}x{geometry.Depth:F1}")));
            }
            else if (!isArticulatedFlatProp && (geometry.HorizontalSpan >= 35f || geometry.MaxExtent >= 40f
                || (!animatedArticulatedProp && geometry.HorizontalSpan >= 28f && geometry.EnclosesOrigin)))
            {
                envScore += 4.0;
                envGeometryMatched = true;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "large-stage-aabb",
                    "environment",
                    4.0,
                    FormattableString.Invariant($"rest-pose span {geometry.Width:F1}x{geometry.Height:F1}x{geometry.Depth:F1}")));
            }
            else if (!isArticulatedFlatProp && !animatedArticulatedProp && geometry.HorizontalSpan >= 24f && geometry.EnclosesOrigin && pmx.Bones.Count <= 25)
            {
                envScore += 2.5;
                envGeometryMatched = true;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "enclosing-stage-aabb",
                    "environment",
                    2.5,
                    FormattableString.Invariant($"origin-enclosing rest-pose span {geometry.Width:F1}x{geometry.Height:F1}x{geometry.Depth:F1}")));
            }

            if (envGeometryMatched)
            {
                if (pmx.Bones.Count <= 12)
                {
                    envScore += 1.0;
                    signals.Add(new PmaClassifySignal(
                        "geometry",
                        "minimal-stage-rig",
                        "environment",
                        1.0,
                        FormattableString.Invariant($"stage geometry with minimal rig ({pmx.Bones.Count} bones)")));
                }
                if (staticBodies >= 1)
                {
                    envScore += 1.0;
                    signals.Add(new PmaClassifySignal(
                        "geometry",
                        "static-collision-bodies",
                        "environment",
                        1.0,
                        FormattableString.Invariant($"stage geometry with {staticBodies} static rigid body(ies)")));
                }
            }
            else if (!skeletallyPlausibleHumanoid && geometry.MaxExtent > 0.001f && geometry.MaxExtent < 10.0f
                && (pmx.Bones.Count <= 15 || (!skeleton.HasHumanoidBodyCore && pmx.Bones.Count <= 64)))
            {
                propScore += 3.5;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "compact-prop-aabb",
                    "prop",
                    3.5,
                    FormattableString.Invariant($"compact rest-pose extent {geometry.MaxExtent:F2} ({pmx.Bones.Count} bones)")));
            }
            else if (frame0MorphShrunk && !skeletallyPlausibleHumanoid && geometry.MaxExtent > 0.001f
                && geometry.MaxExtent < (animatedArticulatedProp ? 35.0f : 24.0f) && pmx.Bones.Count <= 25)
            {
                propScore += 3.0;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "pre-morph-scaled-prop",
                    "prop",
                    3.0,
                    FormattableString.Invariant($"frame-0 morph-scaled extent {restGeometry.MaxExtent:F1} -> {geometry.MaxExtent:F1} ({pmx.Bones.Count} bones)")));
            }
            else if (isArticulatedFlatProp && geometry.MaxExtent > 0.001f)
            {
                propScore += 3.0;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "flat-prop-aabb",
                    "prop",
                    3.0,
                    FormattableString.Invariant($"flat articulated prop span {geometry.Width:F1}x{geometry.Height:F1}x{geometry.Depth:F1} ({pmx.Bones.Count} bones, {pmx.Morphs.Count} morphs)")));
            }
            else if (!skeletallyPlausibleHumanoid && geometry.MaxExtent >= 10.0f && geometry.MaxExtent < 35.0f && !geometry.EnclosesOrigin && pmx.Bones.Count <= 15)
            {
                propScore += 1.0;
                envScore += 0.6;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "midsize-aabb",
                    "prop",
                    1.0,
                    FormattableString.Invariant($"mid-size rest-pose extent {geometry.MaxExtent:F1}")));
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "midsize-aabb",
                    "environment",
                    0.6,
                    FormattableString.Invariant($"mid-size rest-pose extent {geometry.MaxExtent:F1}")));
            }
        }

        // ------------------------------------------------------------------
        // Signal 3: PMM Scene Context & Kinematics
        // ------------------------------------------------------------------
        var opInfo = AnalyzeOutsideParentContext(doc, model, pmx);
        if (opInfo.IsChild)
        {
            double weight = !skeleton.HasStrongHumanoidSkeleton ? 3.0 : 0.4;
            propScore += weight;
            signals.Add(new PmaClassifySignal(
                "context",
                "op-child-mount",
                "prop",
                weight,
                "model is outside-parent mounted onto another actor"));
        }
        if (opInfo.IsHost)
        {
            double weight = opInfo.HostsOnRecognizedBodyBone ? 2.0 : 1.5;
            charScore += weight;
            signals.Add(new PmaClassifySignal(
                "context",
                "op-parent-host",
                "character",
                weight,
                opInfo.HostsOnRecognizedBodyBone
                    ? "actor hosts an outside-parent mounted model on a body/hand bone"
                    : "actor hosts an outside-parent mounted model"));
        }

        if (distinctAnimatedBones >= 4 && effectiveAnimatedBoneKeyframes >= 8)
        {
            charScore += 1.8;
            signals.Add(new PmaClassifySignal(
                "context",
                "rich-bone-animation",
                "character",
                1.8,
                FormattableString.Invariant($"{effectiveAnimatedBoneKeyframes} bone keyframes across {distinctAnimatedBones} tracks")));
        }
        else if (animatedArticulatedProp)
        {
            propScore += 3.0;
            signals.Add(new PmaClassifySignal(
                "context",
                "animated-prop-bones",
                "prop",
                3.0,
                FormattableString.Invariant($"bones={pmx.Bones.Count}, animatedBones={distinctAnimatedBones}, boneKeys={effectiveAnimatedBoneKeyframes}, maxExtent={geometry.MaxExtent:F1}")));
        }
        if (skeletallyPlausibleHumanoid && model.MorphKeyframes.Count >= 4)
        {
            charScore += 1.2;
            signals.Add(new PmaClassifySignal(
                "context",
                "morph-animation",
                "character",
                1.2,
                FormattableString.Invariant($"{model.MorphKeyframes.Count} morph keyframes")));
        }
        if (!skeleton.HasStrongHumanoidSkeleton && !isArticulatedFlatProp
            && effectiveAnimatedBoneKeyframes == 0 && model.MorphKeyframes.Count == 0
            && geometry.HasFiniteVertices && (geometry.HorizontalSpan >= 35f || geometry.MaxExtent >= 40f))
        {
            envScore += 1.0;
            signals.Add(new PmaClassifySignal(
                "context",
                "static-unanimated",
                "environment",
                1.0,
                "unanimated large geometry"));
        }

        // ------------------------------------------------------------------
        // Signal 4: Generic Directory & Path Token Heuristics (leak-free)
        // ------------------------------------------------------------------
        var (matchedEnvPath, matchedPropPath, matchedCharPath) = AnalyzePathTokens(model, resolvedSourcePath);
        if (matchedEnvPath)
        {
            envScore += 1.0;
            signals.Add(new PmaClassifySignal("path", "path-token:stage", "environment", 1.0, "matched generic environment path token"));
        }
        if (matchedPropPath)
        {
            propScore += 1.0;
            signals.Add(new PmaClassifySignal("path", "path-token:prop", "prop", 1.0, "matched generic prop path token"));
        }
        if (matchedCharPath)
        {
            charScore += 1.0;
            signals.Add(new PmaClassifySignal("path", "path-token:character", "character", 1.0, "matched generic character path token"));
        }

        // ------------------------------------------------------------------
        // Final Decision & Confidence
        // ------------------------------------------------------------------
        double roundedChar = Math.Round(charScore, 2);
        double roundedEnv = Math.Round(envScore, 2);
        double roundedProp = Math.Round(propScore, 2);

        (ModelRole topRole, double topScore, double secondScore) = SelectTopTwoRoles(roundedChar, roundedEnv, roundedProp);
        double margin = Math.Round(topScore - secondScore, 2);

        ModelRole finalRole;
        string confidence;
        string? note = null;

        if (topScore < 2.2 || margin < 0.8)
        {
            finalRole = ModelRole.Unspecified;
            confidence = "low";
            note = "ambiguous signals; review or override with --role";
        }
        else
        {
            finalRole = topRole;
            if (topScore >= 4.5 && margin >= 2.0)
            {
                confidence = "high";
            }
            else if (topScore >= 2.8 && margin >= 1.2)
            {
                confidence = "medium";
            }
            else
            {
                confidence = "low";
                note = "low confidence; review or override with --role";
            }
        }

        // ------------------------------------------------------------------
        // Environment Sub-Hints (mutually exclusive PhysicalStage vs Indoor/Outdoor)
        // ------------------------------------------------------------------
        bool physicalStage = false;
        bool? environmentIndoor = null;

        if (finalRole == ModelRole.Environment)
        {
            if (staticBodies >= 3 || (staticBodies >= 1 && hasLargeStaticCollider))
            {
                physicalStage = true;
                environmentIndoor = null;
                signals.Add(new PmaClassifySignal(
                    "geometry",
                    "physical-stage-colliders",
                    "physical-stage",
                    0,
                    FormattableString.Invariant($"{staticBodies} static collision body(ies) on stage")));
            }
            else if (geometry.HasFiniteVertices)
            {
                PmaClassifySignal? indoorSignal;
                if (indoorEvaluated)
                {
                    environmentIndoor = precomputedIndoor;
                    indoorSignal = precomputedIndoorSignal;
                }
                else
                {
                    (environmentIndoor, indoorSignal) = ClassifyEnvironmentIndoor(pmx, deformedPositions, geometry);
                }

                if (indoorSignal is not null)
                    signals.Add(indoorSignal);
            }
        }

        var morphBinding = AnalyzeMorphBindings(model, pmx);
        if (!morphBinding.HasAmbiguousEncoding && !morphBinding.HasUsedDuplicateMorph
            && !morphBinding.HasInvalidMorphTrackLinks && morphBinding.UnusedDuplicateSlots.Length > 0)
        {
            signals.Add(new PmaClassifySignal(
                "binding",
                "unused-duplicate-morphs",
                "none",
                0,
                FormattableString.Invariant($"{morphBinding.UnusedDuplicateSlots.Length} unused duplicate morph slot(s) ignored (all weights 0)")));
        }

        SceneLightingEditor.ValidatePurpose("classify", finalRole, environmentIndoor, physicalStage);

        var purpose = new ModelPurpose(finalRole, environmentIndoor, physicalStage);
        var classification = new PmaActorClassification(
            Index: model.Index,
            Record: record,
            Status: status,
            Role: finalRole.ToString(),
            EnvironmentIndoor: environmentIndoor,
            PhysicalStage: physicalStage,
            Confidence: confidence,
            Scores: new PmaRoleScores(roundedChar, roundedEnv, roundedProp),
            Signals: signals.ToArray(),
            VmdHeaderFits20Bytes: vmdHeaderFits,
            SelfShadowEnabled: model.SelfShadowEnabled,
            Note: note);

        return (purpose, classification);
    }

    public static PmaClassifyResult Classify(
        string inputKind, PmmDocument doc, string templateFolder, string? revision,
        IReadOnlyDictionary<byte, (string Status, PmxModel? Model, string? Path)> models,
        IReadOnlySet<byte>? externalActors = null)
    {
        ArgumentNullException.ThrowIfNull(inputKind);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(models);

        int ordinaryAccessoryCount = CountOrdinaryAccessories(doc);
        bool hasBackgroundTransform = HasBackgroundTransform(doc);
        int mediaCount = CountMediaReferences(doc);

        var issues = new List<string>();
        if (doc.Version != 2)
            issues.Add("PMM version 0002 is required");
        if (doc.Models.Count == 0)
            issues.Add("PMM contains no models");
        if (ordinaryAccessoryCount > 0)
            issues.Add(FormattableString.Invariant($"PMM contains {ordinaryAccessoryCount} unsupported ordinary .x accessory(ies)"));
        if (hasBackgroundTransform)
            issues.Add("PMM contains unsupported background video or image transform");
        if (doc.CurrentFrame < 0)
            issues.Add("PMM current frame must be non-negative");
        if (doc.OutputWidth <= 0 || doc.OutputHeight <= 0)
            issues.Add("PMM output dimensions must be positive");
        if (!IsSupportedFrameRate(doc.Settings.PreferredFps))
            issues.Add("PMM output frame rate is out of supported rational range");

        try
        {
            _ = new PmmSceneTracks(doc).SavedCamera.CreateCamera().ViewProjection(1, 1);
        }
        catch
        {
            issues.Add("PMM camera configuration is invalid");
        }

        var actors = new List<PmaActorClassification>(doc.Models.Count);
        foreach (var m in doc.Models)
        {
            (string status, PmxModel? pmx, string? resolvedPath) = models.TryGetValue(m.Index, out var entry)
                ? entry
                : ("missing", null, null);

            var (_, classification) = ClassifyActor(doc, m, pmx, resolvedPath, status);
            actors.Add(classification);

            if (status != "present" || pmx is null)
            {
                issues.Add(FormattableString.Invariant($"actor {m.Index} PMX is {(status != "present" ? status : "unavailable")}"));
            }
            else
            {
                if (pmx.Vertices.Count == 0 || pmx.Faces.Count == 0 || pmx.Materials.Count == 0)
                    issues.Add(FormattableString.Invariant($"actor {m.Index} PMX has no renderable geometry"));
                if (HasBlankBoneName(pmx))
                    issues.Add(FormattableString.Invariant($"actor {m.Index} PMX contains invalid blank bone name"));
                if (HasDuplicateBoneNames(pmx))
                    issues.Add(FormattableString.Invariant($"actor {m.Index} PMX contains duplicate bone names"));
                if (HasInvalidOrCyclicBoneHierarchy(pmx))
                    issues.Add(FormattableString.Invariant($"actor {m.Index} PMX has invalid or cyclic bone hierarchy"));
                if (HasInvalidBoneAppend(pmx))
                    issues.Add(FormattableString.Invariant($"actor {m.Index} PMX has invalid bone append reference or weight"));
                if (HasAmbiguousOrDuplicateMorphBinding(m, pmx))
                    issues.Add(FormattableString.Invariant($"actor {m.Index} PMX contains duplicate morph names"));
                if (HasInvalidIkSwitchBoneName(m, pmx, doc.AnsiCodePage))
                    issues.Add(FormattableString.Invariant($"actor {m.Index} IK bone name exceeds 20 bytes or cannot be encoded in CP{doc.AnsiCodePage}"));
                bool isExternal = externalActors is not null && externalActors.Contains(m.Index);
                if (resolvedPath is not null && HasUnsafeTextureReference(pmx, resolvedPath, isExternal))
                {
                    issues.Add(isExternal
                        ? FormattableString.Invariant($"actor {m.Index} external PMX references unsafe non-texture file")
                        : FormattableString.Invariant($"actor {m.Index} PMX references unsafe non-texture file"));
                }
            }

            if (!classification.VmdHeaderFits20Bytes)
                issues.Add(FormattableString.Invariant($"actor {m.Index} model name exceeds 20 bytes or cannot be encoded in CP{doc.AnsiCodePage}; pass --model-header {m.Index}=<shortName>"));
        }

        CheckMediaReference(templateFolder, doc.Settings.AudioPath.Value, SceneMediaKind.Audio, "audio", issues);
        CheckMediaReference(templateFolder, doc.Settings.VideoPath.Value, SceneMediaKind.Video, "video", issues);
        CheckMediaReference(templateFolder, doc.Settings.ImagePath.Value, SceneMediaKind.BackgroundImage, "image", issues);

        return new PmaClassifyResult(
            InputKind: inputKind,
            CodePage: doc.AnsiCodePage,
            Revision: revision,
            CanExport: issues.Count == 0,
            OrdinaryAccessoryCount: ordinaryAccessoryCount,
            HasBackgroundTransform: hasBackgroundTransform,
            MediaCount: mediaCount,
            Issues: issues.ToArray(),
            Actors: actors.ToArray());
    }

    public static object ProjectSummary(PmaClassifyResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new
        {
            inputKind = result.InputKind,
            codePage = result.CodePage,
            actorCount = result.Actors.Length,
            canExport = result.CanExport,
            ordinaryAccessoryCount = result.OrdinaryAccessoryCount,
            hasBackgroundTransform = result.HasBackgroundTransform,
            mediaCount = result.MediaCount,
            issueCount = result.Issues.Length,
            roles = result.Actors.Select(a => new
            {
                index = a.Index,
                record = a.Record,
                status = a.Status,
                role = a.Role,
                environmentIndoor = a.EnvironmentIndoor,
                physicalStage = a.PhysicalStage,
                confidence = a.Confidence,
                vmdHeaderFits20Bytes = a.VmdHeaderFits20Bytes,
            }).ToArray(),
        };
    }

    // ----------------------------------------------------------------------
    // Preflight Helpers
    // ----------------------------------------------------------------------

    private static bool IsMmeHelper(PmmAccessory accessory)
    {
        string reference = accessory.Path.Value.Replace('\\', '/').TrimEnd('/');
        foreach (string pair in MmeHelperSuffixes)
        {
            if (reference.Equals(pair, StringComparison.OrdinalIgnoreCase)
                || reference.EndsWith("/" + pair, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasBlankBoneName(PmxModel pmx)
    {
        foreach (var bone in pmx.Bones)
        {
            if (string.IsNullOrWhiteSpace(bone.Name))
                return true;
        }
        return false;
    }

    private static bool HasDuplicateBoneNames(PmxModel pmx)
    {
        var seen = new HashSet<string>(pmx.Bones.Count, StringComparer.Ordinal);
        foreach (var bone in pmx.Bones)
        {
            if (!seen.Add(bone.Name))
                return true;
        }
        return false;
    }

    private static bool HasInvalidOrCyclicBoneHierarchy(PmxModel pmx)
    {
        var bones = pmx.Bones;
        int count = bones.Count;
        if (count == 0)
            return false;

        // 0 = unvisited, 1 = visiting in current chain, 2 = verified acyclic
        byte[] state = new byte[count];
        var path = new List<int>();
        for (int i = 0; i < count; i++)
        {
            if (state[i] == 2)
                continue;

            path.Clear();
            int cur = i;
            while (true)
            {
                if (state[cur] == 2)
                    break;
                if (state[cur] == 1)
                    return true;

                state[cur] = 1;
                path.Add(cur);

                int parent = bones[cur].ParentIndex;
                if (parent == -1)
                    break;
                if (parent < -1 || parent >= count || parent == cur)
                    return true;

                cur = parent;
            }

            foreach (int node in path)
                state[node] = 2;
        }

        return false;
    }

    private static bool HasInvalidBoneAppend(PmxModel pmx)
    {
        var bones = pmx.Bones;
        int count = bones.Count;
        if (count == 0)
            return false;

        const PmxBoneFlags appendMask = PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate;
        for (int i = 0; i < count; i++)
        {
            var b = bones[i];
            if ((b.Flags & appendMask) == 0)
                continue;
            if (!float.IsFinite(b.AppendWeight) || MathF.Abs(b.AppendWeight) > 1000f)
                return true;
            // Parity with Yukiori 421c5712 (PmxCharacterRigAdapter.cs:37):
            // unassigned (-1) or self-referential (i) append source with finite bounded weight is a harmless no-op grant.
            if (b.AppendBoneIndex == -1 || b.AppendBoneIndex == i)
                continue;
            if (b.AppendBoneIndex < -1 || b.AppendBoneIndex >= count)
                return true;
        }

        static int NextAppendSource(IReadOnlyList<PmxBone> list, int idx)
        {
            var b = list[idx];
            if ((b.Flags & appendMask) == 0)
                return -1;
            int next = b.AppendBoneIndex;
            return (next == -1 || next == idx) ? -1 : next;
        }

        // Mirror CharacterRig.ValidateAppendCycles (0 = unvisited, 1 = visiting, 2 = verified acyclic).
        byte[] state = new byte[count];
        for (int i = 0; i < count; i++)
        {
            int cur = i;
            while (cur >= 0 && state[cur] == 0)
            {
                state[cur] = 1;
                cur = NextAppendSource(bones, cur);
            }
            if (cur >= 0 && state[cur] == 1)
                return true;
            cur = i;
            while (cur >= 0 && state[cur] == 1)
            {
                state[cur] = 2;
                cur = NextAppendSource(bones, cur);
            }
        }

        return false;
    }

    internal readonly record struct MorphBindingAnalysis(
        bool HasAmbiguousEncoding,
        bool HasUsedDuplicateMorph,
        bool HasInvalidMorphTrackLinks,
        int[] UnusedDuplicateSlots);

    internal static MorphBindingAnalysis AnalyzeMorphBindings(PmmModel model, PmxModel pmx)
    {
        if (model.MorphNames.Count == 0)
            return new MorphBindingAnalysis(false, false, false, []);

        var pmxCounts = new Dictionary<string, int>(pmx.Morphs.Count, StringComparer.Ordinal);
        foreach (var morph in pmx.Morphs)
        {
            pmxCounts.TryGetValue(morph.Name, out int c);
            pmxCounts[morph.Name] = c + 1;
        }

        bool hasAmbiguousEncoding = false;
        var slotsByMatchedName = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (int i = 0; i < model.MorphNames.Count; i++)
        {
            var candidates = PmmNameResolver.DecodeCandidates(model.MorphNames[i]);
            string? firstMatch = null;
            bool multiDistinct = false;
            foreach (var cand in candidates)
            {
                if (!pmxCounts.ContainsKey(cand.Value))
                    continue;
                if (firstMatch is null)
                {
                    firstMatch = cand.Value;
                }
                else if (!string.Equals(firstMatch, cand.Value, StringComparison.Ordinal))
                {
                    multiDistinct = true;
                    break;
                }
            }

            if (multiDistinct)
            {
                hasAmbiguousEncoding = true;
                continue;
            }

            if (firstMatch is not null)
            {
                if (!slotsByMatchedName.TryGetValue(firstMatch, out var list))
                {
                    list = new List<int>(2);
                    slotsByMatchedName[firstMatch] = list;
                }
                list.Add(i);
            }
        }

        var duplicateSlots = new List<int>();
        foreach (var (name, slots) in slotsByMatchedName)
        {
            if (pmxCounts[name] > 1 || slots.Count > 1)
                duplicateSlots.AddRange(slots);
        }

        if (duplicateSlots.Count == 0)
            return new MorphBindingAnalysis(hasAmbiguousEncoding, false, false, []);

        bool[] trackUsed = new bool[model.MorphNames.Count];
        try
        {
            foreach (var (key, track) in PmmMotionAdapter.ResolveTracks(
                model.InitialMorphKeyframes, model.MorphKeyframes, model.MorphNames.Count, "morph"))
            {
                if ((uint)track < (uint)trackUsed.Length
                    && (!float.IsFinite(key.Weight) || MathF.Abs(key.Weight) > 0f))
                {
                    trackUsed[track] = true;
                }
            }
        }
        catch (InvalidDataException)
        {
            return new MorphBindingAnalysis(hasAmbiguousEncoding, false, true, []);
        }

        int stateCount = Math.Min(model.MorphNames.Count, model.MorphStates.Count);
        for (int slot = 0; slot < stateCount; slot++)
        {
            float weight = model.MorphStates[slot].Weight;
            if (!float.IsFinite(weight) || MathF.Abs(weight) > 0f)
                trackUsed[slot] = true;
        }

        bool hasUsedDuplicate = false;
        var unusedDuplicateSlots = new List<int>(duplicateSlots.Count);
        foreach (int slot in duplicateSlots)
        {
            if (trackUsed[slot])
                hasUsedDuplicate = true;
            else
                unusedDuplicateSlots.Add(slot);
        }

        return new MorphBindingAnalysis(
            hasAmbiguousEncoding,
            hasUsedDuplicate,
            false,
            unusedDuplicateSlots.ToArray());
    }

    private static bool HasAmbiguousOrDuplicateMorphBinding(PmmModel model, PmxModel pmx)
    {
        var analysis = AnalyzeMorphBindings(model, pmx);
        return analysis.HasAmbiguousEncoding || analysis.HasUsedDuplicateMorph || analysis.HasInvalidMorphTrackLinks;
    }

    private static bool HasInvalidIkSwitchBoneName(PmmModel model, PmxModel pmx, int codePage)
    {
        if (model.ConstraintBoneIndices.Count == 0)
            return false;

        var boneCounts = new Dictionary<string, int>(pmx.Bones.Count, StringComparer.Ordinal);
        foreach (var bone in pmx.Bones)
        {
            boneCounts.TryGetValue(bone.Name, out int c);
            boneCounts[bone.Name] = c + 1;
        }

        foreach (int idx in model.ConstraintBoneIndices)
        {
            if ((uint)idx >= (uint)model.BoneNames.Count)
                continue;

            var pmmBone = model.BoneNames[idx];
            var candidates = PmmNameResolver.DecodeCandidates(pmmBone);
            string? uniqueMatch = null;
            bool multiple = false;
            foreach (var cand in candidates)
            {
                if (!boneCounts.ContainsKey(cand.Value))
                    continue;
                if (uniqueMatch is null)
                {
                    uniqueMatch = cand.Value;
                }
                else if (!string.Equals(uniqueMatch, cand.Value, StringComparison.Ordinal))
                {
                    multiple = true;
                    break;
                }
            }

            if (multiple || uniqueMatch is null || boneCounts[uniqueMatch] != 1)
                continue;

            if (HasPreservableOriginalName20(pmmBone, uniqueMatch))
                continue;

            if (!VmdHeaderFits20Bytes(uniqueMatch, codePage))
                return true;
        }

        return false;
    }

    private static bool HasPreservableOriginalName20(PmmString source, string boundName)
    {
        if (source.RawBytes.Count == 0)
            return false;
        int len = 0;
        while (len < source.RawBytes.Count && source.RawBytes[len] != 0)
            len++;
        if (len == 0 || len > 20)
            return false;
        byte[] bytes = new byte[len];
        for (int i = 0; i < len; i++)
            bytes[i] = source.RawBytes[i];
        foreach (int page in new[] { 932, 936 })
        {
            try
            {
                if (LegacyAnsiEncoding.Create(page).GetString(bytes) == boundName)
                    return true;
            }
            catch (DecoderFallbackException) { }
        }
        return false;
    }

    internal static bool IsBenignLocalOutsideTexture(string modelDir, string token, bool external)
    {
        if (external || string.IsNullOrEmpty(token))
            return false;
        if (token[0] is '/' or '\\' || token[^1] is '/' or '\\')
            return false;
        if (!ExternalPmx.IsAllowedTextureExtension(token))
            return false;
        if (!AssetPathSafety.TryValidatePath(token, allowParentTraversal: true, out _))
            return false;
        if (Path.IsPathRooted(token) || token.Contains(':'))
            return false;

        bool seenNonParent = false;
        int segStart = 0;
        for (int i = 0; i <= token.Length; i++)
        {
            if (i < token.Length && token[i] is not ('/' or '\\'))
                continue;
            ReadOnlySpan<char> seg = token.AsSpan(segStart, i - segStart);
            segStart = i + 1;
            if (seg.IsEmpty)
                continue;
            if (seg.SequenceEqual(".."))
            {
                if (seenNonParent)
                    return false;
                continue;
            }
            if (seg.SequenceEqual(".") || seg[^1] is '.' or ' ')
                return false;
            seenNonParent = true;
        }

        return ModelTexturePath.Resolve(modelDir, token) is null;
    }

    private static bool HasUnsafeTextureReference(PmxModel pmx, string resolvedPath, bool external)
    {
        string? modelDir;
        try
        {
            modelDir = Path.GetDirectoryName(Path.GetFullPath(resolvedPath));
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(modelDir))
            return false;

        foreach (string token in PmxOriginalStyleAdapter.RequestedTextures(pmx))
        {
            if (IsBenignLocalOutsideTexture(modelDir, token, external))
                continue;
            try
            {
                _ = ExternalPmx.ValidateModelTexture(modelDir, token, external: external);
            }
            catch (InvalidDataException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSupportedFrameRate(float fps)
    {
        if (!float.IsFinite(fps) || fps <= 0f || fps > int.MaxValue)
            return false;
        try
        {
            decimal rate = (decimal)fps;
            if (rate <= 0m)
                return false;
            int denominator = 1;
            while (rate != decimal.Truncate(rate) && denominator <= 100_000_000)
            {
                rate *= 10;
                denominator *= 10;
            }
            return rate <= int.MaxValue && rate == decimal.Truncate(rate);
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static void CheckMediaReference(string templateFolder, string rawPath, SceneMediaKind kind, string label, List<string> issues)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return;

        string? resolved = string.IsNullOrWhiteSpace(templateFolder)
            ? null
            : ModelTexturePath.Resolve(templateFolder, rawPath);

        if (resolved is null
            || AssetPathSafety.CheckReparsePoints(resolved).Status != ReparsePointCheckStatus.Safe
            || !File.Exists(resolved))
        {
            issues.Add($"referenced {label} media is missing or outside project");
            return;
        }

        try
        {
            var asset = PmmMediaImport.LoadIfSupported(kind, resolved, CancellationToken.None);
            if (asset is null)
            {
                issues.Add(kind == SceneMediaKind.Audio
                    ? "referenced audio media is unsupported or invalid PCM WAV"
                    : $"referenced {label} media is unsupported or invalid");
                return;
            }

            if (kind == SceneMediaKind.Audio)
                _ = PcmWaveInfo.Read(asset);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            issues.Add(kind == SceneMediaKind.Audio
                ? "referenced audio media is unsupported or invalid PCM WAV"
                : $"referenced {label} media is unsupported or invalid");
        }
    }

    // ----------------------------------------------------------------------
    // Signal 1 Helpers: Skeleton, Facial Morphs
    // ----------------------------------------------------------------------

    private readonly record struct SkeletonAnalysis(
        int VerifiedChainLinks,
        bool HasTorsoHead,
        bool HasSymmetricArms,
        bool HasSymmetricLegs,
        bool HasLegIkOrAnkles,
        int MaxHierarchyDepth,
        bool HasStrongHumanoidSkeleton,
        bool HasHumanoidBodyCore);

    private static SkeletonAnalysis AnalyzeSkeleton(IReadOnlyList<PmxBone> bones)
    {
        if (bones.Count == 0)
            return default;

        var groups = new List<int>[HumanoidGroupCount];
        for (int g = 0; g < HumanoidGroupCount; g++)
            groups[g] = [];

        for (int i = 0; i < bones.Count; i++)
        {
            var bone = bones[i];
            string n1 = NormalizeBoneName(bone.Name);
            string n2 = NormalizeBoneName(bone.EnglishName);

            bool matched = false;
            if (n1.Length > 0 && BoneGroupLookup.TryGetValue(n1, out var g1))
            {
                groups[(int)g1].Add(i);
                matched = true;
            }
            if (n2.Length > 0 && BoneGroupLookup.TryGetValue(n2, out var g2))
            {
                if (!groups[(int)g2].Contains(i))
                    groups[(int)g2].Add(i);
                matched = true;
            }

            if (!matched && (bone.Flags & PmxBoneFlags.Ik) != 0)
            {
                if (IsLeftLegIkName(n1) || IsLeftLegIkName(n2))
                    groups[(int)HumanoidGroup.LeftLegIk].Add(i);
                else if (IsRightLegIkName(n1) || IsRightLegIkName(n2))
                    groups[(int)HumanoidGroup.RightLegIk].Add(i);
            }
        }

        // Also detect leg IK bones topologically via IK target/link indices.
        var leftLegSet = new HashSet<int>(groups[(int)HumanoidGroup.LeftLeg]);
        leftLegSet.UnionWith(groups[(int)HumanoidGroup.LeftKnee]);
        leftLegSet.UnionWith(groups[(int)HumanoidGroup.LeftAnkle]);

        var rightLegSet = new HashSet<int>(groups[(int)HumanoidGroup.RightLeg]);
        rightLegSet.UnionWith(groups[(int)HumanoidGroup.RightKnee]);
        rightLegSet.UnionWith(groups[(int)HumanoidGroup.RightAnkle]);

        for (int i = 0; i < bones.Count; i++)
        {
            var bone = bones[i];
            if ((bone.Flags & PmxBoneFlags.Ik) == 0)
                continue;
            if (ReferencesAnyBone(bone, leftLegSet) && !groups[(int)HumanoidGroup.LeftLegIk].Contains(i))
                groups[(int)HumanoidGroup.LeftLegIk].Add(i);
            if (ReferencesAnyBone(bone, rightLegSet) && !groups[(int)HumanoidGroup.RightLegIk].Contains(i))
                groups[(int)HumanoidGroup.RightLegIk].Add(i);
        }

        bool HasAncestor(int childIdx, int ancestorIdx)
        {
            if (childIdx == ancestorIdx || childIdx < 0 || childIdx >= bones.Count || ancestorIdx < 0 || ancestorIdx >= bones.Count)
                return false;
            int current = bones[childIdx].ParentIndex;
            int steps = 0;
            while (current >= 0 && current < bones.Count && steps < bones.Count)
            {
                if (current == ancestorIdx)
                    return true;
                current = bones[current].ParentIndex;
                steps++;
            }
            return false;
        }

        bool AnyDescendsFrom(HumanoidGroup childGroup, HumanoidGroup ancestorGroup)
        {
            var children = groups[(int)childGroup];
            var ancestors = groups[(int)ancestorGroup];
            if (children.Count == 0 || ancestors.Count == 0)
                return false;
            foreach (int c in children)
            {
                foreach (int a in ancestors)
                {
                    if (HasAncestor(c, a))
                        return true;
                }
            }
            return false;
        }

        bool headLink = AnyDescendsFrom(HumanoidGroup.Head, HumanoidGroup.Neck)
            || AnyDescendsFrom(HumanoidGroup.Head, HumanoidGroup.UpperBody)
            || AnyDescendsFrom(HumanoidGroup.Head, HumanoidGroup.Center);
        bool neckLink = AnyDescendsFrom(HumanoidGroup.Neck, HumanoidGroup.UpperBody);
        bool upperBodyLink = AnyDescendsFrom(HumanoidGroup.UpperBody, HumanoidGroup.Center)
            || AnyDescendsFrom(HumanoidGroup.UpperBody, HumanoidGroup.LowerBody);

        bool leftElbowLink = AnyDescendsFrom(HumanoidGroup.LeftElbow, HumanoidGroup.LeftArm);
        bool leftWristLink = AnyDescendsFrom(HumanoidGroup.LeftWrist, HumanoidGroup.LeftElbow)
            || AnyDescendsFrom(HumanoidGroup.LeftWrist, HumanoidGroup.LeftArm);
        bool rightElbowLink = AnyDescendsFrom(HumanoidGroup.RightElbow, HumanoidGroup.RightArm);
        bool rightWristLink = AnyDescendsFrom(HumanoidGroup.RightWrist, HumanoidGroup.RightElbow)
            || AnyDescendsFrom(HumanoidGroup.RightWrist, HumanoidGroup.RightArm);

        bool leftKneeLink = AnyDescendsFrom(HumanoidGroup.LeftKnee, HumanoidGroup.LeftLeg);
        bool leftAnkleLink = AnyDescendsFrom(HumanoidGroup.LeftAnkle, HumanoidGroup.LeftKnee)
            || AnyDescendsFrom(HumanoidGroup.LeftAnkle, HumanoidGroup.LeftLeg);
        bool rightKneeLink = AnyDescendsFrom(HumanoidGroup.RightKnee, HumanoidGroup.RightLeg);
        bool rightAnkleLink = AnyDescendsFrom(HumanoidGroup.RightAnkle, HumanoidGroup.RightKnee)
            || AnyDescendsFrom(HumanoidGroup.RightAnkle, HumanoidGroup.RightLeg);

        int verifiedChainLinks = 0;
        if (headLink) verifiedChainLinks++;
        if (neckLink) verifiedChainLinks++;
        if (upperBodyLink) verifiedChainLinks++;
        if (leftElbowLink) verifiedChainLinks++;
        if (leftWristLink) verifiedChainLinks++;
        if (rightElbowLink) verifiedChainLinks++;
        if (rightWristLink) verifiedChainLinks++;
        if (leftKneeLink) verifiedChainLinks++;
        if (leftAnkleLink) verifiedChainLinks++;
        if (rightKneeLink) verifiedChainLinks++;
        if (rightAnkleLink) verifiedChainLinks++;

        bool hasTorsoHead = headLink && (neckLink || upperBodyLink
            || AnyDescendsFrom(HumanoidGroup.Head, HumanoidGroup.UpperBody)
            || AnyDescendsFrom(HumanoidGroup.Head, HumanoidGroup.Neck));
        bool hasSymmetricArms = (leftElbowLink || leftWristLink) && (rightElbowLink || rightWristLink);
        bool hasSymmetricLegs = (leftKneeLink || leftAnkleLink) && (rightKneeLink || rightAnkleLink);
        bool hasLegIkOrAnkles = (groups[(int)HumanoidGroup.LeftLegIk].Count > 0 && groups[(int)HumanoidGroup.RightLegIk].Count > 0)
            || (leftAnkleLink && rightAnkleLink);

        bool hasTorsoGroup = groups[(int)HumanoidGroup.UpperBody].Count > 0
            || groups[(int)HumanoidGroup.LowerBody].Count > 0;
        bool hasHeadGroup = groups[(int)HumanoidGroup.Head].Count > 0
            || groups[(int)HumanoidGroup.Neck].Count > 0;
        bool hasArmGroup = groups[(int)HumanoidGroup.LeftArm].Count > 0
            || groups[(int)HumanoidGroup.RightArm].Count > 0;
        bool hasLegGroup = groups[(int)HumanoidGroup.LeftLeg].Count > 0
            || groups[(int)HumanoidGroup.RightLeg].Count > 0;
        bool hasHumanoidBodyCore = hasTorsoGroup
            || (hasHeadGroup && (hasArmGroup || hasLegGroup))
            || (hasArmGroup && hasLegGroup);

        int maxHierarchyDepth = ComputeMaxHierarchyDepth(bones);
        bool hasStrongHumanoidSkeleton = hasTorsoHead && (hasSymmetricArms || hasSymmetricLegs) && verifiedChainLinks >= 3;

        return new SkeletonAnalysis(
            VerifiedChainLinks: verifiedChainLinks,
            HasTorsoHead: hasTorsoHead,
            HasSymmetricArms: hasSymmetricArms,
            HasSymmetricLegs: hasSymmetricLegs,
            HasLegIkOrAnkles: hasLegIkOrAnkles,
            MaxHierarchyDepth: maxHierarchyDepth,
            HasStrongHumanoidSkeleton: hasStrongHumanoidSkeleton,
            HasHumanoidBodyCore: hasHumanoidBodyCore);
    }

    private static bool ReferencesAnyBone(PmxBone bone, HashSet<int> targets)
    {
        if (targets.Count == 0) return false;
        if (targets.Contains(bone.IkTargetBoneIndex)) return true;
        foreach (var link in bone.IkLinks)
        {
            if (targets.Contains(link.BoneIndex))
                return true;
        }
        return false;
    }

    private static bool IsLeftLegIkName(string normalized)
    {
        if (normalized.Length == 0) return false;
        bool hasLeg = normalized.Contains("足", StringComparison.Ordinal)
            || normalized.Contains("脚", StringComparison.Ordinal)
            || normalized.Contains("leg", StringComparison.Ordinal)
            || normalized.Contains("foot", StringComparison.Ordinal)
            || normalized.Contains("ankle", StringComparison.Ordinal);
        if (!hasLeg) return false;
        return normalized.Contains("左", StringComparison.Ordinal)
            || normalized.Contains("left", StringComparison.Ordinal)
            || normalized.EndsWith("_l", StringComparison.Ordinal)
            || normalized.StartsWith("l_", StringComparison.Ordinal);
    }

    private static bool IsRightLegIkName(string normalized)
    {
        if (normalized.Length == 0) return false;
        bool hasLeg = normalized.Contains("足", StringComparison.Ordinal)
            || normalized.Contains("脚", StringComparison.Ordinal)
            || normalized.Contains("leg", StringComparison.Ordinal)
            || normalized.Contains("foot", StringComparison.Ordinal)
            || normalized.Contains("ankle", StringComparison.Ordinal);
        if (!hasLeg) return false;
        return normalized.Contains("右", StringComparison.Ordinal)
            || normalized.Contains("right", StringComparison.Ordinal)
            || normalized.EndsWith("_r", StringComparison.Ordinal)
            || normalized.StartsWith("r_", StringComparison.Ordinal);
    }

    private static int ComputeMaxHierarchyDepth(IReadOnlyList<PmxBone> bones)
    {
        int count = bones.Count;
        if (count == 0) return 0;

        int[] depthCache = new int[count];
        byte[] state = new byte[count]; // 0 = unvisited, 1 = visiting, 2 = done
        var path = new List<int>();
        int maxDepth = 0;

        for (int i = 0; i < count; i++)
        {
            if (state[i] == 2) continue;
            path.Clear();
            int cur = i;
            int baseDepth = -1;
            while (cur >= 0 && cur < count)
            {
                if (state[cur] == 2) { baseDepth = depthCache[cur]; break; }
                if (state[cur] == 1) { baseDepth = 0; break; } // cycle guard
                state[cur] = 1;
                path.Add(cur);
                int parent = bones[cur].ParentIndex;
                if (parent < 0 || parent >= count || parent == cur) { baseDepth = -1; break; }
                cur = parent;
            }
            for (int k = path.Count - 1; k >= 0; k--)
            {
                baseDepth++;
                int node = path[k];
                depthCache[node] = baseDepth;
                state[node] = 2;
                if (baseDepth > maxDepth) maxDepth = baseDepth;
            }
        }

        return maxDepth;
    }

    private static string NormalizeBoneName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string normalized = raw.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length);
        bool prevSpace = false;
        foreach (char ch in normalized)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
        }
        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;
        return sb.ToString();
    }

    private static int CountFacialVertexMorphs(IReadOnlyList<PmxMorph> morphs)
    {
        int n = morphs.Count;
        if (n == 0)
            return 0;

        // Exact O(V + E) iterative reverse-BFS reachability from all vertex-offset Position morphs.
        // Handles arbitrary diamond DAGs, deep chains, and cycles in linear time without recursion.
        bool[] isVertexBacked = new bool[n];
        var queue = new Queue<int>();
        bool hasGroupMorphs = false;

        for (int i = 0; i < n; i++)
        {
            var morph = morphs[i];
            if (morph.Type == PmxMorphType.Position && morph.PositionOffsets.Count > 0)
            {
                isVertexBacked[i] = true;
                queue.Enqueue(i);
            }
            else if (morph.Type == PmxMorphType.Group && morph.GroupOffsets.Count > 0)
            {
                hasGroupMorphs = true;
            }
        }

        if (queue.Count == 0)
            return 0;

        if (hasGroupMorphs)
        {
            var reverseEdges = new List<int>?[n];
            for (int u = 0; u < n; u++)
            {
                var morph = morphs[u];
                if (morph.Type != PmxMorphType.Group || morph.GroupOffsets.Count == 0)
                    continue;
                foreach (var offset in morph.GroupOffsets)
                {
                    int v = offset.MorphIndex;
                    if ((uint)v < (uint)n)
                    {
                        var list = reverseEdges[v];
                        if (list is null)
                            reverseEdges[v] = list = [];
                        list.Add(u);
                    }
                }
            }

            while (queue.Count > 0)
            {
                int target = queue.Dequeue();
                if (reverseEdges[target] is not { } incoming)
                    continue;
                foreach (int parent in incoming)
                {
                    if (!isVertexBacked[parent])
                    {
                        isVertexBacked[parent] = true;
                        queue.Enqueue(parent);
                    }
                }
            }
        }

        int count = 0;
        for (int i = 0; i < n; i++)
        {
            if (isVertexBacked[i] && morphs[i].ControlPanel is 1 or 2 or 3)
                count++;
        }
        return count;
    }

    // ----------------------------------------------------------------------
    // Signal 2 Helpers: Rest-Pose Geometry & Indoor/Outdoor Stage Heuristics
    // ----------------------------------------------------------------------

    private readonly record struct GeometryBounds(
        bool HasFiniteVertices,
        int FiniteVertexCount,
        Vector3 Min,
        Vector3 Max,
        float Width,
        float Height,
        float Depth,
        float HorizontalSpan,
        float MaxExtent,
        bool EnclosesOrigin);

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFinite(Quaternion q) => float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    private static bool IsFinite(Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
        && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
        && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
        && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    private static Quaternion WeightMorphRotation(Quaternion raw, float weight)
    {
        float half = MathF.Acos(Math.Clamp(raw.W, -1f, 1f));
        if (raw.W < 0f) half -= 3.14f;
        float axisLength = MathF.Sqrt(raw.X * raw.X + raw.Y * raw.Y + raw.Z * raw.Z);
        if (half == 0f || axisLength < 1.1920929e-7f) return Quaternion.Identity;
        float angle = half * weight;
        if (!float.IsFinite(angle)) return Quaternion.Identity;
        float scale = MathF.Sin(angle) / axisLength;
        return new Quaternion(raw.X * scale, raw.Y * scale, raw.Z * scale, MathF.Cos(angle));
    }

    private static int SelectFlipSlot(float weight, int optionCount)
    {
        if (optionCount <= 0 || !(weight > 0f)) return -1;
        float scaled = (optionCount + 1f) * weight;
        if (!float.IsFinite(scaled) || scaled >= optionCount) return optionCount - 1;
        int rawIndex = (int)MathF.Floor(scaled) - 1;
        return rawIndex <= 0 ? 0 : rawIndex;
    }

    private static Vector3[]? EvaluateFrame0MorphPositions(PmmModel model, PmxModel pmx)
    {
        int vertexCount = pmx.Vertices.Count;
        int morphCount = pmx.Morphs.Count;
        int trackCount = Math.Min(model.InitialMorphKeyframes.Count, model.MorphNames.Count);
        if (vertexCount == 0 || morphCount == 0 || trackCount == 0)
            return null;

        // Fast path: skip all allocations when no frame-0 morph has a non-zero finite weight.
        bool anyNonZero = false;
        for (int t = 0; t < trackCount; t++)
        {
            float w = model.InitialMorphKeyframes[t].Weight;
            if (w != 0f && float.IsFinite(w))
            {
                anyNonZero = true;
                break;
            }
        }
        if (!anyNonZero)
            return null;

        var morphNameToIndex = new Dictionary<string, int>(morphCount, StringComparer.Ordinal);
        for (int i = 0; i < morphCount; i++)
            morphNameToIndex.TryAdd(pmx.Morphs[i].Name, i);

        Dictionary<int, double>? rootWeights = null;
        for (int t = 0; t < trackCount; t++)
        {
            float w = model.InitialMorphKeyframes[t].Weight;
            if (w == 0f || !float.IsFinite(w))
                continue;

            var pmmMorphName = model.MorphNames[t];
            var candidates = PmmNameResolver.DecodeCandidates(pmmMorphName);
            int matchedIdx = -1;
            bool ambiguous = false;
            foreach (var cand in candidates)
            {
                if (!morphNameToIndex.TryGetValue(cand.Value, out int idx))
                    continue;
                if (matchedIdx < 0)
                {
                    matchedIdx = idx;
                }
                else if (matchedIdx != idx)
                {
                    ambiguous = true;
                    break;
                }
            }

            if (ambiguous)
                continue;
            if (matchedIdx < 0 && !string.IsNullOrEmpty(pmmMorphName.Value)
                && morphNameToIndex.TryGetValue(pmmMorphName.Value, out int fallbackIdx))
            {
                matchedIdx = fallbackIdx;
            }

            if (matchedIdx >= 0)
            {
                rootWeights ??= new Dictionary<int, double>();
                rootWeights.TryGetValue(matchedIdx, out double existing);
                double combined = existing + w;
                if (double.IsFinite(combined))
                    rootWeights[matchedIdx] = combined;
            }
        }

        if (rootWeights is null || rootWeights.Count == 0)
            return null;

        // O(V + E) reachable subgraph discovery & Kahn topological weight accumulation.
        // Handles arbitrary diamond DAGs in linear time and skips cycles cleanly.
        var reachable = new HashSet<int>();
        var bfs = new Queue<int>();
        foreach (int rootIdx in rootWeights.Keys)
        {
            if ((uint)rootIdx < (uint)morphCount && reachable.Add(rootIdx))
                bfs.Enqueue(rootIdx);
        }

        while (bfs.Count > 0)
        {
            int u = bfs.Dequeue();
            var morph = pmx.Morphs[u];
            if (morph.Type == PmxMorphType.Group)
            {
                foreach (var offset in morph.GroupOffsets)
                {
                    int v = offset.MorphIndex;
                    if ((uint)v < (uint)morphCount && v != u && float.IsFinite(offset.Weight) && offset.Weight != 0f)
                    {
                        if (reachable.Add(v))
                            bfs.Enqueue(v);
                    }
                }
            }
            else if (morph.Type == PmxMorphType.Flip)
            {
                foreach (var offset in morph.FlipOffsets)
                {
                    int v = offset.MorphIndex;
                    if ((uint)v < (uint)morphCount && v != u && float.IsFinite(offset.Weight) && offset.Weight != 0f)
                    {
                        if (reachable.Add(v))
                            bfs.Enqueue(v);
                    }
                }
            }
        }

        var inDegree = new Dictionary<int, int>(reachable.Count);
        foreach (int u in reachable)
            inDegree[u] = 0;

        foreach (int u in reachable)
        {
            var morph = pmx.Morphs[u];
            if (morph.Type == PmxMorphType.Group)
            {
                foreach (var offset in morph.GroupOffsets)
                {
                    int v = offset.MorphIndex;
                    if ((uint)v < (uint)morphCount && v != u && float.IsFinite(offset.Weight) && offset.Weight != 0f && reachable.Contains(v))
                        inDegree[v]++;
                }
            }
            else if (morph.Type == PmxMorphType.Flip)
            {
                foreach (var offset in morph.FlipOffsets)
                {
                    int v = offset.MorphIndex;
                    if ((uint)v < (uint)morphCount && v != u && float.IsFinite(offset.Weight) && offset.Weight != 0f && reachable.Contains(v))
                        inDegree[v]++;
                }
            }
        }

        var effectiveWeights = new Dictionary<int, double>(reachable.Count);
        var ready = new Queue<int>();
        foreach (int u in reachable)
        {
            if (rootWeights.TryGetValue(u, out double rw))
                effectiveWeights[u] = rw;
            if (inDegree[u] == 0)
                ready.Enqueue(u);
        }

        while (ready.Count > 0)
        {
            int u = ready.Dequeue();
            effectiveWeights.TryGetValue(u, out double w);
            var morph = pmx.Morphs[u];
            if (morph.Type == PmxMorphType.Group)
            {
                foreach (var offset in morph.GroupOffsets)
                {
                    int v = offset.MorphIndex;
                    if ((uint)v >= (uint)morphCount || v == u || !float.IsFinite(offset.Weight) || offset.Weight == 0f || !reachable.Contains(v))
                        continue;
                    if (w != 0.0 && double.IsFinite(w))
                    {
                        double contrib = w * offset.Weight;
                        if (double.IsFinite(contrib))
                        {
                            effectiveWeights.TryGetValue(v, out double cur);
                            double next = cur + contrib;
                            if (double.IsFinite(next))
                                effectiveWeights[v] = next;
                        }
                    }
                    if (--inDegree[v] == 0)
                        ready.Enqueue(v);
                }
            }
            else if (morph.Type == PmxMorphType.Flip)
            {
                int chosenSlot = (w > 0.0 && double.IsFinite(w))
                    ? SelectFlipSlot((float)w, morph.FlipOffsets.Count)
                    : -1;
                for (int s = 0; s < morph.FlipOffsets.Count; s++)
                {
                    var offset = morph.FlipOffsets[s];
                    int v = offset.MorphIndex;
                    if ((uint)v >= (uint)morphCount || v == u || !float.IsFinite(offset.Weight) || offset.Weight == 0f || !reachable.Contains(v))
                        continue;
                    if (s == chosenSlot)
                    {
                        effectiveWeights.TryGetValue(v, out double cur);
                        double next = cur + offset.Weight;
                        if (double.IsFinite(next))
                            effectiveWeights[v] = next;
                    }
                    if (--inDegree[v] == 0)
                        ready.Enqueue(v);
                }
            }
        }

        bool hasPositionMorph = false;
        bool hasBoneMorph = false;
        foreach (var (mIdx, w) in effectiveWeights)
        {
            if (w == 0.0 || !double.IsFinite(w))
                continue;
            var morph = pmx.Morphs[mIdx];
            if (morph.Type == PmxMorphType.Position && morph.PositionOffsets.Count > 0)
                hasPositionMorph = true;
            else if (morph.Type == PmxMorphType.Bone && morph.BoneOffsets.Count > 0)
                hasBoneMorph = true;
        }

        if (!hasPositionMorph && !hasBoneMorph)
            return null;

        var positions = new Vector3[vertexCount];
        for (int i = 0; i < vertexCount; i++)
            positions[i] = pmx.Vertices[i].Position;

        if (hasPositionMorph)
        {
            for (int m = 0; m < morphCount; m++)
            {
                if (!effectiveWeights.TryGetValue(m, out double w) || w == 0.0 || !double.IsFinite(w))
                    continue;
                var morph = pmx.Morphs[m];
                if (morph.Type != PmxMorphType.Position || morph.PositionOffsets.Count == 0)
                    continue;
                foreach (var offset in morph.PositionOffsets)
                {
                    int vi = offset.VertexIndex;
                    if ((uint)vi >= (uint)vertexCount || !IsFinite(offset.Position))
                        continue;
                    Vector3 cur = positions[vi];
                    if (!IsFinite(cur))
                        continue;
                    double nx = cur.X + (double)offset.Position.X * w;
                    double ny = cur.Y + (double)offset.Position.Y * w;
                    double nz = cur.Z + (double)offset.Position.Z * w;
                    float fx = (float)nx, fy = (float)ny, fz = (float)nz;
                    if (float.IsFinite(fx) && float.IsFinite(fy) && float.IsFinite(fz))
                        positions[vi] = new Vector3(fx, fy, fz);
                }
            }
        }

        if (hasBoneMorph && pmx.Bones.Count > 0)
        {
            int boneCount = pmx.Bones.Count;
            var boneTrans = new Vector3[boneCount];
            var boneRot = new Quaternion[boneCount];
            Array.Fill(boneRot, Quaternion.Identity);
            bool anyBoneOffset = false;

            for (int m = 0; m < morphCount; m++)
            {
                if (!effectiveWeights.TryGetValue(m, out double w) || w == 0.0 || !double.IsFinite(w))
                    continue;
                var morph = pmx.Morphs[m];
                if (morph.Type != PmxMorphType.Bone || morph.BoneOffsets.Count == 0)
                    continue;
                float wf = (float)w;
                if (!float.IsFinite(wf) || wf == 0f)
                    continue;

                foreach (var bo in morph.BoneOffsets)
                {
                    int bi = bo.BoneIndex;
                    if ((uint)bi >= (uint)boneCount)
                        continue;
                    if (IsFinite(bo.Position) && bo.Position != Vector3.Zero)
                    {
                        double dx = boneTrans[bi].X + (double)bo.Position.X * w;
                        double dy = boneTrans[bi].Y + (double)bo.Position.Y * w;
                        double dz = boneTrans[bi].Z + (double)bo.Position.Z * w;
                        float fx = (float)dx, fy = (float)dy, fz = (float)dz;
                        if (float.IsFinite(fx) && float.IsFinite(fy) && float.IsFinite(fz))
                        {
                            boneTrans[bi] = new Vector3(fx, fy, fz);
                            anyBoneOffset = true;
                        }
                    }
                    if (IsFinite(bo.Rotation))
                    {
                        Quaternion q = WeightMorphRotation(bo.Rotation, wf);
                        if (IsFinite(q) && q != Quaternion.Identity)
                        {
                            Quaternion combined = q * boneRot[bi];
                            float lenSq = combined.LengthSquared();
                            if (float.IsFinite(lenSq) && lenSq > 1e-12f)
                            {
                                boneRot[bi] = Quaternion.Normalize(combined);
                                anyBoneOffset = true;
                            }
                        }
                    }
                }
            }

            if (anyBoneOffset)
            {
                var world = new Matrix4x4[boneCount];
                var skin = new Matrix4x4[boneCount];
                var state = new byte[boneCount]; // 0 = unvisited, 1 = visiting, 2 = done
                var chain = new List<int>();

                for (int i = 0; i < boneCount; i++)
                {
                    if (state[i] == 2) continue;
                    chain.Clear();
                    int cur = i;
                    bool broken = false;
                    while (cur >= 0 && cur < boneCount)
                    {
                        if (state[cur] == 2) break;
                        if (state[cur] == 1) { broken = true; break; }
                        state[cur] = 1;
                        chain.Add(cur);
                        int parent = pmx.Bones[cur].ParentIndex;
                        if (parent == -1) break;
                        if (parent < -1 || parent >= boneCount || parent == cur) { broken = true; break; }
                        cur = parent;
                    }

                    for (int k = chain.Count - 1; k >= 0; k--)
                    {
                        int b = chain[k];
                        var bone = pmx.Bones[b];
                        int p = bone.ParentIndex;
                        Vector3 restPos = bone.Position;
                        if (broken || !IsFinite(restPos))
                        {
                            world[b] = Matrix4x4.Identity;
                            skin[b] = Matrix4x4.Identity;
                            state[b] = 2;
                            continue;
                        }

                        Vector3 localRest = p >= 0 && p < boneCount && IsFinite(pmx.Bones[p].Position)
                            ? restPos - pmx.Bones[p].Position
                            : restPos;
                        Matrix4x4 parentWorld = p >= 0 && p < boneCount ? world[p] : Matrix4x4.Identity;
                        Matrix4x4 local = Matrix4x4.CreateFromQuaternion(boneRot[b])
                            * Matrix4x4.CreateTranslation(localRest + boneTrans[b]);
                        Matrix4x4 wMat = local * parentWorld;
                        Matrix4x4 sMat = Matrix4x4.CreateTranslation(-restPos) * wMat;
                        if (!IsFinite(wMat) || !IsFinite(sMat))
                        {
                            world[b] = Matrix4x4.Identity;
                            skin[b] = Matrix4x4.Identity;
                        }
                        else
                        {
                            world[b] = wMat;
                            skin[b] = sMat;
                        }
                        state[b] = 2;
                    }
                }

                for (int v = 0; v < vertexCount; v++)
                {
                    Vector3 p = positions[v];
                    if (!IsFinite(p)) continue;
                    var vtx = pmx.Vertices[v];
                    var indices = vtx.BoneIndices;
                    var weights = vtx.BoneWeights;
                    int influenceCount = vtx.WeightType switch
                    {
                        PmxVertexWeightType.Bdef1 => 1,
                        PmxVertexWeightType.Bdef2 or PmxVertexWeightType.Sdef => 2,
                        _ => 4
                    };
                    influenceCount = Math.Min(influenceCount, Math.Min(indices.Count, weights.Count));

                    double sx = 0, sy = 0, sz = 0, totalW = 0;
                    for (int k = 0; k < influenceCount; k++)
                    {
                        int bi = indices[k];
                        float bw = weights[k];
                        if ((uint)bi >= (uint)boneCount || !float.IsFinite(bw) || bw == 0f)
                            continue;
                        Vector3 tp = Vector3.Transform(p, skin[bi]);
                        if (!IsFinite(tp)) continue;
                        sx += (double)tp.X * bw;
                        sy += (double)tp.Y * bw;
                        sz += (double)tp.Z * bw;
                        totalW += bw;
                    }

                    if (totalW > 1e-6 && double.IsFinite(sx) && double.IsFinite(sy) && double.IsFinite(sz))
                    {
                        float fx = (float)(sx / totalW);
                        float fy = (float)(sy / totalW);
                        float fz = (float)(sz / totalW);
                        if (float.IsFinite(fx) && float.IsFinite(fy) && float.IsFinite(fz))
                            positions[v] = new Vector3(fx, fy, fz);
                    }
                }
            }
        }

        return positions;
    }

    private static GeometryBounds ComputeGeometryBounds(IReadOnlyList<PmxVertex> vertices)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        int count = 0;
        foreach (var v in vertices)
        {
            var p = v.Position;
            if (!IsFinite(p)) continue;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
            count++;
        }

        return FinalizeGeometryBounds(min, max, count);
    }

    private static GeometryBounds ComputeGeometryBounds(Vector3[] positions)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        int count = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!IsFinite(p)) continue;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
            count++;
        }

        return FinalizeGeometryBounds(min, max, count);
    }

    private static GeometryBounds FinalizeGeometryBounds(Vector3 min, Vector3 max, int count)
    {
        if (count == 0)
            return default;

        double widthD = (double)max.X - min.X;
        double heightD = (double)max.Y - min.Y;
        double depthD = (double)max.Z - min.Z;
        float width = (float)widthD;
        float height = (float)heightD;
        float depth = (float)depthD;
        if (!float.IsFinite(width) || !float.IsFinite(height) || !float.IsFinite(depth))
            return default;

        float horizontalSpan = MathF.Max(width, depth);
        float maxExtent = MathF.Max(horizontalSpan, height);
        bool enclosesOrigin = min.X < -2f && max.X > 2f && min.Z < -2f && max.Z > 2f;

        return new GeometryBounds(true, count, min, max, width, height, depth, horizontalSpan, maxExtent, enclosesOrigin);
    }

    private static (bool? Indoor, PmaClassifySignal? Signal) ClassifyEnvironmentIndoor(PmxModel pmx, Vector3[]? deformedPositions, GeometryBounds bounds)
    {
        int vertexCount = deformedPositions?.Length ?? pmx.Vertices.Count;
        Vector3 GetPosition(int idx) => deformedPositions is not null ? deformedPositions[idx] : pmx.Vertices[idx].Position;

        // 1. Huge spherical / ellipsoidal / hemispherical skydome shell check.
        if (bounds.MaxExtent >= 250f && MathF.Min(bounds.Width, bounds.Depth) >= 0.70f * bounds.HorizontalSpan
            && bounds.Height >= 0.25f * bounds.HorizontalSpan
            && bounds.Width > 1e-3f && bounds.Height > 1e-3f && bounds.Depth > 1e-3f)
        {
            Vector3 center = new(
                (float)((double)bounds.Min.X + 0.5 * bounds.Width),
                (float)((double)bounds.Min.Y + 0.5 * bounds.Height),
                (float)((double)bounds.Min.Z + 0.5 * bounds.Depth));
            float sphereRadius = 0.5f * bounds.MaxExtent;
            float sphereMinR = 0.75f * sphereRadius;
            float sphereMaxR = 1.15f * sphereRadius;

            double invRx = 2.0 / bounds.Width;
            double invRy = 2.0 / bounds.Height;
            double invRz = 2.0 / bounds.Depth;

            bool checkHemisphere = bounds.Height <= 0.70f * bounds.HorizontalSpan;
            Vector3 hemiCenter = new(center.X, bounds.Min.Y, center.Z);
            float hemiRadius = 0.5f * bounds.HorizontalSpan;
            float hemiMinR = 0.75f * hemiRadius;
            float hemiMaxR = 1.15f * hemiRadius;
            double invHemiRy = 1.0 / bounds.Height;

            int sphereShellCount = 0;
            int hemiShellCount = 0;
            int ellipsoidShellCount = 0;
            int hemiEllipsoidShellCount = 0;
            for (int i = 0; i < vertexCount; i++)
            {
                var p = GetPosition(i);
                if (!IsFinite(p)) continue;

                float dSphere = Vector3.Distance(p, center);
                if (float.IsFinite(dSphere) && dSphere >= sphereMinR && dSphere <= sphereMaxR)
                    sphereShellCount++;

                double ex = (p.X - center.X) * invRx;
                double ey = (p.Y - center.Y) * invRy;
                double ez = (p.Z - center.Z) * invRz;
                double eDist = Math.Sqrt(ex * ex + ey * ey + ez * ez);
                if (double.IsFinite(eDist) && eDist >= 0.75 && eDist <= 1.15)
                    ellipsoidShellCount++;

                if (checkHemisphere)
                {
                    float dHemi = Vector3.Distance(p, hemiCenter);
                    if (float.IsFinite(dHemi) && dHemi >= hemiMinR && dHemi <= hemiMaxR)
                        hemiShellCount++;

                    double hey = (p.Y - bounds.Min.Y) * invHemiRy;
                    double heDist = Math.Sqrt(ex * ex + hey * hey + ez * ez);
                    if (double.IsFinite(heDist) && heDist >= 0.75 && heDist <= 1.15)
                        hemiEllipsoidShellCount++;
                }
            }

            double threshold = 0.70 * bounds.FiniteVertexCount;
            bool matchedSphere = sphereShellCount >= threshold;
            bool matchedEllipsoid = ellipsoidShellCount >= threshold;
            bool matchedHemi = checkHemisphere && hemiShellCount >= threshold;
            bool matchedHemiEllipsoid = checkHemisphere && hemiEllipsoidShellCount >= threshold;

            if (matchedSphere || matchedEllipsoid || matchedHemi || matchedHemiEllipsoid)
            {
                bool useFullCenter = matchedSphere || matchedEllipsoid;
                Vector3 shellCenter = useFullCenter ? center : hemiCenter;
                double shellRadius = useFullCenter ? sphereRadius : hemiRadius;
                double shellRx = 0.5 * bounds.Width;
                double shellRy = useFullCenter ? 0.5 * bounds.Height : bounds.Height;
                double shellRz = 0.5 * bounds.Depth;
                var innerRoom = TryClassifyLocalIndoorCore(
                    pmx, deformedPositions, bounds,
                    shellCenter, shellRadius, shellRx, shellRy, shellRz);
                if (innerRoom.Indoor == true)
                    return innerRoom;

                return (false, new PmaClassifySignal(
                    "geometry",
                    "outdoor-skydome",
                    "environment-outdoor",
                    0,
                    FormattableString.Invariant($"large spherical skydome shell (extent {bounds.MaxExtent:F1})")));
            }
        }

        // 2. Open flat ground check (exclude small thin articulated/narrow slabs).
        if (bounds.Height < 5f && bounds.HorizontalSpan >= 40f
            && (bounds.HorizontalSpan >= 55f || MathF.Min(bounds.Width, bounds.Depth) >= 30f))
        {
            return (false, new PmaClassifySignal(
                "geometry",
                "outdoor-open-ground",
                "environment-outdoor",
                0,
                FormattableString.Invariant($"open flat stage geometry (height {bounds.Height:F1}, span {bounds.HorizontalSpan:F1})")));
        }

        // 3. Skybox-safe local playable interior core pass for large stages (e.g. room wrapped inside giant skybox/horizon).
        if (bounds.MaxExtent >= 200f && bounds.Height >= 15f
            && bounds.Width > 1e-3f && bounds.Depth > 1e-3f && bounds.MaxExtent <= 1e6f && pmx.Faces.Count > 0)
        {
            var localGiant = TryClassifyLocalIndoorCore(pmx, deformedPositions, bounds, default, 0.0, 0.0, 0.0, 0.0);
            if (localGiant.Indoor == true)
                return localGiant;
        }

        // 4. General geometric vertical raycast & enclosure check (works for both compact rooms and large halls).
        // Giant skybox-scale envelopes (>= 400u extent and >= 300u height) must prove a local enclosed interior room
        // via Step 3 rather than treating a hollow outer skybox shell as floor/ceiling/walls.
        if (!(bounds.MaxExtent >= 400f && bounds.Height >= 300f)
            && bounds.Height >= 15f && (bounds.EnclosesOrigin || bounds.HorizontalSpan >= 20f)
            && bounds.Width > 1e-3f && bounds.Depth > 1e-3f && bounds.MaxExtent <= 1e6f && pmx.Faces.Count > 0)
        {
            double midX = 0.5 * ((double)bounds.Min.X + bounds.Max.X);
            double midZ = 0.5 * ((double)bounds.Min.Z + bounds.Max.Z);
            double playHalfW = 0.30 * bounds.Width;
            double playHalfD = 0.30 * bounds.Depth;
            double playMinX = midX - playHalfW;
            double playMaxX = midX + playHalfW;
            double playMinZ = midZ - playHalfD;
            double playMaxZ = midZ + playHalfD;

            const int GridN = 5;
            const int CellCount = GridN * GridN;
            double stepX = (playMaxX - playMinX) / GridN;
            double stepZ = (playMaxZ - playMinZ) / GridN;
            if (stepX > 1e-6 && stepZ > 1e-6)
            {
                Span<double> rayX = stackalloc double[GridN];
                Span<double> rayZ = stackalloc double[GridN];
                for (int i = 0; i < GridN; i++)
                {
                    rayX[i] = playMinX + (i + 0.5) * stepX;
                    rayZ[i] = playMinZ + (i + 0.5) * stepZ;
                }
                double rayMinX = rayX[0];
                double rayMaxX = rayX[GridN - 1];
                double rayMinZ = rayZ[0];
                double rayMaxZ = rayZ[GridN - 1];

                double floorBandMaxY = bounds.Min.Y + Math.Max(8.0, 0.25 * bounds.Height);
                double wallVertMinY = bounds.Min.Y + Math.Min(0.15 * bounds.Height, 8.0);
                double wallVertMaxY = bounds.Max.Y - Math.Min(0.10 * bounds.Height, 8.0);
                double wallFaceMinY = bounds.Min.Y + Math.Min(0.10 * bounds.Height, 6.0);

                Span<double> cellUpwardFloorY = stackalloc double[CellCount];
                Span<double> cellAnyFloorY = stackalloc double[CellCount];
                Span<double> cellMaxCeilingY = stackalloc double[CellCount];
                for (int i = 0; i < CellCount; i++)
                {
                    cellUpwardFloorY[i] = double.PositiveInfinity;
                    cellAnyFloorY[i] = double.PositiveInfinity;
                    cellMaxCeilingY[i] = double.NegativeInfinity;
                }

                int wallSidesMask = 0; // bit 0: -X, bit 1: +X, bit 2: -Z, bit 3: +Z

                // Check mid-height perimeter wall vertices.
                for (int i = 0; i < vertexCount; i++)
                {
                    var p = GetPosition(i);
                    if (!IsFinite(p)) continue;
                    if (p.Y >= wallVertMinY && p.Y <= wallVertMaxY)
                    {
                        if (p.X <= playMinX) wallSidesMask |= 1;
                        if (p.X >= playMaxX) wallSidesMask |= 2;
                        if (p.Z <= playMinZ) wallSidesMask |= 4;
                        if (p.Z >= playMaxZ) wallSidesMask |= 8;
                        if (wallSidesMask == 0xF) break;
                    }
                }

                int matIdx = 0;
                int matFaceEnd = 0;
                bool matTwoSided = false;

                var faces = pmx.Faces;
                for (int f = 0; f < faces.Count; f++)
                {
                    while (f >= matFaceEnd && matIdx < pmx.Materials.Count)
                    {
                        var mat = pmx.Materials[matIdx++];
                        matFaceEnd += Math.Max(0, mat.FaceVertexCount / 3);
                        matTwoSided = (mat.DrawMode & PmxDrawModeFlags.BothFaces) != 0;
                    }
                    bool twoSided = f < matFaceEnd && matTwoSided;

                    var face = faces[f];
                    if ((uint)face.A >= (uint)vertexCount || (uint)face.B >= (uint)vertexCount || (uint)face.C >= (uint)vertexCount)
                        continue;
                    Vector3 a = GetPosition(face.A);
                    Vector3 b = GetPosition(face.B);
                    Vector3 c = GetPosition(face.C);
                    if (!IsFinite(a) || !IsFinite(b) || !IsFinite(c))
                        continue;

                    double triMinX = Math.Min(a.X, Math.Min(b.X, c.X));
                    double triMaxX = Math.Max(a.X, Math.Max(b.X, c.X));
                    double triMinZ = Math.Min(a.Z, Math.Min(b.Z, c.Z));
                    double triMaxZ = Math.Max(a.Z, Math.Max(b.Z, c.Z));

                    bool overlapsGrid = triMaxX >= rayMinX && triMinX <= rayMaxX && triMaxZ >= rayMinZ && triMinZ <= rayMaxZ;
                    if (!overlapsGrid && wallSidesMask == 0xF)
                        continue;

                    double e1x = (double)b.X - a.X, e1y = (double)b.Y - a.Y, e1z = (double)b.Z - a.Z;
                    double e2x = (double)c.X - a.X, e2y = (double)c.Y - a.Y, e2z = (double)c.Z - a.Z;
                    double nx = e1y * e2z - e1z * e2y;
                    double nyRaw = e1z * e2x - e1x * e2z;
                    double nz = e1x * e2y - e1y * e2x;
                    double lenSq = nx * nx + nyRaw * nyRaw + nz * nz;
                    if (!double.IsFinite(lenSq) || lenSq <= 1e-12)
                        continue;
                    double ny = nyRaw / Math.Sqrt(lenSq);

                    // Vertical/sloped perimeter wall face evidence (supports simple 8-vertex rooms too).
                    if (wallSidesMask != 0xF && Math.Abs(ny) < 0.5)
                    {
                        double cy = ((double)a.Y + b.Y + c.Y) / 3.0;
                        if (cy >= wallFaceMinY)
                        {
                            double cx = ((double)a.X + b.X + c.X) / 3.0;
                            double cz = ((double)a.Z + b.Z + c.Z) / 3.0;
                            if (cx <= playMinX) wallSidesMask |= 1;
                            if (cx >= playMaxX) wallSidesMask |= 2;
                            if (cz <= playMinZ) wallSidesMask |= 4;
                            if (cz >= playMaxZ) wallSidesMask |= 8;
                        }
                    }

                    if (!overlapsGrid)
                        continue;

                    if (Math.Abs(ny) <= 0.25)
                        continue;

                    bool isCeilingCandidate = ny < -0.25 || (twoSided && Math.Abs(ny) > 0.25);
                    bool isUpwardFloorCandidate = ny > 0.25 || (twoSided && Math.Abs(ny) > 0.25);
                    double triMinY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
                    bool couldHitFloor = triMinY <= floorBandMaxY;
                    if (!isCeilingCandidate && !couldHitFloor)
                        continue;

                    // 2D barycentric XZ determinant: det = e1x * e2z - e2x * e1z = -nyRaw.
                    double det = -nyRaw;
                    if (Math.Abs(det) <= 1e-12)
                        continue;
                    double invDet = 1.0 / det;

                    double dGx0 = Math.Ceiling((triMinX - rayMinX) / stepX - 1e-6);
                    double dGx1 = Math.Floor((triMaxX - rayMinX) / stepX + 1e-6);
                    double dGz0 = Math.Ceiling((triMinZ - rayMinZ) / stepZ - 1e-6);
                    double dGz1 = Math.Floor((triMaxZ - rayMinZ) / stepZ + 1e-6);
                    if (dGx0 > GridN - 1 || dGx1 < 0 || dGx0 > dGx1
                        || dGz0 > GridN - 1 || dGz1 < 0 || dGz0 > dGz1)
                    {
                        continue;
                    }

                    int gx0 = (int)Math.Max(0.0, dGx0);
                    int gx1 = (int)Math.Min(GridN - 1.0, dGx1);
                    int gz0 = (int)Math.Max(0.0, dGz0);
                    int gz1 = (int)Math.Min(GridN - 1.0, dGz1);

                    for (int gz = gz0; gz <= gz1; gz++)
                    {
                        double dz = rayZ[gz] - a.Z;
                        int rowBase = gz * GridN;
                        for (int gx = gx0; gx <= gx1; gx++)
                        {
                            double dx = rayX[gx] - a.X;
                            double u = (dx * e2z - e2x * dz) * invDet;
                            if (u < -1e-5 || u > 1.0 + 1e-5) continue;
                            double v = (e1x * dz - dx * e1z) * invDet;
                            if (v < -1e-5 || u + v > 1.0 + 1e-5) continue;

                            double hitY = a.Y + u * e1y + v * e2y;
                            if (!double.IsFinite(hitY)) continue;

                            int cell = rowBase + gx;
                            if (hitY <= floorBandMaxY)
                            {
                                if (isUpwardFloorCandidate && hitY < cellUpwardFloorY[cell])
                                    cellUpwardFloorY[cell] = hitY;
                                if (hitY < cellAnyFloorY[cell])
                                    cellAnyFloorY[cell] = hitY;
                            }
                            if (isCeilingCandidate && hitY > cellMaxCeilingY[cell])
                                cellMaxCeilingY[cell] = hitY;
                        }
                    }
                }

                int ceilingCells = 0;
                int floorCells = 0;
                for (int cell = 0; cell < CellCount; cell++)
                {
                    double floorY = double.IsFinite(cellUpwardFloorY[cell]) ? cellUpwardFloorY[cell] : cellAnyFloorY[cell];
                    bool hasFloor = double.IsFinite(floorY);
                    if (hasFloor)
                        floorCells++;
                    double refFloorY = hasFloor ? floorY : bounds.Min.Y;
                    if (double.IsFinite(cellMaxCeilingY[cell]) && cellMaxCeilingY[cell] >= refFloorY + 12.0)
                        ceilingCells++;
                }

                int wallSides = BitOperations.PopCount((uint)wallSidesMask);
                if (ceilingCells >= 13 && floorCells >= 8 && wallSides >= 3)
                {
                    return (true, new PmaClassifySignal(
                        "geometry",
                        "indoor-enclosure",
                        "environment-indoor",
                        0,
                        FormattableString.Invariant($"overhead ceiling ({ceilingCells}/{CellCount} cells, floor {floorCells}/{CellCount}) with surrounding walls ({wallSides}/4 sides)")));
                }
            }
        }

        // 5. Local playable core fallback when global AABB enclosure returned null (e.g. asymmetric exterior appendages).
        if (bounds.MaxExtent < 200f && bounds.Height >= 15f
            && bounds.Width > 1e-3f && bounds.Depth > 1e-3f && pmx.Faces.Count > 0)
        {
            var localFallback = TryClassifyLocalIndoorCore(pmx, deformedPositions, bounds, default, 0.0, 0.0, 0.0, 0.0);
            if (localFallback.Indoor == true)
                return localFallback;
        }

        return (null, null);
    }

    private readonly record struct LocalRayVerticalHit(double Y, double Ny, bool TwoSided);

    private static double ComputeMedianDouble(List<double> values)
    {
        values.Sort();
        int mid = values.Count / 2;
        return (values.Count & 1) == 1
            ? values[mid]
            : 0.5 * (values[mid - 1] + values[mid]);
    }

    private static (bool? Indoor, PmaClassifySignal? Signal) TryClassifyLocalIndoorCore(
        PmxModel pmx,
        Vector3[]? deformedPositions,
        GeometryBounds bounds,
        Vector3 outerShellCenter,
        double outerShellRadius,
        double outerShellRx,
        double outerShellRy,
        double outerShellRz)
    {
        int vertexCount = deformedPositions?.Length ?? pmx.Vertices.Count;
        if (vertexCount == 0 || pmx.Faces.Count == 0 || bounds.MaxExtent > 1e6f)
            return (null, null);

        Vector3 GetPosition(int idx) => deformedPositions is not null ? deformedPositions[idx] : pmx.Vertices[idx].Position;

        double p10X = 0, p90X = 0, p10Z = 0, p90Z = 0;
        double anchorY = 0.0;
        bool coreFound = false;

        bool TryExtractCoreInBox(double centerX, double baseY, double centerZ, double halfXZ, double minRelY, double maxRelY, bool updateAnchorY)
        {
            var xs = new List<double>();
            var zs = new List<double>();
            List<double>? ys = updateAnchorY ? new List<double>() : null;
            double loY = baseY + minRelY;
            double hiY = baseY + maxRelY;
            for (int i = 0; i < vertexCount; i++)
            {
                var p = GetPosition(i);
                if (!IsFinite(p)) continue;
                if (Math.Abs(p.X - centerX) <= halfXZ && Math.Abs(p.Z - centerZ) <= halfXZ && p.Y >= loY && p.Y <= hiY)
                {
                    xs.Add(p.X);
                    zs.Add(p.Z);
                    ys?.Add(p.Y);
                }
            }
            if (xs.Count < 4)
                return false;

            xs.Sort();
            zs.Sort();
            int i10 = (int)(0.10 * (xs.Count - 1));
            int i90 = (int)(0.90 * (xs.Count - 1));
            double x10 = xs[i10], x90 = xs[i90];
            double z10 = zs[i10], z90 = zs[i90];
            if (x90 - x10 < 6.0 || z90 - z10 < 6.0)
                return false;

            p10X = x10;
            p90X = x90;
            p10Z = z10;
            p90Z = z90;
            if (ys is not null && ys.Count > 0)
            {
                ys.Sort();
                anchorY = ys[(int)(0.10 * (ys.Count - 1))];
            }
            return true;
        }

        // 1. Identify local playable core around origin (0, 0, 0), expanding or clustering if origin is sparse.
        if (TryExtractCoreInBox(0.0, 0.0, 0.0, halfXZ: 120.0, minRelY: -30.0, maxRelY: 140.0, updateAnchorY: false))
        {
            coreFound = true;
        }
        else if (TryExtractCoreInBox(0.0, 0.0, 0.0, halfXZ: 200.0, minRelY: -50.0, maxRelY: 200.0, updateAnchorY: false))
        {
            coreFound = true;
        }
        else
        {
            const double CellSize = 80.0;
            double shellMinR = 0.75 * outerShellRadius;
            double shellMaxR = 1.15 * outerShellRadius;
            bool hasEllipsoidShell = outerShellRx > 1e-3 && outerShellRy > 1e-3 && outerShellRz > 1e-3;
            double invShellRx = hasEllipsoidShell ? 1.0 / outerShellRx : 0.0;
            double invShellRy = hasEllipsoidShell ? 1.0 / outerShellRy : 0.0;
            double invShellRz = hasEllipsoidShell ? 1.0 / outerShellRz : 0.0;
            var cellCounts = new Dictionary<(int, int, int), int>();
            (int, int, int) bestCell = default;
            int bestCount = 0;

            for (int i = 0; i < vertexCount; i++)
            {
                var p = GetPosition(i);
                if (!IsFinite(p) || MathF.Abs(p.X) > 1e6f || MathF.Abs(p.Y) > 1e6f || MathF.Abs(p.Z) > 1e6f)
                    continue;
                if (outerShellRadius > 0.0)
                {
                    float dShell = Vector3.Distance(p, outerShellCenter);
                    if (float.IsFinite(dShell) && dShell >= shellMinR && dShell <= shellMaxR)
                        continue;
                    if (hasEllipsoidShell)
                    {
                        double ex = (p.X - outerShellCenter.X) * invShellRx;
                        double ey = (p.Y - outerShellCenter.Y) * invShellRy;
                        double ez = (p.Z - outerShellCenter.Z) * invShellRz;
                        double eDist = Math.Sqrt(ex * ex + ey * ey + ez * ez);
                        if (double.IsFinite(eDist) && eDist >= 0.75 && eDist <= 1.15)
                            continue;
                    }
                }

                var key = (
                    (int)Math.Floor(p.X / CellSize),
                    (int)Math.Floor(p.Y / CellSize),
                    (int)Math.Floor(p.Z / CellSize));
                cellCounts.TryGetValue(key, out int c);
                c++;
                cellCounts[key] = c;
                if (c > bestCount)
                {
                    bestCount = c;
                    bestCell = key;
                }
            }

            if (bestCount >= 4)
            {
                double cx = (bestCell.Item1 + 0.5) * CellSize;
                double cy = bestCell.Item2 * CellSize;
                double cz = (bestCell.Item3 + 0.5) * CellSize;
                coreFound = TryExtractCoreInBox(cx, cy, cz, halfXZ: 120.0, minRelY: -40.0, maxRelY: 160.0, updateAnchorY: true);
            }
        }

        if (!coreFound)
            return (null, null);

        double coreMidX = 0.5 * (p10X + p90X);
        double coreMidZ = 0.5 * (p10Z + p90Z);
        double playHalfW = Math.Min(0.30 * (p90X - p10X), 72.0);
        double playHalfD = Math.Min(0.30 * (p90Z - p10Z), 72.0);
        if (playHalfW < 1.0 || playHalfD < 1.0)
            return (null, null);

        double playMinX = coreMidX - playHalfW;
        double playMaxX = coreMidX + playHalfW;
        double playMinZ = coreMidZ - playHalfD;
        double playMaxZ = coreMidZ + playHalfD;

        const int GridN = 5;
        const int CellCount = GridN * GridN;
        double stepX = (playMaxX - playMinX) / GridN;
        double stepZ = (playMaxZ - playMinZ) / GridN;
        if (stepX <= 1e-6 || stepZ <= 1e-6)
            return (null, null);

        Span<double> rayX = stackalloc double[GridN];
        Span<double> rayZ = stackalloc double[GridN];
        for (int i = 0; i < GridN; i++)
        {
            rayX[i] = playMinX + (i + 0.5) * stepX;
            rayZ[i] = playMinZ + (i + 0.5) * stepZ;
        }
        double rayMinX = rayX[0];
        double rayMaxX = rayX[GridN - 1];
        double rayMinZ = rayZ[0];
        double rayMaxZ = rayZ[GridN - 1];

        // 2. Cast 5x5 vertical ray grid across inner 60% of the local playable core.
        var hitsPerRay = new List<LocalRayVerticalHit>?[CellCount];
        var faces = pmx.Faces;
        int matIdx = 0;
        int matFaceEnd = 0;
        bool matTwoSided = false;

        for (int f = 0; f < faces.Count; f++)
        {
            while (f >= matFaceEnd && matIdx < pmx.Materials.Count)
            {
                var mat = pmx.Materials[matIdx++];
                matFaceEnd += Math.Max(0, mat.FaceVertexCount / 3);
                matTwoSided = (mat.DrawMode & PmxDrawModeFlags.BothFaces) != 0;
            }
            bool twoSided = f < matFaceEnd && matTwoSided;

            var face = faces[f];
            if ((uint)face.A >= (uint)vertexCount || (uint)face.B >= (uint)vertexCount || (uint)face.C >= (uint)vertexCount)
                continue;
            Vector3 a = GetPosition(face.A);
            Vector3 b = GetPosition(face.B);
            Vector3 c = GetPosition(face.C);
            if (!IsFinite(a) || !IsFinite(b) || !IsFinite(c))
                continue;

            double triMinX = Math.Min(a.X, Math.Min(b.X, c.X));
            double triMaxX = Math.Max(a.X, Math.Max(b.X, c.X));
            if (triMaxX < rayMinX || triMinX > rayMaxX)
                continue;
            double triMinZ = Math.Min(a.Z, Math.Min(b.Z, c.Z));
            double triMaxZ = Math.Max(a.Z, Math.Max(b.Z, c.Z));
            if (triMaxZ < rayMinZ || triMinZ > rayMaxZ)
                continue;

            double dGx0 = Math.Ceiling((triMinX - rayMinX) / stepX - 1e-6);
            double dGx1 = Math.Floor((triMaxX - rayMinX) / stepX + 1e-6);
            double dGz0 = Math.Ceiling((triMinZ - rayMinZ) / stepZ - 1e-6);
            double dGz1 = Math.Floor((triMaxZ - rayMinZ) / stepZ + 1e-6);
            if (dGx0 > GridN - 1 || dGx1 < 0 || dGx0 > dGx1
                || dGz0 > GridN - 1 || dGz1 < 0 || dGz0 > dGz1)
            {
                continue;
            }

            double e1x = (double)b.X - a.X, e1y = (double)b.Y - a.Y, e1z = (double)b.Z - a.Z;
            double e2x = (double)c.X - a.X, e2y = (double)c.Y - a.Y, e2z = (double)c.Z - a.Z;
            double nx = e1y * e2z - e1z * e2y;
            double nyRaw = e1z * e2x - e1x * e2z;
            double nz = e1x * e2y - e1y * e2x;
            double lenSq = nx * nx + nyRaw * nyRaw + nz * nz;
            if (!double.IsFinite(lenSq) || lenSq <= 1e-12)
                continue;
            double ny = nyRaw / Math.Sqrt(lenSq);
            if (Math.Abs(ny) <= 0.25)
                continue;

            double det = -nyRaw;
            if (Math.Abs(det) <= 1e-12)
                continue;
            double invDet = 1.0 / det;

            int gx0 = (int)Math.Max(0.0, dGx0);
            int gx1 = (int)Math.Min(GridN - 1.0, dGx1);
            int gz0 = (int)Math.Max(0.0, dGz0);
            int gz1 = (int)Math.Min(GridN - 1.0, dGz1);

            for (int gz = gz0; gz <= gz1; gz++)
            {
                double dz = rayZ[gz] - a.Z;
                int rowBase = gz * GridN;
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    double dx = rayX[gx] - a.X;
                    double u = (dx * e2z - e2x * dz) * invDet;
                    if (u < -1e-5 || u > 1.0 + 1e-5) continue;
                    double v = (e1x * dz - dx * e1z) * invDet;
                    if (v < -1e-5 || u + v > 1.0 + 1e-5) continue;

                    double hitY = a.Y + u * e1y + v * e2y;
                    if (!double.IsFinite(hitY)) continue;

                    int cell = rowBase + gx;
                    var list = hitsPerRay[cell];
                    if (list is null)
                        hitsPerRay[cell] = list = new List<LocalRayVerticalHit>(8);
                    list.Add(new LocalRayVerticalHit(hitY, ny, twoSided));
                }
            }
        }

        // 3. Per-ray playable floor & lowest inner ceiling evaluation.
        var floorSamples = new List<double>(CellCount);
        var ceilingSamples = new List<double>(CellCount);
        int bothHitCells = 0;

        double nearBandLo = anchorY - 5.0;
        double nearBandHi = anchorY + 5.0;
        double upBandLo = anchorY - 25.0;
        double upBandHi = anchorY + 15.0;
        double anyBandLo = anchorY - 30.0;
        double anyBandHi = anchorY + 20.0;

        for (int cell = 0; cell < CellCount; cell++)
        {
            var hits = hitsPerRay[cell];
            if (hits is null || hits.Count == 0)
                continue;

            double bestNearFloor = double.NaN;
            double bestNearDist = double.PositiveInfinity;
            double bestUpFloor = double.NaN;
            double bestUpDist = double.PositiveInfinity;
            double lowestAnyFloor = double.PositiveInfinity;

            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                if (h.Y >= anyBandLo && h.Y <= anyBandHi && h.Y < lowestAnyFloor)
                    lowestAnyFloor = h.Y;

                bool isUpward = h.Ny > 0.25 || (h.TwoSided && Math.Abs(h.Ny) > 0.25);
                if (!isUpward || h.Y < upBandLo || h.Y > upBandHi)
                    continue;

                double dist = Math.Abs(h.Y - anchorY);
                if (h.Y >= nearBandLo && h.Y <= nearBandHi && dist < bestNearDist)
                {
                    bestNearDist = dist;
                    bestNearFloor = h.Y;
                }
                if (dist < bestUpDist)
                {
                    bestUpDist = dist;
                    bestUpFloor = h.Y;
                }
            }

            double rayFloorY = double.NaN;
            double chosenUp = double.IsFinite(bestNearFloor) ? bestNearFloor : bestUpFloor;
            if (double.IsFinite(chosenUp))
            {
                double slabTop = Math.Min(upBandHi, chosenUp + 3.0);
                double topOfFloor = chosenUp;
                for (int i = 0; i < hits.Count; i++)
                {
                    var h = hits[i];
                    if (h.Y >= chosenUp && h.Y <= slabTop && h.Y > topOfFloor)
                        topOfFloor = h.Y;
                }
                rayFloorY = topOfFloor;
            }
            else if (double.IsFinite(lowestAnyFloor))
            {
                rayFloorY = lowestAnyFloor;
            }

            if (!double.IsFinite(rayFloorY))
                continue;

            double minCeilY = rayFloorY + 12.0;
            double maxCeilY = rayFloorY + 250.0;
            double lowestInnerCeil = double.PositiveInfinity;
            for (int i = 0; i < hits.Count; i++)
            {
                var h = hits[i];
                if (h.Y < minCeilY || h.Y >= maxCeilY)
                    continue;
                if ((h.Ny < -0.25 || (h.TwoSided && Math.Abs(h.Ny) > 0.25)) && h.Y < lowestInnerCeil)
                    lowestInnerCeil = h.Y;
            }

            if (double.IsFinite(lowestInnerCeil))
            {
                floorSamples.Add(rayFloorY);
                ceilingSamples.Add(lowestInnerCeil);
                bothHitCells++;
            }
        }

        if (bothHitCells < 15) // >= 60% of 25 vertical rays
            return (null, null);

        double medianFloorY = ComputeMedianDouble(floorSamples);
        double medianCeilingY = ComputeMedianDouble(ceilingSamples);
        if (!double.IsFinite(medianFloorY) || !double.IsFinite(medianCeilingY)
            || medianCeilingY - medianFloorY < 12.0)
        {
            return (null, null);
        }

        // 4. Local 4-side perimeter wall enclosure check around (coreMidX, coreMidZ).
        double wallMinY = medianFloorY + 4.0;
        double wallMaxY = medianCeilingY - 2.0;
        double perpXLim = Math.Max(playHalfD * 2.5, 120.0);
        double perpZLim = Math.Max(playHalfW * 2.5, 120.0);

        int wallSidesMask = 0; // bit 0: -X, bit 1: +X, bit 2: -Z, bit 3: +Z
        Span<double> minWallDist = stackalloc double[4];
        minWallDist.Fill(double.PositiveInfinity);

        for (int f = 0; f < faces.Count; f++)
        {
            var face = faces[f];
            if ((uint)face.A >= (uint)vertexCount || (uint)face.B >= (uint)vertexCount || (uint)face.C >= (uint)vertexCount)
                continue;
            Vector3 a = GetPosition(face.A);
            Vector3 b = GetPosition(face.B);
            Vector3 c = GetPosition(face.C);
            if (!IsFinite(a) || !IsFinite(b) || !IsFinite(c))
                continue;

            double triMinY = Math.Min(a.Y, Math.Min(b.Y, c.Y));
            double triMaxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
            if (triMaxY < wallMinY || triMinY > wallMaxY)
                continue;

            double cy = ((double)a.Y + b.Y + c.Y) / 3.0;
            if (cy < medianFloorY + 1.0 || cy > medianCeilingY + 20.0)
                continue;

            double e1x = (double)b.X - a.X, e1y = (double)b.Y - a.Y, e1z = (double)b.Z - a.Z;
            double e2x = (double)c.X - a.X, e2y = (double)c.Y - a.Y, e2z = (double)c.Z - a.Z;
            double nx = e1y * e2z - e1z * e2y;
            double nyRaw = e1z * e2x - e1x * e2z;
            double nz = e1x * e2y - e1y * e2x;
            double lenSq = nx * nx + nyRaw * nyRaw + nz * nz;
            if (!double.IsFinite(lenSq) || lenSq <= 1e-12)
                continue;

            double invLen = 1.0 / Math.Sqrt(lenSq);
            double ny = nyRaw * invLen;
            if (Math.Abs(ny) >= 0.35)
                continue;

            double cx = ((double)a.X + b.X + c.X) / 3.0;
            double cz = ((double)a.Z + b.Z + c.Z) / 3.0;
            double dx = cx - coreMidX;
            double dz = cz - coreMidZ;
            double absNx = Math.Abs(nx * invLen);
            double absNz = Math.Abs(nz * invLen);
            double normDx = Math.Abs(dx) / Math.Max(playHalfW, 1.0);
            double normDz = Math.Abs(dz) / Math.Max(playHalfD, 1.0);

            if (absNx >= absNz || normDx >= normDz)
            {
                double absDx = Math.Abs(dx);
                if (Math.Abs(dz) <= perpXLim && absDx >= 2.0 && absDx <= 200.0)
                {
                    if (dx < 0.0 && cx <= playMinX)
                    {
                        wallSidesMask |= 1;
                        if (absDx < minWallDist[0]) minWallDist[0] = absDx;
                    }
                    else if (dx > 0.0 && cx >= playMaxX)
                    {
                        wallSidesMask |= 2;
                        if (absDx < minWallDist[1]) minWallDist[1] = absDx;
                    }
                }
            }

            if (absNz >= absNx || normDz >= normDx)
            {
                double absDz = Math.Abs(dz);
                if (Math.Abs(dx) <= perpZLim && absDz >= 2.0 && absDz <= 200.0)
                {
                    if (dz < 0.0 && cz <= playMinZ)
                    {
                        wallSidesMask |= 4;
                        if (absDz < minWallDist[2]) minWallDist[2] = absDz;
                    }
                    else if (dz > 0.0 && cz >= playMaxZ)
                    {
                        wallSidesMask |= 8;
                        if (absDz < minWallDist[3]) minWallDist[3] = absDz;
                    }
                }
            }
        }

        int wallSides = BitOperations.PopCount((uint)wallSidesMask);
        if (wallSides < 3)
            return (null, null);

        // When disambiguating inside an outer spherical/hemispherical skydome shell,
        // verify the ceiling and at least 3 enclosing walls lie strictly inside the shell.
        if (outerShellRadius > 0.0)
        {
            if (medianCeilingY >= bounds.Max.Y - 0.15 * bounds.Height)
                return (null, null);
            int innerSides = 0;
            double innerWallLimit = 0.70 * outerShellRadius;
            for (int s = 0; s < 4; s++)
            {
                if (minWallDist[s] < innerWallLimit)
                    innerSides++;
            }
            if (innerSides < 3)
                return (null, null);
        }

        return (true, new PmaClassifySignal(
            "geometry",
            "indoor-enclosure",
            "environment-indoor",
            0,
            FormattableString.Invariant($"local interior ceiling ({bothHitCells}/{CellCount} cells, floor {medianFloorY:F1}, ceiling {medianCeilingY:F1}) with surrounding walls ({wallSides}/4 sides)")));
    }

    // ----------------------------------------------------------------------
    // Signal 3 Helpers: Outside Parent Graph & Animation Activity
    // ----------------------------------------------------------------------

    private readonly record struct OutsideParentContext(bool IsChild, bool IsHost, bool HostsOnRecognizedBodyBone);

    private static OutsideParentContext AnalyzeOutsideParentContext(PmmDocument doc, PmmModel target, PmxModel pmx)
    {
        var validModelIndices = new HashSet<int>(doc.Models.Count);
        foreach (var m in doc.Models)
            validModelIndices.Add(m.Index);

        bool isChild = false;
        bool isHost = false;
        bool hostsOnBodyBone = false;

        Dictionary<string, PmxBone>? pmxBonesByName = null;

        void InspectParent(PmmModel childModel, PmmOutsideParent parent)
        {
            // Skip detached (-1), ground (-2), negative sentinels, self-mounts, and nonexistent model indices.
            if (parent.ModelIndex < 0 || parent.ModelIndex == childModel.Index || !validModelIndices.Contains(parent.ModelIndex))
                return;

            if (childModel.Index == target.Index)
                isChild = true;

            if (parent.ModelIndex == target.Index)
            {
                isHost = true;
                if (!hostsOnBodyBone && parent.BoneIndex >= 0 && parent.BoneIndex < target.BoneNames.Count)
                {
                    pmxBonesByName ??= BuildPmxBoneLookup(pmx);
                    if (IsRecognizedHostBodyBone(target.BoneNames[parent.BoneIndex], pmxBonesByName))
                        hostsOnBodyBone = true;
                }
            }
        }

        foreach (var other in doc.Models)
        {
            foreach (var state in other.OutsideParentStates)
                InspectParent(other, state.Parent);
            foreach (var op in other.InitialModelKeyframe.OutsideParents)
                InspectParent(other, op);
            foreach (var kf in other.ModelKeyframes)
            {
                foreach (var op in kf.OutsideParents)
                    InspectParent(other, op);
            }
        }

        return new OutsideParentContext(isChild, isHost, hostsOnBodyBone);
    }

    private static Dictionary<string, PmxBone> BuildPmxBoneLookup(PmxModel pmx)
    {
        var map = new Dictionary<string, PmxBone>(pmx.Bones.Count, StringComparer.Ordinal);
        foreach (var bone in pmx.Bones)
            map.TryAdd(bone.Name, bone);
        return map;
    }

    private static bool IsRecognizedHostBodyBone(PmmString pmmBoneName, Dictionary<string, PmxBone> pmxBonesByName)
    {
        var candidates = PmmAssetPathResolver.DecodeCandidates(pmmBoneName);
        foreach (string raw in candidates)
        {
            if (MatchesHostBodyBoneName(raw))
                return true;
            if (pmxBonesByName.TryGetValue(raw, out var pmxBone) && MatchesHostBodyBoneName(pmxBone.EnglishName))
                return true;
        }
        return false;
    }

    private static bool MatchesHostBodyBoneName(string? rawName)
    {
        string normalized = NormalizeBoneName(rawName);
        if (normalized.Length == 0)
            return false;

        if (BoneGroupLookup.TryGetValue(normalized, out var group) && group is HumanoidGroup.Center
            or HumanoidGroup.UpperBody or HumanoidGroup.LowerBody or HumanoidGroup.Neck or HumanoidGroup.Head
            or HumanoidGroup.LeftArm or HumanoidGroup.RightArm or HumanoidGroup.LeftElbow or HumanoidGroup.RightElbow
            or HumanoidGroup.LeftWrist or HumanoidGroup.RightWrist)
        {
            return true;
        }

        foreach (string cjk in HostBodyCjkSubstrings)
        {
            if (normalized.Contains(cjk, StringComparison.Ordinal))
                return true;
        }

        foreach (string token in normalized.Split(TokenDelimiters, StringSplitOptions.RemoveEmptyEntries))
        {
            if (HostBodyAsciiTokens.Contains(token))
                return true;
        }

        return false;
    }

    private static Quaternion NormalizeOrIdentity(Quaternion q)
    {
        if (!IsFinite(q))
            return Quaternion.Identity;
        float lenSq = q.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    private static bool BonePoseDiffers(PmmBoneKeyframe first, PmmBoneKeyframe other)
    {
        Vector3 p0 = IsFinite(first.Translation) ? first.Translation : Vector3.Zero;
        Vector3 pk = IsFinite(other.Translation) ? other.Translation : Vector3.Zero;
        float distSq = Vector3.DistanceSquared(p0, pk);
        if (!float.IsFinite(distSq) || distSq > 1e-8f)
            return true;

        Quaternion q0 = NormalizeOrIdentity(first.Rotation);
        Quaternion qk = NormalizeOrIdentity(other.Rotation);
        float dot = MathF.Abs(Quaternion.Dot(q0, qk));
        return !float.IsFinite(dot) || 1f - dot > 1e-6f;
    }

    private static (int AnimatedTracks, int EffectiveAnimatedKeyframes) AnalyzeAnimatedBoneTracks(PmmModel model)
    {
        if (model.BoneKeyframes.Count == 0)
            return (0, 0);

        var extraById = new Dictionary<int, PmmBoneKeyframe>(model.BoneKeyframes.Count);
        foreach (var key in model.BoneKeyframes)
        {
            if (key.ObjectIndex > 0)
                extraById.TryAdd(key.ObjectIndex, key);
        }

        int animatedTracks = 0;
        int effectiveKeyframes = 0;
        var visited = new HashSet<int>();
        for (int track = 0; track < model.InitialBoneKeyframes.Count; track++)
        {
            var firstKey = model.InitialBoneKeyframes[track];
            int nextId = firstKey.NextIndex;
            if (nextId == 0)
                continue;

            int extraCount = 0;
            bool trackDiffers = false;
            int steps = 0;
            while (nextId != 0 && steps <= model.BoneKeyframes.Count)
            {
                if (!extraById.TryGetValue(nextId, out var nextKey))
                    break;
                if (!visited.Add(nextId))
                    break;
                extraCount++;
                if (!trackDiffers && BonePoseDiffers(firstKey, nextKey))
                    trackDiffers = true;
                nextId = nextKey.NextIndex;
                steps++;
            }

            if (trackDiffers)
            {
                animatedTracks++;
                effectiveKeyframes += extraCount;
            }
        }

        if (visited.Count > 0)
            return (animatedTracks, effectiveKeyframes);

        var fallbackTracks = new Dictionary<int, (int Count, bool Differs)>();
        foreach (var key in model.BoneKeyframes)
        {
            int rootIdx = key.PreviousIndex >= 0 && !extraById.ContainsKey(key.PreviousIndex)
                ? key.PreviousIndex
                : -1;
            PmmBoneKeyframe? basis = (uint)rootIdx < (uint)model.InitialBoneKeyframes.Count
                ? model.InitialBoneKeyframes[rootIdx]
                : null;
            bool differs = basis is not null
                ? BonePoseDiffers(basis, key)
                : ((IsFinite(key.Translation) ? Vector3.DistanceSquared(Vector3.Zero, key.Translation) : float.PositiveInfinity) > 1e-8f
                    || 1f - MathF.Abs(Quaternion.Dot(Quaternion.Identity, NormalizeOrIdentity(key.Rotation))) > 1e-6f);

            fallbackTracks.TryGetValue(rootIdx, out var acc);
            fallbackTracks[rootIdx] = (acc.Count + 1, acc.Differs || differs);
        }

        foreach (var (_, acc) in fallbackTracks)
        {
            if (acc.Differs)
            {
                animatedTracks++;
                effectiveKeyframes += acc.Count;
            }
        }

        return (animatedTracks, effectiveKeyframes);
    }

    // ----------------------------------------------------------------------
    // Signal 4 Helpers: Leak-Free Generic Path Token Heuristics
    // ----------------------------------------------------------------------

    private static (bool Env, bool Prop, bool Character) AnalyzePathTokens(PmmModel model, string? resolvedSourcePath)
    {
        bool matchedEnv = false;
        bool matchedProp = false;
        bool matchedChar = false;

        void ScanPath(string? rawPath, int maxSegments)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return;

            string[] rawSegments = rawPath.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (rawSegments.Length == 0)
                return;

            int start = Math.Max(0, rawSegments.Length - maxSegments);
            for (int s = start; s < rawSegments.Length; s++)
            {
                string segment = rawSegments[s];
                if (segment.Length == 2 && segment[1] == ':')
                    continue;
                if (s == rawSegments.Length - 1)
                {
                    int dot = segment.LastIndexOf('.');
                    if (dot > 0)
                        segment = segment[..dot];
                }

                string normalizedSegment = segment.Normalize(NormalizationForm.FormKC);
                foreach (string rawToken in normalizedSegment.Split(TokenDelimiters, StringSplitOptions.RemoveEmptyEntries))
                {
                    string token = rawToken.ToLowerInvariant();
                    if (!matchedEnv && MatchesCategory(token, EnvAsciiKeywords, EnvCjkKeywords))
                        matchedEnv = true;
                    if (!matchedProp && MatchesCategory(token, PropAsciiKeywords, PropCjkKeywords))
                        matchedProp = true;
                    if (!matchedChar && MatchesCategory(token, CharAsciiKeywords, CharCjkKeywords))
                        matchedChar = true;
                    if (matchedEnv && matchedProp && matchedChar)
                        return;
                }
            }
        }

        foreach (string candidate in PmmAssetPathResolver.DecodeCandidates(model.Path))
        {
            ScanPath(candidate, maxSegments: 4);
            if (matchedEnv && matchedProp && matchedChar)
                break;
        }

        if (!(matchedEnv && matchedProp && matchedChar))
            ScanPath(resolvedSourcePath, maxSegments: 3);

        return (matchedEnv, matchedProp, matchedChar);
    }

    private static bool MatchesCategory(string token, HashSet<string> asciiKeywords, string[] cjkKeywords)
    {
        if (asciiKeywords.Contains(token))
            return true;
        foreach (string kw in cjkKeywords)
        {
            if (token.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // ----------------------------------------------------------------------
    // Role Tie-Break Helper
    // ----------------------------------------------------------------------

    private static (ModelRole TopRole, double TopScore, double SecondScore) SelectTopTwoRoles(
        double charScore, double envScore, double propScore)
    {
        // Deterministic priority order: Character > Environment > Prop.
        (ModelRole Role, double Score) first = (ModelRole.Character, charScore);
        (ModelRole Role, double Score) second = (ModelRole.Environment, envScore);
        if (second.Score > first.Score)
            (first, second) = (second, first);

        (ModelRole Role, double Score) third = (ModelRole.Prop, propScore);
        if (third.Score > first.Score)
        {
            second = first;
            first = third;
        }
        else if (third.Score > second.Score)
        {
            second = third;
        }

        return (first.Role, first.Score, second.Score);
    }
}
