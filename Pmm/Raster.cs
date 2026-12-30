using System.Numerics;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;

static class Raster
{
    public const int Width = 800, Height = 600;

    public static SceneTexture Texture(string root, string name, string? expected = null)
    {
        string path = ModelTexturePath.Resolve(root, name) ?? throw new InvalidDataException("nonlocal texture");
        AssetPathSafety.RejectReparsePoints(path);
        using var file = File.OpenRead(path);
        if (expected != null)
        {
            Template.Require(Convert.ToHexString(SHA256.HashData(file)) == expected, "changed dependency");
            file.Position = 0;
        }
        Span<byte> header = stackalloc byte[18];
        file.ReadExactly(header);
        if (header[1] == 0 && header[2] == 2 && header[16] == 32 && header[17] == 8)
        {
            int width = BitConverter.ToUInt16(header[12..]), height = BitConverter.ToUInt16(header[14..]);
            if (width is < 1 or > 4096 || height is < 1 or > 4096) throw new InvalidDataException("invalid TGA dimensions");
            var rgba = new byte[width * height * 4];
            file.Position += header[0];
            for (int y = height - 1; y >= 0; y--) file.ReadExactly(rgba.AsSpan(y * width * 4, width * 4));
            for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
            return new(name, width, height, rgba);
        }
        file.Position = 0;
        var frame = BitmapDecoder.Create(file, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int w = image.PixelWidth, h = image.PixelHeight;
        var data = new byte[checked(w * h * 4)];
        image.CopyPixels(data, w * 4, 0);
        for (int i = 0; i < data.Length; i += 4) (data[i], data[i + 2]) = (data[i + 2], data[i]);
        return new(name, w, h, data);
    }

    static Vector4 Pixel(SceneTexture map, int x, int y)
    {
        x = (x + map.Width) % map.Width;
        y = (y + map.Height) % map.Height;
        int i = 4 * (y * map.Width + x);
        var b = map.Rgba;
        return new Vector4(b[i], b[i + 1], b[i + 2], b[i + 3]) / 255;
    }

    static Vector4 Sample(SceneTexture map, Vector2 uv)
    {
        float x = (uv.X - MathF.Floor(uv.X)) * map.Width - .5f, y = (uv.Y - MathF.Floor(uv.Y)) * map.Height - .5f;
        int i = (int)MathF.Floor(x), j = (int)MathF.Floor(y);
        var row0 = Vector4.Lerp(Pixel(map, i, j), Pixel(map, i + 1, j), x - i);
        var row1 = Vector4.Lerp(Pixel(map, i, j + 1), Pixel(map, i + 1, j + 1), x - i);
        return Vector4.Lerp(row0, row1, y - j);
    }

    readonly record struct Edge(long A, long B, long C)
    {
        public static Edge From(Vector3 a, Vector3 b)
        {
            long ax = (long)Math.Round(a.X * 256), ay = (long)Math.Round(a.Y * 256);
            long bx = (long)Math.Round(b.X * 256), by = (long)Math.Round(b.Y * 256);
            return new(ay - by, bx - ax, ax * by - bx * ay);
        }
        public long At(int x, int y) => A * (256L * x + 128) + B * (256L * y + 128) + C;
    }

    public static byte[] Draw(OriginalFrameScene frame, SceneCamera camera, string path, int scale)
    {
        int w = Width * scale, h = Height * scale;
        var scene = frame.Surface;
        var mesh = scene.Snapshot;
        var view = camera.ViewProjection(w, h);
        var vertices = mesh.Vertices;
        var points = new Vector3[vertices.Length];
        for (int i = 0; i < points.Length; i++)
        {
            var p = Vector4.Transform(new Vector4(vertices[i].Position, 1), view);
            if (p.W < camera.Near || p.W > camera.Far) throw new InvalidDataException("mesh crosses depth clip plane");
            points[i] = new((1 + p.X / p.W) * w * .5f, (1 - p.Y / p.W) * h * .5f, 1 / p.W);
        }
        var depth = new float[w * h];
        var colors = new Vector3[w * h];
        Array.Fill(colors, new Vector3(.89f, .92f, .94f));
        var indices = mesh.Indices;
        for (int m = 0; m < mesh.Materials.Count; m++)
        {
            var material = mesh.Materials[m];
            var style = scene.Materials[m];
            var flags = frame.Materials[m];
            if (!flags.SurfaceEnabled || material.Diffuse.W <= 0) continue;
            bool both = style.DrawsBothSides(flags, Math.Min(1, material.Diffuse.W));
            var diffuse = material.DiffuseTexture < 0 ? null : mesh.Textures[material.DiffuseTexture];
            var sphere = style.SphereTexture < 0 ? null : mesh.Textures[style.SphereTexture];
            var host = OriginalStyleMath.ResolveHostColors(material, scene.Profile);
            for (int n = material.StartIndex; n < material.StartIndex + material.IndexCount; n += 3)
            {
                int ia = (int)indices[n], ib = (int)indices[n + 1], ic = (int)indices[n + 2];
                var a = points[ia]; var b = points[ib]; var c = points[ic];
                var lo = Vector3.Min(a, Vector3.Min(b, c)); var hi = Vector3.Max(a, Vector3.Max(b, c));
                var e0 = Edge.From(b, c); var e1 = Edge.From(c, a); var e2 = Edge.From(a, b);
                long area = e0.C + e1.C + e2.C;
                // Screen Y points down. A front face has positive signed area in the
                // left-handed PMM view. A right-handed view reverses projected X.
                if (area == 0 || (!both && (area > 0) != camera.LeftHanded)) continue;
                int x0 = Math.Max(0, (int)lo.X), x1 = Math.Min(w - 1, (int)hi.X);
                int y0 = Math.Max(0, (int)lo.Y), y1 = Math.Min(h - 1, (int)hi.Y);
                var va = vertices[ia]; var vb = vertices[ib]; var vc = vertices[ic];
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float u = (float)e0.At(x, y) / area, v = (float)e1.At(x, y) / area, t = (float)e2.At(x, y) / area;
                        if (u < 0 || v < 0 || t < 0) continue;
                        int k = y * w + x;
                        u *= a.Z; v *= b.Z; t *= c.Z;
                        float z = u + v + t;
                        if (z < depth[k]) continue;
                        u /= z; v /= z; t /= z;
                        var uv = va.Uv * u + vb.Uv * v + vc.Uv * t;
                        var tex = diffuse == null ? Vector4.One : Sample(diffuse, uv);
                        if (tex.W * host.EgColor.W < material.AlphaCutoff) continue;
                        var normal = va.Normal * u + vb.Normal * v + vc.Normal * t;
                        var pos = va.Position * u + vb.Position * v + vc.Position * t;
                        var env = sphere == null ? Vector4.One : Sample(sphere, OriginalStyleMath.SphereUv(normal, scene.Profile.SphereRotation));
                        var rgba = OriginalStyleMath.EvaluateSurface(host.EgColor, host.SpecularPower, style.ToonShadowColor,
                            normal, pos, camera.Eye, mesh.LightDirection, tex, env, style.SphereMode, diffuse != null);
                        if (rgba.W <= 0) continue;
                        colors[k] = Vector3.Lerp(colors[k], new(rgba.X, rgba.Y, rgba.Z), rgba.W);
                        depth[k] = z;
                    }
            }
        }
        var output = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                var rgb = Vector3.Zero;
                for (int dy = 0; dy < scale; dy++)
                    for (int dx = 0; dx < scale; dx++)
                        rgb += colors[(y * scale + dy) * w + x * scale + dx];
                rgb = Vector3.Clamp(rgb / (scale * scale), Vector3.Zero, Vector3.One) * 255 + new Vector3(.5f);
                int k = 4 * (y * Width + x);
                output[k] = (byte)rgb.Z; output[k + 1] = (byte)rgb.Y; output[k + 2] = (byte)rgb.X; output[k + 3] = 255;
            }
        return Save(path, output);
    }

    public static byte[] Save(string path, byte[] output)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, output, Width * 4)));
        using var stream = File.Open(path, FileMode.CreateNew);
        encoder.Save(stream);
        return output;
    }
}
