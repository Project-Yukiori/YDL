using System.Numerics;
using static Template;

record ContactHold(int Frame,ContactRequest Probe);
record GuardEvidence(object[] Motion,ContactFrame[] Contacts,PlantResult[] Supports,int Samples,double[] UnknownFrames,
    double? MinMargin,int BlockedSamples,bool SubstitutedSavedLight);
sealed class RepairGuards(RepairPolicy policy,Scope scope,int[] frames)
{
    readonly ReviewRange r = policy.Range;

    public GuardEvidence Measure(Template scene,Template original)
    {
        var contacts = new List<ContactFrame>();
        var supports = new List<PlantResult>();
        var doc = Observation.ForPlayback(scene.Doc);
        using var a = original.Playback(Observation.ForPlayback(original.Doc),true);
        using var b = scene.Playback(doc,true);
        bool Bone(string id) => id.StartsWith($"m{r.Actor}/b",StringComparison.Ordinal) && scene.Tracks.ContainsKey(id);
        foreach (var hold in policy.Contacts)
        {
            int f = hold.Frame;
            var req = hold.Probe;
            Require(f>=r.Start && f<r.End && Bone(req.Source),"invalid contact guard");
            var query = new ObservationRequest(r.Actor,[req.Source],r.Start,r.End);
            a.Seek(f); b.Seek(f);
            var from = new Contact(original,query,req).Sample(a);
            var to = new Contact(scene,query,req).Sample(b);
            bool Held(ContactFrame v) => v.Faces>0 && v.Degenerate==0 && v.Range<=req.Tolerance &&
                v.AnchorHit?.NearSurface==true && (req.Vertex==null || v.VertexHit?.NearSurface==true);
            if (!Held(from)) throw new SolveFailure("unverified baseline contact",from);
            if (!Held(to) || from.Target!=to.Target || (from.Anchor-to.Anchor).Length()>req.Tolerance)
                throw new SolveFailure("contact regression",new { from,to });
            FkAudit.Watch(from,to,req);
            contacts.Add(to);
        }

        foreach (var plant in policy.Plants)
        {
            Require(Bone(plant.Track) && plant.Start>=r.Start && plant.End<=r.End && plant.End-plant.Start>=2 &&
                double.IsFinite(plant.Tolerance) && plant.Tolerance>=0,"invalid support guard");
            var left = Observation.Bone(original,plant.Track);
            var right = Observation.Bone(scene,plant.Track);
            var before = new ShotSnapshot.SupportTrace(plant);
            var after = new ShotSnapshot.SupportTrace(plant);
            var leftXZ = new ShotSnapshot.SupportTrace(plant);
            var rightXZ = new ShotSnapshot.SupportTrace(plant);
            double drift=0;
            for (int f=plant.Start;f<plant.End;f++)
            {
                a.Seek(f); b.Seek(f);
                var x = left(a).World!.Value.Translation;
                var y = right(b).World!.Value.Translation;
                before.Add(f,x); after.Add(f,y);
                leftXZ.Add(f,new(x.X,0,x.Z)); rightXZ.Add(f,new(y.X,0,y.Z));
                drift=Math.Max(drift,Vector3.Distance(x,y));
            }
            var old = before.Result();
            var current = after.Result();
            if (old.FirstDrift!=null) throw new SolveFailure("unverified baseline support",old);
            var horizontal = rightXZ.Result();
            if (drift>plant.Tolerance || current.Peak>old.Peak || current.Path>old.Path ||
                horizontal.Peak>leftXZ.Result().Peak || horizontal.Path>leftXZ.Result().Path)
                throw new SolveFailure("support slide regression",new { old,current,drift,horizontal });
            supports.Add(current);
        }

        ViewSample[] samples=[];
        CameraSafety.Read(scene,scope,r.Revision,new(r.Actor,r.Start,r.End,policy.Points,policy.Margin),s=>samples=s);
        if (scene!=original && samples.FirstOrDefault(s=>s.State=="blocked") is {} violation)
            throw new SolveFailure("unsafe framing or camera",violation);
        var read = Observation.Bone(scene,r.Track);
        var motion = frames.Select(f=>
        {
            b.Seek(f);
            return new { frame=f,pose=read(b).Describe(null) };
        }).ToArray();
        return new(motion,contacts.ToArray(),supports.ToArray(),samples.Length,
            samples.Where(v=>v.State=="unknown").Select(v=>v.Frame).ToArray(),
            samples.SelectMany(v=>v.Points).Where(p=>p.Margins!=null).Select(p=>(double?)p.Margins!.Min()).Min(),
            samples.Count(s=>s.State=="blocked"),doc!=scene.Doc);
    }
}
