using System.Numerics;
using Yukiori.Formats;
using End = FkPoseSearch.End;
using Pivot = FkSearch.Pivot;

static class FkPoseChecks
{
    static Pivot Joint(Vector3 at, Vector3 axis, double original = 0, double min = -120, double max = 120) =>
        new(at,axis,original,new("test",0,"X",min,max));

    static Pivot TrackJoint(string track, int pmxIndex, string axisName, Vector3 at, Vector3 axis,
        double original = 0, double min = -120, double max = 120) =>
        new(at,axis,original,new(track,pmxIndex,axisName,min,max));

    static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    public static void Run()
    {
        RunOriginal();
        RunMultiAxis();
        RunLocalAxis();
    }

    static void RunOriginal()
    {
        var o = Vector3.Zero;
        var x = Vector3.UnitX;
        var y = Vector3.UnitY;
        var z = Vector3.UnitZ;
        static FkPoseSearch.Search Search(End input, End target, params Pivot[] joints) =>
            FkPoseSearch.Find(input,target,joints,.00005,.001,48);
        static bool Meets(FkPoseSearch.Candidate c) => c.Distance <= .00005 && c.Degrees <= .001;

        var same = Search(new(o,x),new(o,x),Joint(o,y,19));
        Check(same.Choices[0] is { Changed: 0, Travel: 0 } && Meets(same.Choices[0]),"unchanged first");
        var flip = Search(new(o,x),new(o,-x),Joint(o,y,90));
        Check(Meets(flip.Choices[0]) && flip.Choices[0].Angles[0]==-90,"opposite calibrated axes at one pivot");
        var side = Search(new(o,z),new(o,x),Joint(o,y),Joint(o,y));
        Check(side.Choices[0].Changed==1 && side.Choices.Count(c => Meets(c) && c.Changed==1)==2,
            "two single-joint alternatives before coordinated motion");
        var limited = Search(new(o,z),new(o,x),Joint(o,y,0,-55,55),Joint(o,y,0,-55,55));
        Check(Meets(limited.Choices[0]) && limited.Choices[0].Changed==2 && limited.Choices.All(c => c.Margin>=0),
            "bounded simultaneous axes");
        // +90 around distal Z sends the point to (0,-2,0) and X to Y.
        // +90 around proximal X restores the origin and sends Y to Z.
        var pair = Search(new(o,x),new(o,z),Joint(new(1,-1,0),z),Joint(new(0,-1,1),x));
        Check(pair.Choices[0].Changed==2 && Meets(pair.Choices[0]) &&
            pair.Choices[0].Angles.All(a => Math.Abs(a-90)<.001),"non-coaxial compensation at one position");
        foreach (int deg in new[] { -72,-13,21,58 })
        {
            double a = deg*Math.PI/180;
            var d = new Vector3((float)Math.Cos(a),(float)Math.Sin(a),0);
            var moving = Search(new(x,x),new(d,d),Joint(o,z));
            Check(Meets(moving.Choices[0]) && Math.Abs(moving.Choices[0].Angles[0]-deg)<.001,
                "moving anchor and direction " + deg);
        }
        var conflict = Search(new(x,x),new(x,y),Joint(o,z));
        Check(!conflict.Choices.Any(Meets),"no proposal satisfies incompatible goals");
        var wrap = Search(new(o,x),new(o,-x),Joint(o,z,0,-35,165));
        Check(wrap.Choices.Any(c => c.Angles[0]==165) && !wrap.Choices.Any(Meets),"nearest limit across wrap");
        static FkPoseSearch.Candidate Key(double angle) =>
            new([angle],0,0,angle==0 ? 0 : 1,Math.Abs(angle),120-Math.Abs(angle));
        var smooth = FkPosePath.Select([[Key(0),Key(10)],[Key(20)]],[0],[30],20,10);
        Check(smooth != null && smooth[0].Angles[0]==10,"choose continuous alternative over locally cheaper key");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],10,10,[-25],[30])==null,
            "entry acceleration includes previous fixed step");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],10,10,[-10],[9])==null,
            "exit acceleration includes following fixed step");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],10,10,[-20],[40])!=null,
            "exact acceleration boundary, outside steps unchanged");
        Check(FkPosePath.Select([[Key(10)]],[0],[20],9,20)==null,"step budget blocks entire path");
        try { Search(new(o,o),new(o,x),Joint(o,y)); }
        catch (InvalidDataException e) when (e.Message.Contains("unknown pose direction"))
        {
            Check(true,"unknown direction rejected");
            return;
        }
        throw new Exception("missing direction accepted");
    }

    static void RunMultiAxis()
    {
        var o = Vector3.Zero;
        var x = Vector3.UnitX;
        var y = Vector3.UnitY;
        var z = Vector3.UnitZ;

        static Vector3 Basis(char c) => c switch
        {
            'X' => Vector3.UnitX,
            'Y' => Vector3.UnitY,
            'Z' => Vector3.UnitZ,
            _ => throw new ArgumentOutOfRangeException(nameof(c))
        };

        static bool AnglesClose(double[] a, double[] b, double tol = 1e-4) =>
            a.Length == b.Length && a.Zip(b, (u, v) => Math.Abs(u - v) <= tol).All(ok => ok);

        static End ApplyWorldTurns(End start, Pivot[] chain, double[] targetAngles)
        {
            var cur = start;
            for (int i = 0; i < chain.Length; i++)
            {
                double delta = targetAngles[i] - chain[i].Original;
                if (delta == 0) continue;
                var q = Quaternion.CreateFromAxisAngle(chain[i].Axis, (float)(delta * Math.PI / 180.0));
                cur = new(
                    Vector3.Transform(cur.Point - chain[i].Position, q) + chain[i].Position,
                    Vector3.Normalize(Vector3.Transform(cur.Direction, q)));
            }
            return cur;
        }

        // 1. MultiAxis.Compose + MultiAxis.Angles round-trip for 2-axis pairs (forward & reversed)
        //    and negative-W hemisphere preservation.
        foreach (string order in new[] { "XY", "YZ", "ZX", "YX", "ZY", "XZ" })
        {
            var axes = order.Select(Basis).ToArray();
            foreach (var deg in new[] { new[] { 23.5, -41.25 }, new[] { -67.0, 52.5 } })
            {
                var qPos = MultiAxis.Compose(axes, deg, Quaternion.Identity);
                var backPos = MultiAxis.Angles(qPos, axes);
                Check(qPos.W > 0f && AnglesClose(backPos, deg), $"2-axis round-trip {order} ({deg[0]},{deg[1]})");

                var negRef = -qPos;
                var qNeg = MultiAxis.Compose(axes, deg, negRef);
                var backNeg = MultiAxis.Angles(qNeg, axes);
                Check(qNeg.W < 0f && Quaternion.Dot(qNeg, negRef) > 0.9999f && AnglesClose(backNeg, deg),
                    $"2-axis negative-W hemisphere {order} ({deg[0]},{deg[1]})");
            }
        }

        // 2. MultiAxis.Compose + MultiAxis.Angles round-trip for 3-axis triples + negative-W + alt Euler branch.
        foreach (string order in new[] { "XYZ", "YXZ", "ZYX", "ZXY", "XZY" })
        {
            var axes = order.Select(Basis).ToArray();
            foreach (var deg in new[] { new[] { 18.5, -34.25, 49.0 }, new[] { -55.0, 27.5, -62.25 } })
            {
                var qPos = MultiAxis.Compose(axes, deg, Quaternion.Identity);
                var backPos = MultiAxis.Angles(qPos, axes);
                Check(qPos.W > 0f && AnglesClose(backPos, deg), $"3-axis round-trip {order} ({deg[0]},{deg[1]},{deg[2]})");

                var negRef = -qPos;
                var qNeg = MultiAxis.Compose(axes, deg, negRef);
                var backNeg = MultiAxis.Angles(qNeg, axes);
                Check(qNeg.W < 0f && Quaternion.Dot(qNeg, negRef) > 0.9999f && AnglesClose(backNeg, deg),
                    $"3-axis negative-W hemisphere {order} ({deg[0]},{deg[1]},{deg[2]})");
            }
        }

        // Alternative Euler branch (|theta1| > 90 deg) when limits select the alternate branch.
        foreach (var (order, altDeg, altLim) in new (string, double[], (double Min, double Max)[])[]
        {
            ("XYZ", [150.0, 120.0, -140.0], [(100, 175), (95, 160), (-175, -100)]),
            ("YXZ", [-145.0, -115.0, 135.0], [(-175, -100), (-160, -95), (100, 175)]),
            ("ZYX", [140.0, 110.0, -130.0], [(100, 175), (95, 160), (-175, -100)])
        })
        {
            var axes = order.Select(Basis).ToArray();
            var limits = Enumerable.Range(0, 3)
                .Select(i => new JointLimit("m7/b3", 3, order[i].ToString(), altLim[i].Min, altLim[i].Max))
                .ToArray();
            var q = MultiAxis.Compose(axes, altDeg, Quaternion.Identity);
            var primary = MultiAxis.Angles(q, axes);
            Check(Math.Abs(primary[1]) < 90.0, $"3-axis primary branch |theta1|<90 {order}");
            var alt = MultiAxis.Angles(q, axes, limits);
            Check(Math.Abs(alt[1]) > 90.0 && AnglesClose(alt, altDeg),
                $"3-axis alternative Euler branch |theta1|>90 {order}");
            var recomposed = MultiAxis.Compose(axes, alt, q);
            Check(Math.Abs(Quaternion.Dot(recomposed, q)) > 1.0f - 1e-6f,
                $"3-axis alternative branch recomposes quaternion {order}");
        }

        // 3. Exact kinematics equivalence (< 1e-5) under a non-trivial rotated parent with non-zero initial
        //    2-axis and 3-axis local rotations, verified via both direct Turn and FkPoseSearch.Find.
        var qParent = MultiAxis.Compose([x, y, z], [37.0, -28.0, 51.0], Quaternion.Identity);
        var pivotPos = new Vector3(1.25f, -2.5f, 0.75f);
        var localPt = new Vector3(0.4f, -1.1f, 0.65f);
        var localDir = Vector3.Normalize(new Vector3(0.3f, 0.7f, -0.5f));

        foreach (var (label, order, origAngles, nextAngles) in new (string, string, double[], double[])[]
        {
            ("2-axis XY", "XY", [25.0, -35.0], [-40.0, 48.0]),
            ("2-axis YX", "YX", [-18.0, 42.0], [33.0, -29.0]),
            ("3-axis XYZ", "XYZ", [22.0, -31.0, 44.0], [-37.0, 29.0, -52.0]),
            ("3-axis YXZ", "YXZ", [-26.0, 19.0, -38.0], [31.0, -24.0, 46.0])
        })
        {
            var axes = order.Select(Basis).ToArray();
            var qOrig = MultiAxis.Compose(axes, origAngles, Quaternion.Identity);
            var qWorldOrig = Quaternion.Normalize(qParent * qOrig);
            var worldMat = Matrix4x4.CreateFromQuaternion(qWorldOrig);
            worldMat.Translation = pivotPos;

            var worldAxes = MultiAxis.WorldAxes(worldMat, qOrig, axes, origAngles);
            var pivots = Enumerable.Range(0, axes.Length)
                .Select(k => TrackJoint("m7/b3", 3, order[k].ToString(), pivotPos, worldAxes[k], origAngles[k], -120, 120))
                .ToArray();

            var endOrig = new End(
                pivotPos + Vector3.Transform(localPt, qWorldOrig),
                Vector3.Normalize(Vector3.Transform(localDir, qWorldOrig)));

            var qNext = MultiAxis.Compose(axes, nextAngles, qOrig);
            var qWorldNext = Quaternion.Normalize(qParent * qNext);
            var endExpected = new End(
                pivotPos + Vector3.Transform(localPt, qWorldNext),
                Vector3.Normalize(Vector3.Transform(localDir, qWorldNext)));

            // Direct sequential world-axis Turn vs qParent * MultiAxis.Compose
            var endTurn = ApplyWorldTurns(endOrig, pivots, nextAngles);
            double turnPtErr = Vector3.Distance(endTurn.Point, endExpected.Point);
            double turnDirErr = Vector3.Distance(endTurn.Direction, endExpected.Direction);
            Check(turnPtErr < 1e-5 && turnDirErr < 1e-5,
                $"exact kinematics Turn equivalence <1e-5 ({label}): pt={turnPtErr:E2} dir={turnDirErr:E2}");

            // FkPoseSearch.Find solution recomposed via qParent * MultiAxis.Compose
            var found = FkPoseSearch.Find(endOrig, endExpected, pivots, 1e-4, 1e-3, 64);
            var best = found.Choices[0];
            var qSolved = MultiAxis.Compose(axes, best.Angles, qOrig);
            var qWorldSolved = Quaternion.Normalize(qParent * qSolved);
            var endSolved = new End(
                pivotPos + Vector3.Transform(localPt, qWorldSolved),
                Vector3.Normalize(Vector3.Transform(localDir, qWorldSolved)));
            double solvePtErr = Vector3.Distance(endSolved.Point, endExpected.Point);
            double solveDirErr = Vector3.Distance(endSolved.Direction, endExpected.Direction);
            Check(best.Distance <= 1e-4 && best.Degrees <= 1e-3 && solvePtErr < 1e-5 && solveDirErr < 1e-5,
                $"exact kinematics FkPoseSearch equivalence <1e-5 ({label}): pt={solvePtErr:E2} dir={solveDirErr:E2}");
        }

        // 4. Multi-axis preference ordering in FkPoseSearch.Find:
        // 4a. 1 bone (2 axes on same track) strictly preferred over 2 bones (2 distinct tracks),
        //     even when the 2-bone solution has strictly smaller angular travel!
        {
            var chain = new[]
            {
                TrackJoint("m7/b3", 3, "X", o, x, 0, -120, 120),
                TrackJoint("m7/b3", 3, "Y", o, y, 0, -120, 120),
                TrackJoint("m7/b2", 2, "X", o, x, 0, -120, 120),
            };
            var start = new End(o, z);
            // Q(Y, 40) * Q(X, 50) * +Z:
            //   1-bone (b3.X=50, b3.Y=40, b2.X=0) -> travel 90 deg, 1 bone, 2 axes
            //   2-bone (b3.X=0, b3.Y~=24.4, b2.X~=57.3) -> travel ~81.7 deg < 90 deg, 2 bones, 2 axes
            var goal = ApplyWorldTurns(start, chain, [50.0, 40.0, 0.0]);
            var search = FkPoseSearch.Find(start, goal, chain, 1e-4, 1e-3, 64);
            bool MeetsPose(FkPoseSearch.Candidate c) => c.Distance <= 1e-4 && c.Degrees <= 1e-3;
            var best = search.Choices[0];
            bool hasCheaperTwoBone = search.Choices.Any(c =>
                MeetsPose(c) && Math.Abs(c.Angles[0]) < 1e-4 && Math.Abs(c.Angles[2]) > 1.0 && c.Travel < best.Travel);
            Check(MeetsPose(best) && Math.Abs(best.Angles[2]) == 0 && best.Changed == 2 && hasCheaperTwoBone,
                "1 bone (2 axes) preferred over 2 bones even with smaller 2-bone travel");
        }

        // 4b. 1 axis preferred over 2 axes on the same bone.
        {
            var chain = new[]
            {
                TrackJoint("m7/b3", 3, "Z", o, z, 0, -120, 120),
                TrackJoint("m7/b3", 3, "X", o, x, 0, -120, 120),
                TrackJoint("m7/b3", 3, "Y", o, y, 0, -120, 120),
            };
            var start = new End(o, x);
            // Rotating +X by Y=50 deg is reachable by Y=50 alone (1 axis) and also by Z=50, X=90 (2 axes).
            var goal = ApplyWorldTurns(start, chain, [0.0, 0.0, 50.0]);
            var search = FkPoseSearch.Find(start, goal, chain, 1e-4, 1e-3, 64);
            bool MeetsPose(FkPoseSearch.Candidate c) => c.Distance <= 1e-4 && c.Degrees <= 1e-3;
            var best = search.Choices[0];
            Check(MeetsPose(best) && best.Changed == 1 &&
                Math.Abs(best.Angles[0]) == 0 && Math.Abs(best.Angles[1]) == 0 && Math.Abs(best.Angles[2] - 50.0) < 1e-3,
                "1 axis preferred over 2 axes on the same bone");
        }

        // 4c. 6-DOF search (chain.Length == 6: 3+3 axes across 2 bones) converges cleanly and respects limits & margins.
        {
            var wristPos = o;
            var elbowPos = new Vector3(0f, 2f, 0f);
            var chain6 = new[]
            {
                TrackJoint("m7/b3", 3, "X", wristPos, x, 5, -75, 75),
                TrackJoint("m7/b3", 3, "Y", wristPos, y, -5, -75, 75),
                TrackJoint("m7/b3", 3, "Z", wristPos, z, 5, -75, 75),
                TrackJoint("m7/b2", 2, "X", elbowPos, x, -5, -75, 75),
                TrackJoint("m7/b2", 2, "Y", elbowPos, y, 5, -75, 75),
                TrackJoint("m7/b2", 2, "Z", elbowPos, z, -5, -75, 75),
            };
            var start6 = new End(new Vector3(0.4f, -0.9f, 0.2f), z);
            var goal6 = ApplyWorldTurns(start6, chain6, [25.0, -20.0, 30.0, -28.0, 22.0, -18.0]);
            var search6 = FkPoseSearch.Find(start6, goal6, chain6, 1e-4, 1e-3, 64);
            var best6 = search6.Choices[0];
            bool withinLimits = Enumerable.Range(0, 6)
                .All(i => best6.Angles[i] >= chain6[i].Limit.Min && best6.Angles[i] <= chain6[i].Limit.Max);
            Check(chain6.Length == 6 && best6.Distance <= 1e-4 && best6.Degrees <= 1e-3 &&
                withinLimits && best6.Margin >= 0 && search6.Choices.All(c => c.Margin >= 0),
                "6-DOF search (3+3 across 2 bones) converges cleanly within limits and margins");
        }

        // 5. Error & singularity checks:
        // 5a. Off-manifold 2-axis quaternion rejected by strict MultiAxis.Angles, projected smoothly by SampleAngles.
        {
            var qOffManifold = MultiAxis.Compose([x, y, z], [20.0, -15.0, 25.0], Quaternion.Identity);
            bool rejected = false;
            try { MultiAxis.Angles(qOffManifold, [x, y]); }
            catch (InvalidDataException e) when (e.Message.Contains("requires normalized multi-axis FK keys"))
            {
                rejected = true;
            }
            Check(rejected, "off-manifold 2-axis quaternion rejected by strict MultiAxis.Angles");

            var sampled = MultiAxis.SampleAngles(qOffManifold, [x, y]);
            Check(sampled.Length == 2 && sampled.All(double.IsFinite) &&
                sampled.All(a => a is > -180 and < 180),
                "off-manifold 2-axis quaternion projected smoothly by MultiAxis.SampleAngles");
        }

        // 5b. 3-axis gimbal singularity (|theta1| == 90 deg) throws SolveFailure("gimbal singularity").
        foreach (double theta1 in new[] { 90.0, -90.0 })
        {
            var qSing = MultiAxis.Compose([x, y, z], [20.0, theta1, 15.0], Quaternion.Identity);
            bool threwStrict = false;
            try { MultiAxis.Angles(qSing, [x, y, z]); }
            catch (SolveFailure e) when (e.Message.Contains("gimbal singularity"))
            {
                threwStrict = true;
            }
            bool threwSample = false;
            try { MultiAxis.SampleAngles(qSing, [x, y, z]); }
            catch (SolveFailure e) when (e.Message.Contains("gimbal singularity"))
            {
                threwSample = true;
            }
            Check(threwStrict && threwSample, $"3-axis gimbal singularity theta1={theta1} throws SolveFailure");
        }

        // Changing a later regular key cannot choose an earlier gimbal branch.
        {
            Vector3[] axes = [x, y, z];
            JointLimit[] limits = [new("test", 0, "X", -120, 120), new("test", 0, "Y", -120, 120),
                new("test", 0, "Z", -120, 120)];
            var singular = MultiAxis.Compose(axes, [0, 90, 0], Quaternion.Identity);
            foreach (double tail in new[] { -30.0, 30.0 })
            {
                var keys = new Dictionary<int, PmmBoneKeyframe>
                {
                    [1] = new() { Rotation = singular },
                    [2] = new() { Rotation = singular },
                    [3] = new() { Rotation = MultiAxis.Compose(axes, [tail, 75, tail], Quaternion.Identity) }
                };
                var decoded = new Dictionary<int, double[]>();
                var strict = FkSolve.DecodeMultiAxisInterior(keys, 1, 4, axes, limits, decoded);
                Check(strict.SetEquals([3]) && decoded[1].SequenceEqual(decoded[2]) &&
                    Math.Abs(decoded[1][0]) < 1e-6 && Math.Abs(decoded[1][2]) < 1e-6,
                    $"leading singular keys ignore future strict rotation {tail}");
            }
        }

        // 6. Multi-axis boundary continuity in FkPosePath.Select (2-DOF and 3-DOF with outer neighbors).
        static FkPoseSearch.Candidate MultiKey(double[] angles) =>
            new(angles, 0, 0, angles.Count(a => a != 0), angles.Sum(Math.Abs), 120 - angles.Max(Math.Abs));

        // 6a. 2-DOF trajectory respecting step & acceleration budgets with outer neighbors.
        {
            var row1 = new[] { MultiKey([0, 0]), MultiKey([10, -10]) };
            var row2 = new[] { MultiKey([20, -20]) };
            var picked = FkPosePath.Select([row1, row2], [0, 0], [30, -30], 15, 5, [-10, 10], [40, -40]);
            Check(picked != null && picked[0].Angles.SequenceEqual([10.0, -10.0]) &&
                picked[1].Angles.SequenceEqual([20.0, -20.0]),
                "2-DOF path selects smooth continuous candidate with outer neighbors");

            // Entry neighbor acceleration breach on axis 0: prev step = 0 - (-25) = 25, next step = 10 -> accel 15 > 5.
            Check(FkPosePath.Select([row1, row2], [0, 0], [30, -30], 15, 5, [-25, 10], [40, -40]) == null,
                "2-DOF entry acceleration against outer neighbor rejected");

            // Exit neighbor acceleration breach on axis 1: last interior step = -30 - (-20) = -10, exit = -56 - (-30) = -26 -> accel 16 > 5.
            Check(FkPosePath.Select([row1, row2], [0, 0], [30, -30], 15, 5, [-10, 10], [40, -56]) == null,
                "2-DOF exit acceleration against outer neighbor rejected");

            // Tight step budget blocks 2-DOF path.
            Check(FkPosePath.Select([row1, row2], [0, 0], [30, -30], 9, 50, [-10, 10], [40, -40]) == null,
                "2-DOF step budget blocks path");
        }

        // 6b. 3-DOF trajectory respecting step & acceleration budgets on all 3 axes with outer neighbors.
        {
            var row1 = new[] { MultiKey([10, -10, 0]), MultiKey([10, -10, 12]) };
            var row2 = new[] { MultiKey([20, -20, 24]) };
            var picked = FkPosePath.Select([row1, row2], [0, 0, 0], [30, -30, 36], 15, 6, [-10, 10, -12], [40, -40, 48]);
            Check(picked != null && picked[0].Angles.SequenceEqual([10.0, -10.0, 12.0]) &&
                picked[1].Angles.SequenceEqual([20.0, -20.0, 24.0]),
                "3-DOF path selects continuous 3rd-axis candidate over locally cheaper key");

            // Entry neighbor acceleration breach on axis 2 only: prev step = 0 - (-25) = 25 vs 12 -> accel 13 > 6.
            Check(FkPosePath.Select([row1, row2], [0, 0, 0], [30, -30, 36], 15, 6, [-10, 10, -25], [40, -40, 48]) == null,
                "3-DOF entry acceleration on axis 2 rejected");

            // Exit neighbor acceleration breach on axis 2 only: last step = 12 vs exit = 60 - 36 = 24 -> accel 12 > 6.
            Check(FkPosePath.Select([row1, row2], [0, 0, 0], [30, -30, 36], 15, 6, [-10, 10, -12], [40, -40, 60]) == null,
                "3-DOF exit acceleration on axis 2 rejected");

            // Exact boundary on axis 2 passes (accel == 6).
            Check(FkPosePath.Select([row1, row2], [0, 0, 0], [30, -30, 36], 15, 6, [-10, 10, -18], [40, -40, 54]) != null,
                "3-DOF exact acceleration boundary with outer neighbors accepted");
        }

        // 7. FkPosePath.Select ChangedBones priority (Critic P1-1):
        // 7a. Single-frame row: 1-bone candidate beats 2-bone candidate with strictly smaller travel.
        {
            var cand1Bone = new FkPoseSearch.Candidate([50, 40, 0], 0, 0, 2, 90.0, 70.0, ChangedBones: 1);
            var cand2Bone = new FkPoseSearch.Candidate([0, 24.4, 57.3], 0, 0, 2, 81.67, 62.7, ChangedBones: 2);
            // Put 2-bone candidate first in row so ordering cannot accidentally favor index 0.
            var picked = FkPosePath.Select([[cand2Bone, cand1Bone]], [0, 0, 0], [0, 0, 0], 90, 180);
            Check(picked != null && picked[0] == cand1Bone && picked[0].ChangedBones == 1,
                "FkPosePath.Select prefers 1-bone (ChangedBones=1) over smaller-travel 2-bone candidate");
        }

        // 7b. Multi-frame accumulation: total ChangedBones takes precedence over total Travel,
        //     while equal ChangedBones breaks ties by fewer changed axes / smaller travel.
        {
            // Disjoint continuous paths under maxStep=35:
            //   Path 1 (p1a -> p1b): ChangedBones = 1+1 = 2, Travel = 60+60 = 120.
            //   Path 2 (p2a -> p2b): ChangedBones = 2+1 = 3, Travel = 20+20 = 40.
            var p1a = new FkPoseSearch.Candidate([30, 30, 0], 0, 0, 2, 60.0, 90.0, ChangedBones: 1);
            var p1b = new FkPoseSearch.Candidate([30, 30, 0], 0, 0, 2, 60.0, 90.0, ChangedBones: 1);
            var p2a = new FkPoseSearch.Candidate([-10, 0, -10], 0, 0, 2, 20.0, 110.0, ChangedBones: 2);
            var p2b = new FkPoseSearch.Candidate([-10, 0, -10], 0, 0, 2, 20.0, 110.0, ChangedBones: 1);
            var multi = FkPosePath.Select([[p2a, p1a], [p2b, p1b]], [0, 0, 0], [0, 0, 0], 35, 90);
            Check(multi != null && multi[0] == p1a && multi[1] == p1b,
                "FkPosePath.Select accumulates ChangedBones across multiple frames over smaller travel");

            // Tie in ChangedBones (2 == 2): smaller Travel wins.
            var tieA1 = new FkPoseSearch.Candidate([25, 25, 0], 0, 0, 2, 50.0, 95.0, ChangedBones: 1);
            var tieA2 = new FkPoseSearch.Candidate([25, 25, 0], 0, 0, 2, 50.0, 95.0, ChangedBones: 1);
            var tieB1 = new FkPoseSearch.Candidate([-10, -10, 0], 0, 0, 2, 20.0, 110.0, ChangedBones: 1);
            var tieB2 = new FkPoseSearch.Candidate([-10, -10, 0], 0, 0, 2, 20.0, 110.0, ChangedBones: 1);
            var tied = FkPosePath.Select([[tieA1, tieB1], [tieA2, tieB2]], [0, 0, 0], [0, 0, 0], 30, 60);
            Check(tied != null && tied[0] == tieB1 && tied[1] == tieB2,
                "FkPosePath.Select breaks equal ChangedBones ties by smaller travel");
        }

        // 8. FkPoseSearch.Find infeasible candidate residual ordering (Critic P1-2):
        //    Slightly beyond geometric max reach of a 6-DOF 2-bone chain so no candidate is feasible
        //    under tight distanceLimit=1e-5; Choices[0] must be the near-feasible 2-bone candidate,
        //    NOT an untouched ChangedBones==0 huge-error candidate.
        {
            var wristPos = o;
            var elbowPos = new Vector3(0f, 2f, 0f);
            var chain6 = new[]
            {
                TrackJoint("m7/b3", 3, "X", wristPos, x, 0, -60, 60),
                TrackJoint("m7/b3", 3, "Y", wristPos, y, 0, -60, 60),
                TrackJoint("m7/b3", 3, "Z", wristPos, z, 0, -60, 60),
                TrackJoint("m7/b2", 2, "X", elbowPos, x, 0, -60, 60),
                TrackJoint("m7/b2", 2, "Y", elbowPos, y, 0, -60, 60),
                TrackJoint("m7/b2", 2, "Z", elbowPos, z, 0, -60, 60),
            };
            // Straight arm down from elbow (0,2,0) through wrist (0,0,0) to tip (0,-1,0): max reach = 3.0.
            var start6 = new End(new Vector3(0f, -1f, 0f), z);
            // Rotate wrist around Y=30 (preserves straight arm length 3.0) and elbow by (35,-25,20).
            var reachableMax = ApplyWorldTurns(start6, chain6, [0.0, 30.0, 0.0, 35.0, -25.0, 20.0]);
            var outward = Vector3.Normalize(reachableMax.Point - elbowPos);
            // Push goal 0.002 units past the strict max reach sphere (radius 3.002 > 3.0).
            var infeasibleGoal = new End(reachableMax.Point + outward * 0.002f, reachableMax.Direction);
            const double distLim = 1e-5;
            const double degLim = 1e-4;
            var search = FkPoseSearch.Find(start6, infeasibleGoal, chain6, distLim, degLim, 64);
            static double Score(FkPoseSearch.Candidate c) =>
                (c.Distance / Math.Max(distLim, 1e-6)) + (c.Degrees / Math.Max(degLim, 1e-6));
            var untouched = search.Choices.Single(c => c.Changed == 0);
            var best = search.Choices[0];
            bool nonDecreasing = Enumerable.Range(1, search.Choices.Length - 1)
                .All(i => Score(search.Choices[i]) + 1e-9 >= Score(search.Choices[i - 1]));
            Check(!search.Choices.Any(c => c.Distance <= distLim && c.Degrees <= degLim) &&
                untouched.Distance > 1.0 &&
                best.Distance < 0.005 && best.Degrees < 0.1 &&
                best.ChangedBones == 2 && nonDecreasing,
                "FkPoseSearch.Find ranks near-feasible 2-bone candidate ahead of huge-error 0-DOF when infeasible");
        }
    }

    static void RunLocalAxis()
    {
        static PmxBone MakeBone(Vector3 lx, Vector3 lz,
            PmxBoneFlags flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowControl | PmxBoneFlags.LocalAxis) => new()
        {
            Name = "arm",
            EnglishName = "arm",
            Position = Vector3.Zero,
            ParentIndex = 0,
            DeformDepth = 0,
            Flags = flags,
            LocalXAxis = lx,
            LocalZAxis = lz
        };

        static bool AnglesClose(double[] a, double[] b, double tol = 1e-4) =>
            a.Length == b.Length && a.Zip(b, (u, v) => Math.Abs(u - v) <= tol).All(ok => ok);

        static double QuatChord(Quaternion a, Quaternion b)
        {
            var na = Quaternion.Normalize(a);
            var nb = Quaternion.Normalize(b);
            return Math.Min((na - nb).Length(), (na + nb).Length());
        }

        static Quaternion ComposeFromAxisAngle(Vector3[] axes, double[] degs)
        {
            var acc = Quaternion.Identity;
            for (int i = axes.Length - 1; i >= 0; i--)
                acc = Quaternion.Normalize(acc * Quaternion.CreateFromAxisAngle(axes[i], (float)(degs[i] * Math.PI / 180.0)));
            return acc;
        }

        static End ApplyWorldTurns(End start, Pivot[] chain, double[] targetAngles)
        {
            var cur = start;
            for (int i = 0; i < chain.Length; i++)
            {
                double delta = targetAngles[i] - chain[i].Original;
                if (delta == 0) continue;
                var q = Quaternion.CreateFromAxisAngle(chain[i].Axis, (float)(delta * Math.PI / 180.0));
                cur = new(
                    Vector3.Transform(cur.Point - chain[i].Position, q) + chain[i].Position,
                    Vector3.Normalize(Vector3.Transform(cur.Direction, q)));
            }
            return cur;
        }

        var qParent = MultiAxis.Compose([Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ], [29.0, -41.0, 33.0], Quaternion.Identity);
        var pivotPos = new Vector3(-1.1f, 2.3f, 0.45f);
        var localPt = new Vector3(0.35f, -0.85f, 0.55f);
        var localDir = Vector3.Normalize(new Vector3(-0.4f, 0.65f, 0.6f));

        // 1. Permuted orthogonal basis lx=(0,1,0), lz=(0,0,1) => ly=(-1,0,0)
        // 2. Oblique arm-like basis lx=(-0.7358,-0.6767,0.0271), lz=(0.0200,0.0184,0.9996)
        var basisCases = new (string Label, Vector3 RawX, Vector3 RawZ)[]
        {
            ("permuted", new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, 1f)),
            ("oblique-arm", new Vector3(-0.7358f, -0.6767f, 0.0271f), new Vector3(0.0200f, 0.0184f, 0.9996f)),
        };

        var legacyZ = new Vector3(5e-7f, 0, 1);
        var legacy = MakeBone(Vector3.UnitX, legacyZ, PmxBoneFlags.LocalAxis | PmxBoneFlags.AllowRotate);
        Check(Hinge.Axis(legacy, "legacy", "Z") == Vector3.Normalize(legacyZ) &&
              Hinge.LocalBasis(legacy, "multi").Z == Vector3.UnitZ, "single-axis history preserves original Z bits");

        var nativeAxes = MultiAxis.Axes(legacy, "legacy", ["X", "Z"]);
        var singleZ = Hinge.Axis(legacy, "legacy", "Z");
        var originalKey = Hinge.Rotation(singleZ, 30);
        var combinedKey = MultiAxis.Compose(nativeAxes, [0, 30], Quaternion.Identity);
        Check(nativeAxes[1] == singleZ && combinedKey == originalKey &&
              Hinge.Angle(combinedKey, singleZ) == Hinge.Angle(originalKey, singleZ) &&
              Math.Abs(MultiAxis.Angles(originalKey, nativeAxes)[1] - 30) < 1e-5,
              "near-orthogonal local Z keys interchange exactly between single and multi-axis writers");

        var plainBone = MakeBone(Vector3.Zero, Vector3.Zero, PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowControl);
        Check(Hinge.TryLocalBasis(plainBone, out var px, out var py, out var pz) &&
            px == Vector3.UnitX && py == Vector3.UnitY && pz == Vector3.UnitZ &&
            Template.LocalAxisOf(plainBone) == null,
            "LocalBasis defaults to cardinal axes and LocalAxisOf is null when LocalAxis flag is clear");

        foreach (var (basisLabel, rawX, rawZ) in basisCases)
        {
            var bone = MakeBone(rawX, rawZ);
            bool tryOk = Hinge.TryLocalBasis(bone, out var tx, out var ty, out var tz);
            var (lx, ly, lz) = Hinge.LocalBasis(bone, "m0/b1");
            var exported = Template.LocalAxisOf(bone);
            Check(tryOk && lx == tx && ly == ty && lz == tz && exported != null &&
                MathF.Abs(lx.Length() - 1f) < 1e-6f &&
                MathF.Abs(ly.Length() - 1f) < 1e-6f &&
                MathF.Abs(lz.Length() - 1f) < 1e-6f &&
                MathF.Abs(Vector3.Dot(lx, ly)) < 1e-6f &&
                MathF.Abs(Vector3.Dot(lx, lz)) < 1e-6f &&
                MathF.Abs(Vector3.Dot(ly, lz)) < 1e-6f &&
                MathF.Abs(Vector3.Dot(Vector3.Cross(lx, ly), lz) - 1f) < 1e-6f,
                $"LocalBasis orthonormal right-handed det=+1 ({basisLabel})");

            if (basisLabel == "permuted")
            {
                Check(lx == new Vector3(0f, 1f, 0f) && ly == new Vector3(-1f, 0f, 0f) && lz == new Vector3(0f, 0f, 1f),
                    "permuted LocalAxis basis equals (0,1,0), (-1,0,0), (0,0,1)");
            }

            Vector3 Pick(char c) => c switch
            {
                'X' => lx,
                'Y' => ly,
                'Z' => lz,
                _ => throw new ArgumentOutOfRangeException(nameof(c))
            };

            foreach (string order in new[] { "XY", "YX", "XZ", "YZ" })
            {
                var axes = order.Select(Pick).ToArray();
                var limits = Enumerable.Range(0, 2)
                    .Select(i => new JointLimit("m0/b1", 1, order[i].ToString(), -120, 120))
                    .ToArray();
                var origAngles = new[] { 24.5, -37.25 };
                var nextAngles = new[] { -43.0, 51.75 };

                var qComposed = MultiAxis.Compose(axes, origAngles, Quaternion.Identity);
                var qRefAxisAngle = ComposeFromAxisAngle(axes, origAngles);
                var decoded = MultiAxis.Angles(qComposed, axes, limits);
                var qNeg = MultiAxis.Compose(axes, origAngles, -qComposed);
                var decodedNeg = MultiAxis.Angles(qNeg, axes, limits);
                Check(QuatChord(qComposed, qRefAxisAngle) < 1e-5 &&
                    AnglesClose(decoded, origAngles, 1e-4) &&
                    qNeg.W < 0f && AnglesClose(decodedNeg, origAngles, 1e-4),
                    $"LocalAxis 2-axis Compose/Angles/AxisAngle parity ({basisLabel} {order})");

                var qWorldOrig = Quaternion.Normalize(qParent * qComposed);
                var worldMat = Matrix4x4.CreateFromQuaternion(qWorldOrig);
                worldMat.Translation = pivotPos;
                var worldAxes = MultiAxis.WorldAxes(worldMat, qComposed, axes, origAngles);
                var pivots = Enumerable.Range(0, 2)
                    .Select(k => TrackJoint("m0/b1", 1, order[k].ToString(), pivotPos, worldAxes[k], origAngles[k], -120, 120))
                    .ToArray();
                var endOrig = new End(
                    pivotPos + Vector3.Transform(localPt, qWorldOrig),
                    Vector3.Normalize(Vector3.Transform(localDir, qWorldOrig)));
                var qWorldNext = Quaternion.Normalize(qParent * MultiAxis.Compose(axes, nextAngles, qComposed));
                var endExpected = new End(
                    pivotPos + Vector3.Transform(localPt, qWorldNext),
                    Vector3.Normalize(Vector3.Transform(localDir, qWorldNext)));
                var endTurn = ApplyWorldTurns(endOrig, pivots, nextAngles);
                Check(Vector3.Distance(endTurn.Point, endExpected.Point) < 1e-5 &&
                    Vector3.Distance(endTurn.Direction, endExpected.Direction) < 1e-5,
                    $"LocalAxis 2-axis WorldAxes kinematics parity ({basisLabel} {order})");
            }

            foreach (string order in new[] { "XYZ", "YXZ", "ZYX" })
            {
                var axes = order.Select(Pick).ToArray();
                var limits = Enumerable.Range(0, 3)
                    .Select(i => new JointLimit("m0/b1", 1, order[i].ToString(), -120, 120))
                    .ToArray();
                var origAngles = new[] { 19.25, -31.5, 46.75 };
                var nextAngles = new[] { -34.5, 27.0, -53.25 };

                var qComposed = MultiAxis.Compose(axes, origAngles, Quaternion.Identity);
                var qRefAxisAngle = ComposeFromAxisAngle(axes, origAngles);
                var decoded = MultiAxis.Angles(qComposed, axes, limits);
                var qNeg = MultiAxis.Compose(axes, origAngles, -qComposed);
                var decodedNeg = MultiAxis.Angles(qNeg, axes, limits);
                Check(QuatChord(qComposed, qRefAxisAngle) < 1e-5 &&
                    AnglesClose(decoded, origAngles, 1e-4) &&
                    qNeg.W < 0f && AnglesClose(decodedNeg, origAngles, 1e-4),
                    $"LocalAxis 3-axis Compose/Angles/AxisAngle parity ({basisLabel} {order})");

                var qWorldOrig = Quaternion.Normalize(qParent * qComposed);
                var worldMat = Matrix4x4.CreateFromQuaternion(qWorldOrig);
                worldMat.Translation = pivotPos;
                var worldAxes = MultiAxis.WorldAxes(worldMat, qComposed, axes, origAngles);
                var pivots = Enumerable.Range(0, 3)
                    .Select(k => TrackJoint("m0/b1", 1, order[k].ToString(), pivotPos, worldAxes[k], origAngles[k], -120, 120))
                    .ToArray();
                var endOrig = new End(
                    pivotPos + Vector3.Transform(localPt, qWorldOrig),
                    Vector3.Normalize(Vector3.Transform(localDir, qWorldOrig)));
                var qWorldNext = Quaternion.Normalize(qParent * MultiAxis.Compose(axes, nextAngles, qComposed));
                var endExpected = new End(
                    pivotPos + Vector3.Transform(localPt, qWorldNext),
                    Vector3.Normalize(Vector3.Transform(localDir, qWorldNext)));
                var endTurn = ApplyWorldTurns(endOrig, pivots, nextAngles);
                Check(Vector3.Distance(endTurn.Point, endExpected.Point) < 1e-5 &&
                    Vector3.Distance(endTurn.Direction, endExpected.Direction) < 1e-5,
                    $"LocalAxis 3-axis WorldAxes kinematics parity ({basisLabel} {order})");
            }
        }

        // Negative LocalAxis validation: skewed and degenerate axes rejected
        {
            var skewed = MakeBone(Vector3.UnitX, new Vector3(0.1f, 0f, 1f));
            bool rejectedSkewed = false;
            try { Hinge.LocalBasis(skewed, "m0/b1"); }
            catch (InvalidDataException e) when (e.Message.Contains("nonorthogonal PMX axes")) { rejectedSkewed = true; }
            Check(!Hinge.TryLocalBasis(skewed, out _, out _, out _) && Template.LocalAxisOf(skewed) == null && rejectedSkewed,
                "skewed LocalAxis rejected by TryLocalBasis and LocalBasis");

            foreach (var (lbl, bad) in new[] { ("zero", Vector3.Zero), ("nan", new Vector3(float.NaN, 0f, 0f)) })
            {
                var degen = MakeBone(bad, Vector3.UnitZ);
                bool rejectedDegen = false;
                try { Hinge.LocalBasis(degen, "m0/b1"); }
                catch (InvalidDataException e) when (e.Message.Contains("degenerate PMX axis")) { rejectedDegen = true; }
                Check(!Hinge.TryLocalBasis(degen, out _, out _, out _) && Template.LocalAxisOf(degen) == null && rejectedDegen,
                    $"degenerate LocalAxis ({lbl}) rejected by TryLocalBasis and LocalBasis");
            }
        }

        // ProjectedNeighborAngle & ValidateUnitKey checks (Item 2.4)
        {
            var (obliqueX, _, obliqueZ) = Hinge.LocalBasis(
                MakeBone(new Vector3(-0.7358f, -0.6767f, 0.0271f), new Vector3(0.0200f, 0.0184f, 0.9996f)), "m0/b1");

            foreach (var (lbl, axis, swingAxis) in new[]
            {
                ("cardinal-Y", Vector3.UnitY, Vector3.UnitX),
                ("oblique-Z", obliqueZ, obliqueX)
            })
            {
                var pure = Hinge.Rotation(axis, 27.5);
                double exact = Hinge.Angle(pure, axis);
                double projectedPure = Hinge.ProjectedNeighborAngle(pure, axis, 0.0);
                double projectedNegPure = Hinge.ProjectedNeighborAngle(-pure, axis, 0.0);
                Check(projectedPure == exact && projectedNegPure == exact,
                    $"ProjectedNeighborAngle bit-identical on pure single-axis (+W/-W) ({lbl})");

                var qSwingTwist = Quaternion.Normalize(Hinge.Rotation(swingAxis, 35.0) * Hinge.Rotation(axis, 22.5));
                var qTwistSwing = Quaternion.Normalize(Hinge.Rotation(axis, 22.5) * Hinge.Rotation(swingAxis, 35.0));
                double a1 = Hinge.ProjectedNeighborAngle(qSwingTwist, axis, 10.0);
                double a2 = Hinge.ProjectedNeighborAngle(qTwistSwing, axis, 10.0);
                double aNeg = Hinge.ProjectedNeighborAngle(-qSwingTwist, axis, 10.0);
                Check(Math.Abs(a1 - 22.5) < 1e-4 && Math.Abs(a2 - 22.5) < 1e-4 && Math.Abs(aNeg - 22.5) < 1e-4,
                    $"ProjectedNeighborAngle extracts exact twist under orthogonal swing ({lbl})");
            }

            // Shortest-arc unwrapping near reference
            double unwrapped = Hinge.ProjectedNeighborAngle(Hinge.Rotation(Vector3.UnitY, 150.0), Vector3.UnitY, -50.0);
            Check(Math.Abs(unwrapped - (-210.0)) < 1e-4,
                "ProjectedNeighborAngle unwraps closest to referenceDegrees");

            // Invalid unit/NaN keys rejected
            foreach (var (lbl, badQ) in new[]
            {
                ("non-unit", new Quaternion(0f, 0f, 0f, 2f)),
                ("nan", new Quaternion(float.NaN, 0f, 0f, 1f))
            })
            {
                bool vRej = false, pRej = false;
                try { Hinge.ValidateUnitKey(badQ); }
                catch (InvalidDataException e) when (e.Message.Contains("requires normalized single-axis FK keys")) { vRej = true; }
                try { Hinge.ProjectedNeighborAngle(badQ, Vector3.UnitY, 0.0); }
                catch (InvalidDataException e) when (e.Message.Contains("requires normalized single-axis FK keys")) { pRej = true; }
                Check(vRej && pRej, $"ProjectedNeighborAngle/ValidateUnitKey reject {lbl} quaternion");
            }

            // Ambiguous 180-degree swing & half-turn arc rejected
            foreach (var (lbl, badQ, refDeg) in new[]
            {
                ("pure-180-swing", new Quaternion(1f, 0f, 0f, 0f), 0.0),
                ("half-turn-from-ref", Hinge.Rotation(Vector3.UnitY, 150.0), -30.0)
            })
            {
                bool arcRej = false;
                try { Hinge.ProjectedNeighborAngle(badQ, Vector3.UnitY, refDeg); }
                catch (InvalidDataException e) when (e.Message.Contains("ambiguous rotation arc")) { arcRej = true; }
                Check(arcRej, $"ProjectedNeighborAngle rejects {lbl} as ambiguous rotation arc");
            }
        }
    }
}
