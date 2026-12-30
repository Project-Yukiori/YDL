from math import sin,cos,tau
from struct import pack
from pathlib import Path
import sys
sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
from head_rig import integer,text,bitmap


def model(timing=False,continuity=False,handoff=False,retarget=None,layers=False,support=None,blend=None,detach=False,portrait=None):
    order=[0,5,1,2,3,4] if retarget else list(range(9))
    def height(bone,y):
        if not retarget or bone not in (2,3,4):
            return y*1.05 if support=="tall" else y
        wrist=9.54+.672*cos(tau/12)
        return wrist+(y-10.1)*1.2
    vertices=[]
    materials=[]
    def paint(name,rgb):
        materials.append((name,rgb,[]))
    def polygon(points,z,bone=0):
        start=len(vertices)
        for x,y in points:
            vertices.append(pack("<8fBBf",x,height(bone,y),z,0,0,-1,0,0,0,order.index(bone),1))
        for n in range(1,len(points)-1):
            materials[-1][2].extend((start,start+n+1,start+n))
    def rect(x,y,w,h,z,bone=0):
        polygon([(x,y),(x+w,y),(x+w,y+h),(x,y+h)],z,bone)
    def disk(x,y,rx,ry,z,bone=0):
        polygon([(x+rx*cos(i*tau/16),y+ry*sin(i*tau/16)) for i in range(16)],z,bone)
    paint("trousers",(.13,.2,.34))
    for x in [-.9,.1]:
        rect(x,8,.8,2,.1)
    paint("shirt",(.06,.56,.58))
    polygon([(-.94,9.7),(.94,9.7),(1.15,13.1),(-1.15,13.1)],0)
    rect(.9,11.5,.66,1.6,.06)
    paint("sleeve",(.91,.33,.13))
    rect(-1.54,11.45,.67,1.57,-.16,1)
    disk(-1.205,13,.335,.335,-.16,1)
    paint("Face" if portrait else "skin",(1,.76,.54))
    disk(0,14.42,1.43,1.48,-.11,5)
    if portrait:
        paint("skin",(1,.76,.54))
    rect(1.04,10.27,.44,1.24,0)
    rect(-1.43,10.1,.45,1.46,-.18,2)
    disk(-1.205,9.94,.34,.4,-.19,3)
    rect(-1.5,9.25,.14,.6,-.21,3)
    rect(-1.31,9.21,.14,.61,-.21,3)
    paint("finger",(1,.54,.28))
    rect(-1.1,8.97,.18,.83,-.22,4)
    if continuity:
        paint("continuation",(.18,.52,.42))
        rect(-.85,0,.7,.45,-.08,6)
        rect(-.85,14.94,1.7,.5,-.24,7)
        rect(-1.05,9.6,2.1,.65,-.26,8)
    if support:
        paint("shoe",(.19,.14,.22))
        rect(-.8,0,.6,.4,-.1,6)
    if layers:
        paint("hairpin",(.8,.3,.25))
        rect(-.35,15.75,.7,.55,-.2,5)
    if portrait:
        if portrait != "brows":
            paint("Hair",(.24,.12,.46) if portrait != "other" else (.12,.38,.24))
            polygon([(-1.18,15.1),(-.55,14.55),(-.25,15.8),(-1.0,15.55)],-.33,5)
            polygon([(-.25,15.8),(.29,14.86),(1.22,15.13),(.8,15.76)],-.33,5)
        if portrait != "hair":
            paint("Eyebrow",(.16,.08,.07))
            for x in (-.52,.52):
                rect(x-.3,15,.6,.08,-.18,5)
            paint("Eyelash",(.12,.06,.11))
            for x in (-.52,.52):
                rect(x-.2,14.8,.4,.06,-.18,5)
        paint("ribbon",(.3,.65,.93))
        rect(-.46,12.7,.92,.28,-.38,5)
    paint("Eye" if portrait else "ink",(.17,.11,.15))
    for x in (-.52,.52):
        disk(x,14.65,.11,.21,-.14,5)
    if portrait:
        paint("mouth",(.5,.12,.12))
    mouth=len(vertices)
    rect(-.67,13.87,.67,.085,-.14,5)
    rect(0,13.87,.67,.085,-.14,5)
    if blend:
        morph_table=blend(vertices,materials,mouth)
    assert len(vertices)<256
    data=pack("<4sf9B",b"PMX ",2.,8,1,0,1,1,1,1,1,1)
    data+=text("Twin")+text("")*3+integer(len(vertices))+b"".join(vertices)
    faces=bytes(i for _,_,tri in materials for i in tri)
    data+=integer(len(faces))+faces+integer(1)+text("white.bmp")+integer(len(materials))
    for name,rgb,tri in materials:
        flags=(12 if name=="Face" else 13) if portrait else 1
        opacity=.55 if name=="ribbon" else 1
        # Yukiori checks edge alpha as well as CastSelfShadow for a PMX shadow caster.
        edge_alpha=1 if portrait else 0
        data+=text(name)+text("")+pack("<11fB5f",*rgb,opacity,0,0,0,1,*[c*.4 for c in rgb],flags,0,0,0,edge_alpha,0)
        data+=pack("<bbBBB",0,-1,0,1,0)+text("")+integer(len(tri))
    bones=[("根",0,0,-1),("右腕",-1.205,13,0),("右ひじ",-1.205,11.5,1),
           ("右手首",-1.205,10.1,2),("右人指１",-1.01,9.8,3),("頭",0,13,0)]
    if continuity:
        bones.extend([("Foot",-.5,0,0),("Hair",0,15,5),("Skirt",0,10,0)])
    if support:
        bones.append(("Foot",-.5,0,1 if support=="slip" else 0))
    if handoff:
        bones.append(("Locator",0,0,-1))
    data+=integer(len(bones)+int(timing or detach))
    for i in order[:len(bones)]:
        name,x,y,parent=bones[i]
        local=retarget and i in (2,3)
        if retarget=="duplicate" and i==4:
            name=bones[3][0]
        if retarget=="zero" and i==3:
            y=11.5
        if retarget=="tilted" and i==3:
            x+=.1
        data+=text(name)+text("")+pack("<3fbiH3f",x,height(i,y),0,order.index(parent) if parent>=0 else -1,0,
                                       30 if detach and i==3 else 26+2048 if local else 26,0,-1,0)
        if local:
            data+=pack("<6f",1,0,0,*((0,1,0) if retarget=="axis" else (0,0,-1)))
    if timing or detach:
        data+=text("WristIK")+text("")+pack("<3fbiH3f",-1.205,10.1,0,0,1,62,0,-1,0)
        data+=pack("<bifibB",3,8,.25,1,2,0)
    if blend:
        return data+morph_table+integer(0)*3
    data+=integer(4 if continuity else 2 if timing else 1)+text("笑い")+text("")+pack("<BBi",3,1,4)
    for i in (0,3,5,6):
        data+=pack("<B3f",mouth+i,0,.32,0)
    if timing:
        data+=text("Blink")+text("")+pack("<BBi",2,1,32)
        for i in range(mouth-32,mouth):
            data+=pack("<B3f",i,0,-.19*sin((i-mouth)*tau/16),0)
    if continuity:
        for label,first,n,delta in (("Blink",mouth-32,32,-.2),("SmileEye",mouth-32,32,.1),("Wink",mouth-16,16,-.2)):
            data+=text(label)+text("")+pack("<BBi",2,1,n)
            for i in range(first,first+n):
                data+=pack("<B3f",i,0,delta*(1+sin((i-first)*tau/16)),0)
    return data+integer(0)*3
