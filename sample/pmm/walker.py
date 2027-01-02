from struct import pack
from head_rig import integer, text


def walker():
    joints = [
        ("Pelvis", 0, 4.7, -1),
        ("HipL", -.65, 4.7, 0), ("KneeL", -.65, 2.15, 1), ("FootL", -.65, -.4, 2),
        ("HipR", .65, 4.7, 0), ("KneeR", .65, 1.95, 4), ("FootR", .65, -.8, 5),
        ("Trunk", 0, 6, 0), ("Shoulder", 1, 7, 7), ("Wrist", 2, 7, 8),
        ("Finger", 2.2, 7, 9), ("Head", 0, 8, 7), ("Eyes", 0, 8.2, 11), ("Chest", 0, 6.7, 7)]
    vertices, indices = [], []
    for i, (_, x, y, parent) in enumerate(joints):
        first = len(vertices)
        horizontal = parent >= 0 and joints[parent][2] == y
        for end, j in enumerate([max(parent, 0), i]):
            for side in [-.08, .08]:
                px = joints[j][1] + (0 if horizontal else side)
                py = joints[j][2] + (side if horizontal else 0) + (.15*end if i == 0 else 0)
                vertices.append(pack("<8fBBf", px, py, 0, 0, 0, -1, 0, 0, 0, j, 1))
        indices.extend(first+n for n in (0, 2, 1, 1, 2, 3))
    data = pack("<4sf9B", b"PMX ", 2., 8, 1, 0, 1, 1, 1, 1, 1, 1)
    data += text("Walker") + text("")*3 + integer(len(vertices)) + b"".join(vertices)
    data += integer(len(indices)) + bytes(indices) + integer(0) + integer(1)
    data += text("rig") + text("") + pack("<11fB5f", .4,.6,.8,1,0,0,0,1,.1,.2,.3,1,0,0,0,0,0)
    data += pack("<bbBBB", -1,-1,0,1,0) + text("") + integer(len(indices))
    data += integer(len(joints))
    for name, x, y, parent in joints:
        data += text(name) + text("") + pack("<3fbiH3f", x, y, 0, parent, 0, 30, 0, 1, 0)
    return data + integer(0)*4
