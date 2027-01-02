using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

internal static partial class MorphSafety
{
    public static object AuditTimeline(Template scene, PmmModel actor, int start, int end, MorphSafetyRequest? request = null) =>
        AuditEngine.RunTimeline(scene, actor, start, end, request);

    public static object AuditCombination(
        PmxModel model,
        IReadOnlyList<(string Track, int PmxIndex, float Weight)> weights,
        double activeThreshold = 0.05,
        double overstackLimit = 1.05) =>
        AuditEngine.RunCombination(model, weights, activeThreshold, overstackLimit);

    internal static object BuildCatalogSummary(MorphModelAnalysis analysis) =>
        AuditEngine.SummarizeCatalog(analysis);

    private static class AuditEngine
    {
        const string CodeMutualExclusion = "MUTUAL_EXCLUSION_CONFLICT";
        const string CodeOverstack = "MORPH_OVERSTACK";
        const string CodePupilScale = "PUPIL_SCALE_CAUTION";
        const string CodeEyeOverlay = "EYE_OVERLAY_CAUTION";
        const string CodeEyeWiden = "EYE_WIDEN_CAUTION";

        const string SeverityWarning = "warning";
        const string SeverityCaution = "caution";
        const string SeverityInfo = "info";

        const string FlagPupilScaleRisk = "PUPIL_SCALE_RISK";
        const string FlagEyeOverlayOrSwap = "EYE_OVERLAY_OR_SWAP";
        const string FlagEyeWidenRisk = "EYE_WIDEN_RISK";

        const double DefaultActiveThreshold = 0.05;
        const double DefaultOverstackLimit = 1.05;
        const double MouthModifierOverlapThreshold = 0.25;
        const float MouthModifierDirectionDotThreshold = 0.5f;
        const double OverstackOverlapThreshold = 0.20;
        const double OverstackEpsilon = 1e-9;
        const int MaxCrossfadeFrames = 6;
        const double CrossfadeMonoEps = 1e-6;
        const int MaxExpansionDepth = 32;
        const int MaxExpandedNodes = 65_536;

        static readonly HashSet<int> EmptyVertices = [];
        static readonly HashSet<int> EmptyNodes = [];

        sealed record TrackEvaluator(string Track, int PmxIndex, MorphCatalogEntry Entry, MmdMorphMotionAdapter Evaluator);

        sealed record ActiveMorph(
            string Track,
            int PmxIndex,
            float Weight,
            MorphCatalogEntry Entry,
            bool IsComposite,
            List<(int LeafIndex, float Weight)> ActiveLeaves,
            HashSet<int> ActiveCompositeNodes,
            string[] RuntimeClusters,
            HashSet<int> Vertices,
            Vector3? DominantDirection,
            HashSet<int> MouthModifierVertices,
            Vector3? MouthModifierDirection);

        readonly record struct IntervalKey(string Code, string Cluster, string TrackSignature);

        sealed record FrameFinding(
            string Code,
            string Severity,
            string Cluster,
            string[] Tracks,
            string[] MorphNames,
            string TrackSignature,
            double WeightSum,
            Dictionary<string, double> Weights);

        sealed record IntervalReport(
            string Code,
            string Severity,
            string Cluster,
            string[] Tracks,
            string[] MorphNames,
            int Start,
            int End,
            int FrameCount,
            int PeakFrame,
            double PeakWeightSum,
            Dictionary<string, double> PeakWeights,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsCrossfade = null);

        sealed record FindingReport(
            string Code,
            string Severity,
            string Cluster,
            string[] Tracks,
            string[] MorphNames,
            double WeightSum,
            Dictionary<string, double> Weights,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsCrossfade = null);

        sealed class OpenInterval(
            string code,
            string severity,
            string cluster,
            string[] tracks,
            string[] morphNames,
            string trackSignature,
            int start,
            int end,
            int peakFrame,
            double peakWeightSum,
            Dictionary<string, double> peakWeights)
        {
            public string Code { get; } = code;
            public string Severity { get; set; } = severity;
            public bool IsCrossfade { get; set; }
            public string Cluster { get; } = cluster;
            public string[] Tracks { get; } = tracks;
            public string[] MorphNames { get; } = morphNames;
            public string TrackSignature { get; } = trackSignature;
            public int Start { get; } = start;
            public int End { get; set; } = end;
            public int PeakFrame { get; set; } = peakFrame;
            public double PeakWeightSum { get; set; } = peakWeightSum;
            public Dictionary<string, double> PeakWeights { get; set; } = peakWeights;
        }

        public static object RunTimeline(Template scene, PmmModel actor, int start, int end, MorphSafetyRequest? request)
        {
            if (scene is null || actor is null)
                throw new InvalidDataException("invalid morph safety arguments");
            Require(scene.Models.ContainsKey(actor.Index), "unknown actor");
            Require(start >= 0 && end > start, "invalid morph safety window");

            if (request != null)
                ValidateRequest(request);

            double activeThreshold = request?.ActiveThreshold ?? DefaultActiveThreshold;
            double overstackLimit = request?.OverstackLimit ?? DefaultOverstackLimit;
            bool detail = request?.Detail ?? false;
            bool includeOtherPanel = request?.IncludeOtherPanel ?? true;

            var model = scene.Models[actor.Index].Model;
            var analysis = AnalyzeModel(model);
            var entryByPmx = BuildEntryMap(analysis);

            string morphPrefix = $"m{actor.Index}/f";
            var trackEvaluators = new List<TrackEvaluator>();
            foreach (var pair in scene.Tracks.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!pair.Key.StartsWith(morphPrefix, StringComparison.Ordinal)) continue;
                if (pair.Value.Length == 0 || pair.Value[0] is not PmmMorphKeyframe) continue;
                if (!scene.TryBound(pair.Key, out var bound) || bound == null) continue;
                int pmxIndex = bound.PmxIndex;
                if (!entryByPmx.TryGetValue(pmxIndex, out var entry)) continue;
                if (!includeOtherPanel && entry.ControlPanel == 4) continue;
                if (!entry.IsHeadRelevant) continue;
                bool alwaysZero = activeThreshold > 0.0 && pair.Value.Cast<PmmMorphKeyframe>().All(k => k.Weight == 0f);
                if (alwaysZero) continue;
                trackEvaluators.Add(new TrackEvaluator(pair.Key, pmxIndex, entry, MorphTiming.Evaluator(pair.Key, pair.Value)));
            }

