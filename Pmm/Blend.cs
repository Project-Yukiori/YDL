using System.Numerics;
using Yukiori.Formats;
using static Template;
using static Workspace;

record BlendWeight(string Track,int PmxIndex,float Weight);
record BlendPair(int A,int B);
record BlendRequest(string Revision,int Actor,string ModelSha256,int Start,int End,BlendWeight[] Weights,
    long MaxVertices,long MaxPairs,int[]? Faces=null,Region? Region=null,BlendPair[]? Allow=null,long? MaxFaces=null);

static class BlendCommand
{
    static int[] Select(PmxModel model,BlendRequest r)
    {
        Require((r.Faces==null)!=(r.Region==null),"select faces or one rest region");
        if (r.Region is not {} region)
        {
            var list=r.Faces!;
            Require(list.Distinct().Count()==list.Length && list.All(i=>i>=0 && i<model.Faces.Count),"invalid blend faces");
            return list.Order().ToArray();
        }
        region.Validate();
        var min=new Vector3(region.Min); var max=new Vector3(region.Max);
        return Enumerable.Range(0,model.Faces.Count).Where(i=>
        {
            var f=model.Faces[i];
            var a=model.Vertices[f.A].Position; var b=model.Vertices[f.B].Position; var c=model.Vertices[f.C].Position;
            var low=Vector3.Min(a,Vector3.Min(b,c)); var high=Vector3.Max(a,Vector3.Max(b,c));
            return high.X>=min.X && high.Y>=min.Y && high.Z>=min.Z && low.X<=max.X && low.Y<=max.Y && low.Z<=max.Z;
        }).ToArray();
    }

    internal static bool Adjacent(PmxTriangle a,PmxTriangle b)
    {
        bool Shared(int i) => i==a.A || i==a.B || i==a.C;
        return Shared(b.A) || Shared(b.B) || Shared(b.C);
    }

    static string Origin(BlendHit[] hits)
    {
        if (hits[^1].State=="cross")
        {
            if (hits[0].State=="cross") return "preexisting";
            if (hits.Skip(1).SkipLast(1).Any(h=>h.State=="cross")) return "single-also-crosses";
            return hits.All(h=>h.Known) ? "combination-only" : "origin-unknown";
        }
        if (!hits[^1].Known) return "unresolved";
        if (hits[0].State=="cross") return "cleared";
        return hits.All(h=>h.Known) ? "single-only" : "unresolved";
    }

    sealed record PairsOutcome(object Report,long CombinedCrosses,long PermittedCrosses,long UncertainPairs,long CombinationOnlyCrosses);

    static PairsOutcome Pairs(PmxModel model,int[] faces,BlendSurface[] variants,HashSet<BlendPair> allow,long take)
    {
        var evidence=new List<object>();
        long adjacent=0,visited=0,uncertain=0,combinedCrosses=0,permitted=0,combinationOnly=0;
        for (int i=0;i<faces.Length && visited<take;i++)
        for (int j=i+1;j<faces.Length && visited<take;j++)
        {
            visited++;
            int a=faces[i],b=faces[j];
            if (Adjacent(model.Faces[a],model.Faces[b])) { adjacent++; continue; }
            var hits=variants.Select(v=>BlendIntersection.Test(v.Faces[i],v.Faces[j])).ToArray();
            if (hits.All(h=>h.State=="apart")) continue;
            bool allowed=allow.Contains(new(a,b));
            if (hits.Any(h=>!h.Known)) uncertain++;
            string origin=Origin(hits);
            if (hits[^1].State=="cross")
            {
                combinedCrosses++;
                if (allowed) permitted++;
                if (origin=="combination-only") combinationOnly++;
            }
            evidence.Add(new { a,b,allowed,origin,baseline=hits[0],singles=hits[1..^1],combined=hits[^1] });
        }
        return new(new { visited,adjacent,tested=visited-adjacent,uncertain,combinedCrosses,permitted,evidence },
            combinedCrosses,permitted,uncertain,combinationOnly);
    }

