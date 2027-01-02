using System.Buffers.Binary;
using Yukiori.Formats;
using static Template;

enum SplicePartitionKind { Bone, Morph, State, Camera }

// PMM 0002. Initial records omit the four-byte object id. All links use ids, never physical ordinals.
sealed class SplicePartition
{
    readonly SplicePartitionKind kind;
    readonly int? actorIndex;
    readonly PmmKeyframe[] rows;
    readonly Dictionary<int,(int Prev,int Next)> links=new();
    readonly Dictionary<int,PmmKeyframe> replaced=new();
    readonly int initial;
    readonly int initialSize;
    readonly int extraSize;
    public int Start { get; }
    public int End { get; }
    public byte[] Data { get; }
    public object Report { get; }

    public SplicePartition(Template source,SplicePartitionKind kind,PmmModel? model,SpliceChange[] edits)
        : this(source,kind,model,edits.Select(e=>(e.Before,e.After)).ToArray()) { }

    internal SplicePartition(Template source,PmmModel model,bool bone,(PmmKeyframe[] Before,PmmKeyframe[] After)[] edits)
        : this(source,bone ? SplicePartitionKind.Bone : SplicePartitionKind.Morph,model,edits) { }

    internal SplicePartition(Template source,SplicePartitionKind kind,PmmModel? model,(PmmKeyframe[] Before,PmmKeyframe[] After)[] edits)
    {
        this.kind=kind;
        actorIndex=kind==SplicePartitionKind.Camera ? null : model!.Index;
        var old=Records(source.Doc,kind,actorIndex);
        long boundary;
        switch (kind)
        {
            case SplicePartitionKind.Bone:
                initial=model!.BoneNames.Count;
                initialSize=58; extraSize=62;
                boundary=model.InitialMorphKeyframes.FirstOrDefault()?.Offset ?? model.InitialModelKeyframe.Offset-4;
                break;
            case SplicePartitionKind.Morph:
                initial=model!.MorphNames.Count;
                initialSize=17; extraSize=21;
                boundary=model.InitialModelKeyframe.Offset;
                break;
            case SplicePartitionKind.State:
                initial=1;
                initialSize=checked(14+model!.ConstraintBoneIndices.Count+8*model.OutsideParentSubjectBoneIndices.Count);
                extraSize=checked(initialSize+4);
                boundary=StateBoundary(source.Doc,model);
                break;
            case SplicePartitionKind.Camera:
                initial=1;
                initialSize=78; extraSize=82;
                boundary=source.Doc.Light.Offset-37;
                break;
            default:
                throw new InvalidDataException("unsupported splice partition kind");
        }
        Require(initial>0 && old.Length>=initial,"unknown splice partition layout");
        Start=checked((int)old[0].Offset);
        int countAt=checked(Start+initialSize*initial);
        End=checked(countAt+4+(old.Length-initial)*extraSize);
        Require(End==boundary && BinaryPrimitives.ReadInt32LittleEndian(source.Bytes.AsSpan(countAt))==old.Length-initial,
            "unknown splice partition layout");

        var deletedIds=new HashSet<int>();
        var added=new List<PmmKeyframe>();
        int max=old.Max(k=>k.ObjectIndex);
        foreach (var (before,after) in edits)
        {
            var beforeById=before.ToDictionary(k=>k.ObjectIndex);
            var afterIds=after.Where(k=>k.ObjectIndex>=0).Select(k=>k.ObjectIndex).ToHashSet();
            foreach (var k in before)
                if (!afterIds.Contains(k.ObjectIndex)) deletedIds.Add(k.ObjectIndex);
            foreach (var k in after)
            {
                ValidateKeyframe(k,kind,model);
                if (k.ObjectIndex<0)
                {
                    Require(k.Offset==0,"new key has source offset");
                    k.ObjectIndex=checked(++max);
                    added.Add(k);
                    continue;
                }
                if (!beforeById.TryGetValue(k.ObjectIndex,out var prevKey))
                    throw new InvalidDataException("unknown retained key");
                if (!ReferenceEquals(k,prevKey))
                {
                    Require(k.GetType()==prevKey.GetType() && k.Offset==prevKey.Offset &&
                        k.RecordIndex==prevKey.RecordIndex && k.Frame==prevKey.Frame,
                        "retained key fields changed");
                    replaced.Add(k.ObjectIndex,k);
                }
            }
            for (int i=0;i<after.Length;i++)
            {
                links.Add(after[i].ObjectIndex,(i==0 ? after[i].PreviousIndex : after[i-1].ObjectIndex,
                    i+1==after.Length ? 0 : after[i+1].ObjectIndex));
            }
        }
        // Root previous fields are preserved verbatim, including those on untouched lanes.
        Require(!old.Take(initial).Any(k=>deletedIds.Contains(k.PreviousIndex)),
            "splice would orphan initial previous id");
        rows=old.Where(k=>!deletedIds.Contains(k.ObjectIndex))
            .Select(k=>replaced.TryGetValue(k.ObjectIndex,out var r) ? r : k)
            .Concat(added).ToArray();
        byte[] data=new byte[checked(End-Start+(rows.Length-old.Length)*extraSize)];
        using var writer=new BinaryWriter(new MemoryStream(data));
        for (int i=0;i<rows.Length;i++)
        {
            if (i==initial) writer.Write(rows.Length-initial);
            var k=rows[i];
            var pair=Neighbors(k);
            bool extra=i>=initial;
            if (k.Offset==0)
            {
                Require(extra,"new key in initial slot");
                WriteRecord(writer,k,extra:true,pair);
                continue;
            }
            long expected=extra ? countAt+4+(long)(k.RecordIndex-initial)*extraSize : Start+(long)i*initialSize;
            Require(k.Offset==expected,"unexpected record boundary");
            if (replaced.TryGetValue(k.ObjectIndex,out var updatedKey))
            {
                WriteRecord(writer,updatedKey,extra,pair);
                continue;
            }
            int pos=checked((int)writer.BaseStream.Position);
            writer.Write(source.Bytes,(int)k.Offset,extra ? extraSize : initialSize);
            int link=pos+(extra ? 8 : 4);
            if (extra) BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(link),pair.Prev);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(link+4),pair.Next);
        }
        if (rows.Length==initial) writer.Write(0);
        Require(writer.BaseStream.Position==data.Length,"splice length mismatch");
        Data=data;
        var ordinals=rows.Select((k,i)=>(k.ObjectIndex,i)).ToDictionary(p=>p.ObjectIndex,p=>p.i);
        string partitionName=kind switch
        {
            SplicePartitionKind.Bone => "bone",
            SplicePartitionKind.Morph => "morph",
            SplicePartitionKind.State => "state",
            SplicePartitionKind.Camera => "camera",
            _ => throw new InvalidDataException("unsupported splice partition kind")
        };
        Report=new { partition=partitionName,actor=actorIndex,initial,oldCount=old.Length,newCount=rows.Length,
            mapping=old.Concat(added).Select(k=>new { k.ObjectIndex,k.Frame,
                from=k.Offset==0 ? (int?)null : k.RecordIndex,
                to=ordinals.TryGetValue(k.ObjectIndex,out int n) ? (int?)n : null }) };
    }

    static long StateBoundary(PmmDocument doc,PmmModel model)
    {
        if (model.BoneStates.Count>0) return model.BoneStates[0].Offset;
        if (model.MorphStates.Count>0) return model.MorphStates[0].Offset;
        if (model.ConstraintStates.Count>0) return model.ConstraintStates[0].Offset;
        if (model.OutsideParentStates.Count>0) return model.OutsideParentStates[0].Offset;
        int pos=-1;
        for (int i=0;i<doc.Models.Count;i++)
            if (ReferenceEquals(doc.Models[i],model)) { pos=i; break; }
        Require(pos>=0,"unknown model in document");
        long nextOffset=pos+1<doc.Models.Count ? doc.Models[pos+1].Offset : doc.Camera.Offset;
        return nextOffset-7;
    }

    static PmmKeyframe[] Records(PmmDocument doc,SplicePartitionKind kind,int? actor)
    {
        if (kind==SplicePartitionKind.Camera)
            return [doc.Camera.InitialKeyframe,..doc.Camera.Keyframes];
        var model=doc.Models.Single(m=>m.Index==actor!.Value);
        return kind switch
        {
            SplicePartitionKind.Bone => [..model.InitialBoneKeyframes,..model.BoneKeyframes],
            SplicePartitionKind.Morph => [..model.InitialMorphKeyframes,..model.MorphKeyframes],
            SplicePartitionKind.State => [model.InitialModelKeyframe,..model.ModelKeyframes],
            _ => throw new InvalidDataException("unsupported splice partition kind")
        };
    }

    static void ValidateKeyframe(PmmKeyframe k,SplicePartitionKind kind,PmmModel? model)
    {
        Require(k.Frame>=0,"negative splice frame");
        switch (kind,k)
        {
            case (SplicePartitionKind.Bone,PmmBoneKeyframe b):
                Require(b.Interpolation.Count==16 && b.Interpolation.All(x=>x<=127),"invalid interpolation");
                Require(float.IsFinite(b.Translation.X) && float.IsFinite(b.Translation.Y) && float.IsFinite(b.Translation.Z) &&
                    float.IsFinite(b.Rotation.X) && float.IsFinite(b.Rotation.Y) && float.IsFinite(b.Rotation.Z) && float.IsFinite(b.Rotation.W),
                    "nonfinite bone keyframe");
                break;
            case (SplicePartitionKind.Morph,PmmMorphKeyframe m):
                Require(float.IsFinite(m.Weight),"nonfinite morph weight");
                break;
            case (SplicePartitionKind.State,PmmModelKeyframe s):
                Require(model!=null && s.ConstraintEnabled.Count==model.ConstraintBoneIndices.Count &&
                    s.OutsideParents.Count==model.OutsideParentSubjectBoneIndices.Count,"invalid model state layout");
                break;
            case (SplicePartitionKind.Camera,PmmCameraKeyframe c):
                Require(c.Interpolation.Count==24 && c.Interpolation.All(x=>x<=127),"invalid camera interpolation");
                Require(float.IsFinite(c.Distance) &&
                    float.IsFinite(c.LookAt.X) && float.IsFinite(c.LookAt.Y) && float.IsFinite(c.LookAt.Z) &&
                    float.IsFinite(c.Angle.X) && float.IsFinite(c.Angle.Y) && float.IsFinite(c.Angle.Z) &&
                    c.Fov is >=1 and <=179,"invalid camera keyframe");
                break;
            default:
                throw new InvalidDataException("unexpected keyframe type in partition");
        }
    }

    (int Prev,int Next) Neighbors(PmmKeyframe k) =>
        links.GetValueOrDefault(k.ObjectIndex,(Prev:k.PreviousIndex,Next:k.NextIndex));

    public void Verify(PmmDocument doc,byte[] source,byte[] output)
    {
        var actual=Records(doc,kind,actorIndex);
        Require(actual.Length==rows.Length,"record count mismatch");
        for (int i=0;i<actual.Length;i++)
        {
            var k=rows[i];
            var check=actual[i];
            var pair=Neighbors(k);
            Require(check.ObjectIndex==k.ObjectIndex && check.Frame==k.Frame && check.RecordIndex==i &&
                pair==(check.PreviousIndex,check.NextIndex),"record identity or link mismatch");
            bool extra=i>=initial;
            int recordSize=extra ? extraSize : initialSize;
            if (k.Offset==0 || replaced.ContainsKey(k.ObjectIndex))
            {
                var expectedBytes=SerializeRecord(k,extra,pair,recordSize);
                Require(output.AsSpan((int)check.Offset,recordSize).SequenceEqual(expectedBytes),
                    "written key payload mismatch");
            }
            else
            {
                int header=extra ? 16 : 12;
                int payload=recordSize-header;
                Require(source.AsSpan((int)k.Offset+header,payload).SequenceEqual(output.AsSpan((int)check.Offset+header,payload)),
                    "retained key payload changed");
            }
        }
    }

    static byte[] SerializeRecord(PmmKeyframe k,bool extra,(int Prev,int Next) links,int expectedSize)
    {
        var buf=new byte[expectedSize];
        using var writer=new BinaryWriter(new MemoryStream(buf));
        WriteRecord(writer,k,extra,links);
        Require(writer.BaseStream.Position==expectedSize,"serialized record length mismatch");
        return buf;
    }

    static void WriteRecord(BinaryWriter w,PmmKeyframe k,bool extra,(int Prev,int Next) links)
    {
        if (extra) w.Write(k.ObjectIndex);
        w.Write(k.Frame);
        w.Write(links.Prev);
        w.Write(links.Next);
        switch (k)
        {
            case PmmBoneKeyframe b:
                w.Write(b.Interpolation.ToArray());
                w.Write(b.Translation.X); w.Write(b.Translation.Y); w.Write(b.Translation.Z);
                w.Write(b.Rotation.X); w.Write(b.Rotation.Y); w.Write(b.Rotation.Z); w.Write(b.Rotation.W);
                w.Write(b.Selected);
                w.Write(b.PhysicsDisabled);
                break;
            case PmmMorphKeyframe m:
                w.Write(m.Weight);
                w.Write(m.Selected);
                break;
            case PmmModelKeyframe s:
                w.Write(s.Visible);
                foreach (bool enabled in s.ConstraintEnabled) w.Write(enabled);
                foreach (var parent in s.OutsideParents) { w.Write(parent.ModelIndex); w.Write(parent.BoneIndex); }
                w.Write(s.Selected);
                break;
            case PmmCameraKeyframe c:
                w.Write(c.Distance);
                w.Write(c.LookAt.X); w.Write(c.LookAt.Y); w.Write(c.LookAt.Z);
                w.Write(c.Angle.X); w.Write(c.Angle.Y); w.Write(c.Angle.Z);
                w.Write(c.ParentModelIndex);
                w.Write(c.ParentBoneIndex);
                w.Write(c.Interpolation.ToArray());
                w.Write(c.Perspective ? (byte)0 : (byte)1);
                w.Write(c.Fov);
                w.Write(c.Selected);
                break;
            default:
                throw new InvalidDataException("unsupported splice keyframe type");
        }
    }
}
