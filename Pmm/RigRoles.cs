using System.Globalization;
using System.Numerics;
using System.Text;
using Yukiori.Formats;
using static Template;

record RigRoleOverrides(
    string? Center = null, string? Groove = null, string? Pelvis = null, string? LowerBody = null,
    string? Spine = null, string? UpperBody2 = null, string? Neck = null, string? Head = null,
    string? Eyes = null, string? LeftEye = null, string? RightEye = null,
    string? LeftShoulder = null, string? LeftUpperArm = null, string? LeftElbow = null, string? LeftWrist = null,
    string? RightShoulder = null, string? RightUpperArm = null, string? RightElbow = null, string? RightWrist = null,
    string? LeftHip = null, string? LeftKnee = null, string? LeftAnkle = null, string? LeftToe = null,
    string? RightHip = null, string? RightKnee = null, string? RightAnkle = null, string? RightToe = null);

internal sealed record ResolvedBoneRole(string Role, string? TrackId, int PmxIndex, int PmmSlot, string Source);

internal sealed record ResolvedRig(
    int Actor,
    double Scale,
    double? LegLength,
    double? TorsoLength,
    IReadOnlyDictionary<string, ResolvedBoneRole> Roles)
{
    public bool TryGet(string role, out ResolvedBoneRole entry) =>
        Roles.TryGetValue(role, out entry!) && entry.Source != "unknown" && entry.TrackId != null && entry.PmxIndex >= 0 && entry.PmmSlot >= 0;
}

internal static class RigRoles
{
    internal static readonly string[] CanonicalRoles =
    [
        "center", "groove", "pelvis", "lowerBody",
        "spine", "upperBody2", "neck", "head",
        "eyes", "leftEye", "rightEye",
        "leftShoulder", "leftUpperArm", "leftElbow", "leftWrist",
        "rightShoulder", "rightUpperArm", "rightElbow", "rightWrist",
        "leftHip", "leftKnee", "leftAnkle", "leftToe",
        "rightHip", "rightKnee", "rightAnkle", "rightToe"
    ];

