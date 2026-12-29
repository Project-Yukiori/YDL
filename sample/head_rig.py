"""A small original smile rig, all lengths in PMX units."""
from struct import pack


def bitmap(rgb):
    return pack("<2sIHHIIiiHHIIiiII",b"BM",58,0,0,54,40,1,1,1,24,0,4,0,0,0,0)+bytes(rgb[::-1])+b"\0"


def integer(n):
    return pack("<i",n)


def text(value):
    data = value.encode()
    return integer(len(data))+data


def rig():
    # Face follows head. Two dark eye patches, segmented mouth, independent wrist.
    vertices, indices = [], []
    def quad(x,y,w,h,z=0,bone=0):
        start = len(vertices)
        for u,v in [(0,0),(1,0),(1,1),(0,1)]:
            vertices.append(pack("<8fBBf",x+w*u,y+h*v,z,0,0,-1,u,v,0,bone,1))
        indices.extend(start+i for i in (0,2,1,0,3,2))

    quad(-2,14,4,4,bone=2)
    quad(-1.5,10,3,3.9)
    quad(-3,12,.8,1.5,bone=1)
    skin = len(indices)
    quad(-1.15,16.25,.28,.5,-.05,bone=2)
    quad(.87,16.25,.28,.5,-.05,bone=2)
    mouth = len(vertices)
    quad(-1,15,.99,.14,-.05,bone=2)
    quad(-.01,15,1.01,.14,-.05,bone=2)
    data = pack("<4sf9B",b"PMX ",2.,8,1,0,1,1,1,1,1,1)
    data += text("微笑练习")+text("")*3+integer(len(vertices))+b"".join(vertices)
    data += integer(len(indices))+bytes(indices)+integer(1)+text("skin.bmp")+integer(2)
    for name,rgb,index,count in [("肌",(1,1,1),0,skin),("线",(.1,.04,.04),-1,len(indices)-skin)]:
        data += text(name)+text("")+pack("<11fB5f",*rgb,1,0,0,0,1,*rgb,1,0,0,0,0,0)
        data += pack("<bbBBB",index,-1,0,1,0)+text("")+integer(count)
    data += integer(3)
    for name,x,y,parent in [("根",0,0,-1),("右手首",-2.6,12,0),("頭",0,14,0)]:
        data += text(name)+text("")+pack("<3fbiH3f",x,y,0,parent,0,26,0,1,0)
    data += integer(1)+text("笑い")+text("")+pack("<BBi",3,1,4)
    for i in (0,3,5,6):
        data += pack("<B3f",mouth+i,0,.55,0)
    return data+integer(0)*3
