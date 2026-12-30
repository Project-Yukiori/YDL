using System.Buffers.Binary;
using Yukiori.Formats;
using static Template;
using static Workspace;

static class Splice
{
    public static void Run(string[] args)
    {
        var (book,source,scope,revision)=Open(args[1]);
        var request=Load<SpliceRequest>(args[2]);
        var (scene,report)=Apply(source,scope,revision,request);
        var stamp=new SpliceStep(request,Hash(scene.Bytes));
        var next=book with { History=[..book.History,new Step(null,null,Keys:stamp)] };
        string token=Hash(Encode(next));
        if (args[0]=="splice-apply")
        {
            Require(token==args[3],"stale preview");
            Save(args[1],args[4],next);
        }
        Print(new { revision,token,pmIn=Hash(source.Bytes),pmOut=stamp.Output,report });
    }

    static int Validate(Template t)
    {
        Require(t.Doc.Settings.ModelSelections.Count==0,"unsupported selection trailer");
        var tracks=Clock.Tracks(t);
        foreach (var (id,keys) in tracks)
        {
            Require(keys[0].Frame==0,"initial frame "+id);
            for (int i=0;i<keys.Length;i++)
            {
                var k=keys[i];
                // The PMM reader validates root previous ids but never follows them.
                Require((i==0 || keys[i-1].Frame<k.Frame && k.PreviousIndex==keys[i-1].ObjectIndex) &&
                    k.NextIndex==(i+1==keys.Length ? 0 : keys[i+1].ObjectIndex),"broken splice chain "+id);
            }
        }
        return Clock.Last(t.Doc,tracks);
    }

    // Compare logical ranges at their new offsets. Only the actor end marker and edited tables may differ.
    static void VerifyCopy(byte[] original,byte[] result,int marker,SplicePartition[] parts)
    {
        int read=0,written=0;
        void CopyTo(int end)
        {
            int length=end-read;
            Require(original.AsSpan(read,length).SequenceEqual(result.AsSpan(written,length)),
                "untouched PMM bytes changed");
            read=end;
            written+=length;
        }
        CopyTo(marker);
        read+=4;
        written+=4;
        foreach (var part in parts)
        {
            CopyTo(part.Start);
            read=part.End;
            written+=part.Data.Length;
        }
        CopyTo(original.Length);
        Require(written==result.Length,"trailing bytes changed");
    }

    public static (Template Scene,object Report) Apply(Template source,Scope scope,string revision,SpliceRequest request)
    {
        int actor=scope.Actor;
        Require(revision==request.Revision && request.Actor==actor && request.ModelSha256==ModelProfile.ModelHash(source,actor),
            "stale splice or actor binding");
        Require(request.Operations.Length>0 && request.Operations.Select(o=>o.Track).Distinct().Count()==request.Operations.Length,
            "one splice operation per track");
        int last=Validate(source);
        var model=source.Doc.Models.Single(m=>m.Index==actor);
        long budget=request.SampleBudget;
        var changes=new List<SpliceChange>();
        foreach (var op in request.Operations)
            changes.Add(SpliceChange.PlanChange(source,model,scope,op,last,ref budget));
        var parts=changes.GroupBy(c=>c.Before[0] is PmmBoneKeyframe)
            .Select(g=>new SplicePartition(source,model,g.Key,g.ToArray())).OrderBy(p=>p.Start).ToArray();

        // A stored padding interval belongs to the creator. Only a derived end follows a removed terminal key.
        var ends=Clock.Tracks(source).Where(p=>p.Key.StartsWith($"m{actor}/",StringComparison.Ordinal))
            .ToDictionary(p=>p.Key,p=>p.Value[^1].Frame);
        int oldEnd=ends.Values.Max();
        Require(model.LastFrame>=oldEnd,"model last frame before keys");
        foreach (var change in changes) ends[change.Op.Track]=change.After[^1].Frame;
        int newEnd=model.LastFrame==oldEnd ? ends.Values.Max() : model.LastFrame;
        if (newEnd<model.LastFrame)
            Require(model.OutsideParentStates.All(p=>p.EndFrame<=newEnd),"model end crosses outside-parent interval");

        using var buffer=new MemoryStream();
        int cursor=0;
        foreach (var part in parts)
        {
            buffer.Write(source.Bytes,cursor,part.Start-cursor);
            buffer.Write(part.Data);
            cursor=part.End;
        }
        buffer.Write(source.Bytes,cursor,source.Bytes.Length-cursor);
        var bytes=buffer.ToArray();
        var marker=Clock.Markers(source.Doc).Single(m=>m.Track==$"m{actor}/last");
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(checked((int)marker.Offset)),newEnd);
        var scene=new Template(source.FileName,source.Doc.AnsiCodePage,bytes);
        var updated=scene.Doc.Models.Single(m=>m.Index==actor);
        Require(updated.LastFrame==newEnd && Validate(scene)==last,"project end would change");
        VerifyCopy(source.Bytes,scene.Bytes,(int)marker.Offset,parts);
        foreach (var part in parts) part.Verify(updated,source.Bytes,scene.Bytes);
        Require(source.Doc.UnknownTail.SequenceEqual(scene.Doc.UnknownTail),"unknown tail changed");
        var impacts=changes.Select(c=>c.Check(scene,last)).ToArray();
        return (scene,new { actor,last,oldModelEnd=model.LastFrame,newModelEnd=newEnd,
            partitions=parts.Select(p=>p.Report),impacts,samples=request.SampleBudget-budget,
            units="integer and half frames, local degrees, PMX units, morph weight",
            unknown=new[]{"between samples","world IK, parenting, physics and contact","final image"} });
    }
}