    static readonly (string Role, string[] Primary, string[] Secondary)[] RoleAliasSpecs =
    [
        ("center",
            ["センター", "center"],
            ["重心", "中心", "root center", "root_center", "rootcenter"]),
        ("groove",
            ["グルーブ", "groove"],
            ["グルーヴ"]),
        ("pelvis",
            ["pelvis", "骨盤", "bip01 pelvis", "bip001 pelvis"],
            []),
        ("lowerBody",
            ["下半身", "lower body", "lower_body", "lowerbody", "hips", "bip01 hips", "bip001 hips", "mixamorig:hips", "j_bip_c_hips"],
            ["hip", "腰"]),
        ("spine",
            ["上半身", "upper body", "upper_body", "upperbody", "spine", "spine0", "spine 0", "spine_0", "spine1", "spine 1", "spine_1", "bip01 spine", "bip001 spine", "mixamorig:spine", "j_bip_c_spine"],
            ["torso", "trunk", "胴"]),
        ("upperBody2",
            ["上半身2", "upper body2", "upper body 2", "upper_body2", "upper_body_2", "upperbody2", "chest", "spine2", "spine 2", "spine_2", "bip01 spine1", "bip001 spine1", "bip01 spine2", "bip001 spine2", "mixamorig:spine1", "mixamorig:spine2", "j_bip_c_chest"],
            ["upperchest", "upper chest", "upper_chest", "上半身3", "upper body3", "upper body 3", "upper_body3", "胸", "j_bip_c_upperchest"]),
        ("neck",
            ["首", "neck", "bip01 neck", "bip001 neck", "mixamorig:neck", "j_bip_c_neck", "脖子"],
            []),
        ("head",
            ["頭", "head", "bip01 head", "bip001 head", "mixamorig:head", "j_bip_c_head", "头", "頭部"],
            []),
        ("eyes",
            ["両目", "eyes", "both eyes", "both_eyes", "botheyes", "双眼"],
            ["eye_center", "eye center", "eyecenter"]),
        ("leftEye",
            ["左目", "eye_l", "eye l", "l_eye", "l eye", "left eye", "left_eye", "lefteye", "j_adj_l_faceeye", "左眼"],
            ["eyel", "leye"]),
        ("rightEye",
            ["右目", "eye_r", "eye r", "r_eye", "r eye", "right eye", "right_eye", "righteye", "j_adj_r_faceeye", "右眼"],
            ["eyer", "reye"]),
        ("leftShoulder",
            ["左肩", "shoulder_l", "shoulder l", "l_shoulder", "l shoulder", "left shoulder", "left_shoulder", "leftshoulder", "clavicle_l", "clavicle l", "l_clavicle", "l clavicle", "left clavicle", "left_clavicle", "leftclavicle", "bip01 l clavicle", "bip001 l clavicle", "mixamorig:leftshoulder", "j_bip_l_shoulder"],
            ["shoulderl", "lshoulder"]),
        ("leftUpperArm",
            ["左腕", "arm_l", "arm l", "l_arm", "l arm", "upper arm_l", "upper_arm_l", "upperarm_l", "upper arm l", "upperarm l", "l_upperarm", "l_upper_arm", "l upperarm", "l upper arm", "left arm", "left_arm", "leftarm", "left upper arm", "left_upper_arm", "leftupperarm", "bip01 l upperarm", "bip001 l upperarm", "mixamorig:leftarm", "j_bip_l_upperarm", "左上腕", "左臂"],
            ["arml", "larm"]),
        ("leftElbow",
            ["左ひじ", "左肘", "elbow_l", "elbow l", "l_elbow", "l elbow", "lower arm_l", "lower_arm_l", "lowerarm_l", "lower arm l", "lowerarm l", "l_lowerarm", "l_lower_arm", "l lowerarm", "l lower arm", "forearm_l", "forearm l", "l_forearm", "l forearm", "left elbow", "left_elbow", "leftelbow", "left lower arm", "left_lower_arm", "leftlowerarm", "left forearm", "left_forearm", "leftforearm", "bip01 l forearm", "bip001 l forearm", "mixamorig:leftforearm", "j_bip_l_lowerarm", "左前腕"],
            ["elbowl", "lelbow"]),
        ("leftWrist",
            ["左手首", "wrist_l", "wrist l", "l_wrist", "l wrist", "hand_l", "hand l", "l_hand", "l hand", "left wrist", "left_wrist", "leftwrist", "left hand", "left_hand", "lefthand", "bip01 l hand", "bip001 l hand", "mixamorig:lefthand", "j_bip_l_hand", "左手", "左手腕"],
            ["wristl", "lwrist", "handl", "lhand"]),
        ("rightShoulder",
            ["右肩", "shoulder_r", "shoulder r", "r_shoulder", "r shoulder", "right shoulder", "right_shoulder", "rightshoulder", "clavicle_r", "clavicle r", "r_clavicle", "r clavicle", "right clavicle", "right_clavicle", "rightclavicle", "bip01 r clavicle", "bip001 r clavicle", "mixamorig:rightshoulder", "j_bip_r_shoulder"],
            ["shoulderr", "rshoulder"]),
        ("rightUpperArm",
            ["右腕", "arm_r", "arm r", "r_arm", "r arm", "upper arm_r", "upper_arm_r", "upperarm_r", "upper arm r", "upperarm r", "r_upperarm", "r_upper_arm", "r upperarm", "r upper arm", "right arm", "right_arm", "rightarm", "right upper arm", "right_upper_arm", "rightupperarm", "bip01 r upperarm", "bip001 r upperarm", "mixamorig:rightarm", "j_bip_r_upperarm", "右上腕", "右臂"],
            ["armr", "rarm"]),
        ("rightElbow",
            ["右ひじ", "右肘", "elbow_r", "elbow r", "r_elbow", "r elbow", "lower arm_r", "lower_arm_r", "lowerarm_r", "lower arm r", "lowerarm r", "r_lowerarm", "r_lower_arm", "r lowerarm", "r lower arm", "forearm_r", "forearm r", "r_forearm", "r forearm", "right elbow", "right_elbow", "rightelbow", "right lower arm", "right_lower_arm", "rightlowerarm", "right forearm", "right_forearm", "rightforearm", "bip01 r forearm", "bip001 r forearm", "mixamorig:rightforearm", "j_bip_r_lowerarm", "右前腕"],
            ["elbowr", "relbow"]),
        ("rightWrist",
            ["右手首", "wrist_r", "wrist r", "r_wrist", "r wrist", "hand_r", "hand r", "r_hand", "r hand", "right wrist", "right_wrist", "rightwrist", "right hand", "right_hand", "righthand", "bip01 r hand", "bip001 r hand", "mixamorig:righthand", "j_bip_r_hand", "右手", "右手腕"],
            ["wristr", "rwrist", "handr", "rhand"]),
        ("leftHip",
            ["左足", "leg_l", "leg l", "l_leg", "l leg", "thigh_l", "thigh l", "l_thigh", "l thigh", "hip_l", "hip l", "l_hip", "l hip", "hipl", "upper leg_l", "upper_leg_l", "upperleg_l", "upper leg l", "upperleg l", "l_upperleg", "l_upper_leg", "l upperleg", "l upper leg", "upleg_l", "upleg l", "l_upleg", "left leg", "left_leg", "leftleg", "left thigh", "left_thigh", "leftthigh", "left hip", "left_hip", "lefthip", "left upper leg", "left_upper_leg", "leftupperleg", "leftupleg", "bip01 l thigh", "bip001 l thigh", "mixamorig:leftupleg", "j_bip_l_upperleg", "左大腿", "左太もも"],
            ["左足d", "legl", "lleg", "thighl"]),
        ("leftKnee",
            ["左ひざ", "左膝", "knee_l", "knee l", "l_knee", "l knee", "kneel", "shin_l", "shin l", "l_shin", "l shin", "calf_l", "calf l", "l_calf", "l calf", "lower leg_l", "lower_leg_l", "lowerleg_l", "lower leg l", "lowerleg l", "l_lowerleg", "l_lower_leg", "l lowerleg", "l lower leg", "left knee", "left_knee", "leftknee", "left shin", "left_shin", "leftshin", "left calf", "left_calf", "leftcalf", "left lower leg", "left_lower_leg", "leftlowerleg", "bip01 l calf", "bip001 l calf", "mixamorig:leftleg", "j_bip_l_lowerleg", "左すね", "左小腿"],
            ["左ひざd", "左膝d", "lknee"]),
        ("leftAnkle",
            ["左足首", "ankle_l", "ankle l", "l_ankle", "l ankle", "foot_l", "foot l", "l_foot", "l foot", "footl", "left ankle", "left_ankle", "leftankle", "left foot", "left_foot", "leftfoot", "bip01 l foot", "bip001 l foot", "mixamorig:leftfoot", "j_bip_l_foot", "左脚踝", "左足踝"],
            ["左足首d", "anklel", "lankle", "lfoot"]),
        ("leftToe",
            ["左つま先", "toe_l", "toe l", "l_toe", "l toe", "toes_l", "toes l", "l_toes", "l toes", "toel", "left toe", "left_toe", "lefttoe", "left toes", "left_toes", "lefttoes", "lefttoebase", "left toe base", "left_toe_base", "toebase_l", "bip01 l toe0", "bip001 l toe0", "mixamorig:lefttoebase", "j_bip_l_toebase", "左足先", "左脚尖"],
            ["ltoe"]),
        ("rightHip",
            ["右足", "leg_r", "leg r", "r_leg", "r leg", "thigh_r", "thigh r", "r_thigh", "r thigh", "hip_r", "hip r", "r_hip", "r hip", "hipr", "upper leg_r", "upper_leg_r", "upperleg_r", "upper leg r", "upperleg r", "r_upperleg", "r_upper_leg", "r upperleg", "r upper leg", "upleg_r", "upleg r", "r_upleg", "right leg", "right_leg", "rightleg", "right thigh", "right_thigh", "rightthigh", "right hip", "right_hip", "righthip", "right upper leg", "right_upper_leg", "rightupperleg", "rightupleg", "bip01 r thigh", "bip001 r thigh", "mixamorig:rightupleg", "j_bip_r_upperleg", "右大腿", "右太もも"],
            ["右足d", "legr", "rleg", "thighr"]),
        ("rightKnee",
            ["右ひざ", "右膝", "knee_r", "knee r", "r_knee", "r knee", "kneer", "shin_r", "shin r", "r_shin", "r shin", "calf_r", "calf r", "r_calf", "r calf", "lower leg_r", "lower_leg_r", "lowerleg_r", "lower leg r", "lowerleg r", "r_lowerleg", "r_lower_leg", "r lowerleg", "r lower leg", "right knee", "right_knee", "rightknee", "right shin", "right_shin", "rightshin", "right calf", "right_calf", "rightcalf", "right lower leg", "right_lower_leg", "rightlowerleg", "bip01 r calf", "bip001 r calf", "mixamorig:rightleg", "j_bip_r_lowerleg", "右すね", "右小腿"],
            ["右ひざd", "右膝d", "rknee"]),
        ("rightAnkle",
            ["右足首", "ankle_r", "ankle r", "r_ankle", "r ankle", "foot_r", "foot r", "r_foot", "r foot", "footr", "right ankle", "right_ankle", "rightankle", "right foot", "right_foot", "rightfoot", "bip01 r foot", "bip001 r foot", "mixamorig:rightfoot", "j_bip_r_foot", "右脚踝", "右足踝"],
            ["右足首d", "ankler", "rankle", "rfoot"]),
        ("rightToe",
            ["右つま先", "toe_r", "toe r", "r_toe", "r toe", "toes_r", "toes r", "r_toes", "r toes", "toer", "right toe", "right_toe", "righttoe", "right toes", "right_toes", "righttoes", "righttoebase", "right toe base", "right_toe_base", "toebase_r", "bip01 r toe0", "bip001 r toe0", "mixamorig:righttoebase", "j_bip_r_toebase", "右足先", "右脚尖"],
            ["rtoe"])
    ];

