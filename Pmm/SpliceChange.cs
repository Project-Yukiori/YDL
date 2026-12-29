using Yukiori.Formats;
using static Template;

record SpliceOp(string Track,string Action,int Frame,double? Value=null,int? End=null,int? Step=null,CurveLimit? Limit=null);
record SpliceRequest(string Revision,int Actor,string ModelSha256,long SampleBudget,SpliceOp[] Operations);
record SpliceStep(SpliceRequest Splice,string Output);

sealed record SpliceChange(SpliceOp Op,PmmKeyframe[] Before,PmmKeyframe[] After,int Left,int Right,bool Tail,
    SpliceCurve Original)
{
    public static SpliceChange PlanChange(Template t,PmmModel model,Scope scope,SpliceOp op,int last,ref long budget)
    {
        string track=op.Track;
        Require(scope.Tracks.Contains(track) && track.StartsWith($"m{scope.Actor}/",StringComparison.Ordinal),
            "outside splice selection");
        var keys=t.Tracks[track];
        bool bone=keys[0] is PmmBoneKeyframe;
        int slot=keys[0].ObjectIndex;
        Require(keys[0].Frame==0 && track==$"m{scope.Actor}/{(bone ? "b" : "f")}{slot}","unsupported initial key");
        if (bone) Require(!model.ConstraintBoneIndices.Contains(slot) && !model.OutsideParentSubjectBoneIndices.Contains(slot),
            "cannot splice constraint or outside-parent subject");
        bool grid=op.Action=="resample";
        Require(grid || op.End==null && op.Step==null && op.Limit==null,"unexpected sample options");
        Require(op.Action=="insert" || op.Value==null,"unexpected value");
        int frame=op.Frame;
        int i=Array.FindIndex(keys,k=>k.Frame>=frame);
        int left,right;
        bool tail=false;
        switch (op.Action)
        {
            case "insert":
                Require(i>0 && keys[i].Frame>frame,"need empty interior frame");
                left=keys[i-1].Frame; right=keys[i].Frame;
                break;
            case "delete":
                Require(i>0 && keys[i].Frame==frame,"missing or initial key");
                Require(keys.Length>2,"cannot delete only additional key");
                tail=i==keys.Length-1;
                left=keys[i-1].Frame; right=tail ? last : keys[i+1].Frame;
                break;
            case "resample":
                Require(i>=0 && keys[i].Frame==frame && op.End>frame && keys.Any(k=>k.Frame==op.End) &&
                    op.Step>0 && op.Limit is { Degrees:>=0,Position:>=0,Weight:>=0 } limit &&
                    double.IsFinite(limit.Degrees+limit.Position+limit.Weight),"need two keyed anchors, step and error limits");
                left=frame; right=op.End!.Value;
                break;
            default: throw new InvalidDataException("unknown splice action");
        }
        Require(left>=scope.Start && (tail ? right<scope.End : right<=scope.End),"influence outside splice selection");
        foreach (var g in scope.Locks)
            Require(g.Track!=track || g.End<=left || g.Start>right,"manual lock in splice neighborhood");
        long count=2L*(right-left)+1;
        Require(count<=budget,"sample budget");
        budget-=count;
        var basis=keys.Last(k=>k.Frame<=left);
        if (bone)
            Require(keys.Cast<PmmBoneKeyframe>().Where(k=>k.Frame>=left && k.Frame<=right)
                .All(k=>k.PhysicsDisabled==((PmmBoneKeyframe)basis).PhysicsDisabled),"physics transition in splice");
        var curve=new SpliceCurve(track,keys);
        PmmKeyframe Create(int f)
        {
            var sampled=curve.Read(f);
            if (!bone)
            {
                float weight=sampled.Weight;
                if (op.Value is double specified)
                {
                    weight=(float)specified;
                    Require(specified is >=0 and <=1 && Plan.CanonicalScalar(weight)==specified,"invalid or lossy weight");
                }
                return new PmmMorphKeyframe { Frame=f,ObjectIndex=-1,Weight=weight };
            }
            var rotation=sampled.Rotation;
            if (op.Value is double degrees)
            {
                var axis=Hinge.Axis(t,track,"Z");
                foreach (var k in keys.Cast<PmmBoneKeyframe>().Where(k=>k.Frame==left || k.Frame==right))
                    Require(Math.Abs(Hinge.Angle(k.Rotation,axis)-degrees)<180,"ambiguous rotation interval");
                rotation=Hinge.Rotation(axis,degrees);
            }
            return new PmmBoneKeyframe { Frame=f,ObjectIndex=-1,Translation=sampled.Position,Rotation=rotation,
                PhysicsDisabled=((PmmBoneKeyframe)basis).PhysicsDisabled,Interpolation=Plan.LinearControls(4) };
        }
        var after=new List<PmmKeyframe>();
        if (grid)
        {
            var existing=keys.ToDictionary(k=>k.Frame);
            after.AddRange(keys.Where(k=>k.Frame<=left || k.Frame>=right));
            for (long f=(long)left+op.Step!.Value;f<right;f+=op.Step.Value)
                after.Add(existing.TryGetValue((int)f,out var k) ? k : Create((int)f));
        }
        else if (op.Action=="delete") after.AddRange(keys.Where(k=>k.Frame!=frame));
        else { after.AddRange(keys); after.Add(Create(frame)); }
        var ordered=after.OrderBy(k=>k.Frame).ToArray();
        Require(!keys.SequenceEqual(ordered),"unchanged key set");
        return new(op,keys,ordered,left,right,tail,curve);
    }

    public object Check(Template output,int last)
    {
        var actual=output.Tracks[Op.Track];
        Require(actual.Select(k=>(k.Frame,k.ObjectIndex)).SequenceEqual(After.Select(k=>(k.Frame,k.ObjectIndex))),
            "splice track readback mismatch");
        var curve=new SpliceCurve(Op.Track,actual);
        var measure=Original.Check(curve,Left,Right,last,Tail,Op.Limit);
        return new { Op.Track,Op.Action,Left,Right,Tail,oldLast=Before[^1].Frame,newLast=actual[^1].Frame,
            before=Original.Read(Op.Frame).Describe(),after=curve.Read(Op.Frame).Describe(),measure };
    }
}