    public static void Run(string project,string path,ExternalPmx? selection,CliReport? cli=null)
    {
        var (_,scene,scope,revision)=Open(project,selection,cli);
        cli?.At("request",2,jsonInput:true);
        var r=Load<BlendRequest>(path);
        cli?.At("blend",2);
        Require(r.Revision==revision && scope.AllowsActor(r.Actor) && r.ModelSha256==ModelProfile.ModelHash(scene,r.Actor),
            "stale blend binding");
        Require(r.Start>=scope.Start && r.End<=scope.End && r.End>r.Start &&
            r.End-1<=Clock.Last(scene.Doc,Clock.Tracks(scene)),"invalid blend window");
        var actor=scene.Doc.Models.Single(m=>m.Index==r.Actor);
        var model=scene.Models[r.Actor].Model;
        var weights=r.Weights;
        if (weights is null) throw new InvalidDataException("need distinct morph tracks");
        Require(weights.Length>=2 && weights.All(w=>w is not null) &&
            weights.Select(w=>w.Track).Distinct().Count()==weights.Length,"need distinct morph tracks");
        foreach (var w in weights)
        {
            if (w.Track is null) throw new InvalidDataException("invalid blend weight, type or track binding");
            Require(w.Weight is >0 and <=1 && w.Track.StartsWith($"m{r.Actor}/f",StringComparison.Ordinal) &&
                scope.Tracks.Contains(w.Track) &&
                scene.Tracks[w.Track][0] is PmmMorphKeyframe && scene.Bound(w.Track).PmxIndex==w.PmxIndex &&
                model.Morphs[w.PmxIndex].Type==PmxMorphType.Position,"invalid blend weight, type or track binding");
        }

        var faces=Select(model,r);
        Require(faces.Length>=2,"need at least two selected faces");
        var allow=new HashSet<BlendPair>();
        foreach (var p in r.Allow??[])
            Require(p!=null && p.A<p.B && Array.BinarySearch(faces,p.A)>=0 && Array.BinarySearch(faces,p.B)>=0 &&
                !Adjacent(model.Faces[p.A],model.Faces[p.B]) && allow.Add(p),"invalid allowed pair");
        int variants=weights.Length+2;
        long evaluations=checked((long)(r.End-r.Start)*variants);
        long vertexWork=checked(evaluations*(long)model.Vertices.Count);
        Require(vertexWork>0 && vertexWork<=r.MaxVertices,$"blend vertex budget (required {vertexWork}, max {r.MaxVertices})");
        long faceWork=checked(evaluations*faces.Length);
        long maxFaces=r.MaxFaces??r.MaxVertices;
        Require(faceWork<=maxFaces,$"blend face budget (required {faceWork}, max {maxFaces})");
        long total=(long)faces.Length*(faces.Length-1)/2;
        long take=Math.Min(total,r.MaxPairs/evaluations);
        Require(take>0,"blend pair budget");
        var vertices=faces.SelectMany(f=>
        {
            var t=model.Faces[f];
            return new[]{t.A,t.B,t.C};
        }).Distinct().Order().ToArray();

        var tracks=weights.Select(w=>w.Track).ToArray();
        var profile=ModelProfile.Measure(scene,actor,new(r.Actor,tracks,r.Start,r.End,
            Regions:r.Region==null ? null : [r.Region]));
        var original=tracks.Select(t=>MorphTiming.Evaluator(t,scene.Tracks[t])).ToArray();
        var samples=Enumerable.Range(-1,variants).Select(index=>BlendSurface.Sample(scene,actor,r,faces,vertices,index)).ToArray();
        var results=new List<object>();
        long combinedCrosses=0,permittedCrosses=0,uncertainPairs=0,combinationOnlyCrosses=0;
        for (int frame=r.Start;frame<r.End;frame++)
        {
            var states=samples.Select(set=>set[frame-r.Start]).ToArray();
            var baseline=states[0];
            var changes=states.Select(s=>s.Changes(baseline,vertices)).ToArray();
            var pairs=Pairs(model,faces,states,allow,take);
            combinedCrosses+=pairs.CombinedCrosses;
            permittedCrosses+=pairs.PermittedCrosses;
            uncertainPairs+=pairs.UncertainPairs;
            combinationOnlyCrosses+=pairs.CombinationOnlyCrosses;
            results.Add(new { frame,baseline.Pose,sourceWeights=original.Select(m=>m.Evaluate(frame)[0]).ToArray(),
                baseline=new { points=baseline.Vertices,quality=changes[0] },
                singles=changes[1..^1],combined=changes[^1],pairs=pairs.Report });
        }
        bool substitutedSavedLight=Observation.ForPlayback(scene.Doc)!=scene.Doc;
        if (cli!=null)
        {
            cli.Success(new { revision,actor=r.Actor,modelSha256=r.ModelSha256,start=r.Start,end=r.End,
                frameCount=r.End-r.Start,morphCount=weights.Length,faceCount=faces.Length,vertexCount=vertices.Length,
                complete=take==total,visitedPerFrame=take,totalPerFrame=total,
                combinedCrosses,permittedCrosses,uncertainPairs,combinationOnlyCrosses,substitutedSavedLight });
            return;
        }
        var morphSafety=MorphSafety.AuditCombination(model,weights.Select(w=>(w.Track,w.PmxIndex,w.Weight)).ToArray());
        Print(new { revision,request=r,profile,vertices,
            topology=faces.Select(f=>new { face=f,model.Faces[f].A,model.Faces[f].B,model.Faces[f].C }),
            coverage=new { vertexWork,faceWork,evaluations,totalPerFrame=total,visitedPerFrame=take,
                omittedPerFrame=total-take,fraction=(double)take/total,complete=take==total,pairWork=checked(take*evaluations) },
            substitutedSavedLight,
            units="published PMX world coordinates, integer frames; singles follow request order",
            unknown=new[]{"unvisited and adjacent pairs","edge, coplanar or ill-conditioned contact",
                "between samples","physics, visibility in final image and artistic intent"},
            morphSafety,
            frames=results });
    }
}
