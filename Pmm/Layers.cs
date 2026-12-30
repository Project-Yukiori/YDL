using Yukiori.Formats;
using static Template;
using static Workspace;

static class Layers
{
    static Edit Resolve(Template scene,Layer layer,Cue cue,PmmKeyframe key)
    {
        var action = cue.Action;
        double[] v = cue.Values;
        double mix = cue.Manual ? 1 : layer.Weight;
        double Blend(double old,double target) => mix==1 ? target : old+(target-old)*mix;
        double Scalar(double old) => mix==1 ? v[0] : Plan.CanonicalScalar((float)Blend(old,v[0]));
        if (key is not PmmCameraKeyframe) Require(v.Length==1,"invalid channel arity");
        double[] values;
        switch (key,action)
        {
            case (PmmBoneKeyframe or PmmMorphKeyframe,"move"):
                Require(v[0]==Math.Truncate(v[0]) && v[0]>=layer.Start && v[0]<layer.End,"beat outside layer");
                values = v;
                break;
            case (PmmMorphKeyframe m,"weight"):
                Require(v[0] is >=0 and <=1,"weight range");
                values = [Scalar(Plan.CanonicalScalar(m.Weight))];
                break;
            case (PmmBoneKeyframe b,"hingeX" or "hingeY" or "hingeZ"):
                var axis = Hinge.Axis(scene,layer.Track,action[^1].ToString());
                var original = Hinge.Angle(b.Rotation,axis);
                Require(v[0] is >-180 and <180 && Math.Abs(v[0]-original)<180,"ambiguous hinge target");
                values = [Blend(original,v[0])];
                break;
            case (PmmCameraKeyframe camera,_):
                Require(action is "distance" or "lookX" or "lookY" or "lookZ" or "easeX" or "easeY" or "easeZ" or "easeDistance",
                    "unsupported camera channel " + action);
                var prior = Plan.CameraField(camera,action).Values;
                Require(v.Length==prior.Length,"invalid channel arity");
                if (Plan.IsCurve(action))
                {
                    Plan.Curve(v);
                    values = prior.Zip(v,(a,b)=>Math.Round(Blend(a,b),MidpointRounding.AwayFromZero)).ToArray();
                }
                else
                {
                    values = [Scalar(prior[0])];
                    if (action=="distance") Require(values[0]<0,"requires negative camera distance");
                }
                break;
            default: throw new InvalidDataException("unsupported layer channel "+action);
        }
        return new(layer.Track,cue.Frame,action,values);
    }

    static Edit[] Compile(Template scene,Scope scope,LayerScript script,int[] cuts)
    {
        var planned = new List<(Layer Owner,Edit Edit,int Index)>();
        var active = new HashSet<(string,int,string)>();
        var moves = new Dictionary<(string,int),int>();
        foreach (var layer in script.Layers)
        {
            Require(scene.Tracks.ContainsKey(layer.Track) && scope.Tracks.Contains(layer.Track),
                "unauthorized layer "+layer.Track);
            var keys = scene.Tracks[layer.Track];
            var channels = new HashSet<(int,string)>();
            foreach (var cue in layer.Keys)
            {
                int i = Array.FindIndex(keys,k=>k.Frame==cue.Frame);
                Require(i>0 && i+1<keys.Length && cue.Frame>=layer.Start && cue.Frame<layer.End,
                    "requires interior layer key "+layer.Track);
                var edit = Resolve(scene,layer,cue,keys[i]);
                string channel = Plan.Channel(edit.Action);
                Require(channels.Add((edit.Frame,channel)),"duplicate layer key");
                if (!layer.On) continue;
                Require(active.Add((edit.Track,edit.Frame,channel)),"layer collision "+layer.Track+" "+edit.Frame);
                if (edit.Action=="move") moves.Add((edit.Track,edit.Frame),(int)edit.Values[0]);
                planned.Add((layer,edit,i));
            }
        }
        foreach (var (owner,edit,i) in planned)
        {
            var keys = scene.Tracks[edit.Track];
            int a = keys[i-1].Frame,b = keys[i+1].Frame;
            int left = Math.Min(a,moves.GetValueOrDefault((edit.Track,a),a));
            int right = Math.Max(b,moves.GetValueOrDefault((edit.Track,b),b));
            bool incoming = keys[i] is PmmCameraKeyframe && Plan.IsCurve(edit.Action);
            if (incoming) right = edit.Frame;
            Require(left>=owner.Start && right<owner.End,"interpolation outside layer "+owner.Name);
            Require(left>=scope.Start && right<=scope.End,"interpolation outside selection");
            Require(!scope.Locks.Any(g=>g.Track==edit.Track && g.Start<right && left<g.End),
                "manual lock "+edit.Track+" from "+left+" to "+right);
            Require(!cuts.Any(c=>c+1>left && c<right || c==edit.Frame || c+1==edit.Frame),
                "hard cut affected by "+owner.Name);
            if (keys[i] is PmmCameraKeyframe)
                foreach (var k in keys[(i-1)..(i+(incoming ? 1 : 2))].Cast<PmmCameraKeyframe>())
                    Require(k.ParentModelIndex<0 && k.Perspective && k.Distance<0,"unsupported camera rig");
        }
        return planned.Select(p=>p.Edit).ToArray();
    }

