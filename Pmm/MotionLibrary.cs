using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using static Template;
using static Workspace;

record Capture(string Origin, string Purpose, bool LocalReuse, int Touch, SolveRequest Motion);
record Credit(string Origin, string Purpose, string Rights, string Revision, string ModelSha256, int Actor, int Start);
record MotionSegment(string Track, int PmxIndex, string Name, string Axis, float[] Basis, float[] Rest);
record Portion(MotionSegment Segment, double[] Angles);
record Gesture(string Format, string Coordinates, string Units, Credit Source, int Frames, int ContactOffset, float[] Point, Portion[] Tracks);
record Reuse(string Clip, Credit Source, Edit[] Edits);

static class MotionLibrary
{
    const string Format = "YDL-MOTION/1";
    const string Coordinates = "PMM model space; signed PMX local hinge";
    const string Units = "MMD model units, degrees, 30 frames/s";
    const string Rights = "local-only/no-redistribution";

    public static MotionSegment Describe(Template t,int actor,FkSolve.Joint joint)
    {
        var limit = joint.Limit;
        var bones = t.Models[actor].Model.Bones;
        var b = bones[limit.PmxIndex];
        var rest = b.Position-bones[b.ParentIndex].Position;
        Require(float.IsFinite(rest.Length()) && rest.Length()>0,"unknown bone scale "+limit.Track);
        Require(BoneLabel(b.Name),"invalid clip name");
        Require(joint.Keys.Values.All(k=>k.Translation==Vector3.Zero),"rotation-only clip requires zero translation "+limit.Track);
        return new(limit.Track,limit.PmxIndex,b.Name,limit.Axis,ModelProfile.V(joint.Axis),ModelProfile.V(rest));
    }

    public static FkSolve.Joint[] Chain(Template t,Scope scope,SolveRequest r)
    {
        if (r == null || r.Goal == null)
            throw new InvalidDataException("requires one accessory contact");
        Require(r.Start>=0 && r.End>r.Start && r.End-r.Start>=3 && r.Mode=="contact" &&
            r.Goal.Accessory.HasValue && r.Goal.TargetBone==null && r.Goal.Vertex==null &&
            (r.Protect==null || r.Protect.Length==0),"requires one accessory contact");
        Require(r.BakeSparse != true, "motion clips require dense native keys");
        if (r.Joints == null || r.Joints.Any(j => j == null || string.IsNullOrEmpty(j.Track)))
            throw new InvalidDataException("invalid distal chain");
        Require(r.Joints.Select(j=>j.Track).Distinct().Count()==r.Joints.Length,
            "motion clips require one hinge per bone");
        foreach (var j in r.Joints)
        {
            Require(t.Tracks.ContainsKey(j.Track) && j.Track.StartsWith($"m{r.Actor}/b",StringComparison.Ordinal),
                "missing or foreign bone "+j.Track);
            if (t.Bound(j.Track).PmxIndex!=j.PmxIndex)
                throw new SolveFailure("wrong PMX bone",new { requested=j, actual=t.Bound(j.Track) });
        }
        var joints = FkSolve.Bind(t,scope,r);
        foreach (var j in joints)
            Require(j.Angle(r.Start)==0 && j.Angle(r.End-1)==0,"requires neutral boundary guards "+j.Limit.Track);
        return joints;
    }

    public static ContactFrame Measure(Template scene,SolveRequest r,int touch)
    {
        Require(touch>r.Start && touch<r.End-1,"contact outside editable frames");
        var prop = PmmTrackSampling.AccessoryAt(scene.Doc,r.Goal.Accessory!.Value,touch);
        Require(prop.Visible && prop.ParentModelIndex!=r.Actor,"invisible or dependent target");
        using var playback = scene.Playback(Observation.ForPlayback(scene.Doc),true);
        var actor = scene.Doc.Models.Single(m=>m.Index==r.Actor);
        Require(r.End-1<=playback.DurationFrames && PmmMotionAdapter.EvaluateDiscreteKeyframe(
            actor.InitialModelKeyframe,actor.ModelKeyframes,(uint)touch).Visible,
            "contact exceeds playback or actor hidden");
        playback.Seek(touch);
        var sample = FkSolve.Probe(scene,r,r.Goal).Sample(playback);
        Require(sample.Faces>0 && sample.Degenerate==0,"missing or degenerate contact surface");
        return sample;
    }

    static bool BoneLabel(string s) => !string.IsNullOrWhiteSpace(s) && s.IndexOfAny(['/', '\\', ':'])<0;

