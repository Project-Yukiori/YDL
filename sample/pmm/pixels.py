"""Read RGB samples from CPU review PNGs without renderer dependencies."""
from struct import unpack_from
import zlib


def png(path):
    data = path.read_bytes()
    width,height,bits,mode,_,_,interlace = unpack_from(">IIBBBBB",data,16)
    assert (width,height,bits,interlace)==(800,600,8,0) and mode in (2,6)
    step = 4 if mode==6 else 3
    size = width*step
    pos = 8
    chunks = []
    while pos<len(data):
        n,kind = unpack_from(">I4s",data,pos)
        if kind==b"IDAT":
            chunks.append(data[pos+8:pos+8+n])
        pos += n+12
    raw = zlib.decompress(b"".join(chunks))
    rows = [bytearray(size)]
    for y in range(height):
        start = y*(size+1)
        kind = raw[start]
        row = bytearray(raw[start+1:start+size+1])
        prior = rows[-1]
        assert kind<=4
        if kind:
            for i in range(size):
                a = row[i-step] if i>=step else 0
                b = prior[i]
                c = prior[i-step] if i>=step else 0
                if kind==4:
                    p = a+b-c
                    da,db,dc = abs(p-a),abs(p-b),abs(p-c)
                    v = a if da<=db and da<=dc else b if db<=dc else c
                else:
                    v = a if kind==1 else b if kind==2 else (a+b)//2
                row[i] = (row[i]+v)&255
        rows.append(row)
    return lambda x,y: tuple(rows[y+1][step*x:step*x+3])