            var evaluatorByTrack = new Dictionary<string, TrackEvaluator>(trackEvaluators.Count, StringComparer.Ordinal);
            foreach (var te in trackEvaluators)
                evaluatorByTrack[te.Track] = te;

            var open = new Dictionary<IntervalKey, OpenInterval>();
            var completed = new List<OpenInterval>();
            var rawDetailFrames = detail ? new List<(int Frame, List<FrameFinding> Findings)>() : null;
            var unionCache = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            var active = new List<ActiveMorph>(trackEvaluators.Count);
            var seenKeys = new HashSet<IntervalKey>();
            var toClose = new List<IntervalKey>();

            for (int f = start; f < end; f++)
            {
                active.Clear();
                foreach (var track in trackEvaluators)
                {
                    float weight = track.Evaluator.Evaluate(f)[0];
                    if (!float.IsFinite(weight)) continue;
                    double absWeight = Math.Abs((double)weight);
                    if (absWeight <= 0.0 || (!IsCompositeMorph(model, track.PmxIndex) && absWeight < activeThreshold)) continue;
                    var built = BuildActiveMorph(model, analysis, entryByPmx, unionCache,
                        track.Track, track.PmxIndex, weight, track.Entry, activeThreshold);
                    if (built != null)
                        active.Add(built);
                }

                var frameFindings = EvaluateActiveMorphs(analysis, entryByPmx, active, overstackLimit);

                seenKeys.Clear();
                foreach (var finding in frameFindings)
                {
                    var key = new IntervalKey(finding.Code, finding.Cluster, finding.TrackSignature);
                    if (!seenKeys.Add(key)) continue;

                    if (open.TryGetValue(key, out var iv) && iv.End == f)
                    {
                        iv.End = f + 1;
                        if (finding.WeightSum > iv.PeakWeightSum + 1e-12)
                        {
                            iv.PeakFrame = f;
                            iv.PeakWeightSum = finding.WeightSum;
                            iv.PeakWeights = finding.Weights;
                        }
                    }
                    else
                    {
                        if (iv != null) completed.Add(iv);
                        open[key] = new OpenInterval(
                            finding.Code,
                            finding.Severity,
                            finding.Cluster,
                            finding.Tracks,
                            finding.MorphNames,
                            finding.TrackSignature,
                            f,
                            f + 1,
                            f,
                            finding.WeightSum,
                            finding.Weights);
                    }
                }

                if (open.Count > seenKeys.Count)
                {
                    toClose.Clear();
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

                if (rawDetailFrames != null && frameFindings.Count > 0)
                    rawDetailFrames.Add((f, frameFindings));
            }

            foreach (var iv in open.Values)
                completed.Add(iv);

            var orderedIntervals = completed
                .OrderBy(iv => iv.Start)
                .ThenBy(iv => iv.Code, StringComparer.Ordinal)
                .ThenBy(iv => iv.Cluster, StringComparer.Ordinal)
                .ThenBy(iv => iv.TrackSignature, StringComparer.Ordinal)
                .ToArray();

            foreach (var iv in orderedIntervals)
            {
                if (iv.Code == CodeMutualExclusion &&
                    IsCleanCrossfade(model, analysis, entryByPmx, iv, evaluatorByTrack, activeThreshold, overstackLimit))
                {
                    iv.Severity = SeverityInfo;
                    iv.IsCrossfade = true;
                }
            }

            var counts = new
            {
                totalIntervals = orderedIntervals.Length,
                mutualExclusion = orderedIntervals.Count(iv => iv.Code == CodeMutualExclusion && !iv.IsCrossfade),
                crossfadeTransitions = orderedIntervals.Count(iv => iv.IsCrossfade),
                overstack = orderedIntervals.Count(iv => iv.Code == CodeOverstack),
                pupilScale = orderedIntervals.Count(iv => iv.Code == CodePupilScale),
                eyeOverlay = orderedIntervals.Count(iv => iv.Code == CodeEyeOverlay),
                eyeWiden = orderedIntervals.Count(iv => iv.Code == CodeEyeWiden)
            };

            var intervals = orderedIntervals.Select(iv => new IntervalReport(
                iv.Code,
                iv.Severity,
                iv.Cluster,
                iv.Tracks,
                iv.MorphNames,
                iv.Start,
                iv.End,
                iv.End - iv.Start,
                iv.PeakFrame,
                Round6(iv.PeakWeightSum),
                iv.PeakWeights,
                iv.IsCrossfade ? true : (bool?)null)).ToArray();

            object[]? detailFrames = null;
            if (rawDetailFrames != null)
            {
                Dictionary<IntervalKey, List<(int Start, int End)>>? crossfadeRangesByKey = null;
                foreach (var iv in orderedIntervals)
                {
                    if (!iv.IsCrossfade) continue;
                    crossfadeRangesByKey ??= new Dictionary<IntervalKey, List<(int Start, int End)>>();
                    var key = new IntervalKey(iv.Code, iv.Cluster, iv.TrackSignature);
                    if (!crossfadeRangesByKey.TryGetValue(key, out var ranges))
                    {
                        ranges = new List<(int Start, int End)>();
                        crossfadeRangesByKey[key] = ranges;
                    }
                    ranges.Add((iv.Start, iv.End));
                }

                detailFrames = new object[rawDetailFrames.Count];
                for (int i = 0; i < rawDetailFrames.Count; i++)
                {
                    var (frame, frameFindings) = rawDetailFrames[i];
                    var formatted = new FindingReport[frameFindings.Count];
                    for (int j = 0; j < frameFindings.Count; j++)
                    {
                        var finding = frameFindings[j];
                        bool isCrossfade = false;
                        if (crossfadeRangesByKey != null &&
                            finding.Code == CodeMutualExclusion &&
                            crossfadeRangesByKey.TryGetValue(
                                new IntervalKey(finding.Code, finding.Cluster, finding.TrackSignature),
                                out var ranges))
                        {
                            for (int r = 0; r < ranges.Count; r++)
                            {
                                if (frame >= ranges[r].Start && frame < ranges[r].End)
                                {
                                    isCrossfade = true;
                                    break;
                                }
                            }
                        }
                        formatted[j] = FormatFinding(finding, isCrossfade);
                    }
                    detailFrames[i] = new
                    {
                        frame,
                        findings = formatted
                    };
                }
            }

            var catalog = SummarizeCatalog(analysis);

            if (detailFrames != null)
            {
                return new
                {
                    actor = (int)actor.Index,
                    start,
                    end,
                    activeThreshold,
                    overstackLimit,
                    detail,
                    includeOtherPanel,
                    counts,
                    intervals,
                    frames = detailFrames,
                    catalog
                };
            }

            return new
            {
                actor = (int)actor.Index,
                start,
                end,
                activeThreshold,
                overstackLimit,
                detail,
                includeOtherPanel,
                counts,
                intervals,
                catalog
            };
        }