    static readonly Dictionary<string, (string Role, int Tier)> AliasLookup = BuildAliasLookup();

    static readonly (string Proximal, string Mid, string Distal)[] LimbChains =
    [
        ("leftHip", "leftKnee", "leftAnkle"),
        ("rightHip", "rightKnee", "rightAnkle"),
        ("leftUpperArm", "leftElbow", "leftWrist"),
        ("rightUpperArm", "rightElbow", "rightWrist")
    ];

    static readonly string[] HelperSubstrings =
    [
        "キャンセル", "捩", "補助", "ダミー", "dummy", "twist", "cancel", "helper"
    ];

    static readonly string[] ShoulderHelperPrefixes =
    [
        "肩c", "肩p",
        "shoulderc", "shoulderp",
        "shoulder c", "shoulder p",
        "shoulder_c", "shoulder_p",
        "shoulder-c", "shoulder-p"
    ];

    static Dictionary<string, (string Role, int Tier)> BuildAliasLookup()
    {
        var map = new Dictionary<string, (string Role, int Tier)>(StringComparer.Ordinal);
        foreach (var (role, primary, secondary) in RoleAliasSpecs)
        {
            foreach (string raw in primary)
            {
                string key = NormalizeName(raw);
                if (key.Length > 0)
                    map.TryAdd(key, (role, 0));
            }
            foreach (string raw in secondary)
            {
                string key = NormalizeName(raw);
                if (key.Length > 0)
                    map.TryAdd(key, (role, 1));
            }
        }
        return map;
    }

