using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Application;
using Yukiori.Formats;
using static Template;

record BlendSurface(string Pose,ContactPoint[] Vertices,ContactTriangle[] Faces)
{
    internal static ContactTriangle[] PublishedFaces(PmmProjectPlayback play,
        (int Vertex,int Index,PmxModel Model) slice,int[] faces)
    {
        var mesh=play.Frame.Surface.Snapshot;
        ContactPoint At(int v) => ContactPoint.From(Vector3.Transform(mesh.Vertices[slice.Vertex+v].Position,mesh.World));
        var triangles=new ContactTriangle[faces.Length];
        for (int n=0;n<faces.Length;n++)
        {
            int index=faces[n],start=slice.Index+3*index;
            int i=checked((int)mesh.Indices[start]-slice.Vertex);
            int j=checked((int)mesh.Indices[start+1]-slice.Vertex);
            int k=checked((int)mesh.Indices[start+2]-slice.Vertex);
            var original=slice.Model.Faces[index];
            Require(i==original.A && j==original.B && k==original.C,"unexpected published face order");
            triangles[n]=new(index,i,j,k,At(i),At(j),At(k));
        }
        return triangles;
    }

    static BlendSurface Read(PmmProjectPlayback play,PmmModel actor,int[] faces,int[] vertices)
    {
        int id=actor.Index;
        var slice=ContactGeometry.Slice(play,id) ?? throw new InvalidDataException("hidden blend actor");
        var mesh=play.Frame.Surface.Snapshot;
        ContactPoint At(int v) => ContactPoint.From(Vector3.Transform(mesh.Vertices[slice.Vertex+v].Position,mesh.World));
        var triangles=PublishedFaces(play,slice,faces);
        var matrices=new Matrix4x4[actor.BoneNames.Count+1];
        matrices[0]=mesh.World;
        for (int i=0;i<actor.BoneNames.Count;i++) matrices[i+1]=play.GetBoneWorldTransform(id,i);
        return new(Hash(MemoryMarshal.AsBytes(matrices.AsSpan()).ToArray()),vertices.Select(At).ToArray(),triangles);
    }

    public static BlendSurface[] Sample(Template source,PmmModel actor,BlendRequest r,int[] faces,int[] vertices,
        int variant)
    {
        // Change only the requested weight fields on a private copy. Negative variant is neutral,
        // [0,count) is one active control, count is the complete combination.
        var bytes=source.Bytes.ToArray();
        for (int i=0;i<r.Weights.Length;i++)
        {
            var w=r.Weights[i];
            float weight=variant==i || variant==r.Weights.Length ? w.Weight : 0;
            var keys=source.Tracks[w.Track];
            Require(keys[0].Frame==0 && actor.InitialMorphKeyframes.Contains((PmmMorphKeyframe)keys[0]),
                "unexpected initial morph key");
            for (int j=0;j<keys.Length;j++)
            {
                int offset=checked((int)keys[j].Offset+(j==0 ? 12 : 16));
                var field=bytes.AsSpan(offset,sizeof(float));
                Require(BinaryPrimitives.ReadSingleLittleEndian(field)==((PmmMorphKeyframe)keys[j]).Weight,
                    "unexpected morph weight layout");
                BinaryPrimitives.WriteSingleLittleEndian(field,weight);
            }
        }
        var doc=Observation.ForPlayback(Parse(bytes,source.Doc.AnsiCodePage));
        using var play=source.Playback(doc,true);
        Require(r.End-1<=play.DurationFrames,"blend window exceeds playback");
        var result=new BlendSurface[r.End-r.Start];
        for (int f=r.Start;f<r.End;f++)
        {
            play.Seek(f);
            result[f-r.Start]=Read(play,actor,faces,vertices);
        }
        return result;
    }

    public object Changes(BlendSurface baseline,int[] vertices)
    {
        Require(Pose==baseline.Pose,"blend changed skeletal pose");
        var moved=Vertices.Select((point,i)=>new { vertex=vertices[i],delta=point-baseline.Vertices[i] })
            .Where(v=>v.delta!=default).ToArray();
        var anomalies=new List<object>();
        for (int i=0;i<Faces.Length;i++)
        {
            var original=baseline.Faces[i]; var current=Faces[i];
            string before=BlendIntersection.Quality(original),after=BlendIntersection.Quality(current);
            double? cosine=before=="regular" && after=="regular"
                ? original.Normal().Unit().Dot(current.Normal().Unit()) : null;
            if (cosine<0 || after!="regular" || before!="regular")
                anomalies.Add(new { face=current.Index,before,after,cosine,flipSuspect=cosine<0 });
        }
        return new { moved,peak=moved.Select(v=>v.delta.Length()).DefaultIfEmpty().Max(),anomalies };
    }
}