        public static object RunCombination(
            PmxModel model,
            IReadOnlyList<(string Track, int PmxIndex, float Weight)> weights,
            double activeThreshold,
            double overstackLimit)
        {
            if (model is null || weights is null)
                throw new InvalidDataException("invalid morph combination arguments");
            ValidateRequest(new MorphSafetyRequest(ActiveThreshold: activeThreshold, OverstackLimit: overstackLimit));

            var analysis = AnalyzeModel(model);
            var entryByPmx = BuildEntryMap(analysis);
            var unionCache = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            var seenTracks = new HashSet<string>(StringComparer.Ordinal);
            var active = new List<ActiveMorph>(weights.Count);
            var morphs = new List<object>(weights.Count);

            foreach (var item in weights)
            {
                Require(!string.IsNullOrWhiteSpace(item.Track), "invalid morph track");
                Require(seenTracks.Add(item.Track), "duplicate morph track");
                if (item.PmxIndex < 0 || item.PmxIndex >= model.Morphs.Count ||
                    !entryByPmx.TryGetValue(item.PmxIndex, out var entry))
                {
                    throw new InvalidDataException("invalid morph index");
                }

                morphs.Add(new
                {
                    track = item.Track,
                    pmxIndex = entry.PmxIndex,
                    name = entry.Name,
                    panel = PanelName(entry),
                    cluster = entry.Cluster,
                    coarseRegion = entry.CoarseRegion,
                    vertexCount = entry.VertexCount,
                    isSparseOverlay = entry.IsSparseOverlay,
                    riskFlags = entry.RiskFlags
                });

                if (!entry.IsHeadRelevant) continue;
                if (!float.IsFinite(item.Weight)) continue;
                double absWeight = Math.Abs((double)item.Weight);
                if (absWeight <= 0.0 || (!IsCompositeMorph(model, item.PmxIndex) && absWeight < activeThreshold)) continue;

                var built = BuildActiveMorph(model, analysis, entryByPmx, unionCache,
                    item.Track, item.PmxIndex, item.Weight, entry, activeThreshold);
                if (built != null)
                    active.Add(built);
            }

            var findings = EvaluateActiveMorphs(analysis, entryByPmx, active, overstackLimit);

            var counts = new
            {
                mutualExclusion = findings.Count(f => f.Code == CodeMutualExclusion),
                overstack = findings.Count(f => f.Code == CodeOverstack),
                pupilScale = findings.Count(f => f.Code == CodePupilScale),
                eyeOverlay = findings.Count(f => f.Code == CodeEyeOverlay),
                eyeWiden = findings.Count(f => f.Code == CodeEyeWiden)
            };

            return new
            {
                activeThreshold,
                overstackLimit,
                counts,
                findings = findings.Select(f => FormatFinding(f, isCrossfade: false)).ToArray(),
                morphs = morphs.ToArray()
            };
        }

        public static object SummarizeCatalog(MorphModelAnalysis analysis)
        {
            if (analysis is null)
                throw new InvalidDataException("invalid morph analysis");
            var all = analysis.Morphs;

            var clusterCounts = all
                .GroupBy(m => string.IsNullOrEmpty(m.Cluster) ? "other" : m.Cluster, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var riskCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var entry in all)
            {
                if (entry.RiskFlags == null) continue;
                foreach (string flag in entry.RiskFlags)
                {
                    if (string.IsNullOrEmpty(flag)) continue;
                    riskCounts[flag] = riskCounts.GetValueOrDefault(flag) + 1;
                }
            }

            var pupilScaleRiskMorphs = all
                .Where(m => HasFlag(m.RiskFlags, FlagPupilScaleRisk))
                .OrderBy(m => m.PmxIndex)
                .Select(m => new
                {
                    pmxIndex = m.PmxIndex,
                    name = m.Name,
                    panel = PanelName(m),
                    cluster = m.Cluster,
                    vertexCount = m.VertexCount
                })
                .ToArray();

            var eyeOverlayMorphs = all
                .Where(m => HasFlag(m.RiskFlags, FlagEyeOverlayOrSwap))
                .OrderBy(m => m.PmxIndex)
                .Select(m => new
                {
                    pmxIndex = m.PmxIndex,
                    name = m.Name,
                    panel = PanelName(m),
                    cluster = m.Cluster,
                    vertexCount = m.VertexCount
                })
                .ToArray();

            var eyeWidenRiskMorphs = all
                .Where(m => HasFlag(m.RiskFlags, FlagEyeWidenRisk))
                .OrderBy(m => m.PmxIndex)
                .Select(m => new
                {
                    pmxIndex = m.PmxIndex,
                    name = m.Name,
                    panel = PanelName(m),
                    cluster = m.Cluster,
                    vertexCount = m.VertexCount
                })
                .ToArray();

            var sparseOverlayMorphs = all
                .Where(m => m.IsSparseOverlay)
                .OrderBy(m => m.PmxIndex)
                .Select(m => new
                {
                    pmxIndex = m.PmxIndex,
                    name = m.Name,
                    panel = PanelName(m),
                    cluster = m.Cluster,
                    coarseRegion = m.CoarseRegion,
                    vertexCount = m.VertexCount
                })
                .ToArray();

            return new
            {
                totalMorphs = all.Length,
                headRelevantMorphs = all.Count(m => m.IsHeadRelevant),
                clusterCounts,
                riskCounts,
                pupilScaleRiskMorphs,
                eyeOverlayMorphs,
                eyeWidenRiskMorphs,
                sparseOverlayMorphs
            };
        }

