using System.Numerics;
using Yukiori.Formats;
using static Template;

// A watch key and the adjacent approach or departure, with its far end fixed.
sealed class GazeRamp(Vector3 axis, JointLimit limit, Dictionary<int,PmmBoneKeyframe> keys)
{
    public double Angle(int i) => Hinge.Angle(keys[i].Rotation,axis,limit);

    public void Plan(List<Edit> edits, int watch, int other, double target)
    {
        void Check(double a) => Require(a>=limit.Min && a<=limit.Max,"gaze outside limits");
        void Set(int i,double a)
        {
            Check(a);
            if (Hinge.Rotation(axis,a)!=keys[i].Rotation) edits.Add(new(limit.Track,i,"hingeZ",[a]));
        }

        Check(target);
        double original = Angle(watch), anchor = Angle(other);
        int start = Math.Min(watch,other), end = Math.Max(watch,other);
        double Curve(int i,double peak)
        {
            var (first,last) = watch==start ? (peak,anchor) : (anchor,peak);
            double t = (double)(i-start)/(end-start);
            return first+(last-first)*t*t*(3-2*t);
        }

        bool same = target==original || Hinge.Rotation(axis,target)==keys[watch].Rotation;
        // The next import only knows the PMM quaternion, not the solver's double.
        double peak = same ? original : Hinge.Angle(Hinge.Rotation(axis,target),axis,limit);
        Check(peak);
        bool matches = true;
        for (int i=start+1;i<end;i++)
        {
            _ = Angle(i);
            double a = Curve(i,peak);
            Check(a);
            matches &= Hinge.Rotation(axis,a)==keys[i].Rotation;
        }
        if (same && (matches || LegacyMatches(watch,start,end,Curve))) return;
        if (!same) Set(watch,target);
        for (int i=start+1;i<end;i++) Set(i,Curve(i,peak));
    }

    // Legacy curves used the unrounded peak. Each quaternion defines an interval
    // of possible peaks. Bisect their intersection in ordered double space.
    // A witness must regenerate every component at every key exactly.
    bool LegacyMatches(int watch,int start,int end,Func<int,double,double> curve)
    {
        int Compare(int i,double a)
        {
            if (a<limit.Min) return -1;
            if (a>limit.Max) return 1;
            var q = Hinge.Rotation(axis,a);
            var prior = keys[i].Rotation;
            // Signed vector components increase with angle on this hinge.
            for (int k=0;k<3;k++)
                if (q[k]!=prior[k]) return q[k].CompareTo(prior[k])*Math.Sign(axis[k]);
            // With equal sine, cosine increases on the negative half only.
            return q.W.CompareTo(prior.W)*(a<0 ? 1 : -1);
        }
        int sign = Angle(watch)<0 ? -1 : 1;
        long low = 0, high = BitConverter.DoubleToInt64Bits(sign<0 ? -limit.Min : limit.Max);
        while (low<=high)
        {
            long mid = low+(high-low)/2;
            double peak = sign*BitConverter.Int64BitsToDouble(mid);
            int order = Compare(watch,peak);
            for (int i=start+1;i<end && order==0;i++) order = Compare(i,curve(i,peak));
            if (order==0) return true;
            if (sign*order<0) low=mid+1;
            else high=mid-1;
        }
        return false;
    }
}