    static bool Label(string s) => s.Length is >=1 and <=64 &&
        s.All(c=>char.IsLetterOrDigit(c) || c is '-' or '_');

    static void Validate(Gesture g)
    {
        var c = g.Source;
        Require(g.Format==Format && g.Coordinates==Coordinates && g.Units==Units && c.Rights==Rights && Label(c.Origin) && Label(c.Purpose) &&
            c.Revision.Length==64 && c.Revision.All(Uri.IsHexDigit) && c.ModelSha256.Length==64 &&
            c.ModelSha256.All(Uri.IsHexDigit),"invalid clip provenance");
        Require(c.Actor>=0 && c.Start>=0 && (long)c.Start+g.Frames<=int.MaxValue && g.Frames>=3 && g.ContactOffset>0 && g.ContactOffset<g.Frames-1 && g.Tracks.Length is >=1 and <=4 &&
            g.Point.Length==3 && g.Point.All(float.IsFinite) && new Vector3(g.Point)!=Vector3.Zero &&
            g.Tracks.Select(t=>t.Segment.Track).Distinct().Count()==g.Tracks.Length,"invalid motion clip");
        foreach (var p in g.Tracks)
        {
            var s = p.Segment;
            Require(BoneLabel(s.Name) && s.Axis is "X" or "Y" or "Z" && s.PmxIndex>=0 &&
                s.Track.StartsWith($"m{c.Actor}/b",StringComparison.Ordinal) &&
                int.TryParse(s.Track.AsSpan(s.Track.IndexOf('/')+2),out int slot) && slot>=0 &&
                s.Track==$"m{c.Actor}/b{slot}","invalid source segment");
            Require(p.Angles.Length==g.Frames && p.Angles[0]==0 && p.Angles[^1]==0 &&
                p.Angles.All(a=>a is > -180 and < 180) && s.Basis.Length==3 &&
                Math.Abs(new Vector3(s.Basis).LengthSquared()-1)<1e-6 && s.Rest.Length==3 &&
                float.IsFinite(new Vector3(s.Rest).Length()) && new Vector3(s.Rest).Length()>0,"invalid clip samples or scale");
        }
    }

    static object Index(Gesture g,string digest) => new { digest,g.Format,g.Source,g.Frames,g.ContactOffset,
        tracks=g.Tracks.Select(p=>p.Segment), g.Coordinates,g.Units };

    public static void Extract(string[] args, ExternalPmx? selection = null)
    {
        var (_,scene,scope,revision) = Open(args[1], selection);
        var request = Load<Capture>(args[2]);
        Require(request.LocalReuse && Label(request.Origin) && Label(request.Purpose),"require local reuse permission and source labels");
        var r = request.Motion;
        Require(r.Revision==revision,"stale source revision");
        var joints = Chain(scene,scope,r);
        var source = new Credit(request.Origin,request.Purpose,Rights,revision,ModelProfile.ModelHash(scene,r.Actor),r.Actor,r.Start);
        var tracks = joints.Select(j=>new Portion(Describe(scene,r.Actor,j),
            Enumerable.Range(r.Start,r.End-r.Start).Select(j.Angle).ToArray())).ToArray();
        var clip = new Gesture(Format,Coordinates,Units,source,r.End-r.Start,request.Touch-r.Start,r.Goal.Point,tracks);
        Validate(clip);
        var sample = Measure(scene,r,request.Touch);
        if (!(sample.Range<=r.MaxError && sample.AnchorHit?.NearSurface==true))
            throw new SolveFailure("source contact unverified",sample);
        Require(Path.GetExtension(args[3])==".ydlm","expected .ydlm");
        var bytes = Encode(clip);
        Publish(args[3],bytes);
        Print(new { entry=Index(clip,Hash(bytes)),sample,
            substitutedSavedLight=Observation.ForPlayback(scene.Doc)!=scene.Doc });
    }

    public static (Gesture Clip,string Digest) Read(string path)
    {
        var clip = Load<Gesture>(path);
        Validate(clip);
        var data = Encode(clip);
        Require(File.ReadAllBytes(path).SequenceEqual(data),"changed clip encoding");
        return (clip,Hash(data));
    }

    public static void List(string folder)
    {
        AssetPathSafety.RejectReparsePoints(Path.GetFullPath(folder));
        Print(Directory.EnumerateFiles(folder,"*.ydlm").Order(StringComparer.Ordinal).Select(path=>
        {
            var (clip,digest) = Read(path);
            return new { file=Path.GetFileName(path),entry=Index(clip,digest) };
        }).ToArray());
    }
}