    static IEnumerable<(string Role, string? TrackId)> EnumerateOverrides(RigRoleOverrides o)
    {
        yield return ("center", o.Center);
        yield return ("groove", o.Groove);
        yield return ("pelvis", o.Pelvis);
        yield return ("lowerBody", o.LowerBody);
        yield return ("spine", o.Spine);
        yield return ("upperBody2", o.UpperBody2);
        yield return ("neck", o.Neck);
        yield return ("head", o.Head);
        yield return ("eyes", o.Eyes);
        yield return ("leftEye", o.LeftEye);
        yield return ("rightEye", o.RightEye);
        yield return ("leftShoulder", o.LeftShoulder);
        yield return ("leftUpperArm", o.LeftUpperArm);
        yield return ("leftElbow", o.LeftElbow);
        yield return ("leftWrist", o.LeftWrist);
        yield return ("rightShoulder", o.RightShoulder);
        yield return ("rightUpperArm", o.RightUpperArm);
        yield return ("rightElbow", o.RightElbow);
        yield return ("rightWrist", o.RightWrist);
        yield return ("leftHip", o.LeftHip);
        yield return ("leftKnee", o.LeftKnee);
        yield return ("leftAnkle", o.LeftAnkle);
        yield return ("leftToe", o.LeftToe);
        yield return ("rightHip", o.RightHip);
        yield return ("rightKnee", o.RightKnee);
        yield return ("rightAnkle", o.RightAnkle);
        yield return ("rightToe", o.RightToe);
    }

    static bool TryParseBoneTrackId(string trackId, out int actor, out int slot)
    {
        actor = -1;
        slot = -1;
        if (string.IsNullOrEmpty(trackId) || trackId[0] != 'm')
            return false;
        int slash = trackId.IndexOf("/b", StringComparison.Ordinal);
        if (slash <= 1 || slash + 2 >= trackId.Length)
            return false;
        string actorPart = trackId[1..slash];
        string slotPart = trackId[(slash + 2)..];
        if (!int.TryParse(actorPart, NumberStyles.None, CultureInfo.InvariantCulture, out int a) ||
            a < 0 ||
            actorPart != a.ToString(CultureInfo.InvariantCulture))
            return false;
        if (!int.TryParse(slotPart, NumberStyles.None, CultureInfo.InvariantCulture, out int s) ||
            s < 0 ||
            slotPart != s.ToString(CultureInfo.InvariantCulture))
            return false;
        actor = a;
        slot = s;
        return true;
    }

    internal static void ValidateOverridesSyntax(RigRoleOverrides? overrides)
    {
        if (overrides == null) return;
        foreach (var (_, trackId) in EnumerateOverrides(overrides))
        {
            if (trackId == null) continue;
            Require(!string.IsNullOrWhiteSpace(trackId) && TryParseBoneTrackId(trackId, out _, out _),
                "invalid rig override bone");
        }
    }

    internal static void ValidateOverrides(RigRoleOverrides? overrides, int actor, Template? scene = null)
    {
        if (overrides == null) return;
        Require(actor >= 0, "invalid actor");
        foreach (var (_, trackId) in EnumerateOverrides(overrides))
        {
            if (trackId == null) continue;
            Require(
                !string.IsNullOrWhiteSpace(trackId) &&
                TryParseBoneTrackId(trackId, out int parsedActor, out _) &&
                parsedActor == actor,
                "invalid rig override bone");
            if (scene != null)
            {
                Require(
                    scene.Tracks.TryGetValue(trackId, out var keys) &&
                    keys.Length > 0 &&
                    keys[0] is PmmBoneKeyframe &&
                    scene.TryBound(trackId, out _),
                    "invalid rig override bone");
            }
        }
    }

