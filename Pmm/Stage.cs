using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using static Template;

record StageMaterial(string Id, string Name, bool Both, float Opacity, float Cutoff,
    SceneTexture? Map, bool Uncertain, OriginalTextureSampling Sampling)
{
    public float Alpha(Vector2 uv)
    {
        if (Map == null) return Opacity;
        bool wrap = Sampling is OriginalTextureSampling.PointWrap or OriginalTextureSampling.LinearWrap;
        static float Fraction(float x) => x - MathF.Floor(x);
        uv = wrap ? new(Fraction(uv.X),Fraction(uv.Y)) : Vector2.Clamp(uv, Vector2.Zero, Vector2.One);
        int Index(int x, int n) => wrap ? (x+n)%n : Math.Clamp(x,0,n-1);
        float A(int x,int y) => Map.Rgba[4*(Index(y,Map.Height)*Map.Width+Index(x,Map.Width))+3]/255f;
        float u = uv.X*Map.Width, v = uv.Y*Map.Height;
        if (Sampling is OriginalTextureSampling.PointClamp or OriginalTextureSampling.PointWrap)
            return Opacity*A((int)u,(int)v);
        int i = (int)MathF.Floor(u-.5f), j = (int)MathF.Floor(v-.5f);
        float t = u-.5f-i;
        return Opacity*float.Lerp(float.Lerp(A(i,j),A(i+1,j),t),float.Lerp(A(i,j+1),A(i+1,j+1),t),v-.5f-j);
    }
}

record StageFace(ContactTriangle Face, Vector2 A, Vector2 B, Vector2 C, StageMaterial Material);
record StageFrame(List<StageFace> Faces, List<StageBody> Bodies, List<string> Missing);

// Text .x expands vertices. Join only exact matches within one accessory
// so an unrelated wall does not invalidate a separate closed pillar.
sealed class StageBody(StageFace[] faces)
{
    readonly ContactPoint[] vertices = faces.SelectMany(f=>new[]{f.Face.A,f.Face.B,f.Face.C}).ToArray();
    ContactMesh? mesh;

    public Obstacle? Inside(ContactPoint eye)
    {
        if (vertices.All(v=>v.X<=eye.X) || vertices.All(v=>v.X>=eye.X) ||
            vertices.All(v=>v.Y<=eye.Y) || vertices.All(v=>v.Y>=eye.Y) ||
            vertices.All(v=>v.Z<=eye.Z) || vertices.All(v=>v.Z>=eye.Z)) return null;
        mesh ??= new(vertices,Enumerable.Range(0,vertices.Length).ToArray(),vertices);
        if (mesh.Probe(eye,0) is not { } hit || hit.Penetrating==false) return null;
        var face = faces[hit.Face.Index];
        return new(face.Material.Id,face.Face.Index,hit.Penetrating==true ? "inside" : "unknown interior");
    }

    public static IEnumerable<StageBody> Split(List<StageFace> faces, int start)
    {
        var links = new Dictionary<ContactPoint,List<int>>();
        IEnumerable<ContactPoint> Points(int i)
        {
            var t = faces[i].Face;
            yield return t.A;
            yield return t.B;
            yield return t.C;
        }
        for (int i=start;i<faces.Count;i++)
            foreach (var p in Points(i))
            {
                if (!links.TryGetValue(p,out var indices)) links[p] = indices = [];
                indices.Add(i);
            }
        var seen = new HashSet<int>();
        for (int i=start;i<faces.Count;i++)
        {
            if (!seen.Add(i)) continue;
            var component = new List<StageFace>();
            var stack = new Stack<int>();
            stack.Push(i);
            while (stack.TryPop(out var index))
            {
                component.Add(faces[index]);
                foreach (var p in Points(index))
                    if (links.Remove(p,out var neighbors))
                        foreach (int next in neighbors)
                            if (seen.Add(next)) stack.Push(next);
            }
            yield return new(component.ToArray());
        }
    }
}

sealed class Stage(Template scene)
{
    record Prop(OriginalFrameScene Frame, HashSet<int> Uncertain);
    readonly Dictionary<int,Prop?> props = new();

    Prop? Read(int id)
    {
        if (props.TryGetValue(id,out var cached)) return cached;
        try
        {
            var doc = ContactGeometry.ReadAccessory(scene,id,out var path);
            string folder = Path.GetDirectoryName(path)!;
            SceneTexture? Texture(string name)
            {
                var file = ModelTexturePath.Resolve(folder,name);
                if (file == null || !scene.Files.ContainsKey(Path.GetRelativePath(Path.GetDirectoryName(scene.FileName)!,file)))
                    return null;
                return Raster.Texture(folder,name);
            }
            var source = XAccessoryAdapter.FromDocument(doc,Texture).Frame;
            var uncertain = new HashSet<int>();
            for (int i=0;i<doc.Materials.Count;i++)
            {
                var range = doc.Materials[i];
                if (!string.IsNullOrWhiteSpace(range.Material.Texture) && source.Surface.Snapshot.Materials[i].DiffuseTexture < 0 ||
                    doc.Indices.Skip(range.StartIndex).Take(range.IndexCount).Any(n => doc.VertexColors[(int)n].W != 1))
                    uncertain.Add(i);
            }
            return props[id] = new(source,uncertain);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException or FormatException)
        {
            return props[id] = null;
        }
    }

