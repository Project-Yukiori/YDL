using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using static Template;
using static Workspace;

record MorphSafetyRequest(
    double? ActiveThreshold = null,
    double? OverstackLimit = null,
    bool Detail = false,
    bool IncludeOtherPanel = true);

internal sealed record MorphCatalogEntry(
    int PmxIndex,
    string Name,
    string EnglishName,
    byte ControlPanel,
    string PanelName,
    string MorphType,
    string Cluster,
    string CoarseRegion,
    int VertexCount,
    bool IsHeadRelevant,
    bool IsSparseOverlay,
    bool HasMaterialEffect,
    bool HasUvEffect,
    bool HasBoneEffect,
    string[] RiskFlags);

internal sealed record MorphModelAnalysis(
    MorphCatalogEntry[] Morphs,
    IReadOnlyDictionary<int, HashSet<int>> ExpandedVertices,
    IReadOnlyDictionary<int, Vector3> DominantDisplacements,
    IReadOnlyDictionary<int, int[]> FlipSlots,
    IReadOnlyDictionary<int, List<(int TargetIndex, float Weight)>> GroupChildren,
    int HeadVertexCount);

internal static partial class MorphSafety
{
    public static void ValidateRequest(MorphSafetyRequest request)
    {
        Require(request is not null, "invalid morph safety request");
        if (request!.ActiveThreshold is double active)
            Require(double.IsFinite(active) && active > 0.0 && active <= 1.0,
                "activeThreshold must be finite and in (0, 1]");
        if (request.OverstackLimit is double overstack)
            Require(double.IsFinite(overstack) && overstack >= 0.5 && overstack <= 4.0,
                "overstackLimit must be finite and in [0.5, 4.0]");
    }

    public static MorphModelAnalysis AnalyzeModel(PmxModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return new CoreModelAnalyzer(model).Analyze();
    }

    internal static string PanelNameOf(byte controlPanel) => controlPanel switch
    {
        1 => "eyebrow",
        2 => "eye",
        3 => "mouth",
        4 => "other",
        _ => "reserved",
    };

    internal static List<(int LeafIndex, float Weight)> ExpandAtWeight(PmxModel model, int morphIndex, float weight)
    {
        var result = new List<(int LeafIndex, float Weight)>();
        if (model is null || model.Morphs is null || (uint)morphIndex >= (uint)model.Morphs.Count
            || !float.IsFinite(weight) || weight == 0f)
            return result;

        var onPath = new HashSet<int>();
        int visitedNodes = 0;
        CoreModelAnalyzer.ExpandAtWeightCore(model.Morphs, morphIndex, weight, 0, onPath, ref visitedNodes, result);
        return result;
    }

    internal static double VertexOverlapRatio(HashSet<int> a, HashSet<int> b)
    {
        if (a is null || b is null || a.Count == 0 || b.Count == 0) return 0.0;
        var (smaller, larger) = a.Count <= b.Count ? (a, b) : (b, a);
        int intersection = 0;
        foreach (int v in smaller)
            if (larger.Contains(v)) intersection++;
        return (double)intersection / smaller.Count;
    }

    // Encapsulated in a private nested class so helper names never collide with sibling partial files.
    private sealed class CoreModelAnalyzer
    {
        private const int MaxExpansionDepth = 32;
        private const int MaxExpandedNodes = 65_536;
        private const int MaxStaticBranches = 64;
        private const float ZeroLengthSqEps = 1e-12f;

        private const string RiskPupilScale = "PUPIL_SCALE_RISK";
        private const string RiskEyeWiden = "EYE_WIDEN_RISK";
        private const string RiskEyeOverlayOrSwap = "EYE_OVERLAY_OR_SWAP";
        private const string RiskSparseHeadOverlay = "SPARSE_HEAD_OVERLAY";

        private enum SideBucket : byte { Left, Right, Both }

        private sealed class MorphRawData
        {
            public required int Index;
            public required HashSet<int> PositionVertices;
            public required HashSet<int> UvVertices;
            public required HashSet<int> ExpandedVertices;
            public required HashSet<int> AffectedMaterials;
            public required HashSet<int> AffectedBones;
            public required Dictionary<int, Vector3> PrimaryPosDeltas;
            public required Dictionary<int, Vector2> PrimaryUvDeltas;
            public Vector3 DominantDisplacement;
            public bool HasMaterialEffect;
            public bool HasUvEffect;
            public bool HasBoneEffect;
            public bool HasAllMaterialsTarget;
            public bool HasDeformedHeadPos;
            public Vector3 DeformedHeadCentroid;
            public float DeformedHeadMeanAbsX;
            public bool IsHeadRelevant;
            public bool HasPupilScaleRisk;
            public bool HasEyeWidenRisk;
            public bool HasEyeOverlayOrSwapRisk;
            public bool HasNonEyeVerticalEyelidMotion;
            public string CoarseRegion = "unknown";
            public float MeanAbsX;
            public float TotalPosEnergy;
            public float SumAbsDeltaX;
            public float SumAbsDeltaY;
            public float SumAbsForward;
            public float VerticalOpening;
            public float EyeMaterialVertexFraction;
            public float EyelidLashVertexFraction;
            public float EyebrowVertexFraction;
        }

        private readonly PmxModel model;
        private readonly int vertexCount;
        private readonly int materialCount;
        private readonly int boneCount;
        private readonly int morphCount;

        private readonly HashSet<int> irisMaterials = [];
        private readonly HashSet<int> scleraMaterials = [];
        private readonly HashSet<int> eyeMaterials = [];
        private readonly HashSet<int> eyelidLashMaterials = [];
        private readonly HashSet<int> eyebrowMaterials = [];
        private readonly HashSet<int> faceMaterials = [];
        private readonly HashSet<int> hairMaterials = [];
        private readonly HashSet<int> nonHeadBodyMaterials = [];
        private readonly HashSet<int>[] materialVertices;

        private readonly bool[] isIrisVertex;
        private readonly bool[] isScleraVertex;
        private readonly bool[] isEyeVertex;
        private readonly bool[] isEyelidLashVertex;
        private readonly bool[] isEyebrowVertex;
        private readonly bool[] isFaceVertex;
        private readonly bool[] isHairVertex;
        private readonly bool[] isNonHeadBodyVertex;
        private Dictionary<int, HashSet<int>>? vertexNeighbors;

        private int headBoneIndex = -1;
        private readonly HashSet<int> headBones = [];
        private readonly HashSet<int> eyeBones = [];
        private readonly HashSet<int> jawBones = [];

        private Vector3 modelMin, modelMax;
        private bool hasModelBounds;
        private Vector3 headMin, headMax;
        private Vector3 paddedHeadMin, paddedHeadMax;
        private bool hasHeadBounds;
        private float headWidth, headHeight, headDepth;
        private float headCenterX;

        private Vector3 eyeCenter, leftEyeCenter, rightEyeCenter;
        private bool hasDistinctEyes;
        private float eyeCenterY, eyeMaxY, eyeSeparationX, eyeRadius;
        private Vector3 headForward = -Vector3.UnitZ;
        private int irisLeftVertexCount, irisRightVertexCount;

        private bool hasEyebrowAnchor;
        private float eyebrowCenterY;
        private bool hasEyelidLashAnchor;
        private float eyelidLashMeanY;
        private bool hasMouthAnchor;
        private float mouthCenterY;

        private int headVertexCount;

        public CoreModelAnalyzer(PmxModel model)
        {
            this.model = model;
            vertexCount = model.Vertices?.Count ?? 0;
            materialCount = model.Materials?.Count ?? 0;
            boneCount = model.Bones?.Count ?? 0;
            morphCount = model.Morphs?.Count ?? 0;

            materialVertices = new HashSet<int>[materialCount];
            for (int i = 0; i < materialCount; i++) materialVertices[i] = [];

            isIrisVertex = new bool[vertexCount];
            isScleraVertex = new bool[vertexCount];
            isEyeVertex = new bool[vertexCount];
            isEyelidLashVertex = new bool[vertexCount];
            isEyebrowVertex = new bool[vertexCount];
            isFaceVertex = new bool[vertexCount];
            isHairVertex = new bool[vertexCount];
            isNonHeadBodyVertex = new bool[vertexCount];
        }

        public MorphModelAnalysis Analyze()
        {
            BuildMaterialVertexMaps();
            ClassifyMaterials();
            ComputeModelBounds();
            IdentifyHeadAndEyeBones();
            RefineIrisMaterialsFromEyeBones();

            var flipSlots = new Dictionary<int, int[]>();
            var groupChildren = new Dictionary<int, List<(int TargetIndex, float Weight)>>();
            var staticBranches = new List<List<(int LeafIndex, float Weight)>>[morphCount];

            for (int i = 0; i < morphCount; i++)
            {
                var morph = model.Morphs[i];
                if (morph.Type == PmxMorphType.Flip)
                {
                    var flips = morph.FlipOffsets;
                    var validSlots = new List<int>(flips?.Count ?? 0);
                    if (flips is not null)
                    {
                        foreach (var slot in flips)
                            if ((uint)slot.MorphIndex < (uint)morphCount)
                                validSlots.Add(slot.MorphIndex);
                    }
                    flipSlots[i] = validSlots.ToArray();
                }
                else if (morph.Type == PmxMorphType.Group)
                {
                    var groups = morph.GroupOffsets;
                    var children = new List<(int TargetIndex, float Weight)>(groups?.Count ?? 0);
                    if (groups is not null)
                    {
                        foreach (var child in groups)
                            if ((uint)child.MorphIndex < (uint)morphCount && float.IsFinite(child.Weight))
                                children.Add((child.MorphIndex, child.Weight));
                    }
                    groupChildren[i] = children;
                }

                var onPath = new HashSet<int>();
                int nodes = 0;
                staticBranches[i] = ExpandStaticBranches(i, 1f, 0, onPath, ref nodes);
            }

            ComputeHeadEyeAndMouthGeometry(staticBranches);
            ComputeIrisSideVertexCounts();
            ComputeHeadVertexCount();

            var rawList = new MorphRawData[morphCount];
            var expandedVerticesMap = new Dictionary<int, HashSet<int>>(morphCount);
            var dominantDisplacementsMap = new Dictionary<int, Vector3>(morphCount);

            for (int i = 0; i < morphCount; i++)
            {
                var raw = AnalyzeMorphGeometryAndRisks(i, staticBranches[i]);
                rawList[i] = raw;
                expandedVerticesMap[i] = raw.ExpandedVertices;
                dominantDisplacementsMap[i] = raw.DominantDisplacement;
            }

            var clusters = new string?[morphCount];
            var isSparseFlags = new bool[morphCount];
            AssignClustersAndSparseOverlays(rawList, clusters, isSparseFlags);

            var entries = new MorphCatalogEntry[morphCount];
            for (int i = 0; i < morphCount; i++)
            {
                var morph = model.Morphs[i];
                var raw = rawList[i];
                var risks = new List<string>(4);
                if (raw.HasPupilScaleRisk) risks.Add(RiskPupilScale);
                if (raw.HasEyeWidenRisk) risks.Add(RiskEyeWiden);
                if (raw.HasEyeOverlayOrSwapRisk) risks.Add(RiskEyeOverlayOrSwap);
                if (isSparseFlags[i] && clusters[i] == "decal_or_sparse_overlay")
                    risks.Add(RiskSparseHeadOverlay);

                entries[i] = new MorphCatalogEntry(
                    PmxIndex: i,
                    Name: morph.Name ?? string.Empty,
                    EnglishName: morph.EnglishName ?? string.Empty,
                    ControlPanel: morph.ControlPanel,
                    PanelName: PanelNameOf(morph.ControlPanel),
                    MorphType: morph.Type.ToString(),
                    Cluster: clusters[i] ?? (raw.IsHeadRelevant ? "head_other" : "body"),
                    CoarseRegion: raw.CoarseRegion,
                    VertexCount: raw.ExpandedVertices.Count,
                    IsHeadRelevant: raw.IsHeadRelevant,
                    IsSparseOverlay: isSparseFlags[i],
                    HasMaterialEffect: raw.HasMaterialEffect,
                    HasUvEffect: raw.HasUvEffect,
                    HasBoneEffect: raw.HasBoneEffect,
                    RiskFlags: risks.Count == 0 ? Array.Empty<string>() : risks.ToArray());
            }

            return new MorphModelAnalysis(
                Morphs: entries,
                ExpandedVertices: expandedVerticesMap,
                DominantDisplacements: dominantDisplacementsMap,
                FlipSlots: flipSlots,
                GroupChildren: groupChildren,
                HeadVertexCount: headVertexCount);
        }

        internal static void ExpandAtWeightCore(
            IReadOnlyList<PmxMorph> morphs,
            int morphIndex,
            float weight,
            int depth,
            HashSet<int> onPath,
            ref int visitedNodes,
            List<(int LeafIndex, float Weight)> output)
        {
            if ((uint)morphIndex >= (uint)morphs.Count || !float.IsFinite(weight) || weight == 0f) return;
            if (depth >= MaxExpansionDepth || ++visitedNodes > MaxExpandedNodes) return;
            if (!onPath.Add(morphIndex)) return;

            try
            {
                var morph = morphs[morphIndex];
                if (morph.Type == PmxMorphType.Group)
                {
                    var offsets = morph.GroupOffsets;
                    if (offsets is null) return;
                    for (int i = 0; i < offsets.Count; i++)
                    {
                        var child = offsets[i];
                        if ((uint)child.MorphIndex >= (uint)morphs.Count || !float.IsFinite(child.Weight) || child.Weight == 0f)
                            continue;
                        float childWeight = weight * child.Weight;
                        if (float.IsFinite(childWeight) && childWeight != 0f)
                            ExpandAtWeightCore(morphs, child.MorphIndex, childWeight, depth + 1, onPath, ref visitedNodes, output);
                    }
                }
                else if (morph.Type == PmxMorphType.Flip)
                {
                    var flips = morph.FlipOffsets;
                    if (flips is null || flips.Count == 0) return;
                    int slot = SelectFlipSlot(weight, flips.Count);
                    if ((uint)slot >= (uint)flips.Count) return;
                    var chosen = flips[slot];
                    if ((uint)chosen.MorphIndex < (uint)morphs.Count && float.IsFinite(chosen.Weight) && chosen.Weight != 0f)
                        ExpandAtWeightCore(morphs, chosen.MorphIndex, chosen.Weight, depth + 1, onPath, ref visitedNodes, output);
                }
                else
                {
                    output.Add((morphIndex, weight));
                }
            }
            finally
            {
                onPath.Remove(morphIndex);
            }
        }

        // Exact PMX 2.1 discrete slot selection matching Yukiori.Application.PmxMorphWeights.SelectFlipSlot.
        private static int SelectFlipSlot(float weight, int optionCount)
        {
            if (optionCount <= 0 || !(weight > 0f)) return -1;
            float scaled = (optionCount + 1f) * weight;
            if (!float.IsFinite(scaled) || scaled >= optionCount) return optionCount - 1;
            int rawIndex = (int)MathF.Floor(scaled) - 1;
            return rawIndex <= 0 ? 0 : rawIndex;
        }

        private List<List<(int LeafIndex, float Weight)>> ExpandStaticBranches(
            int morphIndex,
            float weight,
            int depth,
            HashSet<int> onPath,
            ref int visitedNodes)
        {
            if ((uint)morphIndex >= (uint)morphCount || !float.IsFinite(weight) || weight == 0f) return [];
            if (depth >= MaxExpansionDepth || ++visitedNodes > MaxExpandedNodes) return [];
            if (!onPath.Add(morphIndex)) return [];

            try
            {
                var morph = model.Morphs[morphIndex];
                if (morph.Type == PmxMorphType.Group)
                {
                    var offsets = morph.GroupOffsets;
                    if (offsets is null || offsets.Count == 0) return [];

                    var branches = new List<List<(int LeafIndex, float Weight)>> { new() };
                    for (int i = 0; i < offsets.Count; i++)
                    {
                        var child = offsets[i];
                        if ((uint)child.MorphIndex >= (uint)morphCount || !float.IsFinite(child.Weight) || child.Weight == 0f)
                            continue;
                        float childWeight = weight * child.Weight;
                        if (!float.IsFinite(childWeight) || childWeight == 0f) continue;

                        var childBranches = ExpandStaticBranches(child.MorphIndex, childWeight, depth + 1, onPath, ref visitedNodes);
                        if (childBranches.Count == 0) continue;

                        if (childBranches.Count == 1)
                        {
                            var single = childBranches[0];
                            for (int b = 0; b < branches.Count; b++)
                                branches[b].AddRange(single);
                        }
                        else if (branches.Count * childBranches.Count <= MaxStaticBranches)
                        {
                            var next = new List<List<(int LeafIndex, float Weight)>>(branches.Count * childBranches.Count);
                            for (int b = 0; b < branches.Count; b++)
                            {
                                for (int c = 0; c < childBranches.Count; c++)
                                {
                                    var merged = new List<(int LeafIndex, float Weight)>(branches[b].Count + childBranches[c].Count);
                                    merged.AddRange(branches[b]);
                                    merged.AddRange(childBranches[c]);
                                    next.Add(merged);
                                }
                            }
                            branches = next;
                        }
                        else
                        {
                            for (int b = 0; b < branches.Count; b++)
                                branches[b].AddRange(childBranches[0]);
                            for (int c = 1; c < childBranches.Count && branches.Count < MaxStaticBranches; c++)
                                branches.Add(new List<(int LeafIndex, float Weight)>(childBranches[c]));
                        }
                    }

                    branches.RemoveAll(b => b.Count == 0);
                    return branches;
                }

                if (morph.Type == PmxMorphType.Flip)
                {
                    var flips = morph.FlipOffsets;
                    if (flips is null || flips.Count == 0) return [];

                    var result = new List<List<(int LeafIndex, float Weight)>>();
                    for (int i = 0; i < flips.Count; i++)
                    {
                        var slot = flips[i];
                        if ((uint)slot.MorphIndex >= (uint)morphCount || !float.IsFinite(slot.Weight) || slot.Weight == 0f)
                            continue;
                        var slotBranches = ExpandStaticBranches(slot.MorphIndex, slot.Weight, depth + 1, onPath, ref visitedNodes);
                        for (int b = 0; b < slotBranches.Count && result.Count < MaxStaticBranches; b++)
                        {
                            if (slotBranches[b].Count > 0)
                                result.Add(slotBranches[b]);
                        }
                    }
                    return result;
                }

                return [new List<(int LeafIndex, float Weight)> { (morphIndex, weight) }];
            }
            finally
            {
                onPath.Remove(morphIndex);
            }
        }