    static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    static string NormalizeRawPreservingCase(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string trimmed = value.Trim();
        if (!trimmed.IsNormalized(NormalizationForm.FormC))
            trimmed = trimmed.Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder(trimmed.Length);
        bool prevSpace = false;
        foreach (char raw in trimmed)
        {
            char c = raw switch
            {
                '\u3000' => ' ',
                >= '\uFF01' and <= '\uFF5E' => (char)(raw - 0xFEE0),
                _ => raw
            };
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    static string NormalizeName(string? value) =>
        NormalizeRawPreservingCase(value).ToLowerInvariant();

    internal static string? LandmarkRole(string? name)
    {
        if (!AliasLookup.TryGetValue(NormalizeName(name), out var match)) return null;
        // “eye center” alone does not establish that a bone controls both eyes.
        return match is ("eyes", 1) ? null : match.Role;
    }

    static bool ContainsBoundedAsciiToken(string text, string token)
    {
        int start = 0;
        while (start < text.Length)
        {
            int idx = text.IndexOf(token, start, StringComparison.Ordinal);
            if (idx < 0) return false;
            bool leftBounded = idx == 0 || !IsAsciiLetter(text[idx - 1]);
            int after = idx + token.Length;
            bool rightBounded = after >= text.Length || !IsAsciiLetter(text[after]);
            if (leftBounded && rightBounded) return true;
            start = idx + 1;
        }
        return false;
    }

    static bool MatchesHelperName(string? raw)
    {
        string norm = NormalizeName(raw);
        if (norm.Length == 0) return false;

        foreach (string sub in HelperSubstrings)
        {
            if (norm.Contains(sub, StringComparison.Ordinal))
                return true;
        }

        foreach (string prefix in ShoulderHelperPrefixes)
        {
            int start = 0;
            while (start < norm.Length)
            {
                int idx = norm.IndexOf(prefix, start, StringComparison.Ordinal);
                if (idx < 0) break;
                int after = idx + prefix.Length;
                if (after >= norm.Length || !IsAsciiLetter(norm[after]))
                    return true;
                start = idx + 1;
            }
        }

        if (ContainsBoundedAsciiToken(norm, "ex"))
            return true;

        return false;
    }

    static bool MatchesIkName(string? raw)
    {
        string rawNorm = NormalizeRawPreservingCase(raw);
        if (rawNorm.Length == 0) return false;
        string lower = rawNorm.ToLowerInvariant();
        if (ContainsBoundedAsciiToken(lower, "ik"))
            return true;

        // Also match camelCase suffixes such as "FootIK", "LegIK_L", "WristIK".
        int start = 0;
        while (start < rawNorm.Length)
        {
            int idx = rawNorm.IndexOf("IK", start, StringComparison.Ordinal);
            if (idx < 0) break;
            int after = idx + 2;
            bool rightOk = after >= rawNorm.Length || !IsAsciiLetter(rawNorm[after]);
            bool leftCamel = idx > 0 && rawNorm[idx - 1] >= 'a' && rawNorm[idx - 1] <= 'z';
            if (leftCamel && rightOk)
                return true;
            start = idx + 1;
        }
        return false;
    }

    internal static bool IsHelperBone(PmxBone bone, string name)
    {
        if (bone != null)
        {
            bool passiveAppend =
                (bone.Flags & (PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate)) != 0 &&
                bone.AppendBoneIndex >= 0 &&
                (bone.Flags & PmxBoneFlags.AllowControl) == 0;
            if (passiveAppend)
                return true;
        }

        if (MatchesHelperName(name))
            return true;
        if (bone != null && (MatchesHelperName(bone.Name) || MatchesHelperName(bone.EnglishName)))
            return true;

        return false;
    }

    static bool IsIkTargetBone(PmxBone bone, string name) =>
        (bone.Flags & PmxBoneFlags.Ik) != 0 ||
        MatchesIkName(name) ||
        MatchesIkName(bone.Name) ||
        MatchesIkName(bone.EnglishName);

    sealed record BoneCandidate(
        string TrackId,
        int PmxIndex,
        int PmmSlot,
        PmxBone Bone,
        string PmmName,
        bool IsHelper,
        bool IsIk);

    internal static ResolvedRig Resolve(Template scene, int actor, RigRoleOverrides? overrides = null, bool autoBind = true)
    {
        Require(scene != null, "invalid scene");
        var pmmModel = scene!.Doc.Models.SingleOrDefault(m => m.Index == actor)
            ?? throw new InvalidDataException("unknown actor");
        Require(scene.Models.TryGetValue(actor, out var modelEntry), "unknown actor");
        var pmx = modelEntry.Model;
        ValidateOverrides(overrides, actor, scene);

        var candidates = new List<BoneCandidate>(pmmModel.BoneNames.Count);
        var byPmx = new Dictionary<int, BoneCandidate>(pmmModel.BoneNames.Count);
        for (int slot = 0; slot < pmmModel.BoneNames.Count; slot++)
        {
            string trackId = $"m{actor}/b{slot}";
            if (!scene.TryBound(trackId, out var binding) || binding == null)
                continue;
            int pmxIndex = binding.PmxIndex;
            if ((uint)pmxIndex >= (uint)pmx.Bones.Count)
                continue;
            var bone = pmx.Bones[pmxIndex];
            string pmmName = binding.Name;
            bool isHelper = IsHelperBone(bone, pmmName);
            bool isIk = IsIkTargetBone(bone, pmmName);
            var candidate = new BoneCandidate(trackId, pmxIndex, slot, bone, pmmName, isHelper, isIk);
            candidates.Add(candidate);
            byPmx.TryAdd(pmxIndex, candidate);
        }

        var resolved = new Dictionary<string, ResolvedBoneRole>(CanonicalRoles.Length, StringComparer.Ordinal);
        var claimedPmx = new HashSet<int>();

        // Step A: Apply explicit overrides first.
        if (overrides != null)
        {
            foreach (var (role, trackId) in EnumerateOverrides(overrides))
            {
                if (trackId == null) continue;
                TryParseBoneTrackId(trackId, out _, out int slot);
                int pmxIndex = scene.Bound(trackId).PmxIndex;
                Require((uint)pmxIndex < (uint)pmx.Bones.Count, "invalid rig override bone");
                resolved[role] = new ResolvedBoneRole(role, trackId, pmxIndex, slot, "override");
                claimedPmx.Add(pmxIndex);
            }
        }

        // Step B: Generic name-based + topology auto-binding when enabled.
        if (autoBind)
        {
            var matchesByRole = new Dictionary<string, List<(int Rank, BoneCandidate Candidate)>>(StringComparer.Ordinal);

            void TryRegisterMatch(string? rawName, int sourceOffset, BoneCandidate cand)
            {
                string key = NormalizeName(rawName);
                if (key.Length == 0 || !AliasLookup.TryGetValue(key, out var match))
                    return;
                if (resolved.ContainsKey(match.Role))
                    return;
                int rank = match.Tier * 3 + sourceOffset;
                if (!matchesByRole.TryGetValue(match.Role, out var list))
                {
                    list = [];
                    matchesByRole[match.Role] = list;
                }
                list.Add((rank, cand));
            }

            foreach (var cand in candidates)
            {
                if (cand.IsHelper || cand.IsIk || claimedPmx.Contains(cand.PmxIndex))
                    continue;
                TryRegisterMatch(cand.Bone.Name, 0, cand);
                TryRegisterMatch(cand.Bone.EnglishName, 1, cand);
                if (!string.Equals(cand.PmmName, cand.Bone.Name, StringComparison.Ordinal))
                    TryRegisterMatch(cand.PmmName, 2, cand);
            }

            foreach (string role in CanonicalRoles)
            {
                if (resolved.ContainsKey(role) || !matchesByRole.TryGetValue(role, out var list) || list.Count == 0)
                    continue;
                var best = list
                    .Where(x => !claimedPmx.Contains(x.Candidate.PmxIndex))
                    .OrderBy(x => x.Rank)
                    .ThenBy(x => x.Candidate.PmxIndex)
                    .FirstOrDefault();
                if (best.Candidate == null)
                    continue;
                resolved[role] = new ResolvedBoneRole(role, best.Candidate.TrackId, best.Candidate.PmxIndex, best.Candidate.PmmSlot, "auto");
                claimedPmx.Add(best.Candidate.PmxIndex);
            }

            // Step B.2: Unambiguous topology fallback for partially unbound limb chains.
            ResolveLimbTopologyFallbacks(pmx.Bones, byPmx, resolved, claimedPmx);

            // Step B.3: Pelvis fallback to lowerBody (preferred anatomical pelvis) or center.
            if (!resolved.ContainsKey("pelvis"))
            {
                if (resolved.TryGetValue("lowerBody", out var lower) && lower.TrackId != null)
                {
                    resolved["pelvis"] = new ResolvedBoneRole("pelvis", lower.TrackId, lower.PmxIndex, lower.PmmSlot, "auto");
                }
                else if (resolved.TryGetValue("center", out var center) && center.TrackId != null)
                {
                    resolved["pelvis"] = new ResolvedBoneRole("pelvis", center.TrackId, center.PmxIndex, center.PmmSlot, "auto");
                }
            }
        }

        // Step C: Populate all remaining canonical roles as explicit "unknown".
        var orderedRoles = new Dictionary<string, ResolvedBoneRole>(CanonicalRoles.Length, StringComparer.Ordinal);
        foreach (string role in CanonicalRoles)
        {
            orderedRoles[role] = resolved.TryGetValue(role, out var entry)
                ? entry
                : new ResolvedBoneRole(role, null, -1, -1, "unknown");
        }

        // Step D: Compute rest anthropometric scale (LegLength, TorsoLength, Scale).
        double? legLength = ComputeLegLength(pmx.Bones, orderedRoles);
        double? torsoLength = ComputeTorsoLength(pmx.Bones, orderedRoles);
        double scale = ComputeScale(pmx, legLength);

        return new ResolvedRig(actor, scale, legLength, torsoLength, orderedRoles);
    }

    static void ResolveLimbTopologyFallbacks(
        IReadOnlyList<PmxBone> bones,
        Dictionary<int, BoneCandidate> byPmx,
        Dictionary<string, ResolvedBoneRole> resolved,
        HashSet<int> claimedPmx)
    {
        int boneCount = bones.Count;
        var children = new List<int>?[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            int p = bones[i].ParentIndex;
            if ((uint)p < (uint)boneCount && p != i)
            {
                children[p] ??= [];
                children[p]!.Add(i);
            }
        }

        List<BoneCandidate> DirectNonHelperBoundChildren(int parentPmx)
        {
            var result = new List<BoneCandidate>();
            var visited = new HashSet<int> { parentPmx };
            var queue = new Queue<int>();
            if (children[parentPmx] is { } rootChildren)
            {
                foreach (int c in rootChildren)
                    if (visited.Add(c)) queue.Enqueue(c);
            }

            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                var bone = bones[cur];
                if (IsIkTargetBone(bone, bone.Name) || (bone.Flags & PmxBoneFlags.DeformAfterPhysics) != 0)
                    continue;
                if (IsHelperBone(bone, bone.Name))
                {
                    if (children[cur] is { } nextChildren)
                    {
                        foreach (int next in nextChildren)
                            if (visited.Add(next)) queue.Enqueue(next);
                    }
                    continue;
                }
                if (byPmx.TryGetValue(cur, out var cand) &&
                    !cand.IsHelper &&
                    !cand.IsIk &&
                    !claimedPmx.Contains(cur) &&
                    Vector3.Distance(bones[parentPmx].Position, bone.Position) > 1e-4f)
                {
                    result.Add(cand);
                }
            }
            return result;
        }

        BoneCandidate? FindUniqueIntermediate(int ancestorPmx, int descendantPmx)
        {
            var intermediates = new List<BoneCandidate>();
            var visited = new HashSet<int> { descendantPmx };
            int cur = bones[descendantPmx].ParentIndex;
            int steps = 0;
            bool reachedAncestor = false;
            while ((uint)cur < (uint)boneCount && steps++ <= boneCount)
            {
                if (cur == ancestorPmx)
                {
                    reachedAncestor = true;
                    break;
                }
                if (!visited.Add(cur))
                    return null;
                var bone = bones[cur];
                if (!IsHelperBone(bone, bone.Name) &&
                    !IsIkTargetBone(bone, bone.Name) &&
                    byPmx.TryGetValue(cur, out var cand) &&
                    !cand.IsHelper &&
                    !cand.IsIk &&
                    !claimedPmx.Contains(cur))
                {
                    intermediates.Add(cand);
                }
                cur = bone.ParentIndex;
            }
            return reachedAncestor && intermediates.Count == 1 ? intermediates[0] : null;
        }

        BoneCandidate? FindNearestNonHelperParent(int childPmx)
        {
            var visited = new HashSet<int> { childPmx };
            int cur = bones[childPmx].ParentIndex;
            int steps = 0;
            while ((uint)cur < (uint)boneCount && steps++ <= boneCount)
            {
                if (!visited.Add(cur))
                    return null;
                var bone = bones[cur];
                if (IsHelperBone(bone, bone.Name))
                {
                    cur = bone.ParentIndex;
                    continue;
                }
                if (IsIkTargetBone(bone, bone.Name) || (bone.Flags & PmxBoneFlags.DeformAfterPhysics) != 0)
                    return null;
                if (byPmx.TryGetValue(cur, out var cand) &&
                    !cand.IsHelper &&
                    !cand.IsIk &&
                    !claimedPmx.Contains(cur) &&
                    Vector3.Distance(bone.Position, bones[childPmx].Position) > 1e-4f)
                {
                    return cand;
                }
                return null;
            }
            return null;
        }

        foreach (var (proxRole, midRole, distRole) in LimbChains)
        {
            bool hasProx = resolved.TryGetValue(proxRole, out var prox);
            bool hasMid = resolved.TryGetValue(midRole, out var mid);
            bool hasDist = resolved.TryGetValue(distRole, out var dist);

            if (hasProx && hasDist && !hasMid)
            {
                var found = FindUniqueIntermediate(prox!.PmxIndex, dist!.PmxIndex);
                if (found != null)
                {
                    mid = new ResolvedBoneRole(midRole, found.TrackId, found.PmxIndex, found.PmmSlot, "auto");
                    resolved[midRole] = mid;
                    claimedPmx.Add(found.PmxIndex);
                    hasMid = true;
                }
            }

            if (hasProx && !hasMid && !hasDist)
            {
                var midCandidates = DirectNonHelperBoundChildren(prox!.PmxIndex);
                if (midCandidates.Count == 1)
                {
                    var foundMid = midCandidates[0];
                    mid = new ResolvedBoneRole(midRole, foundMid.TrackId, foundMid.PmxIndex, foundMid.PmmSlot, "auto");
                    resolved[midRole] = mid;
                    claimedPmx.Add(foundMid.PmxIndex);
                    hasMid = true;
                }
            }

            if (hasProx && hasMid && !hasDist)
            {
                var distCandidates = DirectNonHelperBoundChildren(mid!.PmxIndex);
                if (distCandidates.Count == 1)
                {
                    var foundDist = distCandidates[0];
                    dist = new ResolvedBoneRole(distRole, foundDist.TrackId, foundDist.PmxIndex, foundDist.PmmSlot, "auto");
                    resolved[distRole] = dist;
                    claimedPmx.Add(foundDist.PmxIndex);
                    hasDist = true;
                }
            }

            if (!hasProx && hasMid && hasDist)
            {
                var foundProx = FindNearestNonHelperParent(mid!.PmxIndex);
                if (foundProx != null)
                {
                    prox = new ResolvedBoneRole(proxRole, foundProx.TrackId, foundProx.PmxIndex, foundProx.PmmSlot, "auto");
                    resolved[proxRole] = prox;
                    claimedPmx.Add(foundProx.PmxIndex);
                }
            }
        }
    }

    static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    static double? RestDistance(IReadOnlyList<PmxBone> bones, ResolvedBoneRole a, ResolvedBoneRole b)
    {
        if (a.PmxIndex < 0 || b.PmxIndex < 0 ||
            (uint)a.PmxIndex >= (uint)bones.Count || (uint)b.PmxIndex >= (uint)bones.Count)
            return null;
        var pa = bones[a.PmxIndex].Position;
        var pb = bones[b.PmxIndex].Position;
        if (!IsFinite(pa) || !IsFinite(pb))
            return null;
        double dx = (double)pb.X - pa.X;
        double dy = (double)pb.Y - pa.Y;
        double dz = (double)pb.Z - pa.Z;
        double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        return double.IsFinite(d) && d > 1e-6 ? d : null;
    }

    static double? ComputeLegLength(IReadOnlyList<PmxBone> bones, IReadOnlyDictionary<string, ResolvedBoneRole> roles)
    {
        double? ChainLen(string hipRole, string kneeRole, string ankleRole)
        {
            if (!roles.TryGetValue(hipRole, out var hip) || hip.Source == "unknown") return null;
            if (!roles.TryGetValue(kneeRole, out var knee) || knee.Source == "unknown") return null;
            if (!roles.TryGetValue(ankleRole, out var ankle) || ankle.Source == "unknown") return null;
            var d1 = RestDistance(bones, hip, knee);
            var d2 = RestDistance(bones, knee, ankle);
            return d1.HasValue && d2.HasValue ? d1.Value + d2.Value : null;
        }

        double? left = ChainLen("leftHip", "leftKnee", "leftAnkle");
        double? right = ChainLen("rightHip", "rightKnee", "rightAnkle");
        if (left.HasValue && right.HasValue) return 0.5 * (left.Value + right.Value);
        return left ?? right;
    }

    static double? ComputeTorsoLength(IReadOnlyList<PmxBone> bones, IReadOnlyDictionary<string, ResolvedBoneRole> roles)
    {
        ResolvedBoneRole? PickFirst(params string[] names)
        {
            foreach (string name in names)
                if (roles.TryGetValue(name, out var entry) && entry.Source != "unknown" && entry.PmxIndex >= 0)
                    return entry;
            return null;
        }

        var lower = PickFirst("lowerBody", "pelvis", "center");
        var upper = PickFirst("neck", "head");
        if (lower == null || upper == null) return null;
        return RestDistance(bones, lower, upper);
    }

    static double ComputeScale(PmxModel pmx, double? legLength)
    {
        if (legLength is double ll && double.IsFinite(ll) && ll > 1e-3)
            return ll / 10.0;

        float minY = float.PositiveInfinity;
        float maxY = float.NegativeInfinity;
        bool any = false;
        if (pmx.Vertices != null)
        {
            for (int i = 0; i < pmx.Vertices.Count; i++)
            {
                float y = pmx.Vertices[i].Position.Y;
                if (!float.IsFinite(y)) continue;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                any = true;
            }
        }
        if (any)
        {
            double height = (double)maxY - minY;
            if (double.IsFinite(height) && height > 1e-3)
                return Math.Clamp(height / 16.0, 0.1, 10.0);
        }
        return 1.0;
    }

    internal static Dictionary<string, string?> BoundTrackMap(ResolvedRig rig)
    {
        var map = new Dictionary<string, string?>(CanonicalRoles.Length, StringComparer.Ordinal);
        foreach (string role in CanonicalRoles)
        {
            map[role] = rig.TryGet(role, out var entry) ? entry.TrackId : null;
        }
        foreach (var pair in rig.Roles)
        {
            if (!map.ContainsKey(pair.Key))
                map[pair.Key] = pair.Value.Source != "unknown" ? pair.Value.TrackId : null;
        }
        return map;
    }

    internal static string[] UnknownRoles(ResolvedRig rig, IEnumerable<string> requiredRoles) =>
        requiredRoles
            .Where(r => !rig.TryGet(r, out _))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    internal static HashSet<int> CollectDescendantBones(IReadOnlyList<PmxBone> bones, int rootPmxIndex)
    {
        var result = new HashSet<int>();
        if (bones == null || (uint)rootPmxIndex >= (uint)bones.Count)
            return result;

        int count = bones.Count;
        var children = new List<int>?[count];
        for (int i = 0; i < count; i++)
        {
            int p = bones[i].ParentIndex;
            if ((uint)p < (uint)count && p != i)
            {
                children[p] ??= [];
                children[p]!.Add(i);
            }
        }

        var queue = new Queue<int>();
        result.Add(rootPmxIndex);
        queue.Enqueue(rootPmxIndex);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            var list = children[cur];
            if (list == null) continue;
            for (int i = 0; i < list.Count; i++)
            {
                int child = list[i];
                if (result.Add(child))
                    queue.Enqueue(child);
            }
        }
        return result;
    }