    PmmAccessoryFrame SampleProp(PmmProjectPlayback play,int id,Prop source) =>
        PmmAccessoryScene.Sample(scene.Doc,id,source.Frame,play.CurrentFrame,
            (model,bone)=>play.GetBoneWorldTransform(model,bone));

    // CPU review can only compose fully opaque, ordinary visible accessories.
    public OriginalFrameScene Compose(PmmProjectPlayback play)
    {
        var frames = new List<OriginalFrameScene> { play.Frame };
        foreach (var item in scene.Doc.Accessories)
        {
            if (!PmmTrackSampling.AccessoryAt(scene.Doc,item.Index,play.CurrentFrame).Visible) continue;
            var prop = Read(item.Index) ?? throw new InvalidDataException("numeric only for missing accessory geometry");
            var sample = SampleProp(play,item.Index,prop);
            Require(prop.Uncertain.Count==0 && !sample.AddBlendEnabled && sample.Opacity==1 &&
                sample.Frame.Surface.Snapshot.Materials.All(m=>m.Diffuse.W==1 && m.DiffuseTexture<0),
                "numeric only for unsupported accessory materials");
            frames.Add(sample.Frame);
        }
        return frames.Count==1 ? play.Frame : ProjectSceneAssembler.Combine(frames.ToArray(),
            play.Frame.Surface.Profile.LightAmbient,play.Frame.Surface.Snapshot.LightDirection);
    }

    public StageFrame Sample(PmmProjectPlayback play)
    {
        var frame = new StageFrame([],new(),[]);
        foreach (var actor in play.Plan.Models)
        {
            int id = actor.Source.Index;
            if (ContactGeometry.Slice(play,id) is not { } slice) continue;
            Append(frame,play.Frame,$"m{id}",slice.Index,3*slice.Model.Faces.Count);
        }
        foreach (var accessory in scene.Doc.Accessories)
        {
            int id = accessory.Index;
            if (!PmmTrackSampling.AccessoryAt(scene.Doc,id,play.CurrentFrame).Visible) continue;
            if (Read(id) is not { } source) { frame.Missing.Add($"a{id} geometry"); continue; }
            var sampled = SampleProp(play,id,source);
            Append(frame,sampled.Frame,$"a{id}",0,sampled.Frame.Surface.Snapshot.Indices.Length,
                source.Uncertain,sampled.AddBlendEnabled);
        }
        return frame;
    }

    static void Append(StageFrame frame, OriginalFrameScene draw, string id, int start, int count,
        HashSet<int>? uncertain = null, bool additive = false)
    {
        var s = draw.Surface.Snapshot;
        int firstFace = frame.Faces.Count;
        bool degenerate = false;
        int covered = 0;
        for (int i=0;i<s.Materials.Count;i++)
        {
            var m = s.Materials[i];
            if (m.StartIndex < start || m.StartIndex >= start+count) continue;
            Require(m.StartIndex+m.IndexCount <= start+count,"material outside actor");
            covered += m.IndexCount;
            var flags = draw.Materials[i];
            float opacity = Math.Min(1,m.Diffuse.W);
            if (!flags.SurfaceEnabled || opacity <= 0 || opacity < m.AlphaCutoff) continue;
            var binding = draw.Surface.Materials[i];
            var factor = binding.TextureFactors.Diffuse;
            var material = new StageMaterial(id,m.Name,binding.DrawsBothSides(flags,opacity),opacity,m.AlphaCutoff,
                m.DiffuseTexture < 0 ? null : s.Textures[m.DiffuseTexture],additive || uncertain?.Contains(i)==true ||
                factor.Multiply.W!=1 || factor.Add.W!=0,
                draw.Surface.Profile.TextureSampling);
            for (int k=m.StartIndex;k<m.StartIndex+m.IndexCount;k+=3)
            {
                SceneVertex Vertex(int j) => s.Vertices[(int)s.Indices[j]];
                var a = Vertex(k); var b = Vertex(k+1); var c = Vertex(k+2);
                ContactPoint P(SceneVertex v) => ContactPoint.From(Vector3.Transform(v.Position,s.World));
                var face = new ContactTriangle((k-start)/3,0,1,2,P(a),P(b),P(c));
                if (face.Normal().Length()==0) { degenerate = true; continue; }
                frame.Faces.Add(new(face,a.Uv,b.Uv,c.Uv,material));
            }
        }
        if (covered != count || count == 0) frame.Missing.Add(id+" incomplete mesh");
        if (degenerate) frame.Missing.Add(id+" degenerate faces");
        if (uncertain != null) frame.Bodies.AddRange(StageBody.Split(frame.Faces,firstFace));
    }
}