        private void BuildMaterialVertexMaps()
        {
            if (materialCount == 0 || model.Faces is null || model.Faces.Count == 0) return;

            int faceCursor = 0;
            int totalFaces = model.Faces.Count;
            for (int m = 0; m < materialCount; m++)
            {
                var mat = model.Materials[m];
                int triCount = mat.FaceVertexCount > 0 ? mat.FaceVertexCount / 3 : 0;
                int end = Math.Min(totalFaces, faceCursor + triCount);
                var verts = materialVertices[m];
                for (int f = faceCursor; f < end; f++)
                {
                    var tri = model.Faces[f];
                    if ((uint)tri.A < (uint)vertexCount) verts.Add(tri.A);
                    if ((uint)tri.B < (uint)vertexCount) verts.Add(tri.B);
                    if ((uint)tri.C < (uint)vertexCount) verts.Add(tri.C);
                }
                faceCursor = end;
            }
        }

        private void ClassifyMaterials()
        {
            if (materialCount == 0) return;

            PmxMaterialRoleHints? roleHints = null;
            try
            {
                roleHints = PmxMaterialRoleHints.From(model);
            }
            catch
            {
                roleHints = null;
            }

            for (int m = 0; m < materialCount; m++)
            {
                var mat = model.Materials[m];
                var evidence = roleHints is not null ? roleHints.For(m, mat) : default(PmxCharacterParts.Evidence);
                var part = evidence.Part;
                var hintRole = evidence.Role;

                // Use opaque name-based Guess so hidden alpha=0 overlays with facial/eye names keep their semantic role.
                var nameRole = MaterialSemanticClassifier.Guess(mat.Name);
                var enRole = string.IsNullOrWhiteSpace(mat.EnglishName)
                    ? MaterialSemanticRole.Body
                    : MaterialSemanticClassifier.Guess(mat.EnglishName);
                var effectiveNameRole = nameRole != MaterialSemanticRole.Body ? nameRole : enRole;

                bool isSclera = part == CharacterMaterialPart.EyeWhite;
                bool isIris = part == CharacterMaterialPart.Eye && !isSclera;

                bool isEye = part is CharacterMaterialPart.Eye or CharacterMaterialPart.EyeWhite or CharacterMaterialPart.EyeDetail
                    || hintRole == MaterialSemanticRole.Eye
                    || effectiveNameRole == MaterialSemanticRole.Eye;

                bool isEyebrow = hintRole == MaterialSemanticRole.Eyebrow
                    || effectiveNameRole == MaterialSemanticRole.Eyebrow
                    || (part == CharacterMaterialPart.BrowOrLash && hintRole != MaterialSemanticRole.Eyelash && effectiveNameRole != MaterialSemanticRole.Eyelash);

                bool isEyelidOrLash = part == CharacterMaterialPart.Eyelid
                    || hintRole == MaterialSemanticRole.Eyelash
                    || effectiveNameRole == MaterialSemanticRole.Eyelash
                    || (part == CharacterMaterialPart.BrowOrLash && !isEyebrow);

                bool isFace = isEye || isEyebrow || isEyelidOrLash
                    || part is CharacterMaterialPart.Face or CharacterMaterialPart.Mouth or CharacterMaterialPart.Expression or CharacterMaterialPart.HeadOverlay
                    || hintRole == MaterialSemanticRole.Face
                    || effectiveNameRole == MaterialSemanticRole.Face;

                bool isHair = !isFace && (part == CharacterMaterialPart.Hair
                    || hintRole == MaterialSemanticRole.Hair
                    || effectiveNameRole == MaterialSemanticRole.Hair);

                bool isNonHeadBody = !isFace && !isHair && (part is CharacterMaterialPart.UpperBody or CharacterMaterialPart.Leg or CharacterMaterialPart.Foot
                    || effectiveNameRole is MaterialSemanticRole.Cloth or MaterialSemanticRole.Stage);

                if (isIris) irisMaterials.Add(m);
                if (isSclera) scleraMaterials.Add(m);
                if (isEye) eyeMaterials.Add(m);
                if (isEyelidOrLash) eyelidLashMaterials.Add(m);
                if (isEyebrow) eyebrowMaterials.Add(m);
                if (isFace) faceMaterials.Add(m);
                if (isHair) hairMaterials.Add(m);
                if (isNonHeadBody) nonHeadBodyMaterials.Add(m);

                foreach (int v in materialVertices[m])
                {
                    if (isIris) isIrisVertex[v] = true;
                    if (isSclera) isScleraVertex[v] = true;
                    if (isEye) isEyeVertex[v] = true;
                    if (isEyelidOrLash) isEyelidLashVertex[v] = true;
                    if (isEyebrow) isEyebrowVertex[v] = true;
                    if (isFace) isFaceVertex[v] = true;
                    if (isHair) isHairVertex[v] = true;
                    if (isNonHeadBody) isNonHeadBodyVertex[v] = true;
                }
            }
        }

        private void ComputeModelBounds()
        {
            modelMin = new Vector3(float.PositiveInfinity);
            modelMax = new Vector3(float.NegativeInfinity);
            for (int v = 0; v < vertexCount; v++)
            {
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                modelMin = Vector3.Min(modelMin, p);
                modelMax = Vector3.Max(modelMax, p);
                hasModelBounds = true;
            }
            if (!hasModelBounds)
            {
                modelMin = Vector3.Zero;
                modelMax = Vector3.Zero;
            }
        }

        private void IdentifyHeadAndEyeBones()
        {
            if (boneCount == 0) return;

            for (int b = 0; b < boneCount; b++)
            {
                var bone = model.Bones[b];
                if (headBoneIndex < 0 && (IsHeadBoneName(bone.Name) || IsHeadBoneName(bone.EnglishName)))
                    headBoneIndex = b;
                if (IsEyeBoneName(bone.Name) || IsEyeBoneName(bone.EnglishName))
                    eyeBones.Add(b);
                if (IsJawBoneName(bone.Name) || IsJawBoneName(bone.EnglishName))
                    jawBones.Add(b);
            }

            // Fallback 1: common parent of named eye bones.
            if (headBoneIndex < 0 && eyeBones.Count > 0)
            {
                foreach (int eb in eyeBones)
                {
                    int parent = model.Bones[eb].ParentIndex;
                    if ((uint)parent < (uint)boneCount && !eyeBones.Contains(parent))
                    {
                        headBoneIndex = parent;
                        break;
                    }
                }
            }

            // Fallback 2: bone carrying the highest skinning weight across faceMaterials vertices,
            // guarded so a single root bone carrying lower-body vertices is not mistaken for the head bone.
            if (headBoneIndex < 0 && faceMaterials.Count > 0 && vertexCount > 0)
            {
                var faceWeight = new double[boneCount];
                var lowerBodyWeight = new double[boneCount];
                float lowerCutoffY = hasModelBounds ? modelMin.Y + 0.60f * (modelMax.Y - modelMin.Y) : float.NegativeInfinity;

                for (int v = 0; v < vertexCount; v++)
                {
                    var vert = model.Vertices[v];
                    if (vert.BoneIndices is null || vert.BoneWeights is null) continue;
                    bool isFace = isFaceVertex[v];
                    bool isLowerBody = !isFace && hasModelBounds && IsFiniteVec3(vert.Position) && vert.Position.Y < lowerCutoffY;
                    if (!isFace && !isLowerBody) continue;

                    int n = Math.Min(vert.BoneIndices.Count, vert.BoneWeights.Count);
                    for (int k = 0; k < n; k++)
                    {
                        int bi = vert.BoneIndices[k];
                        float bw = vert.BoneWeights[k];
                        if ((uint)bi >= (uint)boneCount || !float.IsFinite(bw) || bw <= 0f) continue;
                        if (isFace) faceWeight[bi] += bw;
                        if (isLowerBody) lowerBodyWeight[bi] += bw;
                    }
                }

                int bestBone = -1;
                double bestScore = 0.0;
                for (int b = 0; b < boneCount; b++)
                {
                    if (faceWeight[b] <= 0.0 || eyeBones.Contains(b)) continue;
                    if (lowerBodyWeight[b] > faceWeight[b] * 0.5) continue;
                    if (faceWeight[b] > bestScore)
                    {
                        bestScore = faceWeight[b];
                        bestBone = b;
                    }
                }
                if (bestBone >= 0) headBoneIndex = bestBone;
            }

            // Fallback 3: highest non-root torso descendant inside top 25% of skeleton Y (only when multiple bones exist).
            if (headBoneIndex < 0 && boneCount > 1 && faceMaterials.Count == 0)
            {
                float minBoneY = float.PositiveInfinity, maxBoneY = float.NegativeInfinity;
                for (int b = 0; b < boneCount; b++)
                {
                    float y = model.Bones[b].Position.Y;
                    if (!float.IsFinite(y)) continue;
                    minBoneY = MathF.Min(minBoneY, y);
                    maxBoneY = MathF.Max(maxBoneY, y);
                }
                if (float.IsFinite(minBoneY) && maxBoneY > minBoneY + 1e-4f)
                {
                    float topY = maxBoneY - 0.25f * (maxBoneY - minBoneY);
                    int bestBone = -1;
                    float bestY = float.NegativeInfinity;
                    for (int b = 0; b < boneCount; b++)
                    {
                        var bone = model.Bones[b];
                        if ((uint)bone.ParentIndex >= (uint)boneCount || bone.ParentIndex == b) continue;
                        if (!IsFiniteVec3(bone.Position) || bone.Position.Y < topY) continue;
                        if (bone.Position.Y > bestY)
                        {
                            bestY = bone.Position.Y;
                            bestBone = b;
                        }
                    }
                    if (bestBone >= 0) headBoneIndex = bestBone;
                }
            }

            // Mark head bone and all cycle-safe descendants, plus explicit eye/jaw bones.
            if (headBoneIndex >= 0)
            {
                headBones.Add(headBoneIndex);
                for (int b = 0; b < boneCount; b++)
                {
                    if (IsBoneDescendantOf(b, headBoneIndex))
                        headBones.Add(b);
                }
            }
            foreach (int eb in eyeBones) headBones.Add(eb);
            foreach (int jb in jawBones) headBones.Add(jb);
        }

        private void RefineIrisMaterialsFromEyeBones()
        {
            // When PmxCharacterParts could not assign CharacterMaterialPart.Eye (e.g. eyeball bones positioned
            // deeper inside the skull than the front cornea), promote eyeMaterials majority-skinned to eyeBones
            // into irisMaterials while keeping head-skinned sclera strictly out of irisMaterials.
            if (irisMaterials.Count > 0 || eyeMaterials.Count == 0 || eyeBones.Count == 0 || vertexCount == 0)
                return;

            foreach (int m in eyeMaterials)
            {
                if (scleraMaterials.Contains(m)) continue;
                var verts = materialVertices[m];
                if (verts.Count == 0) continue;

                double eyeWeightSum = 0.0;
                int validVerts = 0;
                foreach (int v in verts)
                {
                    var vert = model.Vertices[v];
                    if (vert.BoneIndices is null || vert.BoneWeights is null) continue;
                    int maxSlots = vert.WeightType switch
                    {
                        PmxVertexWeightType.Bdef1 => 1,
                        PmxVertexWeightType.Bdef2 or PmxVertexWeightType.Sdef => 2,
                        _ => 4,
                    };
                    int n = Math.Min(maxSlots, Math.Min(vert.BoneIndices.Count, vert.BoneWeights.Count));
                    float totalW = 0f, eyeW = 0f;
                    for (int k = 0; k < n; k++)
                    {
                        int bi = vert.BoneIndices[k];
                        float bw = vert.BoneWeights[k];
                        if ((uint)bi >= (uint)boneCount || !float.IsFinite(bw) || bw <= 0f) continue;
                        totalW += bw;
                        if (eyeBones.Contains(bi)) eyeW += bw;
                    }
                    if (totalW > 0f)
                    {
                        eyeWeightSum += eyeW / totalW;
                        validVerts++;
                    }
                }

                if (validVerts > 0 && eyeWeightSum / validVerts > 0.5)
                {
                    irisMaterials.Add(m);
                    foreach (int v in verts)
                        isIrisVertex[v] = true;
                }
            }
        }

        private void ComputeIrisSideVertexCounts()
        {
            irisLeftVertexCount = 0;
            irisRightVertexCount = 0;
            if (irisMaterials.Count == 0 || vertexCount == 0) return;

            float splitX = hasDistinctEyes ? 0.5f * (leftEyeCenter.X + rightEyeCenter.X) : headCenterX;
            for (int v = 0; v < vertexCount; v++)
            {
                if (!isIrisVertex[v]) continue;
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                if (p.X >= splitX) irisLeftVertexCount++;
                else irisRightVertexCount++;
            }
        }

        private bool IsBoneDescendantOf(int boneIndex, int ancestorIndex)
        {
            int current = boneIndex;
            for (int step = 0; step < boneCount && (uint)current < (uint)boneCount; step++)
            {
                if (current == ancestorIndex) return true;
                int parent = model.Bones[current].ParentIndex;
                if (parent == current) break;
                current = parent;
            }
            return false;
        }

        private bool TryGetStandingHeadFloorY(out float floorY)
        {
            floorY = float.NegativeInfinity;
            if (headBoneIndex < 0 || (uint)headBoneIndex >= (uint)boneCount)
                return false;
            var headPos = model.Bones[headBoneIndex].Position;
            if (!IsFiniteVec3(headPos) || headPos.Y <= 2.0f)
                return false;
            float modelHeight = hasModelBounds ? MathF.Max(0f, modelMax.Y - modelMin.Y) : 0f;
            floorY = headPos.Y - MathF.Max(4.0f, 0.35f * modelHeight);
            return true;
        }

        private static bool IsCollapsedOrBelowStandingHeadFloor(Vector3 p, bool hasFloor, float floorY) =>
            hasFloor && (p.LengthSquared() < 1e-4f || p.Y < floorY);

        private void ComputeHeadEyeAndMouthGeometry(List<List<(int LeafIndex, float Weight)>>[] staticBranches)
        {
            // Collect panel 1/2/3 position vertices as purely geometric facial anchors (works even with unnamed materials/bones).
            var panelFaceVerts = new HashSet<int>();
            var panelBrowVerts = new HashSet<int>();
            var panelEyeVerts = new HashSet<int>();
            var panelMouthVerts = new HashSet<int>();
            for (int i = 0; i < morphCount; i++)
            {
                byte panel = model.Morphs[i].ControlPanel;
                if (panel is not (1 or 2 or 3)) continue;
                foreach (var branch in staticBranches[i])
                {
                    foreach (var (leafIdx, w) in branch)
                    {
                        var leaf = model.Morphs[leafIdx];
                        if (leaf.Type != PmxMorphType.Position || leaf.PositionOffsets is null) continue;
                        foreach (var po in leaf.PositionOffsets)
                        {
                            if ((uint)po.VertexIndex >= (uint)vertexCount || !IsFiniteVec3(po.Position)) continue;
                            if ((po.Position * w).LengthSquared() <= ZeroLengthSqEps) continue;
                            panelFaceVerts.Add(po.VertexIndex);
                            if (panel == 1) panelBrowVerts.Add(po.VertexIndex);
                            else if (panel == 2) panelEyeVerts.Add(po.VertexIndex);
                            else if (panel == 3) panelMouthVerts.Add(po.VertexIndex);
                        }
                    }
                }
            }

            // On standing characters whose head bone sits well above world origin, ignore rest-pose overlay vertices
            // collapsed at world origin (0,0,0) or parked far below the head bone so they never drag headMin.Y to 0.
            bool hasHeadFloor = TryGetStandingHeadFloorY(out float headFloorY);

            // Build initial head vertex bounding box from faceMaterials, headBone non-hair vertices, and panel 1-3 anchors.
            headMin = new Vector3(float.PositiveInfinity);
            headMax = new Vector3(float.NegativeInfinity);
            int headBoxSamples = 0;

            void IncludeInHeadBox(int v, bool filterStandingFloor)
            {
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) return;
                if (filterStandingFloor && IsCollapsedOrBelowStandingHeadFloor(p, hasHeadFloor, headFloorY))
                    return;
                headMin = Vector3.Min(headMin, p);
                headMax = Vector3.Max(headMax, p);
                headBoxSamples++;
            }

            for (int v = 0; v < vertexCount; v++)
            {
                if (isFaceVertex[v]) IncludeInHeadBox(v, filterStandingFloor: true);
            }

            foreach (int v in panelFaceVerts)
            {
                if (!isNonHeadBodyVertex[v]) IncludeInHeadBox(v, filterStandingFloor: true);
            }

            if (headBoxSamples == 0 && hasHeadFloor)
            {
                // Fallback if every face/panel vertex sat below headFloorY (e.g. unusually offset head-only prop).
                for (int v = 0; v < vertexCount; v++)
                {
                    if (isFaceVertex[v]) IncludeInHeadBox(v, filterStandingFloor: false);
                }
                foreach (int v in panelFaceVerts)
                {
                    if (!isNonHeadBodyVertex[v]) IncludeInHeadBox(v, filterStandingFloor: false);
                }
            }