        static Dictionary<int, MorphCatalogEntry> BuildEntryMap(MorphModelAnalysis analysis)
        {
            var map = new Dictionary<int, MorphCatalogEntry>(analysis.Morphs.Length);
            foreach (var entry in analysis.Morphs)
                map[entry.PmxIndex] = entry;
            return map;
        }

        static ActiveMorph? BuildActiveMorph(
            PmxModel model,
            MorphModelAnalysis analysis,
            IReadOnlyDictionary<int, MorphCatalogEntry> entryByPmx,
            Dictionary<string, HashSet<int>> unionCache,
            string track,
            int pmxIndex,
            float weight,
            MorphCatalogEntry entry,
            double activeThreshold)
        {
            if (!IsCompositeMorph(model, pmxIndex))
            {
                var rawLeaves = ExpandAtWeight(model, pmxIndex, weight);
                var activeLeaves = rawLeaves.Count == 1 &&
                                   rawLeaves[0].LeafIndex == pmxIndex &&
                                   float.IsFinite(rawLeaves[0].Weight) &&
                                   Math.Abs((double)rawLeaves[0].Weight) > 0.0 &&
                                   Math.Abs((double)rawLeaves[0].Weight) >= activeThreshold
                    ? rawLeaves
                    : new List<(int LeafIndex, float Weight)>();
                var verts = analysis.ExpandedVertices.TryGetValue(pmxIndex, out var v) && v != null
                    ? v
                    : EmptyVertices;
                Vector3? dir = analysis.DominantDisplacements.TryGetValue(pmxIndex, out var d) &&
                               TryGetUnitDirection(d, weight >= 0f ? 1f : -1f, out var unit)
                    ? unit
                    : null;
                string[] leafClusters = [NormalizeCluster(entry.Cluster)];
                return new ActiveMorph(
                    track, pmxIndex, weight, entry, IsComposite: false,
                    activeLeaves, EmptyNodes, leafClusters,
                    verts, dir, verts, dir);
            }

            var (expandedActive, activeComposites) = ExpandRuntimePath(model, entryByPmx, pmxIndex, weight, activeThreshold);
            if (expandedActive.Count == 0)
                return null;

            var runtimeClusterSet = new SortedSet<string>(StringComparer.Ordinal);
            var mouthModLeaves = new List<(int LeafIndex, float Weight)>();

            foreach (var leaf in expandedActive)
            {
                var leafEntry = entryByPmx[leaf.LeafIndex];
                string leafCluster = NormalizeCluster(leafEntry.Cluster);
                runtimeClusterSet.Add(leafCluster);
                if (string.Equals(leafCluster, "mouth_modifier", StringComparison.Ordinal))
                    mouthModLeaves.Add(leaf);
            }

            string[] runtimeClusters = runtimeClusterSet.ToArray();
            var vertices = ResolveVerticesForLeaves(analysis, unionCache, expandedActive);
            var dominantDir = ResolveDirectionForLeaves(analysis, expandedActive);

            if (dominantDir == null &&
                model.Morphs[pmxIndex].Type != PmxMorphType.Flip &&
                analysis.DominantDisplacements.TryGetValue(pmxIndex, out var fallback) &&
                TryGetUnitDirection(fallback, weight >= 0f ? 1f : -1f, out var fu))
            {
                dominantDir = fu;
            }

            HashSet<int> mouthModVertices;
            Vector3? mouthModDir;
            if (mouthModLeaves.Count == 0 || mouthModLeaves.Count == expandedActive.Count)
            {
                mouthModVertices = vertices;
                mouthModDir = dominantDir;
            }
            else
            {
                mouthModVertices = ResolveVerticesForLeaves(analysis, unionCache, mouthModLeaves);
                mouthModDir = ResolveDirectionForLeaves(analysis, mouthModLeaves) ?? dominantDir;
            }

            return new ActiveMorph(
                track, pmxIndex, weight, entry, IsComposite: true,
                expandedActive, activeComposites, runtimeClusters,
                vertices, dominantDir, mouthModVertices, mouthModDir);
        }

        static HashSet<int> ResolveVerticesForLeaves(
            MorphModelAnalysis analysis,
            Dictionary<string, HashSet<int>> unionCache,
            IReadOnlyList<(int LeafIndex, float Weight)> leaves)
        {
            if (leaves.Count == 0)
                return EmptyVertices;
            if (leaves.Count == 1)
                return analysis.ExpandedVertices.TryGetValue(leaves[0].LeafIndex, out var single) && single != null
                    ? single
                    : EmptyVertices;

            string key = string.Join(",", leaves.Select(l => l.LeafIndex));
            if (!unionCache.TryGetValue(key, out var cached))
            {
                cached = new HashSet<int>();
                for (int i = 0; i < leaves.Count; i++)
                {
                    if (analysis.ExpandedVertices.TryGetValue(leaves[i].LeafIndex, out var leafVerts) && leafVerts != null)
                        cached.UnionWith(leafVerts);
                }
                unionCache[key] = cached;
            }
            return cached;
        }

        static Vector3? ResolveDirectionForLeaves(
            MorphModelAnalysis analysis,
            IReadOnlyList<(int LeafIndex, float Weight)> leaves)
        {
            if (leaves.Count == 0)
                return null;
            if (leaves.Count == 1)
            {
                var (leafIdx, leafWeight) = leaves[0];
                return analysis.DominantDisplacements.TryGetValue(leafIdx, out var ld) &&
                       TryGetUnitDirection(ld, leafWeight >= 0f ? 1f : -1f, out var u)
                    ? u
                    : null;
            }

            Vector3 combined = Vector3.Zero;
            for (int i = 0; i < leaves.Count; i++)
            {
                var (leafIdx, leafWeight) = leaves[i];
                if (analysis.DominantDisplacements.TryGetValue(leafIdx, out var ld) &&
                    float.IsFinite(ld.X) && float.IsFinite(ld.Y) && float.IsFinite(ld.Z))
                {
                    combined += ld * leafWeight;
                }
            }
            return TryGetUnitDirection(combined, 1f, out var unit) ? unit : null;
        }

