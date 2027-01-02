using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

record AnatomyAuditRequest(
    RigRoleOverrides? Rig = null,
    bool AutoBind = true,
    double? PelvisDropRatio = null,
    double? PelvisOffsetRatio = null,
    double? SpineFlexMaxDeg = null,
    double? NeckPitchMaxDeg = null,
    double? ElbowNonHingeMaxDeg = null,
    double? KneeNonHingeMaxDeg = null,
    double? UpperArmRestDeltaMaxDeg = null,
    double? GimbalFlipMinDeg = null,
    bool Detail = false);

internal sealed record AnatomyAuditSummary(
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("errorCount")] int ErrorCount,
    [property: JsonPropertyName("boundRoleCount")] int BoundRoleCount,
    [property: JsonPropertyName("unknownRoleCount")] int UnknownRoleCount);

internal sealed record AnatomyAuditOutcome(object Report, AnatomyAuditSummary Summary);

internal static class AnatomyAudit
{
    const double DefaultPelvisDropRatio = 3.5;
    const double DefaultPelvisOffsetRatio = 3.8;
    const double DefaultSpineFlexMaxDeg = 52.0;
    const double DefaultNeckPitchMaxDeg = 32.0;
    const double DefaultElbowNonHingeMaxDeg = 25.0;
    const double DefaultKneeNonHingeMaxDeg = 20.0;
    const double DefaultUpperArmRestDeltaMaxDeg = 130.0;
    const double DefaultGimbalFlipMinDeg = 155.0;

    const double HyperextensionMaxDeg = 12.0;
    const double HyperextensionErrorDeg = 25.0;
    const double SingleFrameFlipMaxDeg = 120.0;

    const string CodePelvisCollapse = "PELVIS_COLLAPSE";
    const string CodePelvisHorizontalOffset = "PELVIS_HORIZONTAL_OFFSET";
    const string CodeSpineOverflex = "SPINE_OVERFLEX";
    const string CodeNeckOverextend = "NECK_OVEREXTEND";
    const string CodeElbowGimbalFlip = "ELBOW_GIMBAL_FLIP";
    const string CodeKneeGimbalFlip = "KNEE_GIMBAL_FLIP";
    const string CodeElbowHyperextension = "ELBOW_HYPEREXTENSION";
    const string CodeKneeHyperextension = "KNEE_HYPEREXTENSION";
    const string CodeElbowNonHinge = "ELBOW_NON_HINGE";
    const string CodeKneeNonHinge = "KNEE_NON_HINGE";
    const string CodeUpperArmExtremeAngle = "UPPER_ARM_EXTREME_ANGLE";

    const string SeverityWarning = "warning";
    const string SeverityError = "error";

    readonly record struct IntervalKey(string Code, string Role);

    sealed record FrameViolation(
        string Code,
        string Severity,
        string Role,
        string Track,
        double Value,
        double Limit,
        string Message);

    sealed class OpenInterval(
        string code,
        string severity,
        string role,
        string track,
        int start,
        int end,
        int peakFrame,
        double peakValue,
        double limit,
        string message)
    {
        public string Code { get; } = code;
        public string Severity { get; set; } = severity;
        public string Role { get; } = role;
        public string Track { get; } = track;
        public int Start { get; } = start;
        public int End { get; set; } = end;
        public int PeakFrame { get; set; } = peakFrame;
        public double PeakValue { get; set; } = peakValue;
        public double Limit { get; set; } = limit;
        public string Message { get; set; } = message;
    }

