using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using static Template;
using static Workspace;

static class Splice
{
    readonly record struct SplicePatch(int Start, int End, byte[] Data);

    sealed record SpliceReport(
        int Actor,
        int Last,
        int OldModelEnd,
        int NewModelEnd,
        object[] Partitions,
        object[] Impacts,
        long Samples,
        string Units,
        string[] Unknown,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, object>? ActorEnds = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? CutsAdded = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int[]? ScopeCuts = null);

    public static void Run(string[] args, ExternalPmx? selection)
    {
        var (book,source,scope,revision)=Open(args[1], selection);
        var request=Load<SpliceRequest>(args[2]);
        var (scene,_,report)=ApplyWithScope(source,scope,revision,request);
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
        return Clock.ValidateLinks(t);
    }

    // Compare logical ranges at their new offsets. Only patched markers and edited tables may differ.
    static void VerifyCopy(byte[] original,byte[] result,SplicePatch[] patches)
    {
        int read=0,written=0;
        void CopyTo(int end)
        {
            int length=end-read;
            Require(length>=0 && original.AsSpan(read,length).SequenceEqual(result.AsSpan(written,length)),
                "untouched PMM bytes changed");
            read=end;
            written+=length;
        }
        foreach (var patch in patches)
        {
            CopyTo(patch.Start);
            read=patch.End;
            written+=patch.Data.Length;
        }
        CopyTo(original.Length);
        Require(written==result.Length,"trailing bytes changed");
    }

    static byte[] PatchBytes(byte[] original,SplicePatch[] patches)
    {
        for (int i=0;i<patches.Length;i++)
        {
            Require(patches[i].Start>=0 && patches[i].Start<=patches[i].End && patches[i].End<=original.Length,
                "invalid splice patch range");
            if (i>0) Require(patches[i-1].End<=patches[i].Start,"overlapping splice patches");
        }
        using var buffer=new MemoryStream();
        int cursor=0;
        foreach (var patch in patches)
        {
            buffer.Write(original,cursor,patch.Start-cursor);
            buffer.Write(patch.Data);
            cursor=patch.End;
        }
        buffer.Write(original,cursor,original.Length-cursor);
        return buffer.ToArray();
    }