        // Exact PMX 2.1 runtime expansion matching Yukiori.Application.PmxMorphWeights & MorphSafety.ExpandAtWeight,
        // additionally tracking runtime-active intermediate Group/Flip nodes along head-relevant active leaf paths.
        static (List<(int LeafIndex, float Weight)> ActiveLeaves, HashSet<int> ActiveCompositeNodes) ExpandRuntimePath(
            PmxModel model,
            IReadOnlyDictionary<int, MorphCatalogEntry> entryByPmx,
            int rootIndex,
            float rootWeight,
            double activeThreshold)
        {
            var morphs = model.Morphs;
            var leafTotals = new Dictionary<int, float>();
            var leafAncestors = new Dictionary<int, HashSet<int>>();
            var activePathAncestors = new List<int>();
            var onPath = new HashSet<int>();
            int visitedNodes = 0;

            void Visit(int morphIndex, float weight, int depth)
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
                        if (offsets is null || offsets.Count == 0) return;

                        activePathAncestors.Add(morphIndex);
                        try
                        {
                            for (int i = 0; i < offsets.Count; i++)
                            {
                                var child = offsets[i];
                                if ((uint)child.MorphIndex >= (uint)morphs.Count ||
                                    !float.IsFinite(child.Weight) || child.Weight == 0f)
                                {
                                    continue;
                                }
                                float childWeight = weight * child.Weight;
                                if (float.IsFinite(childWeight) && childWeight != 0f)
                                    Visit(child.MorphIndex, childWeight, depth + 1);
                            }
                        }
                        finally
                        {
                            activePathAncestors.RemoveAt(activePathAncestors.Count - 1);
                        }
                    }
                    else if (morph.Type == PmxMorphType.Flip)
                    {
                        var flips = morph.FlipOffsets;
                        if (flips is null || flips.Count == 0) return;
                        int slot = SelectFlipSlot(weight, flips.Count);
                        if ((uint)slot >= (uint)flips.Count) return;
                        var chosen = flips[slot];
                        if ((uint)chosen.MorphIndex >= (uint)morphs.Count ||
                            !float.IsFinite(chosen.Weight) || chosen.Weight == 0f)
                        {
                            return;
                        }

                        activePathAncestors.Add(morphIndex);
                        try
                        {
                            Visit(chosen.MorphIndex, chosen.Weight, depth + 1);
                        }
                        finally
                        {
                            activePathAncestors.RemoveAt(activePathAncestors.Count - 1);
                        }
                    }
                    else
                    {
                        leafTotals[morphIndex] = leafTotals.TryGetValue(morphIndex, out float prev)
                            ? prev + weight
                            : weight;
                        if (activePathAncestors.Count > 0)
                        {
                            if (!leafAncestors.TryGetValue(morphIndex, out var set))
                            {
                                set = new HashSet<int>();
                                leafAncestors[morphIndex] = set;
                            }
                            for (int i = 0; i < activePathAncestors.Count; i++)
                                set.Add(activePathAncestors[i]);
                        }
                    }
                }
                finally
                {
                    onPath.Remove(morphIndex);
                }
            }

            Visit(rootIndex, rootWeight, 0);

            var expandedActive = new List<(int LeafIndex, float Weight)>(leafTotals.Count);
            var activeComposites = new HashSet<int>();
            foreach (var (leafIdx, effWeight) in leafTotals.OrderBy(kv => kv.Key))
            {
                if (float.IsFinite(effWeight) &&
                    Math.Abs((double)effWeight) > 0.0 &&
                    Math.Abs((double)effWeight) >= activeThreshold &&
                    entryByPmx.TryGetValue(leafIdx, out var leafEntry) &&
                    leafEntry.IsHeadRelevant)
                {
                    expandedActive.Add((leafIdx, effWeight));
                    if (leafAncestors.TryGetValue(leafIdx, out var ancestors))
                        activeComposites.UnionWith(ancestors);
                }
            }

            return (expandedActive, activeComposites);
        }

        static int SelectFlipSlot(float weight, int optionCount)
        {
            if (optionCount <= 0 || !(weight > 0f)) return -1;
            float scaled = (optionCount + 1f) * weight;
            if (!float.IsFinite(scaled) || scaled >= optionCount) return optionCount - 1;
            int rawIndex = (int)MathF.Floor(scaled) - 1;
            return rawIndex <= 0 ? 0 : rawIndex;
        }

        static bool IsCompositeMorph(PmxModel model, int pmxIndex) =>
            (uint)pmxIndex < (uint)model.Morphs.Count &&
            model.Morphs[pmxIndex].Type is PmxMorphType.Group or PmxMorphType.Flip;

        static List<FrameFinding> EvaluateActiveMorphs(
            MorphModelAnalysis analysis,
            IReadOnlyDictionary<int, MorphCatalogEntry> entryByPmx,
            IReadOnlyList<ActiveMorph> active,
            double overstackLimit)
        {
            var findings = new List<FrameFinding>();
            if (active.Count == 0) return findings;

            // 1. MUTUAL_EXCLUSION_CONFLICT
            // 1a. Strict clusters (mouth_primary, eyelid_*, eyebrow_*): >= 2 active authored morphs in same runtime cluster.
            var strictGroups = new Dictionary<string, List<ActiveMorph>>(StringComparer.Ordinal);
            var mouthModifiers = new List<ActiveMorph>();
            foreach (var m in active)
            {
                bool addedMouthModifier = false;
                for (int i = 0; i < m.RuntimeClusters.Length; i++)
                {
                    string cluster = m.RuntimeClusters[i];
                    if (IsStrictMutualExclusionCluster(cluster))
                    {
                        if (!strictGroups.TryGetValue(cluster, out var list))
                        {
                            list = new List<ActiveMorph>();
                            strictGroups[cluster] = list;
                        }
                        list.Add(m);
                    }
                    else if (!addedMouthModifier && string.Equals(cluster, "mouth_modifier", StringComparison.Ordinal))
                    {
                        mouthModifiers.Add(m);
                        addedMouthModifier = true;
                    }
                }
            }

            foreach (var (cluster, group) in strictGroups)
            {
                if (group.Count >= 2)
                    findings.Add(MakeFinding(CodeMutualExclusion, SeverityWarning, cluster, group));
            }

            // 1b. mouth_modifier: >= 2 active authored morphs overlapping vertices (>= 0.25) AND same dominant direction (dot > 0.5).
            if (mouthModifiers.Count >= 2)
            {
                var modifierConflicts = FindConnectedComponents(mouthModifiers, static (a, b) =>
                    SafeOverlap(a.MouthModifierVertices, b.MouthModifierVertices) >= MouthModifierOverlapThreshold &&
                    a.MouthModifierDirection is Vector3 dirA &&
                    b.MouthModifierDirection is Vector3 dirB &&
                    Vector3.Dot(dirA, dirB) > MouthModifierDirectionDotThreshold);

                foreach (var component in modifierConflicts)
                    findings.Add(MakeFinding(CodeMutualExclusion, SeverityWarning, "mouth_modifier", component));
            }

            // 2. MORPH_OVERSTACK: overlapping connected groups (overlap >= 0.20, OR both mouth region, OR shared strict runtime cluster)
            //    with combined active weight sum > overstackLimit + 1e-9.
            if (active.Count >= 2)
            {
                var overstackGroups = FindConnectedComponents(active, static (a, b) =>
                    SafeOverlap(a.Vertices, b.Vertices) >= OverstackOverlapThreshold ||
                    (HasMouthRegionCluster(a) && HasMouthRegionCluster(b)) ||
                    SharesStrictCluster(a, b));

                foreach (var component in overstackGroups)
                {
                    double sum = 0.0;
                    foreach (var m in component)
                        sum += Math.Abs((double)m.Weight);
                    if (sum > overstackLimit + OverstackEpsilon)
                    {
                        string cluster = ResolveOverstackCluster(component);
                        findings.Add(MakeFinding(CodeOverstack, SeverityWarning, cluster, component));
                    }
                }
            }

            // 3. PUPIL_SCALE_CAUTION, 4. EYE_OVERLAY_CAUTION, & 5. EYE_WIDEN_CAUTION
            foreach (var m in active)
            {
                if (TryMatchRiskFlagAtFrame(analysis, entryByPmx, m, FlagPupilScaleRisk, out string pupilCluster))
                    findings.Add(MakeFinding(CodePupilScale, SeverityCaution, pupilCluster, [m]));
                if (TryMatchRiskFlagAtFrame(analysis, entryByPmx, m, FlagEyeOverlayOrSwap, out string eyeCluster))
                    findings.Add(MakeFinding(CodeEyeOverlay, SeverityInfo, eyeCluster, [m]));
                if (TryMatchRiskFlagAtFrame(analysis, entryByPmx, m, FlagEyeWidenRisk, out string widenCluster))
                    findings.Add(MakeFinding(CodeEyeWiden, SeverityCaution, widenCluster, [m]));
            }

            findings.Sort(static (a, b) =>
            {
                int c = StringComparer.Ordinal.Compare(a.Code, b.Code);
                if (c != 0) return c;
                c = StringComparer.Ordinal.Compare(a.Cluster, b.Cluster);
                if (c != 0) return c;
                return StringComparer.Ordinal.Compare(a.TrackSignature, b.TrackSignature);
            });

            return findings;
        }

        static bool TryMatchRiskFlagAtFrame(
            MorphModelAnalysis analysis,
            IReadOnlyDictionary<int, MorphCatalogEntry> entryByPmx,
            ActiveMorph active,
            string flag,
            out string findingCluster)
        {
            if (!active.IsComposite)
            {
                if (HasFlag(active.Entry.RiskFlags, flag))
                {
                    findingCluster = active.RuntimeClusters[0];
                    return true;
                }
                findingCluster = string.Empty;
                return false;
            }

            var matchedClusters = new SortedSet<string>(StringComparer.Ordinal);
            bool matched = false;

            // 1. Check all runtime-expanded active leaves.
            foreach (var (leafIdx, _) in active.ActiveLeaves)
            {
                if (entryByPmx.TryGetValue(leafIdx, out var leafEntry) &&
                    leafEntry.IsHeadRelevant &&
                    HasFlag(leafEntry.RiskFlags, flag))
                {
                    matched = true;
                    matchedClusters.Add(NormalizeCluster(leafEntry.Cluster));
                }
            }

            // 2. Check all active composite nodes visited along the runtime-selected expansion path
            //    (preserving synergistic flags on active intermediate Group nodes inside a selected Flip slot
            //    while never attributing flags inherited from unselected Flip slots or sub-threshold Group branches).
            foreach (int nodeIdx in active.ActiveCompositeNodes)
            {
                if (entryByPmx.TryGetValue(nodeIdx, out var nodeEntry) &&
                    HasFlag(nodeEntry.RiskFlags, flag) &&
                    !AnyDescendantHasFlag(analysis, entryByPmx, nodeIdx, flag))
                {
                    matched = true;
                    matchedClusters.Add(NormalizeCluster(nodeEntry.Cluster));
                }
            }

            if (!matched)
            {
                findingCluster = string.Empty;
                return false;
            }

            findingCluster = ResolveClusterLabel(matchedClusters.ToArray());
            return true;
        }

        static bool AnyDescendantHasFlag(
            MorphModelAnalysis analysis,
            IReadOnlyDictionary<int, MorphCatalogEntry> entryByPmx,
            int rootIndex,
            string flag)
        {
            var visited = new HashSet<int> { rootIndex };
            var stack = new Stack<int>();

            void PushChildren(int index)
            {
                if (analysis.FlipSlots.TryGetValue(index, out var slots) && slots != null)
                {
                    foreach (int child in slots)
                        if (visited.Add(child)) stack.Push(child);
                }
                if (analysis.GroupChildren.TryGetValue(index, out var children) && children != null)
                {
                    foreach (var (target, _) in children)
                        if (visited.Add(target)) stack.Push(target);
                }
            }

            PushChildren(rootIndex);
            while (stack.Count > 0)
            {
                int idx = stack.Pop();
                if (entryByPmx.TryGetValue(idx, out var childEntry) && HasFlag(childEntry.RiskFlags, flag))
                    return true;
                PushChildren(idx);
            }
            return false;
        }

        static List<List<T>> FindConnectedComponents<T>(IReadOnlyList<T> items, Func<T, T, bool> connected)
        {
            int n = items.Count;
            var components = new List<List<T>>();
            if (n < 2) return components;

            var visited = new bool[n];
            var queue = new Queue<int>();
            for (int i = 0; i < n; i++)
            {
                if (visited[i]) continue;
                visited[i] = true;
                queue.Enqueue(i);
                var comp = new List<T>();
                while (queue.Count > 0)
                {
                    int u = queue.Dequeue();
                    comp.Add(items[u]);
                    for (int v = 0; v < n; v++)
                    {
                        if (visited[v]) continue;
                        if (connected(items[u], items[v]))
                        {
                            visited[v] = true;
                            queue.Enqueue(v);
                        }
                    }
                }
                if (comp.Count >= 2)
                    components.Add(comp);
            }
            return components;
        }

        static FrameFinding MakeFinding(string code, string severity, string cluster, IEnumerable<ActiveMorph> group)
        {
            var ordered = group.OrderBy(m => m.Track, StringComparer.Ordinal).ToArray();
            var tracks = new string[ordered.Length];
            var morphNames = new string[ordered.Length];
            var weights = new Dictionary<string, double>(ordered.Length, StringComparer.Ordinal);
            double sum = 0.0;
            for (int i = 0; i < ordered.Length; i++)
            {
                var m = ordered[i];
                tracks[i] = m.Track;
                morphNames[i] = m.Entry.Name;
                double w = m.Weight;
                sum += Math.Abs(w);
                weights[m.Track] = Round6(w);
            }
            string normalizedCluster = string.IsNullOrEmpty(cluster) ? "other" : cluster;
            string signature = string.Join("\0", tracks);
            return new FrameFinding(code, severity, normalizedCluster, tracks, morphNames, signature, sum, weights);
        }

        static bool IsCleanCrossfade(
            PmxModel model,
            MorphModelAnalysis analysis,
            IReadOnlyDictionary<int, MorphCatalogEntry> entryByPmx,
            OpenInterval iv,
            IReadOnlyDictionary<string, TrackEvaluator> evaluatorByTrack,
            double activeThreshold,
            double overstackLimit)
        {
            if (iv.Code != CodeMutualExclusion)
                return false;

            int frameCount = iv.End - iv.Start;
            if (frameCount < 1 || frameCount > MaxCrossfadeFrames)
                return false;

            if (iv.Tracks.Length != 2)
                return false;

            if (!(iv.PeakWeightSum <= overstackLimit + OverstackEpsilon))
                return false;

            if (iv.Start <= 0)
                return false;

            if (!evaluatorByTrack.TryGetValue(iv.Tracks[0], out var track0) ||
                !evaluatorByTrack.TryGetValue(iv.Tracks[1], out var track1))
            {
                return false;
            }

            // Discrete PMX 2.1 Flip morphs (and Groups reaching any Flip) snap between slots and cannot smoothly crossfade.
            if (ContainsFlipInExpansion(model, analysis, track0.PmxIndex) ||
                ContainsFlipInExpansion(model, analysis, track1.PmxIndex))
            {
                return false;
            }

            int fPre = iv.Start - 1;
            int sampleCount = frameCount + 2; // [fPre .. iv.End] inclusive
            Span<double> w0 = stackalloc double[sampleCount];
            Span<double> w1 = stackalloc double[sampleCount];

            for (int k = 0; k < sampleCount; k++)
            {
                int f = fPre + k;
                float raw0 = track0.Evaluator.Evaluate(f)[0];
                float raw1 = track1.Evaluator.Evaluate(f)[0];

                if (!TryEvaluateClusterContribution(model, entryByPmx, track0, raw0, iv.Cluster, out double eff0) ||
                    !TryEvaluateClusterContribution(model, entryByPmx, track1, raw1, iv.Cluster, out double eff1))
                {
                    return false;
                }

                // Interior frames [iv.Start, iv.End): effective cluster weight sum must not exceed overstackLimit.
                if (k >= 1 && k <= frameCount && !(eff0 + eff1 <= overstackLimit + OverstackEpsilon))
                    return false;

                w0[k] = eff0;
                w1[k] = eff1;
            }

            return IsOppositeMonotonicHandoff(w0, w1, activeThreshold) ||
                   IsOppositeMonotonicHandoff(w1, w0, activeThreshold);
        }

        static bool ContainsFlipInExpansion(PmxModel model, MorphModelAnalysis analysis, int rootIndex)
        {
            var morphs = model.Morphs;
            if ((uint)rootIndex >= (uint)morphs.Count)
                return true;

            var visited = new HashSet<int> { rootIndex };
            var stack = new Stack<(int Index, int Depth)>();
            stack.Push((rootIndex, 0));
            int visitedNodes = 0;

            while (stack.Count > 0)
            {
                var (idx, depth) = stack.Pop();
                if ((uint)idx >= (uint)morphs.Count) continue;
                if (++visitedNodes > MaxExpandedNodes) return true;

                var morph = morphs[idx];
                if (morph.Type == PmxMorphType.Flip)
                    return true;

                if (morph.Type == PmxMorphType.Group)
                {
                    if (depth >= MaxExpansionDepth)
                        return true;

                    if (analysis.GroupChildren.TryGetValue(idx, out var children) && children != null)
                    {
                        for (int i = 0; i < children.Count; i++)
                        {
                            var (target, weight) = children[i];
                            if (!float.IsFinite(weight) || weight == 0f) continue;
                            if ((uint)target < (uint)morphs.Count && visited.Add(target))
                                stack.Push((target, depth + 1));
                        }
                    }
                    else if (morph.GroupOffsets is { Count: > 0 } offsets)
                    {
                        for (int i = 0; i < offsets.Count; i++)
                        {
                            var child = offsets[i];
                            if (!float.IsFinite(child.Weight) || child.Weight == 0f) continue;
                            if ((uint)child.MorphIndex < (uint)morphs.Count && visited.Add(child.MorphIndex))
                                stack.Push((child.MorphIndex, depth + 1));
                        }
                    }
                }
            }

            return false;
        }

        static bool TryEvaluateClusterContribution(
            PmxModel model,
            IReadOnlyDictionary<int, MorphCatalogEntry> entryByPmx,
            TrackEvaluator track,
            float rawWeight,
            string targetCluster,
            out double effectiveWeight)
        {
            effectiveWeight = 0.0;
            if (!float.IsFinite(rawWeight) || (double)rawWeight < -CrossfadeMonoEps)
                return false;

            float clampedRaw = rawWeight < 0f ? 0f : rawWeight;
            if (!IsCompositeMorph(model, track.PmxIndex))
            {
                effectiveWeight = clampedRaw;
                return true;
            }

            // Guaranteed to be a Group with no Flip in expansion (checked by ContainsFlipInExpansion).
            if (clampedRaw == 0f)
                return true;

            var (allLeaves, _) = ExpandRuntimePath(model, entryByPmx, track.PmxIndex, clampedRaw, activeThreshold: 0.0);
            double sum = 0.0;
            for (int i = 0; i < allLeaves.Count; i++)
            {
                var (leafIdx, effWeight) = allLeaves[i];
                if (!entryByPmx.TryGetValue(leafIdx, out var leafEntry)) continue;
                if (!string.Equals(NormalizeCluster(leafEntry.Cluster), targetCluster, StringComparison.Ordinal))
                    continue;
                if (!float.IsFinite(effWeight) || effWeight < 0f)
                    return false;
                sum += effWeight;
            }

            if (!double.IsFinite(sum))
                return false;

            effectiveWeight = sum;
            return true;
        }

        static bool IsOppositeMonotonicHandoff(
            ReadOnlySpan<double> fadingOut,
            ReadOnlySpan<double> fadingIn,
            double activeThreshold)
        {
            int last = fadingOut.Length - 1;
            if (last < 2)
                return false;

            // Fading-out track: active at fPre, inactive at fPost, net drop > CrossfadeMonoEps.
            if (!(fadingOut[0] >= activeThreshold) || !(fadingOut[last] < activeThreshold))
                return false;
            if (!(fadingOut[0] > fadingOut[last] + CrossfadeMonoEps))
                return false;

            // Fading-in track: inactive at fPre, active at fPost, net rise > CrossfadeMonoEps.
            if (!(fadingIn[0] < activeThreshold) || !(fadingIn[last] >= activeThreshold))
                return false;
            if (!(fadingIn[last] > fadingIn[0] + CrossfadeMonoEps))
                return false;

            // Strict opposite progression across every step from fPre through fPost inclusive.
            for (int k = 0; k < last; k++)
            {
                if (!(fadingOut[k + 1] < fadingOut[k] - CrossfadeMonoEps))
                    return false;
                if (!(fadingIn[k + 1] > fadingIn[k] + CrossfadeMonoEps))
                    return false;
            }

            return true;
        }

        static FindingReport FormatFinding(FrameFinding finding, bool isCrossfade) => new(
            finding.Code,
            isCrossfade ? SeverityInfo : finding.Severity,
            finding.Cluster,
            finding.Tracks,
            finding.MorphNames,
            Round6(finding.WeightSum),
            finding.Weights,
            isCrossfade ? true : (bool?)null);

        static string ResolveOverstackCluster(IReadOnlyList<ActiveMorph> component)
        {
            var distinct = component
                .SelectMany(m => m.RuntimeClusters)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToArray();
            return ResolveClusterLabel(distinct);
        }

        static string ResolveClusterLabel(string[] sortedDistinctClusters)
        {
            if (sortedDistinctClusters.Length == 0) return "other";
            if (sortedDistinctClusters.Length == 1) return sortedDistinctClusters[0];
            if (sortedDistinctClusters.All(IsMouthRegionCluster)) return "mouth";
            if (sortedDistinctClusters.All(c => c.StartsWith("eyelid_", StringComparison.Ordinal))) return "eyelid";
            if (sortedDistinctClusters.All(c => c.StartsWith("eyebrow_", StringComparison.Ordinal))) return "eyebrow";
            return string.Join("+", sortedDistinctClusters);
        }

        static string NormalizeCluster(string? cluster) =>
            string.IsNullOrEmpty(cluster) ? "other" : cluster;

        static bool HasMouthRegionCluster(ActiveMorph m)
        {
            for (int i = 0; i < m.RuntimeClusters.Length; i++)
                if (IsMouthRegionCluster(m.RuntimeClusters[i]))
                    return true;
            return false;
        }

        static bool SharesStrictCluster(ActiveMorph a, ActiveMorph b)
        {
            for (int i = 0; i < a.RuntimeClusters.Length; i++)
            {
                string ca = a.RuntimeClusters[i];
                if (!IsStrictMutualExclusionCluster(ca)) continue;
                for (int j = 0; j < b.RuntimeClusters.Length; j++)
                    if (string.Equals(ca, b.RuntimeClusters[j], StringComparison.Ordinal))
                        return true;
            }
            return false;
        }

        static bool IsStrictMutualExclusionCluster(string? cluster) =>
            !string.IsNullOrEmpty(cluster) &&
            (string.Equals(cluster, "mouth_primary", StringComparison.Ordinal) ||
             cluster.StartsWith("eyelid_", StringComparison.Ordinal) ||
             cluster.StartsWith("eyebrow_", StringComparison.Ordinal));

        static bool IsMouthRegionCluster(string? cluster) =>
            string.Equals(cluster, "mouth_primary", StringComparison.Ordinal) ||
            string.Equals(cluster, "mouth_modifier", StringComparison.Ordinal);

        static double SafeOverlap(HashSet<int> a, HashSet<int> b) =>
            a.Count == 0 || b.Count == 0 ? 0.0 : VertexOverlapRatio(a, b);

        static bool HasFlag(string[]? flags, string target)
        {
            if (flags == null || flags.Length == 0) return false;
            for (int i = 0; i < flags.Length; i++)
                if (string.Equals(flags[i], target, StringComparison.Ordinal))
                    return true;
            return false;
        }

        static string PanelName(MorphCatalogEntry entry) =>
            string.IsNullOrEmpty(entry.PanelName) ? PanelNameOf(entry.ControlPanel) : entry.PanelName;

        static bool TryGetUnitDirection(Vector3 value, float weightSign, out Vector3 unit)
        {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z))
            {
                unit = Vector3.Zero;
                return false;
            }
            float lenSq = value.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq <= 1e-12f)
            {
                unit = Vector3.Zero;
                return false;
            }
            unit = Vector3.Normalize(value) * weightSign;
            return true;
        }

        static double Round6(double value)
        {
            double rounded = Math.Round(value, 6);
            return rounded == 0.0 ? 0.0 : rounded;
        }
    }
}
