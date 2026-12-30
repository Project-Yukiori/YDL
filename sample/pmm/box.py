def box(open_top=False):
    points = [(x,y,z) for z in (-1,1) for x,y in [(-1,-.5),(1,-.5),(1,.5),(-1,.5)]]
    faces = [(0,3,2,1), (4,5,6,7), (0,1,5,4), (0,4,7,3), (1,2,6,5)]
    if not open_top:
        faces.append((3,7,6,2))
    return ("xof 0303txt 0032\nMesh Box {\n8;\n" +
            ",\n".join(f"{x};{y};{z};" for x,y,z in points) + f";\n{len(faces)};\n" +
            ",\n".join("4;" + ",".join(map(str, f)) + ";" for f in faces) + ";\n}\n")
