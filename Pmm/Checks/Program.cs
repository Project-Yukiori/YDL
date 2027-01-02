using System.Numerics;
using Yukiori.Core;

if (args is ["--fk-pose"])
{
    FkPoseChecks.Run();
    return;
}

if (args is ["--vmd-curves", var motionPath])
{
    using var input = File.OpenRead(motionPath);
    var motion = Yukiori.Formats.VmdReader.Read(input);
    var clip = Yukiori.Application.MmdBoneMotionAdapter.Convert(motion);
    var curves = clip.Tracks.Single(t => t.BoneName == "Arm").Keys.Single(k => k.Frame == 20).Curves;
    var camera = new Yukiori.Application.RuntimeSceneTrackSampler(motion).CameraAt(10)
        ?? throw new InvalidDataException("missing camera");
    // The authored controls have x1+x2=127, so t=1/2 gives exactly half progress.
    // y1+y2=169-3i. Normalize the camera channels back to progress.
    double[] samples = [curves.X.Evaluate(.5),curves.Y.Evaluate(.5),curves.Z.Evaluate(.5),curves.Rotation.Evaluate(.5),
        camera.LookAt.X,camera.LookAt.Y/2,camera.LookAt.Z/3,camera.Angle.X,
        (-20-camera.Distance)/10,(camera.Fov-30)/20];
    for (int i=0; i<samples.Length; i++)
    {
        int channel = i<4 ? i : i-4;
        double expected = .125 + 3.0*(169-3*channel)/(8*127);
        if (!double.IsFinite(samples[i]) || Math.Abs(samples[i]-expected)>1e-6)
            throw new InvalidDataException($"sample {i}: {samples[i]} vs {expected}");
    }
    Console.WriteLine("PASS effective bone slices and camera playback at frame 10");
    return;
}

if (args is ["--groups", var portraits])
{
    PortraitChecks.Run(portraits);
    return;
}

if (args.Length != 1 || Path.Exists(args[0])) throw new ArgumentException("need new output directory");
Directory.CreateDirectory(args[0]);
var red = new Panel(Vector3.UnitX);
var blue = new Panel(Vector3.UnitZ, Reverse: true);
var green = new Panel(Vector3.UnitY, Depth: 1);
var hole = new SceneTexture("split", 4, 1, [255,255,255,0, 255,255,255,64, 255,255,255,255, 255,255,255,255]);
var r = (255,0,0);
var g = (0,255,0);
var b = (0,0,255);

foreach (bool left in new[] { true, false })
{
    // Look along +Z. A clockwise front in model XY has a geometric normal of -Z.
    // Reversing the view reverses which physical side is visible for both conventions.
    void Check(string label, Panel[] layers, (int,int,int) negativeX, (int,int,int) positiveX, bool rear = false)
    {
        var vertices = new List<SceneVertex>();
        var indices = new List<uint>();
        var materials = new List<SceneMaterial>();
        var styles = new List<OriginalStyleMaterialBinding>();
        var flags = new List<OriginalFrameMaterialFlags>();
        foreach (var layer in layers)
        {
            uint i = (uint)vertices.Count;
            foreach (var v in new Vector2[] { new(-2,-2), new(0,2), new(2,-2) })
                vertices.Add(new(new(v,layer.Depth), -Vector3.UnitZ, new(.5f + v.X/4, .5f)));
            materials.Add(new("panel",indices.Count,3,new(layer.Color,layer.Alpha),Vector3.Zero,
                layer.Color,1,layer.Mask ? 0 : -1,AlphaCutoff: layer.Mask ? .5f : 1f/255));
            styles.Add(new(Vector3.One,DoubleSided:layer.Both));
            flags.Add(new(false,false,false,SurfaceEnabled:layer.Enabled,CullTransparentSurface:layer.TransparentBoth));
            if (layer.Flat) indices.AddRange([i,i,i+2]);
            else if (layer.Reverse) indices.AddRange([i+2,i+1,i]);
            else indices.AddRange([i,i+1,i+2]);
        }
        var mesh = new SceneSnapshot(vertices.ToArray(),indices.ToArray(),materials,[hole]);
        var frame = new OriginalFrameScene(new(mesh,styles), materials: flags);
        var camera = new SceneCamera(new(0,0,rear ? 4 : -4),Vector3.Zero,Vector3.UnitY,8,.1f,100,90,left);
        var name = (left ? "lh-" : "rh-") + label;
        if (label is "near-first" or "far-first")
        {
            var rgba = Raster.DrawRgba(frame, camera with { VerticalFovDegrees = null }, 64, 64);
            int center = 4 * (32 * 64 + 32);
            if (rgba[center] != 255 || rgba[center+1] != 0 || rgba[center+2] != 0)
                throw new Exception(name + " orthographic occlusion");
        }
        var output = Raster.Draw(frame,camera,Path.Combine(args[0],name+".png"),1);
        void Pixel(int x,int y,(int,int,int) expected)
        {
            int index = (y*Raster.Width+x)*4;
            var rgb = ((int)output[index+2],(int)output[index+1],(int)output[index]);
            if (rgb != expected) throw new Exception($"{name} at {x},{y} expected {expected} got {rgb}");
        }
        for (int y=306; y<=322; y++)
        for (int x=44; x<=56; x++)
        {
            int dx = left != rear ? x : -x;
            Pixel(400-dx,y,negativeX);
            Pixel(400+dx,y,positiveX);
        }
        Pixel(400,100,(227,235,240));
        Console.WriteLine("PASS "+name);
    }

    Check("front",[red,blue],r,r);
    Check("reordered",[blue,red],r,r);
    Check("rear",[blue,red],b,b,true);
    Check("two-sided",[blue with { Both=true }],b,b);
    Check("near-first",[red,green],r,r);
    Check("far-first",[green,red],r,r);
    Check("cutout",[red with { Mask=true },green],g,r);
    Check("flat",[green,red with { Flat=true }],g,g);
    Check("disabled",[green,red with { Enabled=false }],g,g);
    Check("translucent",[green,red with { Alpha=.25f }],(64,191,0),(64,191,0));
    Check("translucent-back",[green,blue with { Alpha=.25f }],g,g);
    Check("transparent-flag",[green,blue with { Alpha=.25f,TransparentBoth=true }],(0,191,64),(0,191,64));
}

var tiles = Enumerable.Range(0, 33)
    .Select(i => new MorphSheetTileInput(i, i, $"f{i}", "test", [], 1, 1, [0, 0, 0, 255])).ToArray();
var pages = MorphSheetLabels.ComposePages(tiles, 512, 1, 64);
if (pages.Length != 2 || pages[0].TileCount != 32 || pages[1].TileCount != 1 ||
    pages.Any(page => page.Height > Raster.MaxPngDimension))
    throw new Exception("one-column morph sheet exceeded PNG dimensions");
Console.WriteLine("PASS tall morph sheet pagination");

record Panel(Vector3 Color, bool Reverse = false, float Depth = 0, bool Both = false, bool Mask = false,
    bool Flat = false, bool Enabled = true, float Alpha = 1, bool TransparentBoth = false);