    sealed record IntervalReport(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("severity")] string Severity,
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("track")] string Track,
        [property: JsonPropertyName("start")] int Start,
        [property: JsonPropertyName("end")] int End,
        [property: JsonPropertyName("frameCount")] int FrameCount,
        [property: JsonPropertyName("peakFrame")] int PeakFrame,
        [property: JsonPropertyName("peakValue")] double PeakValue,
        [property: JsonPropertyName("limit")] double Limit,
        [property: JsonPropertyName("message")] string Message);

    sealed record HingeJointSpec(
        string Role,
        string TrackId,
        int JointSlot,
        int ParentSlot,
        Vector3 HingeAxis,
        bool IsElbow,
        double NonHingeMaxDeg);

    sealed record UpperArmSpec(
        string Role,
        string TrackId,
        int ArmSlot,
        int ParentSlot);

    internal static void ValidateRequest(AnatomyAuditRequest request)
    {
        Require(request != null, "invalid anatomy audit request");
        if (request!.PelvisDropRatio is double drop)
            Require(double.IsFinite(drop) && drop > 0.0, "invalid pelvisDropRatio");
        if (request.PelvisOffsetRatio is double offset)
            Require(double.IsFinite(offset) && offset > 0.0, "invalid pelvisOffsetRatio");
        if (request.SpineFlexMaxDeg is double spine)
            Require(double.IsFinite(spine) && spine > 0.0 && spine < 180.0, "invalid spineFlexMaxDeg");
        if (request.NeckPitchMaxDeg is double neck)
            Require(double.IsFinite(neck) && neck > 0.0 && neck < 180.0, "invalid neckPitchMaxDeg");
        if (request.ElbowNonHingeMaxDeg is double elbow)
            Require(double.IsFinite(elbow) && elbow > 0.0 && elbow < 180.0, "invalid elbowNonHingeMaxDeg");
        if (request.KneeNonHingeMaxDeg is double knee)
            Require(double.IsFinite(knee) && knee > 0.0 && knee < 180.0, "invalid kneeNonHingeMaxDeg");
        if (request.UpperArmRestDeltaMaxDeg is double arm)
            Require(double.IsFinite(arm) && arm > 0.0 && arm < 180.0, "invalid upperArmRestDeltaMaxDeg");
        if (request.GimbalFlipMinDeg is double flip)
            Require(double.IsFinite(flip) && flip > 90.0 && flip <= 180.0, "invalid gimbalFlipMinDeg");
        RigRoles.ValidateOverridesSyntax(request.Rig);
    }

    internal static Session Create(Template scene, int actor, int start, int end, AnatomyAuditRequest request)
    {
        Require(scene != null, "invalid scene");
        Require(scene!.Models.ContainsKey(actor), "unknown actor");
        Require(start >= 0 && end > start, "invalid anatomy audit window");
        ValidateRequest(request);
        RigRoles.ValidateOverrides(request.Rig, actor, scene);
        var rig = RigRoles.Resolve(scene, actor, request.Rig, request.AutoBind);
        return new Session(scene, actor, start, end, rig, request);
    }

    internal static Session Create(Template scene, int actor, AnatomyAuditRequest request)
    {
        Require(scene != null, "invalid scene");
        Require(scene!.Models.ContainsKey(actor), "unknown actor");
        ValidateRequest(request);
        RigRoles.ValidateOverrides(request.Rig, actor, scene);
        var rig = RigRoles.Resolve(scene, actor, request.Rig, request.AutoBind);
        return new Session(scene, actor, null, null, rig, request);
    }

    internal static AnatomyAuditOutcome Run(
        Template scene,
        Scope scope,
        int actor,
        int start,
        int end,
        AnatomyAuditRequest request)
    {
        Require(scene != null && scope != null, "invalid scene");
        var session = Create(scene!, actor, start, end, request);
        var doc = Observation.ForPlayback(scene!.Doc);
        using var playback = scene.Playback(doc, bonesOnly: true);
        Require(end - 1 <= playback.DurationFrames, "window exceeds playback");
        var cuts = CameraSafety.Cuts(scene!, scope!).ToHashSet();
        for (int f = start; f < end; f++)
        {
            if (f == start) playback.Seek(f);
            else playback.Advance(f, 1.0 / 30);
            session.AddFrame(f, playback, cuts.Contains(f - 1));
        }
        return session.Finish();
    }

    internal sealed class Session
    {
        readonly int actor;
        readonly int? windowStart;
        readonly int? windowEnd;
        readonly ResolvedRig rig;
        readonly AnatomyAuditRequest request;
        readonly Vector3 forwardDir;
        readonly double pelvisDropRatio;
        readonly double pelvisDropLimit;
        readonly double pelvisOffsetRatio;
        readonly double pelvisOffsetLimit;
        readonly double spineFlexMaxDeg;
        readonly double neckPitchMaxDeg;
        readonly double elbowNonHingeMaxDeg;
        readonly double kneeNonHingeMaxDeg;
        readonly double upperArmRestDeltaMaxDeg;
        readonly double gimbalFlipMinDeg;

        readonly ResolvedBoneRole? centerRole;
        readonly ResolvedBoneRole? pelvisRole;
        readonly ResolvedBoneRole? leftAnkleRole;
        readonly ResolvedBoneRole? rightAnkleRole;
        readonly float restCenterY;
        readonly float restPelvisY;

        readonly ResolvedBoneRole? spineTopRole;
        readonly string? spineReportRole;
        readonly string? spineReportTrack;
        readonly int spineBaseSlot = -1;
        readonly bool spineIncludesUpperBody2;

        readonly ResolvedBoneRole? neckRole;
        readonly int neckParentSlot = -1;

        readonly HingeJointSpec[] hingeJoints;
        readonly UpperArmSpec[] upperArms;
        readonly List<string> unknownNotes = [];

        readonly Dictionary<IntervalKey, OpenInterval> open = [];
        readonly List<OpenInterval> completed = [];
        readonly Dictionary<string, Quaternion> prevHingeQuat = new(StringComparer.Ordinal);
        readonly List<object>? frameSamples;
        int? lastFrame;

        public ResolvedRig Rig => rig;

        internal Session(Template scene, int actor, int? start, int? end, ResolvedRig rig, AnatomyAuditRequest request)
        {
            this.actor = actor;
            windowStart = start;
            windowEnd = end;
            this.rig = rig;
            this.request = request;

            var pmx = scene.Models[actor].Model;
            var pmmModel = scene.Doc.Models.Single(m => m.Index == actor);
            var pmxToPmmSlot = new Dictionary<int, int>(pmmModel.BoneNames.Count);
            for (int slot = 0; slot < pmmModel.BoneNames.Count; slot++)
            {
                string trackId = $"m{actor}/b{slot}";
                if (scene.TryBound(trackId, out var binding) && binding != null)
                    pmxToPmmSlot.TryAdd(binding.PmxIndex, slot);
            }

            pelvisDropRatio = request.PelvisDropRatio ?? DefaultPelvisDropRatio;
            pelvisDropLimit = pelvisDropRatio * rig.Scale;
            pelvisOffsetRatio = request.PelvisOffsetRatio ?? DefaultPelvisOffsetRatio;
            pelvisOffsetLimit = pelvisOffsetRatio * rig.Scale;
            spineFlexMaxDeg = request.SpineFlexMaxDeg ?? DefaultSpineFlexMaxDeg;
            neckPitchMaxDeg = request.NeckPitchMaxDeg ?? DefaultNeckPitchMaxDeg;
            elbowNonHingeMaxDeg = request.ElbowNonHingeMaxDeg ?? DefaultElbowNonHingeMaxDeg;
            kneeNonHingeMaxDeg = request.KneeNonHingeMaxDeg ?? DefaultKneeNonHingeMaxDeg;
            upperArmRestDeltaMaxDeg = request.UpperArmRestDeltaMaxDeg ?? DefaultUpperArmRestDeltaMaxDeg;
            gimbalFlipMinDeg = request.GimbalFlipMinDeg ?? DefaultGimbalFlipMinDeg;

            forwardDir = InferRestForward(pmx.Bones, rig);
            var backDir = -forwardDir;

            if (rig.TryGet("center", out var cRole))
            {
                centerRole = cRole;
                restCenterY = pmx.Bones[cRole.PmxIndex].Position.Y;
            }
            if (rig.TryGet("pelvis", out var pRole))
            {
                pelvisRole = pRole;
                restPelvisY = pmx.Bones[pRole.PmxIndex].Position.Y;
            }
            if (centerRole == null && pelvisRole == null)
                unknownNotes.Add("pelvis drop check skipped (unbound center and pelvis)");

            if (rig.TryGet("leftAnkle", out var la)) leftAnkleRole = la;
            if (rig.TryGet("rightAnkle", out var ra)) rightAnkleRole = ra;
            if ((pelvisRole == null && centerRole == null) || leftAnkleRole == null || rightAnkleRole == null)
                unknownNotes.Add("pelvis horizontal offset check skipped (requires pelvis/center and both ankles)");

            // Spine cumulative flexion setup (lowerBody/pelvis/center -> spine[+upperBody2]).
            bool hasSpine = rig.TryGet("spine", out var spRole);
            bool hasUpper2 = rig.TryGet("upperBody2", out var ub2Role);
            if (hasUpper2 || hasSpine)
            {
                spineTopRole = hasUpper2 ? ub2Role : spRole;
                spineReportRole = hasSpine ? "spine" : "upperBody2";
                spineReportTrack = hasSpine ? spRole.TrackId! : ub2Role.TrackId!;
                spineIncludesUpperBody2 = hasSpine && hasUpper2;
                int baseAnchorPmx = hasSpine ? spRole.PmxIndex : ub2Role.PmxIndex;
                spineBaseSlot = ResolveBaseSlot(
                    pmx.Bones, pmxToPmmSlot, rig, baseAnchorPmx,
                    ["lowerBody", "pelvis", "center"]);
                if (spineBaseSlot < 0)
                    unknownNotes.Add("spine flexion check skipped (unbound pelvis/lowerBody base)");
            }
            else
            {
                unknownNotes.Add("spine flexion check skipped (unbound spine/upperBody2)");
            }

            // Neck pitch setup.
            if (rig.TryGet("neck", out var nkRole))
            {
                neckRole = nkRole;
                neckParentSlot = ResolveDirectOrRoleParentSlot(
                    pmx.Bones, pmxToPmmSlot, rig, nkRole.PmxIndex,
                    preferDirectParent: true, skipHelperDirectParent: true,
                    fallbackRoles: ["upperBody2", "spine", "lowerBody", "pelvis", "center"]);
                if (neckParentSlot < 0)
                    unknownNotes.Add("neck pitch check skipped (unbound neck parent)");
            }
            else
            {
                unknownNotes.Add("neck pitch check skipped (unbound neck)");
            }

            // Elbow & Knee hinge specs.
            var hingeList = new List<HingeJointSpec>(4);
            TryAddHingeJoint(hingeList, pmx.Bones, pmxToPmmSlot,
                jointRoleName: "leftElbow", parentRoleName: "leftUpperArm", childRoleName: "leftWrist",
                naturalBendTarget: forwardDir, isElbow: true, isLeft: true, nonHingeMaxDeg: elbowNonHingeMaxDeg);
            TryAddHingeJoint(hingeList, pmx.Bones, pmxToPmmSlot,
                jointRoleName: "rightElbow", parentRoleName: "rightUpperArm", childRoleName: "rightWrist",
                naturalBendTarget: forwardDir, isElbow: true, isLeft: false, nonHingeMaxDeg: elbowNonHingeMaxDeg);
            TryAddHingeJoint(hingeList, pmx.Bones, pmxToPmmSlot,
                jointRoleName: "leftKnee", parentRoleName: "leftHip", childRoleName: "leftAnkle",
                naturalBendTarget: backDir, isElbow: false, isLeft: true, nonHingeMaxDeg: kneeNonHingeMaxDeg);
            TryAddHingeJoint(hingeList, pmx.Bones, pmxToPmmSlot,
                jointRoleName: "rightKnee", parentRoleName: "rightHip", childRoleName: "rightAnkle",
                naturalBendTarget: backDir, isElbow: false, isLeft: false, nonHingeMaxDeg: kneeNonHingeMaxDeg);
            hingeJoints = hingeList.ToArray();

            // Upper arm rest-delta specs.
            var armList = new List<UpperArmSpec>(2);
            TryAddUpperArm(armList, pmx.Bones, pmxToPmmSlot, "leftUpperArm", "leftShoulder");
            TryAddUpperArm(armList, pmx.Bones, pmxToPmmSlot, "rightUpperArm", "rightShoulder");
            upperArms = armList.ToArray();

            unknownNotes.Add("mesh self-penetration, cloth/hair physics, and stylized artistic intent");
            unknownNotes.Add("between-frame subframe extremes");

            if (request.Detail)
                frameSamples = [];
        }

        void TryAddHingeJoint(
            List<HingeJointSpec> list,
            IReadOnlyList<PmxBone> bones,
            Dictionary<int, int> pmxToPmmSlot,
            string jointRoleName,
            string parentRoleName,
            string childRoleName,
            Vector3 naturalBendTarget,
            bool isElbow,
            bool isLeft,
            double nonHingeMaxDeg)
        {
            if (!rig.TryGet(jointRoleName, out var joint))
            {
                unknownNotes.Add($"{jointRoleName} hinge check skipped (unbound {jointRoleName})");
                return;
            }
            int parentSlot = ResolveDirectOrRoleParentSlot(
                bones, pmxToPmmSlot, rig, joint.PmxIndex,
                preferDirectParent: true, skipHelperDirectParent: false,
                fallbackRoles: [parentRoleName]);
            if (parentSlot < 0)
            {
                unknownNotes.Add($"{jointRoleName} hinge check skipped (unbound {parentRoleName})");
                return;
            }

            Vector3? v1 = null;
            if (rig.TryGet(parentRoleName, out var parentRole))
            {
                var d1 = bones[joint.PmxIndex].Position - bones[parentRole.PmxIndex].Position;
                if (IsFinite(d1) && d1.LengthSquared() > 1e-8f)
                    v1 = Vector3.Normalize(d1);
            }
            else
            {
                int directPmx = bones[joint.PmxIndex].ParentIndex;
                if ((uint)directPmx < (uint)bones.Count)
                {
                    var d1 = bones[joint.PmxIndex].Position - bones[directPmx].Position;
                    if (IsFinite(d1) && d1.LengthSquared() > 1e-8f)
                        v1 = Vector3.Normalize(d1);
                }
            }

            Vector3? v2 = null;
            var jointBone = bones[joint.PmxIndex];
            if (rig.TryGet(childRoleName, out var childRole))
            {
                var d2 = bones[childRole.PmxIndex].Position - jointBone.Position;
                if (IsFinite(d2) && d2.LengthSquared() > 1e-8f)
                    v2 = Vector3.Normalize(d2);
            }
            if (!v2.HasValue &&
                jointBone.Flags.HasFlag(PmxBoneFlags.TargetShowMode) &&
                (uint)jointBone.LinkBoneIndex < (uint)bones.Count)
            {
                var d2 = bones[jointBone.LinkBoneIndex].Position - jointBone.Position;
                if (IsFinite(d2) && d2.LengthSquared() > 1e-8f)
                    v2 = Vector3.Normalize(d2);
            }
            if (!v2.HasValue && IsFinite(jointBone.PositionOffset) && jointBone.PositionOffset.LengthSquared() > 1e-8f)
            {
                v2 = Vector3.Normalize(jointBone.PositionOffset);
            }
            if (!v2.HasValue && v1.HasValue)
            {
                v2 = v1.Value;
            }

            Vector3 limbDir = v2 ?? (isElbow ? (isLeft ? Vector3.UnitX : -Vector3.UnitX) : -Vector3.UnitY);
            Vector3 hingeAxis = DeriveHingeAxis(jointBone, v1, limbDir, naturalBendTarget, isElbow, isLeft);
            list.Add(new HingeJointSpec(
                jointRoleName, joint.TrackId!, joint.PmmSlot, parentSlot, hingeAxis, isElbow, nonHingeMaxDeg));
        }

        void TryAddUpperArm(
            List<UpperArmSpec> list,
            IReadOnlyList<PmxBone> bones,
            Dictionary<int, int> pmxToPmmSlot,
            string armRoleName,
            string shoulderRoleName)
        {
            if (!rig.TryGet(armRoleName, out var arm))
            {
                unknownNotes.Add($"{armRoleName} angle check skipped (unbound {armRoleName})");
                return;
            }
            int parentSlot = ResolveDirectOrRoleParentSlot(
                bones, pmxToPmmSlot, rig, arm.PmxIndex,
                preferDirectParent: false, skipHelperDirectParent: false,
                fallbackRoles: [shoulderRoleName, "upperBody2", "spine"]);
            if (parentSlot < 0)
            {
                unknownNotes.Add($"{armRoleName} angle check skipped (unbound shoulder/upperBody parent)");
                return;
            }
            list.Add(new UpperArmSpec(armRoleName, arm.TrackId!, arm.PmmSlot, parentSlot));
        }

        void CloseAllOpen()
        {
            if (open.Count == 0) return;
            foreach (var iv in open.Values)
                completed.Add(iv);
            open.Clear();
        }

        public void AddFrame(int frame, PmmProjectPlayback playback, bool isCutAfterPrev = false)
        {
            Require(playback != null, "invalid playback");
            bool discontinuous = isCutAfterPrev || !lastFrame.HasValue || frame != lastFrame.Value + 1;
            if (discontinuous)
            {
                CloseAllOpen();
                prevHingeQuat.Clear();
            }

            var frameViolations = new List<FrameViolation>();

            // 1. Pelvis drop check.
            double? samplePelvisDrop = null;
            if (centerRole != null || pelvisRole != null)
            {
                double? centerDrop = null;
                double? pelvisDrop = null;
                if (centerRole != null)
                {
                    float cy = playback!.GetBoneWorldTransform(actor, centerRole.PmmSlot).Translation.Y;
                    if (float.IsFinite(cy) && float.IsFinite(restCenterY))
                        centerDrop = (double)restCenterY - cy;
                }
                if (pelvisRole != null)
                {
                    if (centerRole != null && pelvisRole.PmmSlot == centerRole.PmmSlot)
                    {
                        pelvisDrop = centerDrop;
                    }
                    else
                    {
                        float py = playback!.GetBoneWorldTransform(actor, pelvisRole.PmmSlot).Translation.Y;
                        if (float.IsFinite(py) && float.IsFinite(restPelvisY))
                            pelvisDrop = (double)restPelvisY - py;
                    }
                }

                double maxDrop = double.NegativeInfinity;
                string? dropRole = null;
                string? dropTrack = null;
                if (pelvisDrop is double pd && pd > maxDrop)
                {
                    maxDrop = pd;
                    dropRole = "pelvis";
                    dropTrack = pelvisRole!.TrackId!;
                }
                if (centerDrop is double cd && cd > maxDrop + 1e-4)
                {
                    maxDrop = cd;
                    dropRole = "center";
                    dropTrack = centerRole!.TrackId!;
                }
                if (double.IsFinite(maxDrop))
                {
                    samplePelvisDrop = maxDrop;
                    if (maxDrop > pelvisDropLimit && dropRole != null && dropTrack != null)
                    {
                        string sev = maxDrop > 1.5 * pelvisDropLimit ? SeverityError : SeverityWarning;
                        frameViolations.Add(new FrameViolation(
                            CodePelvisCollapse, sev, dropRole, dropTrack, maxDrop, pelvisDropLimit,
                            FormattableString.Invariant($"Pelvis/center dropped {maxDrop:F2}u below rest (limit {pelvisDropLimit:F2}u)")));
                    }
                }
            }

            // 2. Pelvis horizontal XZ offset from ankle midpoint.
            double? samplePelvisOffset = null;
            var offsetAnchor = pelvisRole ?? centerRole;
            if (offsetAnchor != null && leftAnkleRole != null && rightAnkleRole != null)
            {
                var pPos = playback!.GetBoneWorldTransform(actor, offsetAnchor.PmmSlot).Translation;
                var lPos = playback.GetBoneWorldTransform(actor, leftAnkleRole.PmmSlot).Translation;
                var rPos = playback.GetBoneWorldTransform(actor, rightAnkleRole.PmmSlot).Translation;
                if (IsFinite(pPos) && IsFinite(lPos) && IsFinite(rPos))
                {
                    double midX = 0.5 * ((double)lPos.X + rPos.X);
                    double midZ = 0.5 * ((double)lPos.Z + rPos.Z);
                    double dx = pPos.X - midX;
                    double dz = pPos.Z - midZ;
                    double horiz = Math.Sqrt(dx * dx + dz * dz);
                    samplePelvisOffset = horiz;
                    if (horiz > pelvisOffsetLimit)
                    {
                        string sev = horiz > 1.5 * pelvisOffsetLimit ? SeverityError : SeverityWarning;
                        string roleName = pelvisRole != null ? "pelvis" : "center";
                        frameViolations.Add(new FrameViolation(
                            CodePelvisHorizontalOffset, sev, roleName, offsetAnchor.TrackId!, horiz, pelvisOffsetLimit,
                            FormattableString.Invariant($"Pelvis horizontal offset {horiz:F2}u from ankle midpoint (limit {pelvisOffsetLimit:F2}u)")));
                    }
                }
            }

            // 3. Cumulative spine forward/backward sagittal pitch.
            double? sampleSpineFlexDeg = null;
            if (spineTopRole != null && spineBaseSlot >= 0 && spineReportRole != null && spineReportTrack != null)
            {
                var topW = playback!.GetBoneWorldTransform(actor, spineTopRole.PmmSlot);
                var baseW = playback.GetBoneWorldTransform(actor, spineBaseSlot);
                if (TryRelativeRotation(topW, baseW, out var relRot))
                {
                    double pitchDeg = SignedSagittalPitchDeg(relRot, forwardDir);
                    sampleSpineFlexDeg = pitchDeg;
                    double absPitch = Math.Abs(pitchDeg);
                    if (absPitch > spineFlexMaxDeg)
                    {
                        string sev = absPitch > 1.5 * spineFlexMaxDeg ? SeverityError : SeverityWarning;
                        string chainLabel = spineIncludesUpperBody2 ? "Spine + upperBody2" : "Spine";
                        frameViolations.Add(new FrameViolation(
                            CodeSpineOverflex, sev, spineReportRole, spineReportTrack, absPitch, spineFlexMaxDeg,
                            FormattableString.Invariant($"{chainLabel} sagittal pitch {pitchDeg:F1} deg exceeds +/-{spineFlexMaxDeg:F1} deg")));
                    }
                }
            }

            // 4. Neck pitch check.
            double? sampleNeckPitchDeg = null;
            if (neckRole != null && neckParentSlot >= 0)
            {
                var neckW = playback!.GetBoneWorldTransform(actor, neckRole.PmmSlot);
                var parentW = playback.GetBoneWorldTransform(actor, neckParentSlot);
                if (TryRelativeRotation(neckW, parentW, out var relRot))
                {
                    double pitchDeg = SignedSagittalPitchDeg(relRot, forwardDir);
                    sampleNeckPitchDeg = pitchDeg;
                    double absPitch = Math.Abs(pitchDeg);
                    if (absPitch > neckPitchMaxDeg)
                    {
                        string sev = absPitch > 1.5 * neckPitchMaxDeg ? SeverityError : SeverityWarning;
                        frameViolations.Add(new FrameViolation(
                            CodeNeckOverextend, sev, "neck", neckRole.TrackId!, absPitch, neckPitchMaxDeg,
                            FormattableString.Invariant($"Neck sagittal pitch {pitchDeg:F1} deg exceeds +/-{neckPitchMaxDeg:F1} deg")));
                    }
                }
            }

            // 5. Elbow & Knee hinge, hyperextension, non-hinge twist, and gimbal flip checks.
            Dictionary<string, object>? jointDetail = request.Detail ? new Dictionary<string, object>(StringComparer.Ordinal) : null;
            foreach (var joint in hingeJoints)
            {
                var jWorld = playback!.GetBoneWorldTransform(actor, joint.JointSlot);
                var pWorld = playback.GetBoneWorldTransform(actor, joint.ParentSlot);
                if (!TryRelativeRotation(jWorld, pWorld, out var relRot))
                {
                    prevHingeQuat.Remove(joint.Role);
                    continue;
                }

                var qDelta = CanonicalQuaternion(relRot);
                DecomposeSwingTwist(qDelta, joint.HingeAxis, out double hingeDeg, out double nonHingeDeg, out double totalDeg);

                double? stepDeg = null;
                if (!discontinuous && prevHingeQuat.TryGetValue(joint.Role, out var prevQ))
                    stepDeg = QuaternionGeodesicDeg(prevQ, qDelta);
                prevHingeQuat[joint.Role] = qDelta;

                bool staticFlip = totalDeg >= gimbalFlipMinDeg;
                bool frameStepFlip = stepDeg.HasValue && stepDeg.Value > SingleFrameFlipMaxDeg;
                if (staticFlip || frameStepFlip)
                {
                    string code = joint.IsElbow ? CodeElbowGimbalFlip : CodeKneeGimbalFlip;
                    double metric = staticFlip && (!frameStepFlip || totalDeg >= stepDeg!.Value)
                        ? totalDeg
                        : stepDeg!.Value;
                    double limit = staticFlip && (!frameStepFlip || totalDeg >= stepDeg!.Value)
                        ? gimbalFlipMinDeg
                        : SingleFrameFlipMaxDeg;
                    string reason = staticFlip && frameStepFlip
                        ? FormattableString.Invariant($"Total local rotation {totalDeg:F1} deg and 1-frame jump {stepDeg!.Value:F1} deg indicate gimbal flip")
                        : staticFlip
                            ? FormattableString.Invariant($"Total local rotation {totalDeg:F1} deg reaches gimbal flip threshold ({gimbalFlipMinDeg:F1} deg)")
                            : FormattableString.Invariant($"Single-frame joint flip of {stepDeg!.Value:F1} deg exceeds {SingleFrameFlipMaxDeg:F1} deg");
                    frameViolations.Add(new FrameViolation(code, SeverityError, joint.Role, joint.TrackId, metric, limit, reason));
                }

                if (hingeDeg < -HyperextensionMaxDeg)
                {
                    string code = joint.IsElbow ? CodeElbowHyperextension : CodeKneeHyperextension;
                    double hyperDeg = -hingeDeg;
                    string sev = hyperDeg > HyperextensionErrorDeg ? SeverityError : SeverityWarning;
                    frameViolations.Add(new FrameViolation(
                        code, sev, joint.Role, joint.TrackId, hyperDeg, HyperextensionMaxDeg,
                        FormattableString.Invariant($"Joint hyperextended by {hyperDeg:F1} deg past straight (limit {HyperextensionMaxDeg:F1} deg)")));
                }

                if (nonHingeDeg > joint.NonHingeMaxDeg)
                {
                    string code = joint.IsElbow ? CodeElbowNonHinge : CodeKneeNonHinge;
                    string sev = nonHingeDeg > 1.5 * joint.NonHingeMaxDeg ? SeverityError : SeverityWarning;
                    frameViolations.Add(new FrameViolation(
                        code, sev, joint.Role, joint.TrackId, nonHingeDeg, joint.NonHingeMaxDeg,
                        FormattableString.Invariant($"Off-plane non-hinge rotation {nonHingeDeg:F1} deg exceeds {joint.NonHingeMaxDeg:F1} deg")));
                }

                if (jointDetail != null)
                {
                    jointDetail[joint.Role] = new
                    {
                        track = joint.TrackId,
                        hingeDeg = Round4(hingeDeg),
                        nonHingeDeg = Round4(nonHingeDeg),
                        totalDeg = Round4(totalDeg),
                        stepDeg = stepDeg.HasValue ? (double?)Round4(stepDeg.Value) : null
                    };
                }
            }

            // 6. Upper arm extreme angle relative to shoulder/upperBody.
            foreach (var arm in upperArms)
            {
                var armW = playback!.GetBoneWorldTransform(actor, arm.ArmSlot);
                var parentW = playback.GetBoneWorldTransform(actor, arm.ParentSlot);
                if (!TryRelativeRotation(armW, parentW, out var relRot))
                    continue;

                var qDelta = CanonicalQuaternion(relRot);
                double totalDeg = QuaternionAngleDeg(qDelta);
                if (totalDeg > upperArmRestDeltaMaxDeg)
                {
                    double errorThreshold = Math.Min(165.0, upperArmRestDeltaMaxDeg + 25.0);
                    string sev = totalDeg > errorThreshold ? SeverityError : SeverityWarning;
                    frameViolations.Add(new FrameViolation(
                        CodeUpperArmExtremeAngle, sev, arm.Role, arm.TrackId, totalDeg, upperArmRestDeltaMaxDeg,
                        FormattableString.Invariant($"Upper arm rest delta {totalDeg:F1} deg exceeds {upperArmRestDeltaMaxDeg:F1} deg")));
                }

                if (jointDetail != null)
                {
                    jointDetail[arm.Role] = new
                    {
                        track = arm.TrackId,
                        restDeltaDeg = Round4(totalDeg)
                    };
                }
            }

            // Aggregate contiguous per-(code, role) intervals.
            var seenKeys = new HashSet<IntervalKey>();
            foreach (var v in frameViolations)
            {
                var key = new IntervalKey(v.Code, v.Role);
                if (!seenKeys.Add(key)) continue;

                if (open.TryGetValue(key, out var iv) && !discontinuous && iv.End == frame && iv.Track == v.Track)
                {
                    iv.End = frame + 1;
                    if (v.Severity == SeverityError && iv.Severity != SeverityError)
                        iv.Severity = SeverityError;
                    if (v.Value > iv.PeakValue + 1e-12)
                    {
                        iv.PeakFrame = frame;
                        iv.PeakValue = v.Value;
                        iv.Limit = v.Limit;
                        iv.Message = v.Message;
                    }
                }
                else
                {
                    if (iv != null) completed.Add(iv);
                    open[key] = new OpenInterval(
                        v.Code, v.Severity, v.Role, v.Track,
                        frame, frame + 1, frame, v.Value, v.Limit, v.Message);
                }
            }

            if (open.Count > seenKeys.Count)
            {
                var toClose = new List<IntervalKey>();
                foreach (var (key, iv) in open)
                {
                    if (!seenKeys.Contains(key))
                    {
                        completed.Add(iv);
                        toClose.Add(key);
                    }
                }
                foreach (var key in toClose)
                    open.Remove(key);
            }

            if (frameSamples != null)
            {
                frameSamples.Add(new
                {
                    frame,
                    cut = isCutAfterPrev,
                    pelvisDrop = samplePelvisDrop.HasValue ? (double?)Round4(samplePelvisDrop.Value) : null,
                    pelvisHorizontalOffset = samplePelvisOffset.HasValue ? (double?)Round4(samplePelvisOffset.Value) : null,
                    spineFlexDeg = sampleSpineFlexDeg.HasValue ? (double?)Round4(sampleSpineFlexDeg.Value) : null,
                    neckPitchDeg = sampleNeckPitchDeg.HasValue ? (double?)Round4(sampleNeckPitchDeg.Value) : null,
                    joints = jointDetail,
                    violations = frameViolations.Select(v => new
                    {
                        code = v.Code,
                        severity = v.Severity,
                        role = v.Role,
                        track = v.Track,
                        value = Round4(v.Value),
                        limit = Round4(v.Limit),
                        message = v.Message
                    }).ToArray()
                });
            }

            lastFrame = frame;
        }

        public AnatomyAuditOutcome Finish()
        {
            var allIntervals = new List<OpenInterval>(completed.Count + open.Count);
            allIntervals.AddRange(completed);
            allIntervals.AddRange(open.Values);

            var ordered = allIntervals
                .OrderBy(iv => iv.Start)
                .ThenBy(iv => iv.Code, StringComparer.Ordinal)
                .ThenBy(iv => iv.Role, StringComparer.Ordinal)
                .ToArray();

            int warningCount = ordered.Count(iv => iv.Severity == SeverityWarning);
            int errorCount = ordered.Count(iv => iv.Severity == SeverityError);
            var unknownRoles = RigRoles.UnknownRoles(rig, RigRoles.CanonicalRoles);
            int boundRoleCount = RigRoles.CanonicalRoles.Length - unknownRoles.Length;
            int unknownRoleCount = unknownRoles.Length;

            var summary = new AnatomyAuditSummary(warningCount, errorCount, boundRoleCount, unknownRoleCount);

            var intervals = ordered.Select(iv => new IntervalReport(
                iv.Code,
                iv.Severity,
                iv.Role,
                iv.Track,
                iv.Start,
                iv.End,
                iv.End - iv.Start,
                iv.PeakFrame,
                Round4(iv.PeakValue),
                Round4(iv.Limit),
                iv.Message)).ToArray();

            var report = new
            {
                actor,
                start = windowStart,
                end = windowEnd,
                rig = new
                {
                    scale = Round6(rig.Scale),
                    legLength = rig.LegLength.HasValue ? (double?)Round6(rig.LegLength.Value) : null,
                    torsoLength = rig.TorsoLength.HasValue ? (double?)Round6(rig.TorsoLength.Value) : null,
                    boundRoles = RigRoles.BoundTrackMap(rig),
                    unknownRoles
                },
                thresholds = new
                {
                    pelvisDropRatio,
                    pelvisDropLimit = Round4(pelvisDropLimit),
                    pelvisOffsetRatio,
                    pelvisOffsetLimit = Round4(pelvisOffsetLimit),
                    spineFlexMaxDeg,
                    neckPitchMaxDeg,
                    elbowNonHingeMaxDeg,
                    kneeNonHingeMaxDeg,
                    elbowHyperextensionMaxDeg = HyperextensionMaxDeg,
                    kneeHyperextensionMaxDeg = HyperextensionMaxDeg,
                    upperArmRestDeltaMaxDeg,
                    gimbalFlipMinDeg,
                    singleFrameFlipMaxDeg = SingleFrameFlipMaxDeg
                },
                summary,
                intervals,
                samples = request.Detail ? frameSamples : null,
                unknown = unknownNotes.ToArray()
            };

            return new AnatomyAuditOutcome(report, summary);
        }
    }

    static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    static double Round4(double value)
    {
        double r = Math.Round(value, 4);
        return r == 0.0 ? 0.0 : r;
    }

    static double Round6(double value)
    {
        double r = Math.Round(value, 6);
        return r == 0.0 ? 0.0 : r;
    }

    static Vector3 InferRestForward(IReadOnlyList<PmxBone> bones, ResolvedRig rig)
    {
        bool TryDeltaZ(string frontRole, string backRole, out float dz)
        {
            dz = 0f;
            if (!rig.TryGet(frontRole, out var front) || !rig.TryGet(backRole, out var back))
                return false;
            var pf = bones[front.PmxIndex].Position;
            var pb = bones[back.PmxIndex].Position;
            if (!IsFinite(pf) || !IsFinite(pb))
                return false;
            dz = pf.Z - pb.Z;
            return MathF.Abs(dz) > 0.05f;
        }

        float sum = 0f;
        int votes = 0;
        if (TryDeltaZ("leftToe", "leftAnkle", out float lToeDz)) { sum += lToeDz; votes++; }
        if (TryDeltaZ("rightToe", "rightAnkle", out float rToeDz)) { sum += rToeDz; votes++; }
        if (votes == 0)
        {
            if (TryDeltaZ("leftEye", "head", out float lEyeDz)) { sum += lEyeDz; votes++; }
            if (TryDeltaZ("rightEye", "head", out float rEyeDz)) { sum += rEyeDz; votes++; }
            if (votes == 0 && TryDeltaZ("eyes", "head", out float eyesDz)) { sum += eyesDz; votes++; }
        }
        if (votes > 0 && MathF.Abs(sum) > 0.05f)
            return sum < 0f ? -Vector3.UnitZ : Vector3.UnitZ;

        // Standard MMD left-handed Y-up convention: face/chest look toward -Z.
        return -Vector3.UnitZ;
    }

    static int ResolveBaseSlot(
        IReadOnlyList<PmxBone> bones,
        Dictionary<int, int> pmxToPmmSlot,
        ResolvedRig rig,
        int childPmxIndex,
        string[] preferredRoles)
    {
        foreach (string role in preferredRoles)
        {
            if (rig.TryGet(role, out var entry) && entry.PmxIndex != childPmxIndex)
                return entry.PmmSlot;
        }
        int parentPmx = bones[childPmxIndex].ParentIndex;
        if ((uint)parentPmx < (uint)bones.Count && pmxToPmmSlot.TryGetValue(parentPmx, out int slot))
            return slot;
        return -1;
    }

    static int ResolveDirectOrRoleParentSlot(
        IReadOnlyList<PmxBone> bones,
        Dictionary<int, int> pmxToPmmSlot,
        ResolvedRig rig,
        int childPmxIndex,
        bool preferDirectParent,
        bool skipHelperDirectParent,
        string[] fallbackRoles)
    {
        int TryDirect()
        {
            var visited = new HashSet<int> { childPmxIndex };
            int cur = bones[childPmxIndex].ParentIndex;
            int steps = 0;
            while ((uint)cur < (uint)bones.Count && steps++ <= bones.Count)
            {
                if (!visited.Add(cur)) return -1;
                if (skipHelperDirectParent && RigRoles.IsHelperBone(bones[cur], bones[cur].Name))
                {
                    cur = bones[cur].ParentIndex;
                    continue;
                }
                if (pmxToPmmSlot.TryGetValue(cur, out int directSlot))
                    return directSlot;
                if (!skipHelperDirectParent)
                    return -1;
                cur = bones[cur].ParentIndex;
            }
            return -1;
        }

        int TryRoles()
        {
            foreach (string role in fallbackRoles)
            {
                if (rig.TryGet(role, out var entry) && entry.PmxIndex != childPmxIndex)
                    return entry.PmmSlot;
            }
            return -1;
        }

        if (preferDirectParent)
        {
            int direct = TryDirect();
            return direct >= 0 ? direct : TryRoles();
        }
        else
        {
            int byRole = TryRoles();
            return byRole >= 0 ? byRole : TryDirect();
        }
    }

    static bool TryBoneLocalBasis(PmxBone bone, out Vector3 x, out Vector3 y, out Vector3 z)
    {
        if (!bone.Flags.HasFlag(PmxBoneFlags.LocalAxis))
        {
            x = y = z = default;
            return false;
        }
        if (Hinge.TryLocalBasis(bone, out x, out y, out z))
            return true;

        // Tolerate mildly non-orthogonal community PMX LocalAxis definitions via Gram-Schmidt.
        if (!IsFinite(bone.LocalXAxis) || bone.LocalXAxis.LengthSquared() <= 1e-12f ||
            !IsFinite(bone.LocalZAxis) || bone.LocalZAxis.LengthSquared() <= 1e-12f)
            return false;
        var lx = Vector3.Normalize(bone.LocalXAxis);
        var lzRaw = Vector3.Normalize(bone.LocalZAxis);
        if (MathF.Abs(Vector3.Dot(lx, lzRaw)) >= 0.5f)
            return false;
        var lyRaw = Vector3.Cross(lzRaw, lx);
        if (!IsFinite(lyRaw) || lyRaw.LengthSquared() <= 1e-12f)
            return false;
        var ly = Vector3.Normalize(lyRaw);
        var lzCross = Vector3.Cross(lx, ly);
        if (!IsFinite(lzCross) || lzCross.LengthSquared() <= 1e-12f)
            return false;
        x = lx;
        y = ly;
        z = Vector3.Normalize(lzCross);
        return true;
    }

    // Derive unit hinge axis h in parent-rest space oriented so positive rotation curls limbDir toward naturalBendTarget:
    // under System.Numerics Rodrigues rotation v' = v cos(t) + (h x v) sin(t) + ..., dot(h x limbDir, naturalBendTarget) > 0.
    static Vector3 DeriveHingeAxis(
        PmxBone jointBone,
        Vector3? v1,
        Vector3 limbDir,
        Vector3 naturalBendTarget,
        bool isElbow,
        bool isLeft)
    {
        var idealRaw = Vector3.Cross(limbDir, naturalBendTarget);
        if (idealRaw.LengthSquared() <= 1e-6f && v1.HasValue)
            idealRaw = Vector3.Cross(v1.Value, naturalBendTarget);
        if (idealRaw.LengthSquared() <= 1e-6f)
            idealRaw = isElbow ? (isLeft ? Vector3.UnitY : -Vector3.UnitY) : -Vector3.UnitX;
        var ideal = Vector3.Normalize(idealRaw);

        Vector3 referenceAxis = ideal;
        if (v1.HasValue)
        {
            var bendCross = Vector3.Cross(v1.Value, limbDir);
            float crossLen = bendCross.Length();
            if (crossLen > 0.25f)
            {
                var preBend = bendCross / crossLen;
                // Only accept a substantial rest pre-bend tightly aligned with both ideal and naturalBendTarget
                // so minor A-pose arm droop or A-stance thigh flare cannot tilt the hinge axis.
                float align = Vector3.Dot(Vector3.Cross(preBend, limbDir), naturalBendTarget);
                if (MathF.Abs(Vector3.Dot(preBend, ideal)) > 0.94f && MathF.Abs(align) > 0.94f)
                    referenceAxis = align >= 0f ? preBend : -preBend;
            }
        }

        Vector3 chosen = referenceAxis;
        if (TryBoneLocalBasis(jointBone, out var lx, out var ly, out var lz))
        {
            Vector3 best = lx;
            float bestDot = MathF.Abs(Vector3.Dot(lx, referenceAxis));
            float dy = MathF.Abs(Vector3.Dot(ly, referenceAxis));
            if (dy > bestDot) { bestDot = dy; best = ly; }
            float dz = MathF.Abs(Vector3.Dot(lz, referenceAxis));
            if (dz > bestDot) { bestDot = dz; best = lz; }
            if (bestDot > 0.7f)
                chosen = best;
        }

        float bendSign = Vector3.Dot(Vector3.Cross(chosen, limbDir), naturalBendTarget);
        if (bendSign < -1e-5f || (MathF.Abs(bendSign) <= 1e-5f && Vector3.Dot(chosen, ideal) < 0f))
            chosen = -chosen;

        return Vector3.Normalize(chosen);
    }

    static bool TryExtractRotation(Matrix4x4 m, out Matrix4x4 rot)
    {
        var r0 = new Vector3(m.M11, m.M12, m.M13);
        var r1 = new Vector3(m.M21, m.M22, m.M23);
        var r2 = new Vector3(m.M31, m.M32, m.M33);
        if (!IsFinite(r0) || !IsFinite(r1) || !IsFinite(r2))
        {
            rot = Matrix4x4.Identity;
            return false;
        }
        float l0 = r0.Length();
        if (l0 < 1e-6f)
        {
            rot = Matrix4x4.Identity;
            return false;
        }
        r0 /= l0;
        r1 -= r0 * Vector3.Dot(r1, r0);
        float l1 = r1.Length();
        if (l1 < 1e-6f)
        {
            rot = Matrix4x4.Identity;
            return false;
        }
        r1 /= l1;
        var r2Ortho = Vector3.Cross(r0, r1);
        float l2 = r2Ortho.Length();
        if (l2 < 1e-6f)
        {
            rot = Matrix4x4.Identity;
            return false;
        }
        r2Ortho /= l2;
        if (Vector3.Dot(r2Ortho, r2) <= 0f)
        {
            rot = Matrix4x4.Identity;
            return false;
        }
        rot = new Matrix4x4(
            r0.X, r0.Y, r0.Z, 0f,
            r1.X, r1.Y, r1.Z, 0f,
            r2Ortho.X, r2Ortho.Y, r2Ortho.Z, 0f,
            0f, 0f, 0f, 1f);
        return true;
    }

    static bool TryRelativeRotation(Matrix4x4 jointWorld, Matrix4x4 parentWorld, out Matrix4x4 relRot)
    {
        if (!TryExtractRotation(jointWorld, out var jRot) || !TryExtractRotation(parentWorld, out var pRot))
        {
            relRot = Matrix4x4.Identity;
            return false;
        }
        relRot = jRot * Matrix4x4.Transpose(pRot);
        return true;
    }

    static Quaternion CanonicalQuaternion(Matrix4x4 rot)
    {
        var q = Quaternion.CreateFromRotationMatrix(rot);
        double len = Math.Sqrt((double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W);
        if (!double.IsFinite(len) || len <= 1e-12)
            return Quaternion.Identity;
        double inv = q.W < 0f ? -1.0 / len : 1.0 / len;
        return new Quaternion((float)(q.X * inv), (float)(q.Y * inv), (float)(q.Z * inv), (float)(q.W * inv));
    }

    static double QuaternionAngleDeg(Quaternion q)
    {
        double vLen = Math.Sqrt((double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z);
        double w = Math.Abs((double)q.W);
        return 2.0 * Math.Atan2(vLen, w) * (180.0 / Math.PI);
    }

    static double QuaternionGeodesicDeg(Quaternion a, Quaternion b)
    {
        double dot = Math.Abs((double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z + (double)a.W * b.W);
        double clamped = Math.Clamp(dot, 0.0, 1.0);
        double sinHalf = Math.Sqrt(Math.Max(0.0, 1.0 - clamped * clamped));
        return 2.0 * Math.Atan2(sinHalf, clamped) * (180.0 / Math.PI);
    }

    static void DecomposeSwingTwist(
        Quaternion qDelta,
        Vector3 hingeAxis,
        out double hingeDeg,
        out double nonHingeDeg,
        out double totalDeg)
    {
        double vx = qDelta.X, vy = qDelta.Y, vz = qDelta.Z, w = qDelta.W;
        if (w < 0.0)
        {
            vx = -vx;
            vy = -vy;
            vz = -vz;
            w = -w;
        }

        double vLen = Math.Sqrt(vx * vx + vy * vy + vz * vz);
        totalDeg = 2.0 * Math.Atan2(vLen, w) * (180.0 / Math.PI);

        double proj = vx * hingeAxis.X + vy * hingeAxis.Y + vz * hingeAxis.Z;
        double twistLen = Math.Sqrt(proj * proj + w * w);

        if (twistLen < 1e-8)
        {
            hingeDeg = 0.0;
            nonHingeDeg = 180.0;
            return;
        }

        hingeDeg = 2.0 * Math.Atan2(proj, w) * (180.0 / Math.PI);

        double px = vx - proj * hingeAxis.X;
        double py = vy - proj * hingeAxis.Y;
        double pz = vz - proj * hingeAxis.Z;
        double perpLen = Math.Sqrt(px * px + py * py + pz * pz);
        nonHingeDeg = 2.0 * Math.Atan2(perpLen, twistLen) * (180.0 / Math.PI);
    }

    static double SignedSagittalPitchDeg(Matrix4x4 relRot, Vector3 forwardDir)
    {
        var fPrime = Vector3.TransformNormal(forwardDir, relRot);
        var uPrime = Vector3.TransformNormal(Vector3.UnitY, relRot);
        double fHoriz = Math.Sqrt((double)fPrime.X * fPrime.X + (double)fPrime.Z * fPrime.Z);
        double signedHoriz = uPrime.Y < 0f ? -fHoriz : fHoriz;
        return Math.Atan2(-fPrime.Y, signedHoriz) * (180.0 / Math.PI);
    }
}
