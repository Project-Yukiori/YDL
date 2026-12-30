using System.Buffers.Binary;
using Yukiori.Formats;
using static Template;

// PMM 0002. Initial records omit the four-byte object id. All links use ids, never physical ordinals.
sealed class SplicePartition
{
    readonly PmmKeyframe[] rows;
    readonly Dictionary<int,(int Prev,int Next)> links=new();
    readonly int initial;
    readonly bool bones;
    public int Start { get; }
    public int End { get; }
    public byte[] Data { get; }
    public object Report { get; }

    public SplicePartition(Template source,PmmModel model,bool bone,SpliceChange[] edits)
    {
        bones=bone;
        var old=Records(model);
        initial=bone ? model.BoneNames.Count : model.MorphNames.Count;
        int size=bone ? 62 : 21;
        Start=checked((int)old[0].Offset);
        int countAt=checked(Start+(size-4)*initial);
        End=checked(countAt+4+(old.Length-initial)*size);
        long boundary=bone ? model.InitialMorphKeyframes.FirstOrDefault()?.Offset ?? model.InitialModelKeyframe.Offset-4
            : model.InitialModelKeyframe.Offset;
        Require(End==boundary && BinaryPrimitives.ReadInt32LittleEndian(source.Bytes.AsSpan(countAt))==old.Length-initial,
            "unknown splice partition layout");
        var removed=new HashSet<PmmKeyframe>();
        var added=new List<PmmKeyframe>();
        int max=old.Max(k=>k.ObjectIndex);
        foreach (var edit in edits)
        {
            removed.UnionWith(edit.Before.Except(edit.After));
            foreach (var k in edit.After.Where(k=>k.ObjectIndex<0))
            {
                k.ObjectIndex=checked(++max);
                added.Add(k);
            }
            for (int i=0;i<edit.After.Length;i++)
            {
                var lane=edit.After;
                links.Add(lane[i].ObjectIndex,(i==0 ? lane[i].PreviousIndex : lane[i-1].ObjectIndex,
                    i+1==lane.Length ? 0 : lane[i+1].ObjectIndex));
            }
        }
        // Root previous fields are preserved verbatim, including those on untouched lanes.
        var deletedIds=removed.Select(k=>k.ObjectIndex).ToHashSet();
        Require(!old.Take(initial).Any(k=>deletedIds.Contains(k.PreviousIndex)),
            "splice would orphan initial previous id");
        rows=old.Where(k=>!removed.Contains(k)).Concat(added).ToArray();
        byte[] data=new byte[checked(End-Start+(rows.Length-old.Length)*size)];
        using var writer=new BinaryWriter(new MemoryStream(data));
        for (int i=0;i<rows.Length;i++)
        {
            if (i==initial) writer.Write(rows.Length-initial);
            var k=rows[i];
            var pair=Neighbors(k);
            if (k.Offset==0)
            {
                WriteExtra(writer,k,pair);
                continue;
            }
            bool extra=i>=initial;
            long expected=extra ? countAt+4+(long)(k.RecordIndex-initial)*size : Start+i*(size-4);
            Require(k.Offset==expected,"unexpected record boundary");
            int pos=checked((int)writer.BaseStream.Position);
            writer.Write(source.Bytes,(int)k.Offset,extra ? size : size-4);
            int link=pos+(extra ? 8 : 4);
            if (extra) BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(link),pair.Prev);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(link+4),pair.Next);
        }
        if (rows.Length==initial) writer.Write(0);
        Require(writer.BaseStream.Position==data.Length,"splice length mismatch");
        Data=data;
        var ordinals=rows.Select((k,i)=>(k,i)).ToDictionary(p=>p.k,p=>p.i);
        Report=new { partition=bone ? "bone" : "morph",initial,oldCount=old.Length,newCount=rows.Length,
            mapping=old.Concat(added).Select(k=>new { k.ObjectIndex,k.Frame,
                from=k.Offset==0 ? (int?)null : k.RecordIndex,
                to=ordinals.TryGetValue(k,out int n) ? (int?)n : null }) };
    }

    PmmKeyframe[] Records(PmmModel model) => bones ?
        [..model.InitialBoneKeyframes,..model.BoneKeyframes] :
        [..model.InitialMorphKeyframes,..model.MorphKeyframes];

    (int Prev,int Next) Neighbors(PmmKeyframe k) =>
        links.GetValueOrDefault(k.ObjectIndex,(Prev:k.PreviousIndex,Next:k.NextIndex));

    public void Verify(PmmModel model,byte[] source,byte[] output)
    {
        var actual=Records(model);
        Require(actual.Length==rows.Length,"record count mismatch");
        for (int i=0;i<actual.Length;i++)
        {
            var k=rows[i];
            var check=actual[i];
            Require(check.ObjectIndex==k.ObjectIndex && check.Frame==k.Frame && check.RecordIndex==i &&
                Neighbors(k)==(check.PreviousIndex,check.NextIndex),"record identity or link mismatch");
            if (k.Offset==0) continue;
            int header=i<initial ? 12 : 16;
            int payload=bones ? 46 : 5;
            Require(source.AsSpan((int)k.Offset+header,payload).SequenceEqual(output.AsSpan((int)check.Offset+header,payload)),
                "retained key payload changed");
        }
    }

    static void WriteExtra(BinaryWriter w,PmmKeyframe k,(int Prev,int Next) links)
    {
        w.Write(k.ObjectIndex); w.Write(k.Frame); w.Write(links.Prev); w.Write(links.Next);
        if (k is PmmBoneKeyframe b)
        {
            w.Write(b.Interpolation.ToArray());
            w.Write(b.Translation.X); w.Write(b.Translation.Y); w.Write(b.Translation.Z);
            w.Write(b.Rotation.X); w.Write(b.Rotation.Y); w.Write(b.Rotation.Z); w.Write(b.Rotation.W);
            w.Write(false); w.Write(b.PhysicsDisabled);
        }
        else { w.Write(((PmmMorphKeyframe)k).Weight); w.Write(false); }
    }
}