            if (headBoneIndex >= 0 && vertexCount > 0)
            {
                float headBoneY = IsFiniteVec3(model.Bones[headBoneIndex].Position)
                    ? model.Bones[headBoneIndex].Position.Y
                    : (headBoxSamples > 0 ? headMin.Y : modelMin.Y);
                float modelSpanY = hasModelBounds ? MathF.Max(modelMax.Y - modelMin.Y, 0.1f) : 1.0f;
                float minAllowedY = headBoneY - 0.15f * modelSpanY;

                for (int v = 0; v < vertexCount; v++)
                {
                    if (isHairVertex[v] || isNonHeadBodyVertex[v]) continue;
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p) || p.Y < minAllowedY) continue;
                    if (GetDirectHeadOrEyeBoneWeight(v) >= 0.5f)
                        IncludeInHeadBox(v, filterStandingFloor: true);
                }
            }

            // Fallback: top 25% of model Y bounds on synthetic rigs with no named head bone / face materials / facial morphs.
            if (headBoxSamples == 0 && hasModelBounds && vertexCount > 0)
            {
                float modelSpanY = modelMax.Y - modelMin.Y;
                float cutoffY = modelMax.Y - 0.25f * modelSpanY;
                for (int v = 0; v < vertexCount; v++)
                {
                    var p = model.Vertices[v].Position;
                    if (IsFiniteVec3(p) && p.Y >= cutoffY)
                        IncludeInHeadBox(v, filterStandingFloor: false);
                }
            }

            hasHeadBounds = headBoxSamples > 0;
            if (!hasHeadBounds)
            {
                headMin = modelMin;
                headMax = modelMax;
            }

            // Compute eye centers (priority: eyeMaterials -> eyeBones -> panelEyeVerts -> head bbox fallback).
            ComputeEyeGeometry(panelEyeVerts, hasHeadFloor, headFloorY);

            // If head bbox came ONLY from eye materials/bones (tiny Y extent relative to eye separation), expand to full head proportions.
            if (hasHeadBounds && eyeSeparationX > 1e-4f)
            {
                float curSpanY = headMax.Y - headMin.Y;
                if (curSpanY < eyeSeparationX * 1.2f)
                {
                    headMin = Vector3.Min(headMin, new Vector3(
                        eyeCenter.X - 1.8f * eyeSeparationX,
                        eyeCenterY - 1.8f * eyeSeparationX,
                        eyeCenter.Z - 0.5f * eyeSeparationX));
                    headMax = Vector3.Max(headMax, new Vector3(
                        eyeCenter.X + 1.8f * eyeSeparationX,
                        eyeCenterY + 1.6f * eyeSeparationX,
                        eyeCenter.Z + 2.2f * eyeSeparationX));
                }
            }

            headWidth = MathF.Max(headMax.X - headMin.X, MathF.Max(eyeSeparationX * 2.0f, 0.2f));
            headHeight = MathF.Max(headMax.Y - headMin.Y, MathF.Max(headWidth * 0.6f, 0.2f));
            headDepth = MathF.Max(headMax.Z - headMin.Z, MathF.Max(headWidth * 0.5f, 0.2f));
            headCenterX = hasDistinctEyes ? eyeCenter.X : 0.5f * (headMin.X + headMax.X);

            float padX = MathF.Max(headWidth * 0.15f, 0.05f);
            float padYBottom = MathF.Max(headHeight * 0.12f, 0.05f);
            float padYTop = MathF.Max(headHeight * 0.25f, 0.05f);
            float padZ = MathF.Max(headDepth * 0.20f, 0.05f);
            paddedHeadMin = new Vector3(headMin.X - padX, headMin.Y - padYBottom, headMin.Z - padZ);
            paddedHeadMax = new Vector3(headMax.X + padX, headMax.Y + padYTop, headMax.Z + padZ);

            // Refine head forward axis from face/eye normals or eye-to-head-center offset (default -Z in MMD).
            ComputeHeadForwardAxis();

            // Compute eyebrow Y anchor from eyebrow materials (fallback to panel-1 brow morph vertices).
            ComputeEyebrowAndEyelidAnchors(panelBrowVerts, hasHeadFloor, headFloorY);

            // Compute mouth Y anchor if panel-3 mouth morphs exist.
            if (panelMouthVerts.Count > 0)
            {
                double sumY = 0;
                int count = 0;
                foreach (int v in panelMouthVerts)
                {
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p) || IsCollapsedOrBelowStandingHeadFloor(p, hasHeadFloor, headFloorY)) continue;
                    sumY += p.Y;
                    count++;
                }
                if (count == 0 && hasHeadFloor)
                {
                    foreach (int v in panelMouthVerts)
                    {
                        var p = model.Vertices[v].Position;
                        if (!IsFiniteVec3(p)) continue;
                        sumY += p.Y;
                        count++;
                    }
                }
                if (count > 0)
                {
                    mouthCenterY = (float)(sumY / count);
                    hasMouthAnchor = true;
                }
            }
        }

        private void ComputeEyebrowAndEyelidAnchors(HashSet<int> panelBrowVerts, bool hasHeadFloor, float headFloorY)
        {
            double browSumY = 0;
            int browCount = 0;
            for (int v = 0; v < vertexCount; v++)
            {
                if (!isEyebrowVertex[v]) continue;
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p) || IsCollapsedOrBelowStandingHeadFloor(p, hasHeadFloor, headFloorY)) continue;
                browSumY += p.Y;
                browCount++;
            }
            if (browCount == 0 && hasHeadFloor)
            {
                for (int v = 0; v < vertexCount; v++)
                {
                    if (!isEyebrowVertex[v]) continue;
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p)) continue;
                    browSumY += p.Y;
                    browCount++;
                }
            }
            if (browCount == 0 && panelBrowVerts.Count > 0)
            {
                foreach (int v in panelBrowVerts)
                {
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p) || IsCollapsedOrBelowStandingHeadFloor(p, hasHeadFloor, headFloorY)) continue;
                    browSumY += p.Y;
                    browCount++;
                }
                if (browCount == 0 && hasHeadFloor)
                {
                    foreach (int v in panelBrowVerts)
                    {
                        var p = model.Vertices[v].Position;
                        if (!IsFiniteVec3(p)) continue;
                        browSumY += p.Y;
                        browCount++;
                    }
                }
            }
            if (browCount > 0)
            {
                float avgBrowY = (float)(browSumY / browCount);
                if (avgBrowY > eyeCenterY + eyeRadius * 0.25f)
                {
                    eyebrowCenterY = avgBrowY;
                    hasEyebrowAnchor = true;
                }
            }

            if (eyelidLashMaterials.Count > 0)
            {
                float maxEyeDist = MathF.Max(eyeSeparationX * 1.5f, eyeRadius * 4.0f);
                double lidSumY = 0;
                int lidCount = 0;
                for (int v = 0; v < vertexCount; v++)
                {
                    if (!isEyelidLashVertex[v]) continue;
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p) || IsCollapsedOrBelowStandingHeadFloor(p, hasHeadFloor, headFloorY)) continue;
                    if (Vector3.Distance(p, eyeCenter) > maxEyeDist) continue;
                    lidSumY += p.Y;
                    lidCount++;
                }
                if (lidCount > 0)
                {
                    eyelidLashMeanY = (float)(lidSumY / lidCount);
                    hasEyelidLashAnchor = true;
                }
            }
        }

        private void ComputeEyeGeometry(HashSet<int> panelEyeVerts, bool hasHeadFloor, float headFloorY)
        {
            var eyeVertList = new List<Vector3>();
            for (int v = 0; v < vertexCount; v++)
            {
                if (!isEyeVertex[v]) continue;
                var p = model.Vertices[v].Position;
                if (IsFiniteVec3(p) && !IsCollapsedOrBelowStandingHeadFloor(p, hasHeadFloor, headFloorY))
                    eyeVertList.Add(p);
            }
            if (eyeVertList.Count == 0 && hasHeadFloor)
            {
                for (int v = 0; v < vertexCount; v++)
                {
                    if (isEyeVertex[v] && IsFiniteVec3(model.Vertices[v].Position))
                        eyeVertList.Add(model.Vertices[v].Position);
                }
            }

            if (eyeVertList.Count > 0)
            {
                EstimateEyesFromPoints(eyeVertList);
                return;
            }

            // Priority 2: named eye bones.
            Vector3? leftBonePos = null, rightBonePos = null;
            foreach (int eb in eyeBones)
            {
                var bone = model.Bones[eb];
                if (!IsFiniteVec3(bone.Position)) continue;
                if (IsLeftEyeBoneName(bone.Name) || IsLeftEyeBoneName(bone.EnglishName))
                    leftBonePos ??= bone.Position;
                else if (IsRightEyeBoneName(bone.Name) || IsRightEyeBoneName(bone.EnglishName))
                    rightBonePos ??= bone.Position;
            }
            if (leftBonePos is Vector3 l && rightBonePos is Vector3 r)
            {
                leftEyeCenter = l;
                rightEyeCenter = r;
                eyeCenter = 0.5f * (l + r);
                eyeCenterY = eyeCenter.Y;
                eyeSeparationX = MathF.Abs(l.X - r.X);
                hasDistinctEyes = eyeSeparationX > 1e-4f;
                eyeRadius = MathF.Max(eyeSeparationX * 0.25f, 0.05f);
                eyeMaxY = eyeCenterY + eyeRadius;
                return;
            }

            // Priority 3: panel 2 (eye) morph vertices.
            if (panelEyeVerts.Count > 0)
            {
                var panelPts = new List<Vector3>(panelEyeVerts.Count);
                foreach (int v in panelEyeVerts)
                {
                    var p = model.Vertices[v].Position;
                    if (IsFiniteVec3(p) && !IsCollapsedOrBelowStandingHeadFloor(p, hasHeadFloor, headFloorY))
                        panelPts.Add(p);
                }
                if (panelPts.Count == 0 && hasHeadFloor)
                {
                    foreach (int v in panelEyeVerts)
                    {
                        var p = model.Vertices[v].Position;
                        if (IsFiniteVec3(p)) panelPts.Add(p);
                    }
                }
                if (panelPts.Count > 0)
                {
                    EstimateEyesFromPoints(panelPts);
                    return;
                }
            }

            // Priority 4: head bounding box upper-middle fallback.
            float hW = MathF.Max(headMax.X - headMin.X, 0.2f);
            float hH = MathF.Max(headMax.Y - headMin.Y, 0.2f);
            float cx = 0.5f * (headMin.X + headMax.X);
            eyeCenterY = headMin.Y + 0.55f * hH;
            eyeSeparationX = 0.35f * hW;
            eyeCenter = new Vector3(cx, eyeCenterY, headMin.Z);
            leftEyeCenter = new Vector3(cx + 0.5f * eyeSeparationX, eyeCenterY, headMin.Z);
            rightEyeCenter = new Vector3(cx - 0.5f * eyeSeparationX, eyeCenterY, headMin.Z);
            hasDistinctEyes = true;
            eyeRadius = MathF.Max(0.25f * eyeSeparationX, 0.08f * hH);
            eyeMaxY = eyeCenterY + eyeRadius;
        }

        private void EstimateEyesFromPoints(List<Vector3> pts)
        {
            Vector3 sum = Vector3.Zero;
            float maxY = float.NegativeInfinity;
            for (int i = 0; i < pts.Count; i++)
            {
                sum += pts[i];
                if (pts[i].Y > maxY) maxY = pts[i].Y;
            }
            eyeCenter = sum / pts.Count;
            eyeCenterY = eyeCenter.Y;
            eyeMaxY = float.IsFinite(maxY) ? maxY : eyeCenterY;

            float splitX = hasHeadBounds ? 0.5f * (headMin.X + headMax.X) : eyeCenter.X;
            if (MathF.Abs(splitX - eyeCenter.X) > MathF.Max((headMax.X - headMin.X) * 0.25f, 0.1f))
                splitX = eyeCenter.X;

            Vector3 sumL = Vector3.Zero, sumR = Vector3.Zero;
            int cntL = 0, cntR = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                if (pts[i].X >= splitX) { sumL += pts[i]; cntL++; }
                else { sumR += pts[i]; cntR++; }
            }

            if (cntL > 0 && cntR > 0)
            {
                leftEyeCenter = sumL / cntL;
                rightEyeCenter = sumR / cntR;
                eyeSeparationX = MathF.Abs(leftEyeCenter.X - rightEyeCenter.X);

                double sumDist = 0;
                for (int i = 0; i < pts.Count; i++)
                {
                    var c = pts[i].X >= splitX ? leftEyeCenter : rightEyeCenter;
                    sumDist += Vector3.Distance(pts[i], c);
                }
                eyeRadius = MathF.Max((float)(sumDist / pts.Count), MathF.Max(eyeSeparationX * 0.15f, 0.02f));
                hasDistinctEyes = eyeSeparationX > eyeRadius * 0.75f;
                if (hasDistinctEyes)
                {
                    eyeCenter = 0.5f * (leftEyeCenter + rightEyeCenter);
                    eyeCenterY = eyeCenter.Y;
                }
            }
            else
            {
                leftEyeCenter = eyeCenter;
                rightEyeCenter = eyeCenter;
                double sumDist = 0;
                for (int i = 0; i < pts.Count; i++) sumDist += Vector3.Distance(pts[i], eyeCenter);
                eyeRadius = MathF.Max((float)(sumDist / pts.Count), 0.05f);
                eyeSeparationX = hasHeadBounds ? MathF.Max(0.35f * (headMax.X - headMin.X), eyeRadius * 2f) : eyeRadius * 2f;
                hasDistinctEyes = false;
            }
        }

        private void ComputeHeadForwardAxis()
        {
            Vector3 normalSum = Vector3.Zero;
            int normalCount = 0;
            for (int v = 0; v < vertexCount; v++)
            {
                if (!isEyeVertex[v] && !isFaceVertex[v]) continue;
                var n = model.Vertices[v].Normal;
                if (!IsFiniteVec3(n) || n.LengthSquared() < 1e-6f) continue;
                normalSum += Vector3.Normalize(n);
                normalCount++;
            }

            if (normalCount > 0)
            {
                var avgN = normalSum / normalCount;
                if (avgN.Length() > 0.35f && MathF.Abs(avgN.Z) > MathF.Abs(avgN.X) && MathF.Abs(avgN.Z) > MathF.Abs(avgN.Y))
                {
                    headForward = Vector3.Normalize(new Vector3(0f, 0f, avgN.Z));
                    return;
                }
            }

            if (hasHeadBounds)
            {
                float headCenterZ = 0.5f * (headMin.Z + headMax.Z);
                float dz = eyeCenter.Z - headCenterZ;
                if (MathF.Abs(dz) > 0.05f * MathF.Max(headMax.Z - headMin.Z, 1e-3f))
                {
                    headForward = dz < 0f ? -Vector3.UnitZ : Vector3.UnitZ;
                    return;
                }
            }

            headForward = -Vector3.UnitZ;
        }

        private void ComputeHeadVertexCount()
        {
            if (vertexCount == 0)
            {
                headVertexCount = 0;
                return;
            }

            int count = 0;
            float lowerGuardY = headMin.Y - headHeight * 0.5f;
            for (int v = 0; v < vertexCount; v++)
            {
                if (isFaceVertex[v])
                {
                    count++;
                    continue;
                }
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                if (hasHeadBounds && InsideBox(p, headMin, headMax))
                {
                    count++;
                    continue;
                }
                if (headBones.Count > 0 && p.Y >= lowerGuardY && !isNonHeadBodyVertex[v] && GetHeadBoneWeight(v) >= 0.25f)
                    count++;
            }
            headVertexCount = Math.Max(1, count);
        }

        private float GetDirectHeadOrEyeBoneWeight(int vertexIndex)
        {
            if (headBoneIndex < 0 && eyeBones.Count == 0) return 0f;
            var vert = model.Vertices[vertexIndex];
            if (vert.BoneIndices is null || vert.BoneWeights is null) return 0f;
            int n = Math.Min(vert.BoneIndices.Count, vert.BoneWeights.Count);
            float sum = 0f;
            for (int k = 0; k < n; k++)
            {
                int bi = vert.BoneIndices[k];
                float bw = vert.BoneWeights[k];
                if (!float.IsFinite(bw) || bw <= 0f) continue;
                if (bi == headBoneIndex || eyeBones.Contains(bi) || jawBones.Contains(bi))
                    sum += bw;
            }
            return sum;
        }

        private float GetHeadBoneWeight(int vertexIndex)
        {
            if (headBones.Count == 0) return 0f;
            var vert = model.Vertices[vertexIndex];
            if (vert.BoneIndices is null || vert.BoneWeights is null) return 0f;
            int n = Math.Min(vert.BoneIndices.Count, vert.BoneWeights.Count);
            float sum = 0f;
            for (int k = 0; k < n; k++)
            {
                int bi = vert.BoneIndices[k];
                float bw = vert.BoneWeights[k];
                if (!float.IsFinite(bw) || bw <= 0f) continue;
                if (headBones.Contains(bi)) sum += bw;
            }
            return sum;
        }

        private MorphRawData AnalyzeMorphGeometryAndRisks(
            int morphIndex,
            List<List<(int LeafIndex, float Weight)>> branches)
        {
            var posVerts = new HashSet<int>();
            var uvVerts = new HashSet<int>();
            var affectedMaterials = new HashSet<int>();
            var affectedBones = new HashSet<int>();

            bool hasMaterialEffect = false;
            bool hasUvEffect = false;
            bool hasBoneEffect = false;
            bool hasAllMaterialsTarget = false;
            bool hasDeformedHeadPos = false;
            Vector3 deformedHeadPosWeightedSum = Vector3.Zero;
            float deformedHeadAbsXWeightedSum = 0f;
            float deformedHeadWeightSum = 0f;
            bool hasPupilScaleRisk = false;
            bool hasEyeWidenRisk = false;
            bool hasEyeOverlayOrSwapRisk = false;
            bool hasNonEyeVerticalEyelidMotion = false;

            Dictionary<int, Vector3>? primaryPosDeltas = null;
            Dictionary<int, Vector2>? primaryUvDeltas = null;
            Vector3 bestDominantDisp = Vector3.Zero;
            float bestDominantLenSq = -1f;
            float bestBranchEnergy = -1f;

            var morphPanel = model.Morphs[morphIndex].ControlPanel;

            for (int b = 0; b < branches.Count; b++)
            {
                var branch = branches[b];
                var branchPos = new Dictionary<int, Vector3>();
                var branchUv = new Dictionary<int, Vector2>();
                var branchAnyUvVerts = new HashSet<int>();
                var branchMatOffsets = new List<(PmxMorph.MaterialOffset Offset, float Weight)>();

                for (int k = 0; k < branch.Count; k++)
                {
                    var (leafIdx, w) = branch[k];
                    var leaf = model.Morphs[leafIdx];

                    switch (leaf.Type)
                    {
                        case PmxMorphType.Position:
                            if (leaf.PositionOffsets is not null)
                            {
                                foreach (var po in leaf.PositionOffsets)
                                {
                                    if ((uint)po.VertexIndex >= (uint)vertexCount || !IsFiniteVec3(po.Position)) continue;
                                    var d = po.Position * w;
                                    if (!IsFiniteVec3(d) || d.LengthSquared() <= ZeroLengthSqEps) continue;
                                    branchPos[po.VertexIndex] = branchPos.TryGetValue(po.VertexIndex, out var cur) ? cur + d : d;
                                }
                            }
                            break;

                        case PmxMorphType.Uv:
                            if (leaf.UvOffsets is not null)
                            {
                                foreach (var uo in leaf.UvOffsets)
                                {
                                    if ((uint)uo.VertexIndex >= (uint)vertexCount || !IsFiniteVec4(uo.Uv)) continue;
                                    var duv = new Vector2(uo.Uv.X, uo.Uv.Y) * w;
                                    if (!IsFiniteVec2(duv) || duv.LengthSquared() <= ZeroLengthSqEps) continue;
                                    hasUvEffect = true;
                                    branchAnyUvVerts.Add(uo.VertexIndex);
                                    branchUv[uo.VertexIndex] = branchUv.TryGetValue(uo.VertexIndex, out var cur) ? cur + duv : duv;
                                }
                            }
                            break;

                        case PmxMorphType.AdditionalUv1:
                        case PmxMorphType.AdditionalUv2:
                        case PmxMorphType.AdditionalUv3:
                        case PmxMorphType.AdditionalUv4:
                            if (leaf.UvOffsets is not null)
                            {
                                foreach (var uo in leaf.UvOffsets)
                                {
                                    if ((uint)uo.VertexIndex >= (uint)vertexCount || !IsFiniteVec4(uo.Uv)) continue;
                                    var d4 = uo.Uv * w;
                                    if (!IsFiniteVec4(d4) || d4.LengthSquared() <= ZeroLengthSqEps) continue;
                                    hasUvEffect = true;
                                    branchAnyUvVerts.Add(uo.VertexIndex);
                                }
                            }
                            break;

                        case PmxMorphType.Material:
                            if (leaf.MaterialOffsets is not null && leaf.MaterialOffsets.Count > 0)
                            {
                                hasMaterialEffect = true;
                                foreach (var mo in leaf.MaterialOffsets)
                                {
                                    if (mo.MaterialIndex == -1)
                                    {
                                        hasAllMaterialsTarget = true;
                                        branchMatOffsets.Add((mo, w));
                                    }
                                    else if ((uint)mo.MaterialIndex < (uint)materialCount)
                                    {
                                        affectedMaterials.Add(mo.MaterialIndex);
                                        branchMatOffsets.Add((mo, w));
                                    }
                                }
                            }
                            break;

                        case PmxMorphType.Bone:
                            if (leaf.BoneOffsets is not null && leaf.BoneOffsets.Count > 0)
                            {
                                foreach (var bo in leaf.BoneOffsets)
                                {
                                    if ((uint)bo.BoneIndex >= (uint)boneCount) continue;
                                    if (!IsFiniteVec3(bo.Position) || !IsFiniteQuat(bo.Rotation)) continue;
                                    bool moves = (bo.Position * w).LengthSquared() > ZeroLengthSqEps
                                        || MathF.Abs(MathF.Abs(Math.Clamp(bo.Rotation.W, -1f, 1f)) - 1f) > 1e-6f;
                                    if (moves)
                                    {
                                        hasBoneEffect = true;
                                        affectedBones.Add(bo.BoneIndex);
                                    }
                                }
                            }
                            break;
                    }
                }

                // Prune near-zero net position / UV entries in this branch.
                var prunedPos = new Dictionary<int, Vector3>(branchPos.Count);
                Vector3 dispSum = Vector3.Zero;
                float branchEnergy = 0f;
                foreach (var (v, d) in branchPos)
                {
                    float lenSq = d.LengthSquared();
                    if (lenSq <= ZeroLengthSqEps) continue;
                    float len = MathF.Sqrt(lenSq);
                    prunedPos[v] = d;
                    posVerts.Add(v);
                    dispSum += d;
                    branchEnergy += len;
                    if (hasHeadBounds)
                    {
                        var p = model.Vertices[v].Position;
                        if (IsFiniteVec3(p))
                        {
                            var deformed = p + d;
                            if (IsFiniteVec3(deformed) && InsideBox(deformed, paddedHeadMin, paddedHeadMax))
                            {
                                hasDeformedHeadPos = true;
                                deformedHeadPosWeightedSum += deformed * len;
                                deformedHeadAbsXWeightedSum += MathF.Abs(deformed.X - headCenterX) * len;
                                deformedHeadWeightSum += len;
                            }
                        }
                    }
                }

                var prunedUv = new Dictionary<int, Vector2>(branchUv.Count);
                foreach (var (v, duv) in branchUv)
                {
                    if (duv.LengthSquared() <= ZeroLengthSqEps) continue;
                    prunedUv[v] = duv;
                    uvVerts.Add(v);
                }
                foreach (int v in branchAnyUvVerts) uvVerts.Add(v);

                if (prunedPos.Count > 0)
                {
                    var meanDisp = dispSum / prunedPos.Count;
                    float lenSq = meanDisp.LengthSquared();
                    if (lenSq > bestDominantLenSq)
                    {
                        bestDominantLenSq = lenSq;
                        bestDominantDisp = meanDisp;
                    }
                }

                if (branchEnergy > bestBranchEnergy || primaryPosDeltas is null)
                {
                    bestBranchEnergy = branchEnergy;
                    primaryPosDeltas = prunedPos;
                    primaryUvDeltas = prunedUv;
                }

                // Evaluate per-branch eye risks so opposite Flip slots never cancel out.
                EvaluateBranchEyeRisks(
                    morphPanel,
                    prunedPos,
                    prunedUv,
                    branchMatOffsets,
                    ref hasPupilScaleRisk,
                    ref hasEyeWidenRisk,
                    ref hasEyeOverlayOrSwapRisk,
                    ref hasNonEyeVerticalEyelidMotion);
            }

            primaryPosDeltas ??= new Dictionary<int, Vector3>();
            primaryUvDeltas ??= new Dictionary<int, Vector2>();

            var expandedVerts = new HashSet<int>(posVerts);
            expandedVerts.UnionWith(uvVerts);

            // Compute aggregate kinematic statistics for mouth/region classification.
            float totalPosEnergy = 0f, sumAbsX = 0f, sumAbsY = 0f, sumAbsFwd = 0f;
            float weightedAbsX = 0f, weightSum = 0f;
            float restMinY = float.PositiveInfinity, restMaxY = float.NegativeInfinity;
            float defMinY = float.PositiveInfinity, defMaxY = float.NegativeInfinity;
            float maxAbsDeltaY = 0f;

            int eyeMatVertCount = 0, eyelidLashVertCount = 0, eyebrowVertCount = 0;

            foreach (var (v, d) in primaryPosDeltas)
            {
                float len = d.Length();
                totalPosEnergy += len;
                sumAbsX += MathF.Abs(d.X);
                sumAbsY += MathF.Abs(d.Y);
                sumAbsFwd += MathF.Abs(Vector3.Dot(d, headForward));
                maxAbsDeltaY = MathF.Max(maxAbsDeltaY, MathF.Abs(d.Y));

                var p = model.Vertices[v].Position;
                if (IsFiniteVec3(p))
                {
                    weightedAbsX += MathF.Abs(p.X - headCenterX) * len;
                    weightSum += len;
                    restMinY = MathF.Min(restMinY, p.Y);
                    restMaxY = MathF.Max(restMaxY, p.Y);
                    float dy = p.Y + d.Y;
                    defMinY = MathF.Min(defMinY, dy);
                    defMaxY = MathF.Max(defMaxY, dy);
                }
            }

            foreach (int v in expandedVerts)
            {
                if (isEyeVertex[v]) eyeMatVertCount++;
                if (isEyelidLashVertex[v]) eyelidLashVertCount++;
                if (isEyebrowVertex[v]) eyebrowVertCount++;
            }

            float openingDelta = float.IsFinite(restMinY) && float.IsFinite(defMinY)
                ? MathF.Abs((defMaxY - defMinY) - (restMaxY - restMinY))
                : 0f;
            float verticalOpening = MathF.Max(openingDelta, maxAbsDeltaY);
            float meanAbsX = weightSum > 0f ? weightedAbsX / weightSum : ComputeUnweightedMeanAbsX(expandedVerts);

            float eyeMatFrac = expandedVerts.Count > 0 ? (float)eyeMatVertCount / expandedVerts.Count : 0f;
            float eyelidLashFrac = expandedVerts.Count > 0 ? (float)eyelidLashVertCount / expandedVerts.Count : 0f;
            float eyebrowFrac = expandedVerts.Count > 0 ? (float)eyebrowVertCount / expandedVerts.Count : 0f;

            var raw = new MorphRawData
            {
                Index = morphIndex,
                PositionVertices = posVerts,
                UvVertices = uvVerts,
                ExpandedVertices = expandedVerts,
                AffectedMaterials = affectedMaterials,
                AffectedBones = affectedBones,
                PrimaryPosDeltas = primaryPosDeltas,
                PrimaryUvDeltas = primaryUvDeltas,
                DominantDisplacement = bestDominantDisp,
                HasMaterialEffect = hasMaterialEffect,
                HasUvEffect = hasUvEffect,
                HasBoneEffect = hasBoneEffect,
                HasAllMaterialsTarget = hasAllMaterialsTarget,
                HasDeformedHeadPos = hasDeformedHeadPos,
                DeformedHeadCentroid = deformedHeadWeightSum > 0f ? deformedHeadPosWeightedSum / deformedHeadWeightSum : Vector3.Zero,
                DeformedHeadMeanAbsX = deformedHeadWeightSum > 0f ? deformedHeadAbsXWeightedSum / deformedHeadWeightSum : 0f,
                HasPupilScaleRisk = hasPupilScaleRisk,
                HasEyeWidenRisk = hasEyeWidenRisk,
                HasEyeOverlayOrSwapRisk = hasEyeOverlayOrSwapRisk,
                HasNonEyeVerticalEyelidMotion = hasNonEyeVerticalEyelidMotion,
                MeanAbsX = meanAbsX,
                TotalPosEnergy = totalPosEnergy,
                SumAbsDeltaX = sumAbsX,
                SumAbsDeltaY = sumAbsY,
                SumAbsForward = sumAbsFwd,
                VerticalOpening = verticalOpening,
                EyeMaterialVertexFraction = eyeMatFrac,
                EyelidLashVertexFraction = eyelidLashFrac,
                EyebrowVertexFraction = eyebrowFrac,
            };

            raw.IsHeadRelevant = DetermineIsHeadRelevant(raw);
            raw.CoarseRegion = DetermineCoarseRegion(raw, morphPanel);
            return raw;
        }

        private void EvaluateBranchEyeRisks(
            byte morphPanel,
            Dictionary<int, Vector3> posDeltas,
            Dictionary<int, Vector2> uvDeltas,
            List<(PmxMorph.MaterialOffset Offset, float Weight)> matOffsets,
            ref bool hasPupilScaleRisk,
            ref bool hasEyeWidenRisk,
            ref bool hasEyeOverlayOrSwapRisk,
            ref bool hasNonEyeVerticalEyelidMotion)
        {
            // 1. Position-based eye checks.
            if (posDeltas.Count > 0)
            {
                var irisMatPos = new List<(int Vertex, Vector3 Delta)>();
                var scleraMatPos = new List<(int Vertex, Vector3 Delta)>();
                var eyeMatPos = new List<(int Vertex, Vector3 Delta)>();
                var nonEyePos = new List<(int Vertex, Vector3 Delta)>();
                float nonEyeAbsY = 0f, nonEyeTotalLen = 0f;

                foreach (var (v, d) in posDeltas)
                {
                    if (isIrisVertex[v])
                        irisMatPos.Add((v, d));
                    if (isScleraVertex[v])
                        scleraMatPos.Add((v, d));

                    if (isEyeVertex[v])
                    {
                        eyeMatPos.Add((v, d));
                    }
                    else
                    {
                        nonEyePos.Add((v, d));
                        nonEyeAbsY += MathF.Abs(d.Y);
                        nonEyeTotalLen += d.Length();
                    }
                }

                bool branchNonEyeVerticalEyelid = nonEyePos.Count >= 3 && nonEyeTotalLen > 1e-6f && nonEyeAbsY / nonEyeTotalLen >= 0.45f;
                if (branchNonEyeVerticalEyelid)
                    hasNonEyeVerticalEyelidMotion = true;

                // Pupil radial scaling: when CharacterMaterialPart.Eye (or eye-bone-skinned) iris materials exist
                // (separating iris from sclera EyeWhite and highlight EyeDetail), evaluate strictly on irisMaterials
                // so subtle eyelid-adjacent sclera shifts never false-trigger; fall back to eyeMaterials / eye-region
                // on merged-face or synthetic rigs with spatial eye-socket and vertical eyelid-closure guards.
                bool branchPupilScale = false;
                if (irisMaterials.Count > 0)
                {
                    if (irisMatPos.Count >= 3 && DetectPositionRadialPupilScale(
                        irisMatPos,
                        allowHorizontalSlit: true,
                        requireStrong2DCollapse: false,
                        enforceEyeBand: false,
                        enforceEyeSocket: false,
                        guardIrisEyelidFringe: branchNonEyeVerticalEyelid))
                        branchPupilScale = true;
                }
                else if (eyeMatPos.Count >= 3)
                {
                    bool verticalBlink = IsDominantVerticalEyelidClosure(posDeltas, eyeMatPos);
                    if (DetectPositionRadialPupilScale(
                        eyeMatPos,
                        allowHorizontalSlit: true,
                        requireStrong2DCollapse: verticalBlink,
                        enforceEyeBand: true,
                        enforceEyeSocket: false,
                        guardIrisEyelidFringe: false))
                        branchPupilScale = true;
                }
                else if (eyeMaterials.Count == 0 && (morphPanel == 2 || AreVerticesNearEyes(posDeltas)))
                {
                    var allPos = new List<(int Vertex, Vector3 Delta)>(posDeltas.Count);
                    foreach (var (v, d) in posDeltas) allPos.Add((v, d));
                    if (allPos.Count >= 3)
                    {
                        bool verticalBlink = IsDominantVerticalEyelidClosure(posDeltas, allPos);
                        if (DetectPositionRadialPupilScale(
                            allPos,
                            allowHorizontalSlit: false,
                            requireStrong2DCollapse: verticalBlink,
                            enforceEyeBand: true,
                            enforceEyeSocket: true,
                            guardIrisEyelidFringe: false))
                            branchPupilScale = true;
                    }
                }

                if (branchPupilScale)
                    hasPupilScaleRisk = true;

                // Vertical eye widening ("startled wide-eye / sanpaku"): sclera vertically stretches upward/outward
                // exposing white sclera around the iris. Evaluate strictly on EyeWhite sclera materials when present,
                // or fall back to generic eyeMaterials only on synthetic rigs with neither sclera nor iris separation.
                if (scleraMaterials.Count > 0)
                {
                    if (scleraMatPos.Count >= 3 && DetectVerticalEyeWiden(scleraMatPos, nonEyePos, allowIslandFallback: false))
                        hasEyeWidenRisk = true;
                }
                else if (!branchPupilScale && irisMaterials.Count == 0 && eyeMaterials.Count > 0)
                {
                    if (eyeMatPos.Count >= 3 && DetectVerticalEyeWiden(eyeMatPos, nonEyePos, allowIslandFallback: true))
                        hasEyeWidenRisk = true;
                }

                // Z-axis (head forward) eye overlay pop/swap on eyeMaterials (including EyeWhite/EyeDetail) OR small eye-region face overlays.
                if (eyeMatPos.Count >= 1 && DetectForwardAxisSwap(eyeMatPos))
                    hasEyeOverlayOrSwapRisk = true;

                if (!hasEyeOverlayOrSwapRisk && nonEyePos.Count >= 1 && morphPanel is not (1 or 3))
                {
                    var nonEyeDict = new Dictionary<int, Vector3>(nonEyePos.Count);
                    for (int i = 0; i < nonEyePos.Count; i++) nonEyeDict[nonEyePos[i].Vertex] = nonEyePos[i].Delta;
                    if (IsSmallEyeRegionOverlay(nonEyeDict) && DetectForwardAxisSwap(nonEyePos))
                        hasEyeOverlayOrSwapRisk = true;
                }
            }

            // 2. UV-based eye checks (radial UV pupil scale vs uniform UV sheet swap).
            if (uvDeltas.Count > 0)
            {
                var irisUvs = new List<(int Vertex, Vector2 Delta)>();
                var eyeUvs = new List<(int Vertex, Vector2 Delta)>();
                foreach (var (v, duv) in uvDeltas)
                {
                    if (isIrisVertex[v]) irisUvs.Add((v, duv));
                    if (isEyeVertex[v]) eyeUvs.Add((v, duv));
                }
                if (eyeUvs.Count == 0 && eyeMaterials.Count == 0 && morphPanel == 2)
                {
                    foreach (var (v, duv) in uvDeltas) eyeUvs.Add((v, duv));
                }

                var pupilUvs = irisMaterials.Count > 0 ? irisUvs : eyeUvs;
                if (pupilUvs.Count >= 3 && DetectUvRadialPupilScale(pupilUvs))
                    hasPupilScaleRisk = true;
                if (eyeUvs.Count > 0 && DetectUvUniformSwap(eyeUvs))
                    hasEyeOverlayOrSwapRisk = true;
            }

            // 3. Material morph targeting eyeMaterials (Diffuse Alpha or TextureFactor).
            if (matOffsets.Count > 0 && eyeMaterials.Count > 0)
            {
                bool allMatsAreEye = eyeMaterials.Count == materialCount && materialCount > 0;
                foreach (var (offset, w) in matOffsets)
                {
                    bool targetsEye = offset.MaterialIndex >= 0
                        ? eyeMaterials.Contains(offset.MaterialIndex)
                        : allMatsAreEye;
                    if (!targetsEye) continue;

                    float absW = MathF.Abs(w);
                    if (offset.Operation == PmxMaterialMorphOperation.Multiply)
                    {
                        float effAlpha = 1f + (offset.Diffuse.W - 1f) * absW;
                        bool alphaChanged = float.IsFinite(effAlpha) && (effAlpha < 0.95f || effAlpha > 1.05f);
                        bool texChanged = IsFiniteVec4(offset.TextureFactor)
                            && Vector4.DistanceSquared(offset.TextureFactor, Vector4.One) > 1e-6f;
                        if (alphaChanged || texChanged)
                            hasEyeOverlayOrSwapRisk = true;
                    }
                    else if (offset.Operation == PmxMaterialMorphOperation.Add)
                    {
                        float deltaAlpha = offset.Diffuse.W * w;
                        bool alphaChanged = float.IsFinite(deltaAlpha) && MathF.Abs(deltaAlpha) > 0.05f;
                        bool texChanged = IsFiniteVec4(offset.TextureFactor)
                            && offset.TextureFactor.LengthSquared() > 1e-6f;
                        if (alphaChanged || texChanged)
                            hasEyeOverlayOrSwapRisk = true;
                    }
                }
            }
        }

        private bool IsDominantVerticalEyelidClosure(
            Dictionary<int, Vector3> posDeltas,
            List<(int Vertex, Vector3 Delta)> candidateVerts)
        {
            float totalAbsX = 0f, totalAbsY = 0f;
            foreach (var (_, d) in posDeltas)
            {
                totalAbsX += MathF.Abs(d.X);
                totalAbsY += MathF.Abs(d.Y);
            }
            if (totalAbsY < 2.5f * MathF.Max(totalAbsX, 1e-6f))
                return false;

            var sides = SplitEyeSides(candidateVerts);
            for (int s = 0; s < sides.Count; s++)
            {
                var side = sides[s];
                if (side.Count < 3) continue;
                if (TryComputeDemeanedAxisRatios(side, out float sideRXDem, out float sideRYDem, out float sideMeanDy)
                    && sideRXDem >= 0.86f && sideRYDem <= 0.88f && MathF.Abs(sideMeanDy) > 1e-3f)
                    return true;

                if (side.Count >= 4)
                {
                    var islands = SplitConnectedIslands(side);
                    for (int k = 0; k < islands.Count; k++)
                    {
                        var island = islands[k];
                        if (island.Count < 12) continue;
                        if (TryComputeDemeanedAxisRatios(island, out float islRXDem, out float islRYDem, out _)
                            && islRXDem >= 0.92f && islRYDem <= 0.68f)
                            return true;
                    }
                }
            }
            return false;
        }

        private bool TryComputeDemeanedAxisRatios(
            List<(int Vertex, Vector3 Delta)> group,
            out float ratioXDem,
            out float ratioYDem,
            out float meanDy)
        {
            ratioXDem = 1f;
            ratioYDem = 1f;
            meanDy = 0f;
            if (group.Count < 3) return false;

            Vector3 centroid = Vector3.Zero;
            Vector3 sumDPlane = Vector3.Zero;
            float sumDy = 0f;
            int valid = 0;
            for (int i = 0; i < group.Count; i++)
            {
                var p = model.Vertices[group[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = group[i].Delta;
                if (d.LengthSquared() <= ZeroLengthSqEps) continue;
                centroid += p;
                sumDy += d.Y;
                sumDPlane += d - Vector3.Dot(d, headForward) * headForward;
                valid++;
            }
            if (valid < 3) return false;

            centroid /= valid;
            var meanDPlane = sumDPlane / valid;
            meanDy = sumDy / valid;

            double beforeSqX = 0, afterSqXDem = 0;
            double beforeSqY = 0, afterSqYDem = 0;
            for (int i = 0; i < group.Count; i++)
            {
                var p = model.Vertices[group[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = group[i].Delta;
                if (d.LengthSquared() <= ZeroLengthSqEps) continue;

                var r3 = p - centroid;
                var rPlane = r3 - Vector3.Dot(r3, headForward) * headForward;
                var dPlaneDem = (d - Vector3.Dot(d, headForward) * headForward) - meanDPlane;

                beforeSqX += (double)rPlane.X * rPlane.X;
                afterSqXDem += (double)(rPlane.X + dPlaneDem.X) * (rPlane.X + dPlaneDem.X);
                beforeSqY += (double)rPlane.Y * rPlane.Y;
                afterSqYDem += (double)(rPlane.Y + dPlaneDem.Y) * (rPlane.Y + dPlaneDem.Y);
            }

            float beforeRmsX = MathF.Sqrt((float)(beforeSqX / valid));
            float beforeRmsY = MathF.Sqrt((float)(beforeSqY / valid));
            ratioXDem = beforeRmsX > 1e-6f ? MathF.Sqrt((float)(afterSqXDem / valid)) / beforeRmsX : 1f;
            ratioYDem = beforeRmsY > 1e-6f ? MathF.Sqrt((float)(afterSqYDem / valid)) / beforeRmsY : 1f;
            return true;
        }

        private bool IsTinyIrisEyelidFringe(List<(int Vertex, Vector3 Delta)> group)
        {
            if (group.Count == 0) return true;
            float splitX = hasDistinctEyes ? 0.5f * (leftEyeCenter.X + rightEyeCenter.X) : headCenterX;
            float sumX = 0f;
            int valid = 0;
            for (int i = 0; i < group.Count; i++)
            {
                var p = model.Vertices[group[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                sumX += p.X;
                valid++;
            }
            if (valid == 0) return true;
            int sideIrisTotal = (sumX / valid) >= splitX ? irisLeftVertexCount : irisRightVertexCount;
            return sideIrisTotal >= 20 && group.Count < Math.Max(6, (int)(sideIrisTotal * 0.25f));
        }

        private bool DetectPositionRadialPupilScale(
            List<(int Vertex, Vector3 Delta)> verts,
            bool allowHorizontalSlit,
            bool requireStrong2DCollapse,
            bool enforceEyeBand,
            bool enforceEyeSocket,
            bool guardIrisEyelidFringe)
        {
            var groups = SplitEyeSides(verts);
            foreach (var group in groups)
            {
                if (group.Count < 3) continue;
                if (guardIrisEyelidFringe && IsTinyIrisEyelidFringe(group))
                    continue;
                if (EvaluatePositionRadialPupilScaleGroup(
                    group, allowHorizontalSlit, requireStrong2DCollapse, enforceEyeBand, enforceEyeSocket))
                    return true;

                // If direct eye-side evaluation did not trigger, split into connected mesh islands (>= 4 verts)
                // so a shrinking iris island inside a shared eye/sclera/eyelid material is not diluted.
                if (group.Count >= 4)
                {
                    var islands = SplitConnectedIslands(group);
                    for (int k = 0; k < islands.Count; k++)
                    {
                        var island = islands[k];
                        if (island.Count >= group.Count) continue;
                        if (guardIrisEyelidFringe && IsTinyIrisEyelidFringe(island))
                            continue;
                        if (EvaluatePositionRadialPupilScaleGroup(
                            island, allowHorizontalSlit, requireStrong2DCollapse, enforceEyeBand, enforceEyeSocket))
                            return true;
                    }
                }
            }
            return false;
        }

        private bool EvaluatePositionRadialPupilScaleGroup(
            List<(int Vertex, Vector3 Delta)> group,
            bool allowHorizontalSlit,
            bool requireStrong2DCollapse,
            bool enforceEyeBand,
            bool enforceEyeSocket)
        {
            if (group.Count < 3) return false;

            // Centroid and mean rigid displacement of this eye/island's affected vertices.
            Vector3 centroid = Vector3.Zero;
            Vector3 sumDisp3 = Vector3.Zero;
            Vector3 sumDPlane = Vector3.Zero;
            int valid = 0;
            for (int i = 0; i < group.Count; i++)
            {
                var p = model.Vertices[group[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = group[i].Delta;
                if (d.LengthSquared() <= ZeroLengthSqEps) continue;

                centroid += p;
                sumDisp3 += d;
                sumDPlane += d - Vector3.Dot(d, headForward) * headForward;
                valid++;
            }
            if (valid < 3) return false;
            centroid /= valid;

            // Spatial eye-band / eye-socket enclosure gate when no explicit iris material isolates the pupil.
            if (enforceEyeBand && hasHeadBounds)
            {
                if (MathF.Abs(centroid.Y - eyeCenterY) > MathF.Max(eyeRadius * 2.5f, headHeight * 0.22f))
                    return false;
                if (MathF.Abs(centroid.X - headCenterX) > MathF.Max(eyeSeparationX * 1.8f, headWidth * 0.45f))
                    return false;
            }
            if (enforceEyeSocket && hasDistinctEyes)
            {
                var nearestEye = MathF.Abs(centroid.X - leftEyeCenter.X) <= MathF.Abs(centroid.X - rightEyeCenter.X)
                    ? leftEyeCenter
                    : rightEyeCenter;
                float dxEye = MathF.Abs(centroid.X - nearestEye.X);
                float dyEye = MathF.Abs(centroid.Y - nearestEye.Y);
                float maxSocketDx = eyeBones.Count > 0
                    ? MathF.Max(eyeRadius * 1.20f, eyeSeparationX * 0.30f)
                    : MathF.Max(eyeRadius * 1.60f, eyeSeparationX * 0.40f);
                float maxSocketDy = eyeBones.Count > 0
                    ? MathF.Max(eyeRadius * 1.50f, eyeSeparationX * 0.35f)
                    : MathF.Max(eyeRadius * 1.80f, eyeSeparationX * 0.45f);
                if (dxEye > maxSocketDx || dyEye > maxSocketDy)
                    return false;
            }

            var meanDisp3 = sumDisp3 / valid;
            var meanDPlane = sumDPlane / valid;
            float meanDisp3Len = meanDisp3.Length();
            float meanDPlaneLen = meanDPlane.Length();

            float sumRadialProj = 0f;
            float sumDispLen = 0f;
            float sumAbsFwd = 0f;
            float radXProj = 0f, radYProj = 0f;
            float sumAbsDispX = 0f, sumAbsDispY = 0f;
            double beforeSqR = 0, afterSqR = 0;
            double beforeSqX = 0, afterSqX = 0;
            double beforeSqY = 0, afterSqY = 0;

            float sumRadialProjDem = 0f;
            float sumDispLenDemPlane = 0f;
            float sumDispLenDem3 = 0f;
            float radXProjDem = 0f, radYProjDem = 0f;
            float sumAbsDispXDem = 0f, sumAbsDispYDem = 0f, sumAbsFwdDem = 0f;
            double afterSqRDem = 0, afterSqXDem = 0, afterSqYDem = 0;
            int radialSamples = 0;

            for (int i = 0; i < group.Count; i++)
            {
                var p = model.Vertices[group[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = group[i].Delta;
                float dLen = d.Length();
                if (dLen <= 1e-6f) continue;

                sumDispLen += dLen;
                sumAbsFwd += MathF.Abs(Vector3.Dot(d, headForward));
                sumAbsDispX += MathF.Abs(d.X);
                sumAbsDispY += MathF.Abs(d.Y);

                // Project radial offset and displacement onto the eye tangent plane orthogonal to headForward.
                var r3 = p - centroid;
                var rPlane = r3 - Vector3.Dot(r3, headForward) * headForward;
                var dPlane = d - Vector3.Dot(d, headForward) * headForward;
                var dPlaneDem = dPlane - meanDPlane;
                var d3Dem = d - meanDisp3;

                sumDispLenDemPlane += dPlaneDem.Length();
                sumDispLenDem3 += d3Dem.Length();
                sumAbsDispXDem += MathF.Abs(dPlaneDem.X);
                sumAbsDispYDem += MathF.Abs(dPlaneDem.Y);
                sumAbsFwdDem += MathF.Abs(Vector3.Dot(d3Dem, headForward));

                float rLen = rPlane.Length();
                beforeSqR += rPlane.LengthSquared();
                afterSqR += (rPlane + dPlane).LengthSquared();
                beforeSqX += (double)rPlane.X * rPlane.X;
                afterSqX += (double)(rPlane.X + dPlane.X) * (rPlane.X + dPlane.X);
                beforeSqY += (double)rPlane.Y * rPlane.Y;
                afterSqY += (double)(rPlane.Y + dPlane.Y) * (rPlane.Y + dPlane.Y);

                afterSqRDem += (rPlane + dPlaneDem).LengthSquared();
                afterSqXDem += (double)(rPlane.X + dPlaneDem.X) * (rPlane.X + dPlaneDem.X);
                afterSqYDem += (double)(rPlane.Y + dPlaneDem.Y) * (rPlane.Y + dPlaneDem.Y);

                if (rLen > 1e-6f)
                {
                    var unitR = rPlane / rLen;
                    sumRadialProj += Vector3.Dot(dPlane, unitR);
                    radXProj += dPlane.X * unitR.X;
                    radYProj += dPlane.Y * unitR.Y;

                    sumRadialProjDem += Vector3.Dot(dPlaneDem, unitR);
                    radXProjDem += dPlaneDem.X * unitR.X;
                    radYProjDem += dPlaneDem.Y * unitR.Y;
                    radialSamples++;
                }
            }

            if (radialSamples < 3 || sumDispLen <= 1e-6f) return false;

            float beforeRmsR = MathF.Sqrt((float)(beforeSqR / valid));
            // Reject degenerate collapsed-to-point rest specks (pop-in comic icons / tiny decals).
            float minRestRms = MathF.Max(1e-3f, eyeRadius * (valid <= 64 ? 0.12f : 0.10f));
            if (beforeRmsR < minRestRms) return false;

            float meanDemPlane = sumDispLenDemPlane / valid;
            // Pure or near-pure rigid translation (negligible non-rigid deformation relative to radius or rigid shift)
            // must never trigger radial pupil scaling, even on an asymmetrically tessellated mesh.
            if (meanDemPlane < MathF.Max(1e-5f, beforeRmsR * 0.02f))
                return false;
            if (meanDPlaneLen > 1e-5f && meanDemPlane < meanDPlaneLen * 0.05f)
                return false;

            float beforeRmsX = MathF.Sqrt((float)(beforeSqX / valid));
            float beforeRmsY = MathF.Sqrt((float)(beforeSqY / valid));
            float meaningfulMag = MathF.Max(1e-4f, MathF.Min(beforeRmsR * 0.08f, eyeRadius * 0.08f));

            float afterRmsRDem = MathF.Sqrt((float)(afterSqRDem / valid));
            float afterRmsXDem = MathF.Sqrt((float)(afterSqXDem / valid));
            float afterRmsYDem = MathF.Sqrt((float)(afterSqYDem / valid));
            float ratioRDem = afterRmsRDem / beforeRmsR;
            float ratioXDem = beforeRmsX > 1e-6f ? afterRmsXDem / beforeRmsX : 1f;
            float ratioYDem = beforeRmsY > 1e-6f ? afterRmsYDem / beforeRmsY : 1f;

            // Reject extreme pop-out decal expansion from a hidden speck (genuine pupil expansion is ~1.15..2.5x).
            if (ratioRDem > 4.0f) return false;

            float maxIsoShrinkX = enforceEyeBand ? 0.85f : 0.94f;
            bool baseShrinkShapeOk = (ratioXDem <= 0.62f && ratioYDem <= 0.62f)
                || (ratioXDem <= maxIsoShrinkX && MathF.Abs(1f - ratioYDem) <= 1.85f * MathF.Abs(1f - ratioXDem));
            bool expandShapeOk = !requireStrong2DCollapse && ratioRDem <= 4.0f && ratioXDem >= 1.06f && ratioYDem >= 1.06f;

            bool rawForwardDominant = sumAbsFwd / sumDispLen >= 0.65f;

            // 1. Raw radial scaling check (excluded when raw motion is predominantly Z-axis forward/backward;
            // expansion and horizontal slit require demeaned agreement so rigid shifts inflating raw afterSqR
            // on asymmetric meshes can never false-trigger).
            if (!rawForwardDominant)
            {
                float radialCoherence = MathF.Abs(sumRadialProj) / sumDispLen;
                float afterRmsR = MathF.Sqrt((float)(afterSqR / valid));
                float afterRmsX = MathF.Sqrt((float)(afterSqX / valid));
                float afterRmsY = MathF.Sqrt((float)(afterSqY / valid));

                float ratioR = afterRmsR / beforeRmsR;
                float ratioX = beforeRmsX > 1e-6f ? afterRmsX / beforeRmsX : 1f;
                float ratioY = beforeRmsY > 1e-6f ? afterRmsY / beforeRmsY : 1f;
                float radialDelta = MathF.Abs(ratioR - 1f);
                float meanRadialMag = MathF.Abs(sumRadialProj) / radialSamples;
                float maxAxisProj = MathF.Max(MathF.Abs(radXProj), MathF.Abs(radYProj));
                float minAxisProj = MathF.Min(MathF.Abs(radXProj), MathF.Abs(radYProj));

                // Isotropic shrink / deep 2D collapse guard: rejects curved-eyelid blink arches (where vertical shrink
                // dominates horizontal shrink by >1.85x), while under dominant vertical eyelid closure still permitting
                // either deep 2D collapse (<=0.60) OR a strictly isotropic circular radial shrink island (<=0.78).
                bool rawCircularIsoShrink = ratioXDem <= 0.78f && ratioYDem <= 0.78f
                    && MathF.Abs(ratioXDem - ratioYDem) <= 0.10f
                    && maxAxisProj > 1e-6f && minAxisProj >= 0.65f * maxAxisProj
                    && radialCoherence >= 0.80f;
                bool shrinkShapeOkRaw = requireStrong2DCollapse
                    ? ((ratioXDem <= 0.60f && ratioYDem <= 0.60f) || rawCircularIsoShrink)
                    : baseShrinkShapeOk;

                // True 2D radial scaling: both X and Y scale in the same direction (inward or outward),
                // rejecting 1D vertical eyelid blink pinches, curved-eyelid arches, and sub-12% shifts.
                bool twoAxisShrink = shrinkShapeOkRaw
                    && radXProj < 0f && radYProj < 0f && radXProjDem < 0f && radYProjDem < 0f
                    && ratioX <= 0.94f && ratioY <= 0.94f;
                bool twoAxisExpand = expandShapeOk
                    && radXProj > 0f && radYProj > 0f && radXProjDem > 0f && radYProjDem > 0f
                    && ratioX >= 1.06f && ratioY >= 1.06f && ratioR <= 4.0f
                    && ratioXDem >= 1.06f && ratioYDem >= 1.06f && ratioRDem >= 1.1195f;
                bool twoAxisRadial = (twoAxisShrink || twoAxisExpand) && maxAxisProj > 1e-6f && (minAxisProj / maxAxisProj >= 0.30f);

                if (twoAxisRadial && radialCoherence >= 0.60f && radialDelta >= 0.1195f && meanRadialMag >= meaningfulMag)
                    return true;

                bool bothRadiiShrink = shrinkShapeOkRaw
                    && sumRadialProj < 0f && sumRadialProjDem < 0f
                    && ratioX <= 0.88f && ratioY <= 0.88f && ratioR <= 0.82f;
                bool bothRadiiExpand = expandShapeOk
                    && sumRadialProj > 0f && sumRadialProjDem > 0f
                    && ratioR <= 4.0f && ratioXDem >= 1.12f && ratioYDem >= 1.12f && ratioRDem >= 1.18f;
                if ((bothRadiiShrink || bothRadiiExpand) && radialCoherence >= 0.45f && meanRadialMag >= 1e-4f)
                    return true;

                // Optional cat-eye / horizontal-slit pupil shrink strictly on iris/eyeMaterials (never vertical blink).
                if (allowHorizontalSlit && !requireStrong2DCollapse
                    && sumAbsDispX / (sumAbsDispY + sumAbsFwd + 1e-6f) >= 2.0f
                    && MathF.Abs(radXProj) / sumDispLen >= 0.65f
                    && MathF.Abs(ratioX - 1f) >= 0.15f
                    && MathF.Abs(ratioXDem - 1f) >= 0.15f
                    && (radXProj * radXProjDem > 0f)
                    && MathF.Abs(radXProj) / radialSamples >= meaningfulMag)
                    return true;
            }

            // 2. Demeaned radial scaling check: catches iris shrink/expand accompanied by rigid tangent-plane translation,
            // AND when raw motion is Z-axis dominant, ONLY catches deep 2D inward collapse retracting backward into the head
            // (dot(meanDisp3, headForward) < 0, e.g. shrinking & hiding normal irises behind stylized eyes) while strictly
            // rejecting forward-popping decals/tears/blushes.
            if (rawForwardDominant && Vector3.Dot(meanDisp3, headForward) >= 0f)
                return false;

            bool hasRigidShift = rawForwardDominant ? meanDisp3Len > 1e-5f : meanDPlaneLen > 1e-5f;
            if (hasRigidShift && sumDispLenDemPlane > 1e-6f && sumDispLenDem3 > 1e-6f)
            {
                bool nonTrivialDeformation = meanDemPlane >= beforeRmsR * 0.08f
                    && sumAbsFwdDem / sumDispLenDem3 < 0.65f;

                if (nonTrivialDeformation)
                {
                    float radialCoherenceDem = MathF.Abs(sumRadialProjDem) / sumDispLenDem3;
                    float radialDeltaDem = MathF.Abs(ratioRDem - 1f);
                    float meanRadialMagDem = MathF.Abs(sumRadialProjDem) / radialSamples;

                    if (rawForwardDominant)
                    {
                        return sumRadialProjDem < 0f
                            && ratioXDem <= 0.60f && ratioYDem <= 0.60f && ratioRDem <= 0.62f
                            && radialCoherenceDem >= 0.60f
                            && meanRadialMagDem >= meaningfulMag;
                    }

                    float maxAxisProjDem = MathF.Max(MathF.Abs(radXProjDem), MathF.Abs(radYProjDem));
                    float minAxisProjDem = MathF.Min(MathF.Abs(radXProjDem), MathF.Abs(radYProjDem));
                    bool demCircularIsoShrink = ratioXDem <= 0.78f && ratioYDem <= 0.78f
                        && MathF.Abs(ratioXDem - ratioYDem) <= 0.10f
                        && maxAxisProjDem > 1e-6f && minAxisProjDem >= 0.65f * maxAxisProjDem
                        && radialCoherenceDem >= 0.80f;
                    bool shrinkShapeOkDem = requireStrong2DCollapse
                        ? ((ratioXDem <= 0.60f && ratioYDem <= 0.60f) || demCircularIsoShrink)
                        : baseShrinkShapeOk;

                    bool twoAxisShrinkDem = shrinkShapeOkDem
                        && radXProjDem < 0f && radYProjDem < 0f && ratioXDem <= 0.92f && ratioYDem <= 0.92f;
                    bool twoAxisExpandDem = expandShapeOk
                        && radXProjDem > 0f && radYProjDem > 0f && ratioXDem >= 1.08f && ratioYDem >= 1.08f;
                    bool twoAxisRadialDem = (twoAxisShrinkDem || twoAxisExpandDem)
                        && maxAxisProjDem > 1e-6f
                        && (minAxisProjDem / maxAxisProjDem >= 0.30f);

                    if (twoAxisRadialDem && radialCoherenceDem >= 0.60f && radialDeltaDem >= 0.1195f && meanRadialMagDem >= meaningfulMag)
                        return true;

                    bool bothRadiiShrinkDem = shrinkShapeOkDem
                        && sumRadialProjDem < 0f && ratioXDem <= 0.88f && ratioYDem <= 0.88f && ratioRDem <= 0.82f;
                    bool bothRadiiExpandDem = expandShapeOk
                        && sumRadialProjDem > 0f && ratioXDem >= 1.12f && ratioYDem >= 1.12f && ratioRDem >= 1.18f;
                    if ((bothRadiiShrinkDem || bothRadiiExpandDem) && radialCoherenceDem >= 0.45f && meanRadialMagDem >= 1e-4f)
                        return true;

                    if (allowHorizontalSlit && !requireStrong2DCollapse
                        && sumAbsDispXDem / (sumAbsDispYDem + sumAbsFwdDem + 1e-6f) >= 2.0f
                        && MathF.Abs(radXProjDem) / sumDispLenDem3 >= 0.65f
                        && MathF.Abs(ratioXDem - 1f) >= 0.15f
                        && MathF.Abs(radXProjDem) / radialSamples >= meaningfulMag)
                        return true;
                }
            }

            return false;
        }

        private bool DetectVerticalEyeWiden(
            List<(int Vertex, Vector3 Delta)> scleraOrEyePos,
            List<(int Vertex, Vector3 Delta)> nonEyePos,
            bool allowIslandFallback)
        {
            var groups = SplitEyeSides(scleraOrEyePos);
            float splitX = hasDistinctEyes ? 0.5f * (leftEyeCenter.X + rightEyeCenter.X) : headCenterX;

            foreach (var group in groups)
            {
                if (group.Count < 3) continue;
                if (EvaluateVerticalEyeWidenGroup(group, nonEyePos, splitX))
                    return true;

                if (allowIslandFallback && group.Count >= 4)
                {
                    var islands = SplitConnectedIslands(group);
                    for (int k = 0; k < islands.Count; k++)
                    {
                        var island = islands[k];
                        if (island.Count >= group.Count) continue;
                        if (EvaluateVerticalEyeWidenGroup(island, nonEyePos, splitX))
                            return true;
                    }
                }
            }

            return false;
        }

        private bool EvaluateVerticalEyeWidenGroup(
            List<(int Vertex, Vector3 Delta)> group,
            List<(int Vertex, Vector3 Delta)> nonEyePos,
            float splitX)
        {
            if (group.Count < 3) return false;

            Vector3 centroid = Vector3.Zero;
            Vector3 sumDPlane = Vector3.Zero;
            int valid = 0;
            for (int i = 0; i < group.Count; i++)
            {
                var p = model.Vertices[group[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = group[i].Delta;
                if (d.LengthSquared() <= ZeroLengthSqEps) continue;
                centroid += p;
                sumDPlane += d - Vector3.Dot(d, headForward) * headForward;
                valid++;
            }
            if (valid < 3) return false;

            centroid /= valid;
            var meanDPlane = sumDPlane / valid;

            float sumDispLen = 0f;
            float sumAbsFwd = 0f;
            float radYProjDem = 0f;
            double dotYDem = 0;
            double beforeSqX = 0, afterSqXDem = 0;
            double beforeSqY = 0, afterSqYRaw = 0, afterSqYDem = 0;
            int radialSamples = 0;

            for (int i = 0; i < group.Count; i++)
            {
                var p = model.Vertices[group[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = group[i].Delta;
                float dLen = d.Length();
                if (dLen <= 1e-6f) continue;

                sumDispLen += dLen;
                sumAbsFwd += MathF.Abs(Vector3.Dot(d, headForward));

                var r3 = p - centroid;
                var rPlane = r3 - Vector3.Dot(r3, headForward) * headForward;
                var dPlane = d - Vector3.Dot(d, headForward) * headForward;
                var dPlaneDem = dPlane - meanDPlane;

                beforeSqX += (double)rPlane.X * rPlane.X;
                afterSqXDem += (double)(rPlane.X + dPlaneDem.X) * (rPlane.X + dPlaneDem.X);

                beforeSqY += (double)rPlane.Y * rPlane.Y;
                afterSqYRaw += (double)(rPlane.Y + dPlane.Y) * (rPlane.Y + dPlane.Y);
                afterSqYDem += (double)(rPlane.Y + dPlaneDem.Y) * (rPlane.Y + dPlaneDem.Y);
                dotYDem += (double)rPlane.Y * dPlaneDem.Y;

                float rLen = rPlane.Length();
                if (rLen > 1e-6f)
                {
                    var unitR = rPlane / rLen;
                    radYProjDem += dPlaneDem.Y * unitR.Y;
                    radialSamples++;
                }
            }

            if (radialSamples < 3 || sumDispLen <= 1e-6f) return false;
            // Exclude predominantly Z-axis forward/backward swaps.
            if (sumAbsFwd / sumDispLen >= 0.65f) return false;

            float beforeRmsY = MathF.Sqrt((float)(beforeSqY / valid));
            if (beforeRmsY <= 1e-6f) return false;
            float afterRmsYRaw = MathF.Sqrt((float)(afterSqYRaw / valid));
            float afterRmsYDem = MathF.Sqrt((float)(afterSqYDem / valid));

            float beforeRmsX = MathF.Sqrt((float)(beforeSqX / valid));
            float afterRmsXDem = MathF.Sqrt((float)(afterSqXDem / valid));

            float ratioYRaw = afterRmsYRaw / beforeRmsY;
            float ratioYDem = afterRmsYDem / beforeRmsY;
            float ratioXDem = beforeRmsX > 1e-6f ? afterRmsXDem / beforeRmsX : 1f;

            // Require clear outward vertical widening (rejects narrowing/blinks, rigid upward translation, and uniform growth).
            if (!(radYProjDem > 0f && dotYDem > 0.0)) return false;
            if (ratioYRaw < 1.068f || ratioYDem < 1.065f) return false;
            if (ratioYDem < ratioXDem + 0.03f) return false;

            // Corroboration: EITHER strong standalone sclera vertical stretch (>= 1.12)
            // OR eyelid/lash/non-eye face vertices on the same eye side also show vertical aperture expansion.
            if (ratioYRaw >= 1.1195f && ratioYDem >= 1.115f)
                return true;

            return nonEyePos.Count >= 3
                && HasCorroboratingEyeSideVerticalExpansion(nonEyePos, centroid, meanDPlane, splitX);
        }

        private bool HasCorroboratingEyeSideVerticalExpansion(
            List<(int Vertex, Vector3 Delta)> nonEyePos,
            Vector3 sideCentroid,
            Vector3 sideMeanDPlane,
            float splitX)
        {
            bool filterBySide = hasDistinctEyes && MathF.Abs(sideCentroid.X - splitX) >= eyeSeparationX * 0.20f;
            bool sideIsLeft = sideCentroid.X >= splitX;

            float maxDx = MathF.Max(eyeRadius * 2.5f, eyeSeparationX * 0.55f);
            float maxDy = MathF.Max(eyeRadius * 2.5f, eyeSeparationX * 0.50f);
            float maxDz = MathF.Max(eyeRadius * 3.0f, eyeSeparationX * 0.75f);

            var sideLash = new List<(int Vertex, Vector3 Delta)>();
            var sideFringe = new List<(int Vertex, Vector3 Delta)>();
            var sideAll = new List<(int Vertex, Vector3 Delta)>();

            for (int i = 0; i < nonEyePos.Count; i++)
            {
                int v = nonEyePos[i].Vertex;
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                if (filterBySide && ((p.X >= splitX) != sideIsLeft)) continue;
                if (MathF.Abs(p.X - sideCentroid.X) > maxDx) continue;
                if (MathF.Abs(p.Y - sideCentroid.Y) > maxDy) continue;
                if (MathF.Abs(p.Z - sideCentroid.Z) > maxDz) continue;

                sideAll.Add(nonEyePos[i]);
                if (isEyelidLashVertex[v])
                    sideLash.Add(nonEyePos[i]);
                if (isEyelidLashVertex[v] || isEyebrowVertex[v])
                    sideFringe.Add(nonEyePos[i]);
            }

            if (sideLash.Count >= 3 && EvaluateNonEyeVerticalExpansion(sideLash, sideCentroid, sideMeanDPlane))
                return true;
            if (sideFringe.Count >= 3 && sideFringe.Count != sideLash.Count
                && EvaluateNonEyeVerticalExpansion(sideFringe, sideCentroid, sideMeanDPlane))
                return true;
            if (sideAll.Count >= 3 && sideAll.Count != sideFringe.Count
                && EvaluateNonEyeVerticalExpansion(sideAll, sideCentroid, sideMeanDPlane))
                return true;

            return false;
        }

        private bool EvaluateNonEyeVerticalExpansion(
            List<(int Vertex, Vector3 Delta)> verts,
            Vector3 sideCentroid,
            Vector3 sideMeanDPlane)
        {
            if (verts.Count < 3) return false;

            Vector3 ownCentroid = Vector3.Zero;
            Vector3 sumDPlane = Vector3.Zero;
            int valid = 0;
            for (int i = 0; i < verts.Count; i++)
            {
                var p = model.Vertices[verts[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = verts[i].Delta;
                if (d.LengthSquared() <= ZeroLengthSqEps) continue;
                ownCentroid += p;
                sumDPlane += d - Vector3.Dot(d, headForward) * headForward;
                valid++;
            }
            if (valid < 3) return false;

            ownCentroid /= valid;
            var ownMeanDPlane = sumDPlane / valid;

            float sumDispLen = 0f;
            float sumAbsFwd = 0f;

            float radYProjOwnDem = 0f;
            double dotYOwnDem = 0;
            double beforeSqYOwn = 0, afterSqYOwnDem = 0;
            int radialSamplesOwn = 0;

            float radYProjRel = 0f;
            double dotYRel = 0;
            double beforeSqYRel = 0, afterSqYRel = 0;
            int radialSamplesRel = 0;

            for (int i = 0; i < verts.Count; i++)
            {
                var p = model.Vertices[verts[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                var d = verts[i].Delta;
                float dLen = d.Length();
                if (dLen <= 1e-6f) continue;

                sumDispLen += dLen;
                sumAbsFwd += MathF.Abs(Vector3.Dot(d, headForward));

                var dPlane = d - Vector3.Dot(d, headForward) * headForward;

                // A. Own-centroid demeaned vertical aperture expansion (eyelash ring / upper+lower lids).
                var rOwn3 = p - ownCentroid;
                var rOwnPlane = rOwn3 - Vector3.Dot(rOwn3, headForward) * headForward;
                var dOwnDem = dPlane - ownMeanDPlane;

                beforeSqYOwn += (double)rOwnPlane.Y * rOwnPlane.Y;
                afterSqYOwnDem += (double)(rOwnPlane.Y + dOwnDem.Y) * (rOwnPlane.Y + dOwnDem.Y);
                dotYOwnDem += (double)rOwnPlane.Y * dOwnDem.Y;
                float rOwnLen = rOwnPlane.Length();
                if (rOwnLen > 1e-6f)
                {
                    radYProjOwnDem += dOwnDem.Y * (rOwnPlane.Y / rOwnLen);
                    radialSamplesOwn++;
                }

                // B. Relative to moving sclera center (handles single-upper-eyelid rigs while rejecting rigid eye shifts).
                var rRel3 = p - sideCentroid;
                var rRelPlane = rRel3 - Vector3.Dot(rRel3, headForward) * headForward;
                var dRelPlane = dPlane - sideMeanDPlane;

                beforeSqYRel += (double)rRelPlane.Y * rRelPlane.Y;
                afterSqYRel += (double)(rRelPlane.Y + dRelPlane.Y) * (rRelPlane.Y + dRelPlane.Y);
                dotYRel += (double)rRelPlane.Y * dRelPlane.Y;
                float rRelLen = rRelPlane.Length();
                if (rRelLen > 1e-6f)
                {
                    radYProjRel += dRelPlane.Y * (rRelPlane.Y / rRelLen);
                    radialSamplesRel++;
                }
            }

            if (sumDispLen <= 1e-6f || sumAbsFwd / sumDispLen >= 0.65f)
                return false;

            float beforeRmsYOwn = MathF.Sqrt((float)(beforeSqYOwn / valid));
            if (radialSamplesOwn >= 3 && beforeRmsYOwn > 1e-6f)
            {
                float ratioYOwnDem = MathF.Sqrt((float)(afterSqYOwnDem / valid)) / beforeRmsYOwn;
                if (radYProjOwnDem > 0f && dotYOwnDem > 0.0 && ratioYOwnDem >= 1.06f)
                    return true;
            }

            float beforeRmsYRel = MathF.Sqrt((float)(beforeSqYRel / valid));
            if (radialSamplesRel >= 3 && beforeRmsYRel > 1e-4f)
            {
                float ratioYRel = MathF.Sqrt((float)(afterSqYRel / valid)) / beforeRmsYRel;
                if (radYProjRel > 0f && dotYRel > 0.0 && ratioYRel >= 1.06f)
                    return true;
            }

            return false;
        }

        private Dictionary<int, HashSet<int>> GetVertexNeighbors()
        {
            if (vertexNeighbors is not null)
                return vertexNeighbors;

            var adj = new Dictionary<int, HashSet<int>>();
            if (model.Faces is not null && vertexCount > 0)
            {
                for (int f = 0; f < model.Faces.Count; f++)
                {
                    var tri = model.Faces[f];
                    int a = tri.A, b = tri.B, c = tri.C;
                    if ((uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount || (uint)c >= (uint)vertexCount)
                        continue;
                    if (!IsHeadOrEyeAdjacencyVertex(a) && !IsHeadOrEyeAdjacencyVertex(b) && !IsHeadOrEyeAdjacencyVertex(c))
                        continue;

                    AddUndirectedEdge(adj, a, b);
                    AddUndirectedEdge(adj, b, c);
                    AddUndirectedEdge(adj, c, a);
                }
            }

            vertexNeighbors = adj;
            return adj;
        }

        private bool IsHeadOrEyeAdjacencyVertex(int v)
        {
            if (isEyeVertex[v] || isFaceVertex[v] || !hasHeadBounds)
                return true;
            var p = model.Vertices[v].Position;
            return IsFiniteVec3(p) && InsideBox(p, paddedHeadMin, paddedHeadMax);
        }

        private static void AddUndirectedEdge(Dictionary<int, HashSet<int>> adj, int u, int v)
        {
            if (u == v) return;
            if (!adj.TryGetValue(u, out var setU))
            {
                setU = [];
                adj[u] = setU;
            }
            setU.Add(v);
            if (!adj.TryGetValue(v, out var setV))
            {
                setV = [];
                adj[v] = setV;
            }
            setV.Add(u);
        }

        private List<List<(int Vertex, Vector3 Delta)>> SplitConnectedIslands(List<(int Vertex, Vector3 Delta)> group)
        {
            var islands = new List<List<(int Vertex, Vector3 Delta)>>();
            if (group.Count < 4) return islands;

            var inGroup = new Dictionary<int, (int Vertex, Vector3 Delta)>(group.Count);
            for (int i = 0; i < group.Count; i++)
                inGroup[group[i].Vertex] = group[i];

            var neighbors = GetVertexNeighbors();
            var visited = new HashSet<int>(group.Count);
            var queue = new Queue<int>();

            for (int i = 0; i < group.Count; i++)
            {
                int startV = group[i].Vertex;
                if (!visited.Add(startV)) continue;

                var comp = new List<(int Vertex, Vector3 Delta)>();
                queue.Enqueue(startV);
                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    comp.Add(inGroup[cur]);
                    if (neighbors.TryGetValue(cur, out var adj))
                    {
                        foreach (int next in adj)
                        {
                            if (inGroup.ContainsKey(next) && visited.Add(next))
                                queue.Enqueue(next);
                        }
                    }
                }

                if (comp.Count >= 4)
                    islands.Add(comp);
            }

            return islands;
        }

        private bool DetectForwardAxisSwap(List<(int Vertex, Vector3 Delta)> verts)
        {
            if (verts.Count == 0) return false;
            float sumAbsFwd = 0f;
            float sumDispLen = 0f;
            int count = 0;

            for (int i = 0; i < verts.Count; i++)
            {
                var d = verts[i].Delta;
                float len = d.Length();
                if (len <= 1e-6f) continue;
                sumAbsFwd += MathF.Abs(Vector3.Dot(d, headForward));
                sumDispLen += len;
                count++;
            }

            if (count == 0 || sumDispLen <= 1e-6f) return false;
            float forwardRatio = sumAbsFwd / sumDispLen;
            float meanAbsFwd = sumAbsFwd / count;
            return forwardRatio >= 0.70f && meanAbsFwd >= 0.02f;
        }

        private bool DetectUvRadialPupilScale(List<(int Vertex, Vector2 Delta)> eyeUvs)
        {
            var groups = SplitEyeSidesUv(eyeUvs);
            foreach (var group in groups)
            {
                if (group.Count < 3) continue;

                Vector2 uvCenter = Vector2.Zero;
                int valid = 0;
                for (int i = 0; i < group.Count; i++)
                {
                    var uv = model.Vertices[group[i].Vertex].Uv;
                    if (!IsFiniteVec2(uv)) continue;
                    uvCenter += uv;
                    valid++;
                }
                if (valid < 3) continue;
                uvCenter /= valid;

                float sumRadial = 0f, sumLen = 0f;
                float radU = 0f, radV = 0f;
                Vector2 sumDisp = Vector2.Zero;
                double beforeSq = 0, afterSq = 0;
                int samples = 0;

                for (int i = 0; i < group.Count; i++)
                {
                    var uv = model.Vertices[group[i].Vertex].Uv;
                    if (!IsFiniteVec2(uv)) continue;
                    var duv = group[i].Delta;
                    float len = duv.Length();
                    if (len <= 1e-6f) continue;

                    sumDisp += duv;
                    sumLen += len;
                    var r = uv - uvCenter;
                    float rLen = r.Length();
                    beforeSq += r.LengthSquared();
                    afterSq += (r + duv).LengthSquared();
                    if (rLen > 1e-6f)
                    {
                        var unitR = r / rLen;
                        sumRadial += Vector2.Dot(duv, unitR);
                        radU += duv.X * unitR.X;
                        radV += duv.Y * unitR.Y;
                        samples++;
                    }
                }

                if (samples < 3 || sumLen <= 1e-6f) continue;
                // Exclude uniform UV translation/sheet swap.
                float uniformCoherence = sumDisp.Length() / sumLen;
                if (uniformCoherence >= 0.65f) continue;

                float radialCoherence = MathF.Abs(sumRadial) / sumLen;
                float meanMag = sumLen / samples;
                float beforeRmsR = MathF.Sqrt((float)(beforeSq / samples));
                float afterRmsR = MathF.Sqrt((float)(afterSq / samples));
                float uvRadialDelta = beforeRmsR > 1e-6f ? MathF.Abs(afterRmsR / beforeRmsR - 1f) : 0f;
                bool sameSignAxes = (radU > 0f && radV > 0f) || (radU < 0f && radV < 0f);
                if (radialCoherence >= 0.60f && sameSignAxes && uvRadialDelta >= 0.1195f && meanMag >= MathF.Max(0.005f, beforeRmsR * 0.08f))
                    return true;
            }
            return false;
        }

        private static bool DetectUvUniformSwap(List<(int Vertex, Vector2 Delta)> eyeUvs)
        {
            if (eyeUvs.Count == 0) return false;
            Vector2 sumDisp = Vector2.Zero;
            float sumLen = 0f;
            int count = 0;

            for (int i = 0; i < eyeUvs.Count; i++)
            {
                var duv = eyeUvs[i].Delta;
                float len = duv.Length();
                if (len <= 1e-6f) continue;
                sumDisp += duv;
                sumLen += len;
                count++;
            }

            if (count == 0 || sumLen <= 1e-6f) return false;
            float coherence = sumDisp.Length() / sumLen;
            float meanMag = sumLen / count;
            return coherence >= 0.75f && meanMag >= 0.05f;
        }

        private List<List<(int Vertex, Vector3 Delta)>> SplitEyeSides(List<(int Vertex, Vector3 Delta)> verts)
        {
            if (!hasDistinctEyes || verts.Count < 6)
                return [verts];

            float splitX = 0.5f * (leftEyeCenter.X + rightEyeCenter.X);
            var left = new List<(int Vertex, Vector3 Delta)>();
            var right = new List<(int Vertex, Vector3 Delta)>();
            Vector3 sumL = Vector3.Zero, sumR = Vector3.Zero;

            for (int i = 0; i < verts.Count; i++)
            {
                var p = model.Vertices[verts[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                if (p.X >= splitX) { left.Add(verts[i]); sumL += p; }
                else { right.Add(verts[i]); sumR += p; }
            }

            if (left.Count >= 3 && right.Count >= 3)
            {
                var cL = sumL / left.Count;
                var cR = sumR / right.Count;
                if (MathF.Abs(cL.X - cR.X) >= MathF.Max(eyeSeparationX * 0.35f, eyeRadius * 0.6f))
                    return [left, right];
            }

            return [verts];
        }

        private List<List<(int Vertex, Vector2 Delta)>> SplitEyeSidesUv(List<(int Vertex, Vector2 Delta)> verts)
        {
            if (!hasDistinctEyes || verts.Count < 6)
                return [verts];

            float splitX = 0.5f * (leftEyeCenter.X + rightEyeCenter.X);
            var left = new List<(int Vertex, Vector2 Delta)>();
            var right = new List<(int Vertex, Vector2 Delta)>();

            for (int i = 0; i < verts.Count; i++)
            {
                var p = model.Vertices[verts[i].Vertex].Position;
                if (!IsFiniteVec3(p)) continue;
                if (p.X >= splitX) left.Add(verts[i]);
                else right.Add(verts[i]);
            }

            if (left.Count >= 3 && right.Count >= 3)
                return [left, right];
            return [verts];
        }

        private bool AreVerticesNearEyes(Dictionary<int, Vector3> posDeltas)
        {
            if (posDeltas.Count == 0) return false;
            float maxDist = MathF.Max(eyeRadius * 2.5f, eyeSeparationX * 0.70f);
            int near = 0, total = 0;
            foreach (var (v, _) in posDeltas)
            {
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                total++;
                float d = hasDistinctEyes
                    ? MathF.Min(Vector3.Distance(p, leftEyeCenter), Vector3.Distance(p, rightEyeCenter))
                    : Vector3.Distance(p, eyeCenter);
                if (d <= maxDist) near++;
            }
            return total > 0 && near >= total * 0.6f;
        }

        private bool IsSmallEyeRegionOverlay(Dictionary<int, Vector3> posDeltas)
        {
            if (posDeltas.Count == 0) return false;
            bool localized = posDeltas.Count <= 256 || (double)posDeltas.Count / Math.Max(headVertexCount, 1) < 0.15;
            return localized && AreVerticesNearEyes(posDeltas);
        }

        private bool DetermineIsHeadRelevant(MorphRawData raw)
        {
            // 1. Position vertices in faceMaterials or inside padded head bounding box (rest OR deformed position,
            // catching head decals collapsed at world origin at rest that translate into the head region).
            if (raw.HasDeformedHeadPos) return true;
            foreach (int v in raw.PositionVertices)
            {
                if (isFaceVertex[v]) return true;
                var p = model.Vertices[v].Position;
                if (!hasHeadBounds || !IsFiniteVec3(p)) continue;
                if (InsideBox(p, paddedHeadMin, paddedHeadMax))
                    return true;
                if (raw.PrimaryPosDeltas.TryGetValue(v, out var d) && IsFiniteVec3(d))
                {
                    var deformed = p + d;
                    if (IsFiniteVec3(deformed) && InsideBox(deformed, paddedHeadMin, paddedHeadMax))
                        return true;
                }
            }

            // 2. UV vertices on facial/eye vertices or inside padded head bounding box.
            foreach (int v in raw.UvVertices)
            {
                if (isFaceVertex[v]) return true;
                var p = model.Vertices[v].Position;
                if (hasHeadBounds && IsFiniteVec3(p) && InsideBox(p, paddedHeadMin, paddedHeadMax))
                    return true;
            }

            // 3. Material morph targeting facial/eye/head materials.
            if (raw.HasMaterialEffect)
            {
                foreach (int matIdx in raw.AffectedMaterials)
                {
                    if (faceMaterials.Contains(matIdx)) return true;
                    if (!nonHeadBodyMaterials.Contains(matIdx) && IsMaterialInsideHead(matIdx))
                        return true;
                }
                if (raw.HasAllMaterialsTarget && (faceMaterials.Count > 0 || hasHeadBounds))
                    return true;
            }

            // 4. Bone morph affecting head bone or a descendant of the head bone (e.g. eye/jaw bones).
            if (raw.HasBoneEffect)
            {
                foreach (int boneIdx in raw.AffectedBones)
                {
                    if (headBones.Contains(boneIdx)) return true;
                }
            }

            return false;
        }

        private bool IsMaterialInsideHead(int matIdx)
        {
            if (!hasHeadBounds || (uint)matIdx >= (uint)materialCount) return false;
            var verts = materialVertices[matIdx];
            if (verts.Count == 0) return false;
            int inside = 0, total = 0;
            foreach (int v in verts)
            {
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                total++;
                if (InsideBox(p, paddedHeadMin, paddedHeadMax)) inside++;
            }
            return total > 0 && (double)inside / total >= 0.75;
        }

        private string DetermineCoarseRegion(MorphRawData raw, byte morphPanel)
        {
            bool hasGeometry = raw.ExpandedVertices.Count > 0 || raw.AffectedMaterials.Count > 0
                || raw.HasAllMaterialsTarget || raw.AffectedBones.Count > 0;
            if (!hasGeometry) return "unknown";
            if (!raw.IsHeadRelevant) return "body";

            // Direct eye-bone shortcut for bone-only eye morphs.
            if (raw.ExpandedVertices.Count == 0 && !raw.HasMaterialEffect && raw.AffectedBones.Count > 0)
            {
                foreach (int bi in raw.AffectedBones)
                {
                    if (eyeBones.Contains(bi)) return "eye";
                    if (jawBones.Contains(bi)) return "mouth";
                }
            }

            // Material-only morphs without vertex offsets.
            if (raw.ExpandedVertices.Count == 0 && raw.HasMaterialEffect)
            {
                if (raw.AffectedMaterials.Count > 0)
                {
                    bool anyEye = false, anyEyelid = false, anyBrow = false, anyFace = false;
                    foreach (int m in raw.AffectedMaterials)
                    {
                        if (eyeMaterials.Contains(m)) anyEye = true;
                        if (eyelidLashMaterials.Contains(m)) anyEyelid = true;
                        if (eyebrowMaterials.Contains(m)) anyBrow = true;
                        if (faceMaterials.Contains(m)) anyFace = true;
                    }
                    if (anyEye || anyEyelid) return "eye";
                    if (anyBrow) return "forehead";

                    if (TryComputeMaterialsCentroid(raw.AffectedMaterials, out var matCentroid, out float matMeanAbsX))
                        return ClassifyHeadPointRegion(matCentroid, matMeanAbsX, morphPanel, 0f, 0f, 0f);
                    return anyFace ? "head_other" : "unknown";
                }
                return raw.HasAllMaterialsTarget ? "head_other" : "unknown";
            }

            // Compute displacement-weighted centroid (position deltas -> UV deltas -> unweighted expanded vertices -> bones).
            Vector3 centroid;
            float meanAbsX;
            if (!TryComputeRepresentativeCentroid(raw, out centroid, out meanAbsX))
            {
                if (!raw.HasDeformedHeadPos)
                    return "unknown";
                centroid = raw.DeformedHeadCentroid;
                meanAbsX = raw.DeformedHeadMeanAbsX;
            }

            if (hasHeadBounds && raw.EyeMaterialVertexFraction < 0.40f && !InsideBox(centroid, paddedHeadMin, paddedHeadMax))
            {
                if (TryComputeDeformedRepresentativeCentroid(raw, out var defCentroid, out float defMeanAbsX)
                    && InsideBox(defCentroid, paddedHeadMin, paddedHeadMax))
                {
                    centroid = defCentroid;
                    meanAbsX = defMeanAbsX;
                }
                else
                {
                    return "body";
                }
            }

            return ClassifyHeadPointRegion(
                centroid,
                meanAbsX,
                morphPanel,
                raw.EyeMaterialVertexFraction,
                raw.EyelidLashVertexFraction,
                raw.EyebrowVertexFraction);
        }

        private string ClassifyHeadPointRegion(
            Vector3 centroid,
            float meanAbsX,
            byte morphPanel,
            float eyeMatFrac,
            float eyelidLashFrac,
            float eyebrowFrac)
        {
            if (eyeMatFrac >= 0.40f) return "eye";

            if ((eyebrowFrac >= 0.40f || morphPanel == 1) && centroid.Y > eyeCenterY + eyeRadius * 0.25f)
                return "forehead";

            // Asymmetric eye Y-band: upper bound covers the full upper eyelid/eyelash below the brow
            // boundary, while lower bound stops at the lower eyelid so cheek decals cleanly report "cheek".
            float geomEyeTopY = MathF.Max(
                eyeMaxY + eyeRadius * 0.25f,
                eyeCenterY + MathF.Max(eyeRadius * 1.35f, headHeight * 0.085f));
            if (hasEyelidLashAnchor && eyelidLashMeanY > eyeCenterY)
                geomEyeTopY = MathF.Max(geomEyeTopY, eyelidLashMeanY + eyeRadius * 0.35f);

            float eyeTopY = hasEyebrowAnchor
                ? MathF.Min(eyebrowCenterY - 1e-4f, MathF.Max(geomEyeTopY, eyeCenterY + MathF.Max(eyeRadius * 2.0f, headHeight * 0.18f)))
                : geomEyeTopY;

            float eyeBottomY = eyeRadius > 1e-4f
                ? eyeCenterY - eyeRadius * 0.80f
                : eyeCenterY - headHeight * 0.06f;

            float lateralThreshold = eyeSeparationX > 1e-4f
                ? eyeSeparationX * 0.35f
                : headWidth * 0.18f;
            float mouthUpperY = hasMouthAnchor
                ? MathF.Min(eyeBottomY, 0.5f * (eyeBottomY + mouthCenterY))
                : eyeBottomY - headHeight * 0.12f;
            float chinUpperY = hasMouthAnchor
                ? MathF.Min(mouthCenterY - headHeight * 0.10f, headMin.Y + headHeight * 0.12f)
                : headMin.Y + headHeight * 0.12f;

            if (centroid.Y > eyeTopY)
                return "forehead";

            if (centroid.Y >= eyeBottomY)
            {
                if (eyelidLashFrac >= 0.25f || meanAbsX <= MathF.Max(eyeSeparationX * 1.15f, headWidth * 0.42f))
                    return "eye";
                return "head_other";
            }

            // Below eye band.
            if (centroid.Y <= chinUpperY)
                return "chin";

            if (centroid.Y <= mouthUpperY)
            {
                float lowerCheekLateral = eyeSeparationX > 1e-4f
                    ? eyeSeparationX * 0.55f
                    : headWidth * 0.25f;
                if (morphPanel != 3 && meanAbsX > lowerCheekLateral)
                    return "cheek";
                return "mouth";
            }

            // Between eye band and mouth band.
            return meanAbsX > lateralThreshold ? "cheek" : "nose";
        }

        private bool TryComputeDeformedRepresentativeCentroid(MorphRawData raw, out Vector3 centroid, out float meanAbsX)
        {
            if (raw.PrimaryPosDeltas.Count > 0)
            {
                Vector3 weightedPos = Vector3.Zero;
                float weightSum = 0f;
                float absXSum = 0f;
                foreach (var (v, d) in raw.PrimaryPosDeltas)
                {
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p) || !IsFiniteVec3(d)) continue;
                    var def = p + d;
                    if (!IsFiniteVec3(def)) continue;
                    float w = d.Length();
                    if (w <= 0f) continue;
                    weightedPos += def * w;
                    absXSum += MathF.Abs(def.X - headCenterX) * w;
                    weightSum += w;
                }
                if (weightSum > 0f)
                {
                    var primaryDef = weightedPos / weightSum;
                    if (!hasHeadBounds || InsideBox(primaryDef, paddedHeadMin, paddedHeadMax))
                    {
                        centroid = primaryDef;
                        meanAbsX = absXSum / weightSum;
                        return true;
                    }
                }
            }

            // Fallback across all expanded Position branches (e.g. Flip morph where a secondary slot moves
            // an origin-collapsed decal into head bounds while PrimaryPosDeltas is empty or on the body).
            if (raw.HasDeformedHeadPos)
            {
                centroid = raw.DeformedHeadCentroid;
                meanAbsX = raw.DeformedHeadMeanAbsX;
                return true;
            }

            centroid = Vector3.Zero;
            meanAbsX = 0f;
            return false;
        }

        private bool TryComputeRepresentativeCentroid(MorphRawData raw, out Vector3 centroid, out float meanAbsX)
        {
            if (raw.PrimaryPosDeltas.Count > 0)
            {
                Vector3 weightedPos = Vector3.Zero;
                float weightSum = 0f;
                float absXSum = 0f;
                foreach (var (v, d) in raw.PrimaryPosDeltas)
                {
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p)) continue;
                    float w = d.Length();
                    if (w <= 0f) continue;
                    weightedPos += p * w;
                    absXSum += MathF.Abs(p.X - headCenterX) * w;
                    weightSum += w;
                }
                if (weightSum > 0f)
                {
                    centroid = weightedPos / weightSum;
                    meanAbsX = absXSum / weightSum;
                    return true;
                }
            }

            if (raw.PrimaryUvDeltas.Count > 0)
            {
                Vector3 weightedPos = Vector3.Zero;
                float weightSum = 0f;
                float absXSum = 0f;
                foreach (var (v, duv) in raw.PrimaryUvDeltas)
                {
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p)) continue;
                    float w = duv.Length();
                    if (w <= 0f) continue;
                    weightedPos += p * w;
                    absXSum += MathF.Abs(p.X - headCenterX) * w;
                    weightSum += w;
                }
                if (weightSum > 0f)
                {
                    centroid = weightedPos / weightSum;
                    meanAbsX = absXSum / weightSum;
                    return true;
                }
            }

            if (raw.ExpandedVertices.Count > 0)
            {
                Vector3 sum = Vector3.Zero;
                float absXSum = 0f;
                int count = 0;
                foreach (int v in raw.ExpandedVertices)
                {
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p)) continue;
                    sum += p;
                    absXSum += MathF.Abs(p.X - headCenterX);
                    count++;
                }
                if (count > 0)
                {
                    centroid = sum / count;
                    meanAbsX = absXSum / count;
                    return true;
                }
            }

            if (raw.AffectedBones.Count > 0)
            {
                Vector3 sum = Vector3.Zero;
                float absXSum = 0f;
                int count = 0;
                foreach (int bi in raw.AffectedBones)
                {
                    var p = model.Bones[bi].Position;
                    if (!IsFiniteVec3(p)) continue;
                    sum += p;
                    absXSum += MathF.Abs(p.X - headCenterX);
                    count++;
                }
                if (count > 0)
                {
                    centroid = sum / count;
                    meanAbsX = absXSum / count;
                    return true;
                }
            }

            centroid = Vector3.Zero;
            meanAbsX = 0f;
            return false;
        }

        private bool TryComputeMaterialsCentroid(HashSet<int> matIndices, out Vector3 centroid, out float meanAbsX)
        {
            Vector3 sum = Vector3.Zero;
            float absXSum = 0f;
            int count = 0;
            foreach (int m in matIndices)
            {
                if ((uint)m >= (uint)materialCount) continue;
                foreach (int v in materialVertices[m])
                {
                    var p = model.Vertices[v].Position;
                    if (!IsFiniteVec3(p)) continue;
                    sum += p;
                    absXSum += MathF.Abs(p.X - headCenterX);
                    count++;
                }
            }
            if (count > 0)
            {
                centroid = sum / count;
                meanAbsX = absXSum / count;
                return true;
            }
            centroid = Vector3.Zero;
            meanAbsX = 0f;
            return false;
        }

        private float ComputeUnweightedMeanAbsX(HashSet<int> verts)
        {
            if (verts.Count == 0) return 0f;
            float sum = 0f;
            int count = 0;
            foreach (int v in verts)
            {
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                sum += MathF.Abs(p.X - headCenterX);
                count++;
            }
            return count > 0 ? sum / count : 0f;
        }

        private void AssignClustersAndSparseOverlays(MorphRawData[] rawList, string?[] clusters, bool[] isSparseFlags)
        {
            // 1. Identify empty morphs and non-head body morphs first.
            for (int i = 0; i < morphCount; i++)
            {
                var raw = rawList[i];
                bool hasAnyEffect = raw.ExpandedVertices.Count > 0 || raw.HasMaterialEffect
                    || raw.HasUvEffect || raw.HasBoneEffect;
                if (!hasAnyEffect)
                {
                    clusters[i] = "empty";
                }
                else if (!raw.IsHeadRelevant)
                {
                    clusters[i] = "body";
                }
            }

            // 2. Mouth clustering: split into mouth_primary vs mouth_modifier purely geometrically.
            AssignMouthClusters(rawList, clusters);

            // 3. Eyelid clustering: spatial vertex overlap connected components with sidedness isolation.
            AssignEyelidClusters(rawList, clusters);

            // 4. Eyebrow clustering: spatial vertex overlap connected components with sidedness isolation.
            AssignEyebrowClusters(rawList, clusters);

            // 5. Eye special morphs (pupil scale / eye overlay / eye swap / non-position panel-2 eye morphs).
            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                var raw = rawList[i];
                byte panel = model.Morphs[i].ControlPanel;
                if (raw.HasPupilScaleRisk || raw.HasEyeWidenRisk || raw.HasEyeOverlayOrSwapRisk
                    || (panel == 2 && (raw.HasMaterialEffect || raw.HasUvEffect || raw.HasBoneEffect)))
                {
                    clusters[i] = "eye_special";
                }
            }

            // 6. Sparse head overlay detection & decal_or_sparse_overlay cluster assignment.
            var corePosSets = new List<HashSet<int>>();
            for (int i = 0; i < morphCount; i++)
            {
                string? c = clusters[i];
                if (c is not null && rawList[i].PositionVertices.Count > 0
                    && (c == "mouth_primary" || c == "mouth_modifier"
                        || c.StartsWith("eyelid_", StringComparison.Ordinal)
                        || c.StartsWith("eyebrow_", StringComparison.Ordinal)))
                {
                    corePosSets.Add(rawList[i].PositionVertices);
                }
            }

            for (int i = 0; i < morphCount; i++)
            {
                var raw = rawList[i];
                if (!raw.IsHeadRelevant || raw.PositionVertices.Count == 0) continue;

                int posCount = raw.PositionVertices.Count;
                bool isSmall = posCount <= 64 || (double)posCount / Math.Max(headVertexCount, 1) < 0.005;
                if (!isSmall) continue;

                string? c = clusters[i];
                bool isCoreCluster = c is not null && (c == "mouth_primary" || c == "mouth_modifier"
                    || c.StartsWith("eyelid_", StringComparison.Ordinal)
                    || c.StartsWith("eyebrow_", StringComparison.Ordinal));
                if (isCoreCluster) continue;

                byte panel = model.Morphs[i].ControlPanel;
                // A pure radial pupil-scale morph on the eye panel scales the iris/pupil mesh itself, not a decal overlay.
                if (raw.HasPupilScaleRisk && !raw.HasEyeOverlayOrSwapRisk && panel == 2)
                    continue;

                bool disconnectedFromCore = true;
                for (int k = 0; k < corePosSets.Count; k++)
                {
                    if (VertexOverlapRatio(raw.PositionVertices, corePosSets[k]) >= 0.25)
                    {
                        disconnectedFromCore = false;
                        break;
                    }
                }

                if (panel == 4 || disconnectedFromCore)
                {
                    isSparseFlags[i] = true;
                    if (clusters[i] is null)
                        clusters[i] = "decal_or_sparse_overlay";
                }
            }

            // 7. Remaining head-relevant morphs fall back cleanly by panel or head_other.
            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                byte panel = model.Morphs[i].ControlPanel;
                clusters[i] = panel switch
                {
                    1 => "eyebrow_both",
                    2 => "eye_special",
                    3 => "mouth_primary",
                    _ => "head_other",
                };
            }
        }

        private void AssignMouthClusters(MorphRawData[] rawList, string?[] clusters)
        {
            var panel3PosCandidates = new List<int>();
            var panel3NonPosCandidates = new List<int>();

            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                var raw = rawList[i];
                if (model.Morphs[i].ControlPanel != 3) continue;
                if (raw.PositionVertices.Count > 0) panel3PosCandidates.Add(i);
                else panel3NonPosCandidates.Add(i);
            }

            var mouthCandidates = new List<int>(panel3PosCandidates);

            // Also include head-relevant mouth-region position morphs on other panels when they deform lips.
            float minMeanDisp = MathF.Max(1e-4f, headHeight * 0.002f);
            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                byte panel = model.Morphs[i].ControlPanel;
                if (panel is 1 or 2 or 3) continue;
                var raw = rawList[i];
                if (!raw.IsHeadRelevant || raw.CoarseRegion != "mouth" || raw.PositionVertices.Count == 0) continue;
                if (raw.HasPupilScaleRisk || raw.HasEyeWidenRisk || raw.HasEyeOverlayOrSwapRisk) continue;

                float meanDisp = raw.TotalPosEnergy / Math.Max(raw.PrimaryPosDeltas.Count, 1);
                if (meanDisp < minMeanDisp) continue;

                bool predominantlyForwardPop = raw.TotalPosEnergy > 1e-6f && raw.SumAbsForward / raw.TotalPosEnergy >= 0.70f;
                if (predominantlyForwardPop) continue;

                if (panel3PosCandidates.Count > 0)
                {
                    bool overlapsPanel3Mouth = false;
                    for (int k = 0; k < panel3PosCandidates.Count; k++)
                    {
                        if (VertexOverlapRatio(raw.PositionVertices, rawList[panel3PosCandidates[k]].PositionVertices) >= 0.25)
                        {
                            overlapsPanel3Mouth = true;
                            break;
                        }
                    }
                    if (overlapsPanel3Mouth) mouthCandidates.Add(i);
                }
                else if (raw.PositionVertices.Count >= 4)
                {
                    mouthCandidates.Add(i);
                }
            }

            foreach (int i in panel3NonPosCandidates)
                clusters[i] = "mouth_primary";

            if (mouthCandidates.Count == 0) return;

            int maxVertCount = 0;
            float maxEnergy = 0f;
            for (int k = 0; k < mouthCandidates.Count; k++)
            {
                var raw = rawList[mouthCandidates[k]];
                if (raw.PositionVertices.Count > maxVertCount) maxVertCount = raw.PositionVertices.Count;
                if (raw.TotalPosEnergy > maxEnergy) maxEnergy = raw.TotalPosEnergy;
            }

            // Compute vertical opening and lateral spread baselines from broad mouth candidates.
            float maxVertOpening = 0f;
            float broadAbsXSum = 0f;
            int broadCount = 0;
            for (int k = 0; k < mouthCandidates.Count; k++)
            {
                var raw = rawList[mouthCandidates[k]];
                if (raw.PositionVertices.Count >= maxVertCount * 0.55)
                {
                    maxVertOpening = MathF.Max(maxVertOpening, raw.VerticalOpening);
                    broadAbsXSum += raw.MeanAbsX;
                    broadCount++;
                }
            }
            if (broadCount == 0)
            {
                for (int k = 0; k < mouthCandidates.Count; k++)
                {
                    var raw = rawList[mouthCandidates[k]];
                    maxVertOpening = MathF.Max(maxVertOpening, raw.VerticalOpening);
                    broadAbsXSum += raw.MeanAbsX;
                    broadCount++;
                }
            }
            float primaryMeanAbsX = broadCount > 0 ? broadAbsXSum / broadCount : 0f;

            for (int k = 0; k < mouthCandidates.Count; k++)
            {
                int idx = mouthCandidates[k];
                var raw = rawList[idx];
                int vCount = raw.PositionVertices.Count;

                if (mouthCandidates.Count < 2)
                {
                    clusters[idx] = "mouth_primary";
                    continue;
                }

                double maxContainedInLarger = 0.0;
                for (int j = 0; j < mouthCandidates.Count; j++)
                {
                    int otherIdx = mouthCandidates[j];
                    if (otherIdx == idx) continue;
                    var other = rawList[otherIdx];
                    if (other.PositionVertices.Count <= vCount) continue;
                    double ratio = VertexOverlapRatio(raw.PositionVertices, other.PositionVertices);
                    if (ratio > maxContainedInLarger) maxContainedInLarger = ratio;
                }

                bool localizedCount = vCount < maxVertCount * 0.55;
                bool veryLocalizedCount = vCount < maxVertCount * 0.35;
                bool lateralCornerBiased = primaryMeanAbsX > 1e-5f && raw.MeanAbsX > primaryMeanAbsX * 1.15f;
                bool horizontalDominant = raw.SumAbsDeltaX / (raw.SumAbsDeltaY + 1e-6f) > 1.2f;
                bool smallVerticalOpening = maxVertOpening > 1e-5f && raw.VerticalOpening < maxVertOpening * 0.55f;
                bool lowEnergy = maxEnergy > 1e-5f && raw.TotalPosEnergy < maxEnergy * 0.40f;

                bool isModifier =
                    // Localized subset strongly contained inside a larger mouth shape, excluding full-opening lower-lip primaries.
                    (localizedCount && maxContainedInLarger >= 0.70
                        && (smallVerticalOpening || lateralCornerBiased || lowEnergy || veryLocalizedCount))
                    // Predominantly horizontal / corner motion with small vertical opening relative to mouth primaries.
                    || (horizontalDominant && (maxVertOpening <= 1e-5f || raw.VerticalOpening < maxVertOpening * 0.50f)
                        && (vCount < maxVertCount * 0.80 || lateralCornerBiased))
                    // Very small localized corner morph even if disjoint from main lip vertices.
                    || (veryLocalizedCount && lowEnergy && (smallVerticalOpening || lateralCornerBiased));

                clusters[idx] = isModifier ? "mouth_modifier" : "mouth_primary";
            }
        }

        private void AssignEyelidClusters(MorphRawData[] rawList, string?[] clusters)
        {
            var panel2Eyelids = new List<int>();
            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                var raw = rawList[i];
                if (model.Morphs[i].ControlPanel != 2 || raw.PositionVertices.Count == 0) continue;
                if (IsPureEyeSpecial(raw)) continue;
                panel2Eyelids.Add(i);
            }

            var eyelidCandidates = new List<int>(panel2Eyelids);
            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                byte panel = model.Morphs[i].ControlPanel;
                if (panel is 1 or 2 or 3) continue;
                var raw = rawList[i];
                if (!raw.IsHeadRelevant || raw.PositionVertices.Count == 0) continue;
                if (IsPureEyeSpecial(raw)) continue;

                bool predominantlyForwardPop = raw.TotalPosEnergy > 1e-6f && raw.SumAbsForward / raw.TotalPosEnergy >= 0.70f;
                if (predominantlyForwardPop) continue;

                bool overlapsEyelid = false;
                for (int k = 0; k < panel2Eyelids.Count; k++)
                {
                    if (VertexOverlapRatio(raw.PositionVertices, rawList[panel2Eyelids[k]].PositionVertices) >= 0.25)
                    {
                        overlapsEyelid = true;
                        break;
                    }
                }
                if (overlapsEyelid || (raw.EyelidLashVertexFraction >= 0.30f && raw.CoarseRegion == "eye"))
                    eyelidCandidates.Add(i);
            }

            ClusterBySideAndVertexOverlap(rawList, eyelidCandidates, "eyelid", clusters);
        }

        private void AssignEyebrowClusters(MorphRawData[] rawList, string?[] clusters)
        {
            var panel1Brows = new List<int>();
            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                var raw = rawList[i];
                if (model.Morphs[i].ControlPanel != 1 || raw.PositionVertices.Count == 0) continue;
                panel1Brows.Add(i);
            }

            var browCandidates = new List<int>(panel1Brows);
            for (int i = 0; i < morphCount; i++)
            {
                if (clusters[i] is not null) continue;
                byte panel = model.Morphs[i].ControlPanel;
                if (panel is 1 or 2 or 3) continue;
                var raw = rawList[i];
                if (!raw.IsHeadRelevant || raw.PositionVertices.Count == 0) continue;

                bool predominantlyForwardPop = raw.TotalPosEnergy > 1e-6f && raw.SumAbsForward / raw.TotalPosEnergy >= 0.70f;
                if (predominantlyForwardPop) continue;

                bool overlapsBrow = false;
                for (int k = 0; k < panel1Brows.Count; k++)
                {
                    if (VertexOverlapRatio(raw.PositionVertices, rawList[panel1Brows[k]].PositionVertices) >= 0.25)
                    {
                        overlapsBrow = true;
                        break;
                    }
                }
                if (overlapsBrow || (raw.EyebrowVertexFraction >= 0.30f && raw.CoarseRegion == "forehead"))
                    browCandidates.Add(i);
            }

            ClusterBySideAndVertexOverlap(rawList, browCandidates, "eyebrow", clusters);
        }

        private static bool IsPureEyeSpecial(MorphRawData raw)
        {
            if (!raw.HasPupilScaleRisk && !raw.HasEyeOverlayOrSwapRisk) return false;
            return !raw.HasNonEyeVerticalEyelidMotion;
        }

        private void ClusterBySideAndVertexOverlap(
            MorphRawData[] rawList,
            List<int> candidates,
            string prefix,
            string?[] clusters)
        {
            if (candidates.Count == 0) return;

            // Partition by geometric sidedness first so a bilateral blink/brow morph never
            // transitively merges a disjoint left-only wink and right-only wink into the same cluster.
            var buckets = new Dictionary<SideBucket, List<int>>
            {
                [SideBucket.Left] = [],
                [SideBucket.Right] = [],
                [SideBucket.Both] = [],
            };

            foreach (int idx in candidates)
                buckets[DetermineSideBucket(rawList[idx].PositionVertices)].Add(idx);

            foreach (var side in new[] { SideBucket.Left, SideBucket.Right, SideBucket.Both })
            {
                var list = buckets[side];
                if (list.Count == 0) continue;

                string sideSuffix = side switch
                {
                    SideBucket.Left => "left",
                    SideBucket.Right => "right",
                    _ => "both",
                };

                var components = BuildOverlapComponents(rawList, list, 0.25);

                // Sort deterministically: largest union vertex coverage first, tie-break by lowest PmxIndex.
                components.Sort((a, b) =>
                {
                    int cmp = b.UnionVertexCount.CompareTo(a.UnionVertexCount);
                    return cmp != 0 ? cmp : a.MinPmxIndex.CompareTo(b.MinPmxIndex);
                });

                for (int c = 0; c < components.Count; c++)
                {
                    string label = c == 0 ? $"{prefix}_{sideSuffix}" : $"{prefix}_{sideSuffix}_{c}";
                    foreach (int morphIdx in components[c].Members)
                        clusters[morphIdx] = label;
                }
            }
        }

        private SideBucket DetermineSideBucket(HashSet<int> posVerts)
        {
            if (posVerts.Count == 0) return SideBucket.Both;

            float splitX = hasDistinctEyes ? 0.5f * (leftEyeCenter.X + rightEyeCenter.X) : headCenterX;
            float sideEps = MathF.Max(eyeSeparationX * 0.12f, 1e-3f);

            int leftCount = 0, rightCount = 0;
            float sumX = 0f;
            int total = 0;

            foreach (int v in posVerts)
            {
                var p = model.Vertices[v].Position;
                if (!IsFiniteVec3(p)) continue;
                total++;
                sumX += p.X;
                if (p.X > splitX + sideEps) leftCount++;
                else if (p.X < splitX - sideEps) rightCount++;
            }

            if (total == 0) return SideBucket.Both;

            int sidedTotal = leftCount + rightCount;
            if (leftCount > 0 && rightCount > 0)
            {
                int minSide = Math.Min(leftCount, rightCount);
                if (minSide >= Math.Max(1, (int)(sidedTotal * 0.15)))
                    return SideBucket.Both;
                return leftCount > rightCount ? SideBucket.Left : SideBucket.Right;
            }
            if (leftCount > 0) return SideBucket.Left;
            if (rightCount > 0) return SideBucket.Right;

            float meanX = sumX / total;
            if (meanX > splitX + sideEps) return SideBucket.Left;
            if (meanX < splitX - sideEps) return SideBucket.Right;
            return SideBucket.Both;
        }

        private static List<(List<int> Members, int UnionVertexCount, int MinPmxIndex)> BuildOverlapComponents(
            MorphRawData[] rawList,
            List<int> indices,
            double minOverlap)
        {
            int n = indices.Count;
            var visited = new bool[n];
            var components = new List<(List<int> Members, int UnionVertexCount, int MinPmxIndex)>();

            for (int start = 0; start < n; start++)
            {
                if (visited[start]) continue;
                var members = new List<int>();
                var unionVerts = new HashSet<int>();
                var queue = new Queue<int>();
                visited[start] = true;
                queue.Enqueue(start);
                int minPmx = int.MaxValue;

                while (queue.Count > 0)
                {
                    int cur = queue.Dequeue();
                    int curIdx = indices[cur];
                    members.Add(curIdx);
                    if (curIdx < minPmx) minPmx = curIdx;
                    var curVerts = rawList[curIdx].PositionVertices;
                    unionVerts.UnionWith(curVerts);

                    for (int next = 0; next < n; next++)
                    {
                        if (visited[next]) continue;
                        if (VertexOverlapRatio(curVerts, rawList[indices[next]].PositionVertices) >= minOverlap)
                        {
                            visited[next] = true;
                            queue.Enqueue(next);
                        }
                    }
                }

                components.Add((members, unionVerts.Count, minPmx));
            }

            return components;
        }

        private static bool IsHeadBoneName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var span = name.AsSpan().Trim();
            return span is "頭" or "头"
                || span.Equals("head", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsEyeBoneName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var span = name.AsSpan().Trim();
            return span is "左目" or "右目" or "両目" or "左目先" or "右目先" or "左眼" or "右眼" or "双眼"
                || span.Equals("eye_l", StringComparison.OrdinalIgnoreCase)
                || span.Equals("eye_r", StringComparison.OrdinalIgnoreCase)
                || span.Equals("eyes", StringComparison.OrdinalIgnoreCase)
                || span.Equals("left eye", StringComparison.OrdinalIgnoreCase)
                || span.Equals("right eye", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLeftEyeBoneName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var span = name.AsSpan().Trim();
            return span is "左目" or "左眼" or "左目先"
                || span.Equals("eye_l", StringComparison.OrdinalIgnoreCase)
                || span.Equals("left eye", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRightEyeBoneName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var span = name.AsSpan().Trim();
            return span is "右目" or "右眼" or "右目先"
                || span.Equals("eye_r", StringComparison.OrdinalIgnoreCase)
                || span.Equals("right eye", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsJawBoneName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var span = name.AsSpan().Trim();
            return span is "顎" or "あご" or "下顎" or "下颚"
                || span.Equals("jaw", StringComparison.OrdinalIgnoreCase);
        }

        private static bool InsideBox(Vector3 p, Vector3 min, Vector3 max) =>
            p.X >= min.X && p.X <= max.X
            && p.Y >= min.Y && p.Y <= max.Y
            && p.Z >= min.Z && p.Z <= max.Z;

        private static bool IsFiniteVec2(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);
        private static bool IsFiniteVec3(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
        private static bool IsFiniteVec4(Vector4 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);
        private static bool IsFiniteQuat(Quaternion q) => float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);
    }
}