    public static void Run(string[] args, ExternalPmx? selection = null)
    {
        var (book,scene,scope,revision) = Open(args[1], selection);
        var script = LayerScript.Read(args[2]);
        Require(script.Revision==revision,"stale layer revision");
        var cuts = CameraSafety.Cuts(scene,scope);
        var edits = Compile(scene,scope,script,cuts);
        var (bytes,changes) = Plan.Apply(scene,scope,edits);
        var candidate = scene.Rebuild(bytes);
        var next = book with { History=[..book.History,new Step(edits,null)] };
        string nextRevision = Hash(Encode(next));
        string token = Hash(Encode(new { revision,script,nextRevision }));
        var window = scope with { Cuts=cuts };
        var query = new CameraQuery(scope.Actor,script.Start,script.End,script.Points,script.Margin);
        var trace = new ObservationRequest(scope.Actor,edits.Select(e=>e.Track).Distinct().ToArray(),
            script.Start,script.End,Detail:true);
        object Audit(Template t,string version,bool enforce)
        {
            var boxes = new List<object>();
            var unknown = new List<double>();
            var view = CameraSafety.Read(t,window,version,query,samples=>
            {
                unknown.AddRange(samples.Where(v=>v.State=="unknown").Select(v=>v.Frame));
                if (enforce && samples.FirstOrDefault(s=>s.State=="blocked") is { } blocked)
                    throw new SolveFailure("unsafe framing or camera",blocked);
                foreach (var box in script.Boxes)
                {
                    var point = samples.Single(s=>s.Frame==box.Frame).Points.Single(p=>p.Name==box.Name);
                    bool inside = point.Margins is {} m && m[0]>=box.Left && m[0]<=box.Right &&
                        m[1]>=box.Top && m[1]<=box.Bottom;
                    if (enforce && !inside) throw new SolveFailure("missed composition box",new { box,point });
                    boxes.Add(new { box,point,inside });
                }
            });
            return new { view,boxes,unknownFrames=unknown,motion=Observation.Read(t,window,version,trace) };
        }
        var before = Audit(scene,revision,false);
        var after = Audit(candidate,nextRevision,true);
        var output = Encode(new { revision,nextRevision,token,script,edits,changes,before,after,
            pmIn=Hash(scene.Bytes),pmOut=Hash(bytes) });
        if (args[0]=="layers-apply")
        {
            Require(args[3]==token,"stale layer preview");
            Save(args[1],args[4],next);
        }
        Console.OpenStandardOutput().Write(output);
    }
}