    internal static HashSet<int> CollectDeformBoneCluster(IReadOnlyList<PmxBone> bones, int rootPmxIndex)
    {
        var result = new HashSet<int>();
        if (bones == null || (uint)rootPmxIndex >= (uint)bones.Count)
            return result;

        int count = bones.Count;
        var children = new List<int>?[count];
        var appendFollowers = new List<int>?[count];
        const PmxBoneFlags appendMask = PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate;
        for (int i = 0; i < count; i++)
        {
            var bone = bones[i];
            int p = bone.ParentIndex;
            if ((uint)p < (uint)count && p != i)
            {
                children[p] ??= [];
                children[p]!.Add(i);
            }
            if ((bone.Flags & appendMask) != 0 &&
                float.IsFinite(bone.AppendWeight) &&
                MathF.Abs(bone.AppendWeight) > 1e-6f)
            {
                int src = bone.AppendBoneIndex;
                if ((uint)src < (uint)count && src != i)
                {
                    appendFollowers[src] ??= [];
                    appendFollowers[src]!.Add(i);
                }
            }
        }

        var queue = new Queue<int>();
        result.Add(rootPmxIndex);
        queue.Enqueue(rootPmxIndex);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (children[cur] is { } childList)
            {
                for (int i = 0; i < childList.Count; i++)
                {
                    int child = childList[i];
                    if (result.Add(child))
                        queue.Enqueue(child);
                }
            }
            if (appendFollowers[cur] is { } followerList)
            {
                for (int i = 0; i < followerList.Count; i++)
                {
                    int follower = followerList[i];
                    if (result.Add(follower))
                        queue.Enqueue(follower);
                }
            }
        }
        return result;
    }
}
