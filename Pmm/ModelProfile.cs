using System.Numerics;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

record Region(string Label, float[] Min, float[] Max)
{
    public void Validate() => Require(!string.IsNullOrWhiteSpace(Label) && Min.Length==3 && Max.Length==3 &&
        Min.Zip(Max).All(p=>float.IsFinite(p.First) && float.IsFinite(p.Second) && p.First<=p.Second),
        "invalid semantic region");

    public bool Contains(Vector3 p) => p.X >= Min[0] && p.X <= Max[0] && p.Y >= Min[1] &&
        p.Y <= Max[1] && p.Z >= Min[2] && p.Z <= Max[2];
}

record Correction(string Track, string ModelSha256, string Label);

static class ModelProfile
{
    sealed record BoneProfile(
        Binding Binding,
        float[] RestPosition,
        int ParentIndex,
        float? RestLength,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        LocalAxisBasis? LocalAxis = null);

    public static float[] V(Vector3 value) => [value.X, value.Y, value.Z];

    public static string ModelHash(Template t,int actor) =>
        t.ModelHashes[actor];

    static object? Bounds(IEnumerable<Vector3> points)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        int count = 0;
        foreach (var point in points)
        {
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
            count++;
        }
        return count == 0 ? null : new { min = V(min), max = V(max), count };
    }

    public static object Measure(Template scene, PmmModel actor, ObservationRequest request)
    {
        var model = scene.Models[actor.Index].Model;
        var digest = ModelHash(scene,actor.Index);
        var regions = request.Regions ?? [];
        var labels = new HashSet<string>();
        foreach (var r in regions)
        {
            r.Validate();
            Require(labels.Add(r.Label),"invalid semantic region");
        }

        var overrides = new Dictionary<string, string>();
        foreach (var c in request.Corrections ?? [])
            Require(request.Tracks.Contains(c.Track) && scene.Tracks[c.Track][0] is PmmMorphKeyframe &&
                c.ModelSha256 == digest && !string.IsNullOrWhiteSpace(c.Label) && overrides.TryAdd(c.Track, c.Label),
                "invalid or stale correction " + c.Track);

        var adapter = new PmxMorphAdapter(model);
        object Morph(Binding binding)
        {
            int index = binding.PmxIndex;
            var morph = model.Morphs[index];
            var moved = new List<int>();
            float maxDelta = 0;
            var hits = regions.ToDictionary(r => r.Label, _ => 0);
            if (morph.Type == PmxMorphType.Position)
            {
                var pose = adapter.Evaluate(new Dictionary<int, float> { [index] = 1f });
                if (pose != null)
                    for (int i = 0; i < pose.VertexDeltas.Count; i++)
                    {
                        var delta = pose.VertexDeltas[i];
                        if (delta == Vector3.Zero) continue;
                        moved.Add(i);
                        maxDelta = Math.Max(maxDelta, delta.Length());
                        foreach (var r in regions)
                            if (r.Contains(model.Vertices[i].Position)) hits[r.Label]++;
                    }
            }
            // No anatomical guess from a name. Require complete coverage by one unambiguous region.
            string? inferred = moved.Count > 0 && hits.Count(p => p.Value > 0) == 1
                ? hits.SingleOrDefault(p => p.Value == moved.Count).Key : null;
            var manual = overrides.GetValueOrDefault(binding.Id);
            return new
            {
                binding, type = morph.Type.ToString(), supported = morph.Type == PmxMorphType.Position,
                moved = moved.Count, maxDelta, restBounds = Bounds(moved.Select(i => model.Vertices[i].Position)),
                vertices = request.Detail ? moved : null, hits, inferred, manual, label = manual ?? inferred
            };
        }
        BoneProfile Bone(Binding binding)
        {
            var bone = model.Bones[binding.PmxIndex];
            return new(
                binding, V(bone.Position), bone.ParentIndex,
                bone.ParentIndex < 0 ? (float?)null : Vector3.Distance(model.Bones[bone.ParentIndex].Position, bone.Position),
                binding.LocalAxis);
        }
        return new
        {
            actor.Index, originalName = PmmText.Display(actor.Name), pmxName = model.Name, modelSha256 = digest,
            geometry = Bounds(model.Vertices.Select(v => v.Position)), triangles = model.Faces.Count,
            bones = request.Tracks.Where(id => scene.Tracks[id][0] is PmmBoneKeyframe).Select(id => Bone(scene.Bound(id))).ToArray(),
            morphs = request.Tracks.Where(id => scene.Tracks[id][0] is PmmMorphKeyframe).Select(id => Morph(scene.Bound(id))).ToArray(),
            regions, stage = "PMX rest mesh, unit-weight position morph before skinning, IK and physics"
        };
    }
}