    static SplicePatch MarkerPatch(int offset,int value)
    {
        var buf=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf,value);
        return new(offset,offset+4,buf);
    }

    public static (Template Scene,object Report) Apply(Template source,Scope scope,string revision,SpliceRequest request)
    {
        var (scene,_,report)=ApplyWithScope(source,scope,revision,request);
        return (scene,report);
    }

    public static (Template Scene,Scope Scope,object Report) ApplyWithScope(Template source,Scope scope,string revision,SpliceRequest request, bool replayStandalone = false)
    {
        if (request==null) throw new InvalidDataException("stale splice or actor binding");
        Require(revision==request.Revision,"stale splice or actor binding");
        var verifiedActors=new HashSet<int>();
        if (request.Actor is int reqActor)
        {
            Require(scope.AllowsActor(reqActor) && request.ModelSha256==ModelProfile.ModelHash(source,reqActor),
                "stale splice or actor binding");
            verifiedActors.Add(reqActor);
        }
        else
        {
            Require(request.ModelSha256==null,"stale splice or actor binding");
        }
        if (request.ModelSha256ByActor!=null)
        {
            foreach (var (k,h) in request.ModelSha256ByActor)
            {
                Require(int.TryParse(k,NumberStyles.None,CultureInfo.InvariantCulture,out int a) &&
                    k==a.ToString(CultureInfo.InvariantCulture) &&
                    scope.AllowsActor(a) && h==ModelProfile.ModelHash(source,a),
                    "stale splice or actor binding");
                verifiedActors.Add(a);
            }
        }
        if (request.Operations is not { Length: > 0 } ops ||
            ops.Any(o=>o==null || string.IsNullOrEmpty(o.Track) || string.IsNullOrEmpty(o.Action)) ||
            ops.Select(o=>o.Track).Distinct().Count()!=ops.Length)
            throw new InvalidDataException("one splice operation per track");
        Require(request.SampleBudget>0,"sample budget");
        foreach (var op in ops)
        {
            Require(scope.Tracks.Contains(op.Track),"outside splice selection");
            if (op.Track!="camera")
            {
                Require(Clock.TryParseActorTrack(op.Track,out int opActor) && scope.AllowsActor(opActor),
                    "outside splice selection");
                Require(verifiedActors.Contains(opActor),"stale splice or actor binding");
            }
        }

        int last=Validate(source);
        long budget=request.SampleBudget;
        var changes=new List<SpliceChange>(ops.Length);
        foreach (var op in ops)
            changes.Add(SpliceChange.PlanChange(source,scope,op,last,ref budget, replayStandalone));

        int[] declaredCuts=changes
            .SelectMany(c=>c.DeclaredCuts ?? [])
            .Distinct()
            .Order()
            .ToArray();
        int[]? cutsAdded=null;
        int[]? scopeCuts=null;
        Scope updatedScope=scope;
        if (declaredCuts.Length>0)
        {
            int[] existingCuts=scope.Cuts ?? [];
            int[] added=declaredCuts.Where(c=>Array.IndexOf(existingCuts,c)<0).Order().ToArray();
            int[] merged=existingCuts.Union(declaredCuts).Order().ToArray();
            for (int i=1;i<merged.Length;i++)
                Require(merged[i]-merged[i-1]>=2,"adjacent camera cuts");
            updatedScope=added.Length>0 ? scope with { Cuts=merged } : scope;
            cutsAdded=added;
            scopeCuts=updatedScope.Cuts ?? merged;
        }

        var parts=changes
            .GroupBy(c=>(c.ActorIndex,c.Kind))
            .Select(g=>
            {
                var model=g.Key.ActorIndex is int a ? source.Doc.Models.Single(m=>m.Index==a) : null;
                return new SplicePartition(source,g.Key.Kind,model,g.ToArray());
            })
            .OrderBy(p=>p.Start)
            .ToArray();

        // A stored padding interval belongs to the creator. Only a derived end follows a removed terminal key,
        // while appending or upserting past model.LastFrame grows it cleanly.
        var allTracks=Clock.Tracks(source);
        var allMarkers=Clock.Markers(source.Doc).ToDictionary(m=>m.Track);
        var actorEnds=new Dictionary<int,(int OldEnd,int NewEnd,int MarkerOffset)>();
        foreach (var group in changes.Where(c=>c.ActorIndex.HasValue).GroupBy(c=>c.ActorIndex!.Value))
        {
            int a=group.Key;
            var model=source.Doc.Models.Single(m=>m.Index==a);
            var ends=allTracks.Where(p=>p.Key.StartsWith($"m{a}/",StringComparison.Ordinal))
                .ToDictionary(p=>p.Key,p=>p.Value[^1].Frame);
            int oldEnd=ends.Values.Max();
            Require(model.LastFrame>=oldEnd,"model last frame before keys");
            foreach (var change in group) ends[change.Op.Track]=change.After[^1].Frame;
            int afterMax=ends.Values.Max();
            int newEnd=afterMax>model.LastFrame ? afterMax
                : model.LastFrame==oldEnd ? afterMax
                : model.LastFrame;
            if (newEnd<model.LastFrame)
                Require(model.OutsideParentStates.All(p=>p.EndFrame<=newEnd),"model end crosses outside-parent interval");
            var marker=allMarkers[$"m{a}/last"];
            actorEnds[a]=(model.LastFrame,newEnd,checked((int)marker.Offset));
        }

        var patchList=new List<SplicePatch>(actorEnds.Count+parts.Length);
        foreach (var (_,(_,newEnd,markerOffset)) in actorEnds)
            patchList.Add(MarkerPatch(markerOffset,newEnd));
        foreach (var part in parts)
            patchList.Add(new(part.Start,part.End,part.Data));
        var patches=patchList.OrderBy(p=>p.Start).ToArray();

        var bytes=PatchBytes(source.Bytes,patches);
        var scene=source.Rebuild(bytes);
        int newLast=Validate(scene);
        foreach (var (a,(_,newEnd,_)) in actorEnds)
        {
            var updated=scene.Doc.Models.Single(m=>m.Index==a);
            Require(updated.LastFrame==newEnd,"project end would change");
        }
        bool allowGrow=ops.Any(o=>o.Action is "append" or "upsert" or "cut" or "envelope");
        Require(allowGrow ? newLast>=last : newLast==last,"project end would change");
        VerifyCopy(source.Bytes,scene.Bytes,patches);
        foreach (var part in parts) part.Verify(scene.Doc,source.Bytes,scene.Bytes);
        Require(source.Doc.UnknownTail.SequenceEqual(scene.Doc.UnknownTail),"unknown tail changed");
        if (declaredCuts.Length>0)
            Plan.Validate(scene,updatedScope);
        var impacts=changes.Select(c=>c.Check(scene,newLast)).ToArray();

        int primaryActor=actorEnds.Count==1 ? actorEnds.Keys.Single() : (request.Actor ?? scope.Actor);
        var primaryModel=source.Doc.Models.Single(m=>m.Index==primaryActor);
        int primaryOldEnd=actorEnds.TryGetValue(primaryActor,out var pe) ? pe.OldEnd : primaryModel.LastFrame;
        int primaryNewEnd=actorEnds.TryGetValue(primaryActor,out pe) ? pe.NewEnd : primaryModel.LastFrame;
        Dictionary<string,object>? multiActorEnds=actorEnds.Count>1
            ? actorEnds.OrderBy(p=>p.Key).ToDictionary(
                p=>p.Key.ToString(CultureInfo.InvariantCulture),
                p=>(object)new { oldModelEnd=p.Value.OldEnd,newModelEnd=p.Value.NewEnd })
            : null;
        return (scene,updatedScope,new SpliceReport(
            primaryActor,
            newLast,
            primaryOldEnd,
            primaryNewEnd,
            parts.Select(p=>p.Report).ToArray(),
            impacts,
            request.SampleBudget-budget,
            "integer and half frames, local degrees, PMX units, morph weight",
            ["between samples","world IK, parenting, physics and contact","final image"],
            multiActorEnds,
            cutsAdded,
            scopeCuts));
    }

    public static (Template Scene,object Report,int AddedKeys) Bake(Template source,Scope scope,string revision,BakeKeys request)
    {
        if (request==null) throw new InvalidDataException("stale bake or actor binding");
        Require(revision==request.Revision && scope.AllowsActor(request.Actor) &&
            request.ModelSha256==ModelProfile.ModelHash(source,request.Actor),"stale bake or actor binding");
        int actor=request.Actor;
        if (request.Tracks==null || request.Tracks.Length==0 ||
            request.Tracks.Any(t=>t==null || string.IsNullOrEmpty(t.Track)) ||
            request.Tracks.Select(t=>t.Track).Distinct().Count()!=request.Tracks.Length)
            throw new InvalidDataException("invalid bake tracks");
        int last=Validate(source);
        var model=source.Doc.Models.Single(m=>m.Index==actor);

        var plans=new List<SpliceBake>(request.Tracks.Length);
        foreach (var spec in request.Tracks)
            plans.Add(SpliceBake.PlanTrack(source,model,scope,spec,last));

        int totalAdded=plans.Sum(p=>p.InsertedFrames.Length);
        Require(totalAdded>0,"no missing keys to bake");

        var parts=new[]{ new SplicePartition(source,model,bone:true,plans.Select(p=>(p.Before,p.After)).ToArray()) };
        var ends=Clock.Tracks(source).Where(p=>p.Key.StartsWith($"m{actor}/",StringComparison.Ordinal))
            .ToDictionary(p=>p.Key,p=>p.Value[^1].Frame);
        int oldEnd=ends.Values.Max();
        Require(model.LastFrame>=oldEnd,"model last frame before keys");
        foreach (var plan in plans) ends[plan.Track]=plan.After[^1].Frame;
        int newEnd=Math.Max(model.LastFrame,ends.Values.Max());

        var marker=Clock.Markers(source.Doc).Single(m=>m.Track==$"m{actor}/last");
        var patches=new[]
        {
            MarkerPatch(checked((int)marker.Offset),newEnd),
            new SplicePatch(parts[0].Start,parts[0].End,parts[0].Data)
        }.OrderBy(p=>p.Start).ToArray();

        var bytes=PatchBytes(source.Bytes,patches);
        var scene=source.Rebuild(bytes);
        var updated=scene.Doc.Models.Single(m=>m.Index==actor);
        Require(updated.LastFrame==newEnd && Validate(scene)==last,"project end would change");
        VerifyCopy(source.Bytes,scene.Bytes,patches);
        foreach (var part in parts) part.Verify(scene.Doc,source.Bytes,scene.Bytes);
        Require(source.Doc.UnknownTail.SequenceEqual(scene.Doc.UnknownTail),"unknown tail changed");
        var tracks=plans.Select(p=>p.Check(scene,last)).ToArray();
        return (scene,new { actor,addedKeys=totalAdded,oldModelEnd=model.LastFrame,newModelEnd=newEnd,tracks },totalAdded);
    }
}
