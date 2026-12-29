"""Exercise inclusive native FK limits and local neighbor sampling via the PMM CLI."""
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
import unittest
from pmm.rig import model, bitmap

dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        if p.returncode != 1 or error not in json.loads(p.stderr)["error"]:
            raise AssertionError((args, p.returncode, p.stderr))
    elif p.returncode:
        raise AssertionError((args, p.stderr))
    elif p.stdout:
        return json.loads(p.stdout)


def save(name, value):
    path = out / (name + ".json")
    path.write_text(json.dumps(value, indent=2), encoding="utf-8")
    return path


(out/"actor.pmx").write_bytes(model())
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
for name in ("table","grip"):
    (out/(name+".x")).write_text("xof 0303txt 0032\nMesh T { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
pmm = out/"source.pmm"
cli("contact-sample",pmm)
raw = pmm.read_bytes()
scope = save("scope",dict(actor=7,start=0,end=48,tracks=["m7/b5"],locks=[]))
records = cli("inspect",pmm,932)["timing"]["tracks"]
offset = {(t["track"],k["frame"]):k["offset"] for t in records for k in t["keys"]}


def yaw(degrees):
    t = math.radians(degrees)/2
    return (0,math.sin(t),0,math.cos(t))


def variant(name, rotations, sparse=False, track_id="m7/b5", selection=scope, both_sides=False):
    data = bytearray(raw)
    for (track,f),q in rotations.items():
        struct.pack_into("<4f",data,offset[track,f]+44,*q)
    if sparse:
        for (track,f),pos in offset.items():
            if track == track_id and f >= 3:
                struct.pack_into("<i",data,pos+4,f+1+int(both_sides and f>=6))
    path = out/(name+".pmm")
    path.write_bytes(data)
    book = path.with_suffix(".ydlp")
    cli("import",path,932,selection,book)
    return book


def plan(book, target, start=3):
    goal = dict(source="m7/b5",point=[0,0,0],axis=[0,0,1],targetBone="m19/b5",
                targetPoint=[target-2,0,2],tolerance=.00001)
    joint = dict(track="m7/b5",pmxIndex=5,axis="Y",min=-45,max=45)
    return save(book.stem+"-plan",dict(revision=cli("info",book)["revision"],actor=7,
        start=start,end=start+3,mode="gaze",goal=goal,joints=[joint],iterations=8,
        maxError=.0001,maxStep=45,maxAcceleration=90))


class HingeLimits(unittest.TestCase):
    def test_solved_limit(self):
        for sign in (-1,1):
            with self.subTest(sign=sign):
                book = variant(f"limit{sign}",{})
                request = plan(book,2*sign)
                preview = cli("solve-preview",book,request)
                self.assertEqual(preview["audit"]["motion"][0]["angles"],[0,45*sign,0])
                dest = out/f"applied{sign}.ydlp"
                cli("solve-apply",book,request,preview["token"],dest)
                binary = dest.with_suffix(".pmm")
                cli("export",dest,binary)
                pos = offset["m7/b5",4]+44
                # The writer multiplies every axis component by sin(halfAngle),
                # including the sign of zero for negative angles.
                s = math.sin(math.pi/8)*sign
                expected = struct.pack("<4f",0*s,s,0*s,math.cos(math.pi/8))
                self.assertEqual(binary.read_bytes()[pos:pos+16],expected)
                self.assertEqual(cli("solve-preview",dest,plan(dest,0))["audit"]["motion"][0]["original"],
                                 [0,45*sign,0])

    def test_native_limit(self):
        for sign in (-1,1):
            with self.subTest(sign=sign):
                book = variant(f"native{sign}",{("m7/b5",4):yaw(45*sign)})
                restored = cli("solve-preview",book,plan(book,0))
                self.assertEqual(restored["audit"]["motion"][0]["original"],[0,45*sign,0])

    def test_next_float_outside(self):
        for sign in (-1,1):
            q = list(yaw(45*sign))
            bits, = struct.unpack("<I",struct.pack("<f",q[1]))
            q[1], = struct.unpack("<f",struct.pack("<I",bits+1))
            book = variant(f"outside{sign}",{("m7/b5",4):q})
            cli("solve-preview",book,plan(book,0),error="original outside limits")

    def test_rotating_parent(self):
        for sparse in (False,True):
            with self.subTest(sparse=sparse):
                # The child stays exactly on its local Y axis. Parent motion has all three axes.
                root = (.1,.2,.3,math.sqrt(.86))
                book = variant(f"parent{sparse}",{("m7/b0",2):root, ("m7/b0",3):root,
                    ("m7/b0",6+int(sparse)):root, ("m7/b5",2):yaw(-10), ("m7/b5",6):yaw(25)},sparse)
                preview = cli("solve-preview",book,plan(book,1,3+int(sparse)))
                steps = preview["audit"]["motion"][0]["stepsWithNeighbors"]
                self.assertAlmostEqual(steps[0],5 if sparse else 10,delta=.00001)
                self.assertAlmostEqual(steps[-1],25,delta=.00001)

    def test_native_swing(self):
        for frame in (2,4,6):
            book = variant(f"swing{frame}",{("m7/b5",frame):(1e-9,0,0,1)})
            cli("solve-preview",book,plan(book,1),error="normalized single-axis")


class WristAxes(unittest.TestCase):
    wrist = "m7/b3"

    def setUp(self):
        self.selection = save("wrist",dict(actor=7,start=0,end=48,tracks=[self.wrist],locks=[]))
        self.addCleanup((out/"actor.pmx").write_bytes,model())

    def axes(self, x, z):
        rig = model()
        tag = "右手首".encode()
        base = rig.index(tag)+len(tag)+4
        self.assertEqual(struct.unpack_from("<H",rig,base+17),(26,))
        (out/"actor.pmx").write_bytes(rig[:base+17]+struct.pack("<H",26|0x800)+
            rig[base+19:base+31]+struct.pack("<6f",*x,*z)+rig[base+31:])

    def scene(self, name, axis, direction, target, rotations, sparse=False):
        root = (.2,-.3,.1,math.sqrt(.86))
        data = {("m7/b2",f):root for f in (2,3,6,7)}
        data.update({(self.wrist,f):q for f,q in rotations.items()})
        book = variant(name,data,sparse,self.wrist,self.selection,both_sides=True)
        goal = dict(source=self.wrist,point=[0,0,0],axis=direction,targetBone="m19/b3",
                    targetPoint=target,tolerance=0)
        joint = dict(track=self.wrist,pmxIndex=3,axis=axis,min=-45,max=45)
        start = 3+int(sparse)
        request = save(name+"-plan",dict(revision=cli("info",book)["revision"],actor=7,
            start=start,end=start+3,mode="gaze",goal=goal,joints=[joint],iterations=12,
            maxError=.0001,maxStep=45,maxAcceleration=90))
        return book,request

    def reject(self, book, request):
        files = [book,book.with_suffix(".pmm"),request,out/"actor.pmx"]
        before = [p.read_bytes() for p in files]
        blocked = out/"blocked.ydlp"
        cli("solve-preview",book,request,error="normalized single-axis")
        cli("solve-apply",book,request,"invalid",blocked,error="normalized single-axis")
        self.assertFalse(blocked.exists())
        self.assertEqual(before,[p.read_bytes() for p in files])

    def accept(self, book, request):
        result = cli("solve-preview",book,request)
        dest = out/(book.stem+"-edited.ydlp")
        cli("solve-apply",book,request,result["token"],dest)
        cli("export",dest,dest.with_suffix(".pmm"))
        return result["audit"]["motion"][0]

    def test_signed_axes(self):
        for sign in (-1,1):
            for axis,look,target,swing in (
                ("Z",[2,0,0],[-1,1.000001,0],(0,1e-9,0,1)),
                ("X",[0,2,0],[-2,1,1.000001],(0,1e-9,0,1)),
                ("Y",[2,0,0],[-1,0,-1.000001],(1e-9,0,0,1))):
                self.axes((sign if axis=="X" else 1,0,0),(0,0,1 if axis=="X" else sign))
                name = f"local{axis}{sign}"
                with self.subTest(name=name):
                    motion = self.accept(*self.scene(name,axis,look,target,{}))
                    self.assertEqual(motion["angles"],[0,45*sign,0])
                for frame in (2,4,6):
                    with self.subTest(name=name,frame=frame):
                        self.reject(*self.scene(name+str(frame),axis,look,target,{frame:swing}))

    def test_oblique_sparse(self):
        self.axes((0,0,1),(3,4,0))
        args = ("Z",[0,0,2],[-1.2,-.6,1])
        def f32(v):
            return struct.unpack("<f",struct.pack("<f",v))[0]
        s = f32(math.sin(math.pi/18))
        pure = (f32(.6)*s,f32(.8)*s,0,math.cos(math.pi/18))
        motion = self.accept(*self.scene("diagonal",*args,{2:pure,4:pure,6:pure},True))
        self.assertAlmostEqual(motion["stepsWithNeighbors"][0],-10,delta=.00001)
        self.assertAlmostEqual(motion["stepsWithNeighbors"][-1],10,delta=.00001)
        for frame in (2,4,6):
            for i,bad in enumerate(((*pure[:2],1e-9,pure[3]),(pure[0]+2e-7,*pure[1:]))):
                with self.subTest(frame=frame,i=i):
                    self.reject(*self.scene(f"tilt{frame}-{i}",*args,{frame:bad},True))


if __name__ == "__main__":
    unittest.main(argv=[sys.argv[0]],verbosity=2)
