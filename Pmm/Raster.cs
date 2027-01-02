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
    private const long MaxTextureFileBytes = 128L * 1024 * 1024;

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
        long length = file.Length;
        if (length == 0) throw new InvalidDataException("empty texture");
        if (length > MaxTextureFileBytes) throw new InvalidDataException("texture file too large");
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);

        if (!HasKnownNonTgaMagic(bytes))
        {
            bool isTgaExt = Path.GetExtension(name).Equals(".tga", StringComparison.OrdinalIgnoreCase);
            if (isTgaExt || LooksLikeTgaHeader(bytes))
                return DecodeTga(name, bytes);
        }

        using var ms = new MemoryStream(bytes, writable: false);
        var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        int w = frame.PixelWidth, h = frame.PixelHeight;
        if (w is < 1 or > 4096 || h is < 1 or > 4096) throw new InvalidDataException("invalid texture dimensions");
        var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var data = new byte[checked(w * h * 4)];
        image.CopyPixels(data, w * 4, 0);
        for (int i = 0; i < data.Length; i += 4) (data[i], data[i + 2]) = (data[i + 2], data[i]);
        return new(name, w, h, data);
    }

    static bool HasKnownNonTgaMagic(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 4)
        {
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true; // PNG
            if (b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x38) return true; // GIF8
            if (b[0] == 0x49 && b[1] == 0x49 && b[2] == 0x2A && b[3] == 0x00) return true; // TIFF LE
            if (b[0] == 0x4D && b[1] == 0x4D && b[2] == 0x00 && b[3] == 0x2A) return true; // TIFF BE
        }
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true; // JPEG
        if (b.Length >= 2 && b[0] == 0x42 && b[1] == 0x4D) return true; // BMP
        return false;
    }

    static bool LooksLikeTgaHeader(ReadOnlySpan<byte> h)
    {
        if (h.Length < 18) return false;
        byte colorMapType = h[1];
        byte imageType = h[2];
        if (colorMapType is not (0 or 1)) return false;
        if (imageType is not (1 or 2 or 3 or 9 or 10 or 11)) return false;
        int width = BitConverter.ToUInt16(h[12..]);
        int height = BitConverter.ToUInt16(h[14..]);
        if (width is < 1 or > 4096 || height is < 1 or > 4096) return false;
        byte bpp = h[16];
        byte desc = h[17];
        if ((desc & 0xC0) != 0) return false;
        bool indexed = imageType is 1 or 9;
        bool trueColor = imageType is 2 or 10;
        bool gray = imageType is 3 or 11;
        if (indexed)
        {
            int cmOrigin = BitConverter.ToUInt16(h[3..]);
            int cmLength = BitConverter.ToUInt16(h[5..]);
            byte cmDepth = h[7];
            return colorMapType == 1 && bpp == 8 && cmOrigin == 0 && cmLength > 0 && cmDepth is 24 or 32;
        }
        if (trueColor) return bpp is 24 or 32;
        if (gray) return bpp == 8;
        return false;
    }

    static SceneTexture DecodeTga(string name, byte[] bytes)
    {
        if (bytes.Length < 18) throw new InvalidDataException("truncated TGA header");
        int idLength = bytes[0];
        byte colorMapType = bytes[1];
        byte imageType = bytes[2];
        int cmOrigin = BitConverter.ToUInt16(bytes, 3);
        int cmLength = BitConverter.ToUInt16(bytes, 5);
        byte cmDepth = bytes[7];
        int width = BitConverter.ToUInt16(bytes, 12);
        int height = BitConverter.ToUInt16(bytes, 14);
        byte bpp = bytes[16];
        byte descriptor = bytes[17];

        if (width is < 1 or > 4096 || height is < 1 or > 4096)
            throw new InvalidDataException("invalid TGA dimensions");
        if ((descriptor & 0xC0) != 0)
            throw new InvalidDataException("interleaved TGA is not supported");
        if (colorMapType is not (0 or 1))
            throw new InvalidDataException("unsupported TGA color map type");

        bool indexed = imageType is 1 or 9;
        bool trueColor = imageType is 2 or 10;
        bool gray = imageType is 3 or 11;
        bool rle = imageType is 9 or 10 or 11;
        if (!indexed && !trueColor && !gray)
            throw new InvalidDataException("unsupported TGA image type");
        if (gray && bpp != 8)
            throw new InvalidDataException("unsupported TGA grayscale bit depth");
        if (trueColor && bpp is not (24 or 32))
            throw new InvalidDataException("unsupported TGA truecolor bit depth");
        if (indexed && (colorMapType != 1 || bpp != 8 || cmOrigin != 0 || cmLength == 0 || cmDepth is not (24 or 32)))
            throw new InvalidDataException("unsupported TGA color map format");

        int offset = 18 + idLength;
        if (offset > bytes.Length)
            throw new InvalidDataException("truncated TGA image ID");

        int cmOffset = offset;
        int cmEntryBytes = 0;
        if (colorMapType == 1)
        {
            if (cmLength > 0 && cmDepth is not (15 or 16 or 24 or 32))
                throw new InvalidDataException("unsupported TGA color map entry depth");
            cmEntryBytes = (cmDepth + 7) / 8;
            long cmBytes = (long)cmLength * cmEntryBytes;
            if (bytes.Length - offset < cmBytes)
                throw new InvalidDataException("truncated TGA color map");
            offset += (int)cmBytes;
        }

        int bytesPerPixel = bpp / 8;
        bool rightToLeft = (descriptor & 0x10) != 0;
        bool topToBottom = (descriptor & 0x20) != 0;
        bool checkZeroAlpha = !indexed && bpp == 32 && (descriptor & 0x0F) == 0;
        var rgba = new byte[checked(width * height * 4)];
        bool hasNonZeroAlpha = false, hasNonZeroRgb = false;

        (byte R, byte G, byte B, byte A) ReadPixel(int src)
        {
            if (gray)
            {
                byte v = bytes[src];
                return (v, v, v, 255);
            }
            if (trueColor)
            {
                byte b = bytes[src], g = bytes[src + 1], r = bytes[src + 2];
                byte a = bytesPerPixel == 4 ? bytes[src + 3] : (byte)255;
                return (r, g, b, a);
            }
            int idx = bytes[src];
            if (idx >= cmLength) throw new InvalidDataException("TGA color map index out of range");
            int cm = cmOffset + idx * cmEntryBytes;
            byte cb = bytes[cm], cg = bytes[cm + 1], cr = bytes[cm + 2];
            byte ca = cmEntryBytes == 4 ? bytes[cm + 3] : (byte)255;
            return (cr, cg, cb, ca);
        }

        void WritePixel(int row, int col, byte r, byte g, byte b, byte a)
        {
            int dstY = topToBottom ? row : height - 1 - row;
            int dstX = rightToLeft ? width - 1 - col : col;
            int dst = (dstY * width + dstX) * 4;
            rgba[dst] = r;
            rgba[dst + 1] = g;
            rgba[dst + 2] = b;
            rgba[dst + 3] = a;
            if (checkZeroAlpha)
            {
                hasNonZeroAlpha |= a != 0;
                hasNonZeroRgb |= (r | g | b) != 0;
            }
        }

        if (!rle)
        {
            long expectedBytes = (long)width * height * bytesPerPixel;
            if (bytes.Length - offset < expectedBytes)
                throw new InvalidDataException("truncated TGA pixel data");
            for (int row = 0; row < height; row++)
            {
                for (int col = 0; col < width; col++)
                {
                    var (r, g, b, a) = ReadPixel(offset);
                    offset += bytesPerPixel;
                    WritePixel(row, col, r, g, b, a);
                }
            }
        }
        else
        {
            for (int row = 0; row < height; row++)
            {
                int col = 0;
                while (col < width)
                {
                    if (offset >= bytes.Length)
                        throw new InvalidDataException("truncated TGA RLE packet");
                    byte packet = bytes[offset++];
                    int count = (packet & 0x7F) + 1;
                    int remaining = width - col;
                    if (count > remaining)
                        throw new InvalidDataException("TGA RLE packet crosses row boundary");
                    if ((packet & 0x80) != 0)
                    {
                        if (bytes.Length - offset < bytesPerPixel)
                            throw new InvalidDataException("truncated TGA RLE pixel");
                        var (r, g, b, a) = ReadPixel(offset);
                        offset += bytesPerPixel;
                        for (int k = 0; k < count; k++)
                            WritePixel(row, col + k, r, g, b, a);
                        col += count;
                    }
                    else
                    {
                        long needed = (long)count * bytesPerPixel;
                        if (bytes.Length - offset < needed)
                            throw new InvalidDataException("truncated TGA RLE raw pixels");
                        for (int k = 0; k < count; k++)
                        {
                            var (r, g, b, a) = ReadPixel(offset);
                            offset += bytesPerPixel;
                            WritePixel(row, col + k, r, g, b, a);
                        }
                        col += count;
                    }
                }
            }
        }

        if (checkZeroAlpha && !hasNonZeroAlpha && hasNonZeroRgb)
        {
            for (int i = 3; i < rgba.Length; i += 4)
                rgba[i] = 255;
        }
        return new(name, width, height, rgba);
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

    internal const int MaxPngDimension = 16384;

    internal static byte[] DrawRgba(OriginalFrameScene frame, SceneCamera camera, int width, int height, int scale = 1)
    {
        Template.Require(width is >= 1 and <= 4096 && height is >= 1 and <= 4096 && scale is >= 1 and <= 4,
            "invalid raster dimensions");
        int w = checked(width * scale), h = checked(height * scale);
        var scene = frame.Surface;
        var mesh = scene.Snapshot;
        var view = camera.ViewProjection(w, h);
        var vertices = mesh.Vertices;
        var points = new Vector3[vertices.Length];
        var valid = new bool[vertices.Length];
        for (int i = 0; i < points.Length; i++)
        {
            var p = Vector4.Transform(new Vector4(vertices[i].Position, 1), view);
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.W) || !float.IsFinite(p.Z)
                || (camera.VerticalFovDegrees == null ? p.Z is < 0 or > 1 : p.W <= camera.Near || p.W > camera.Far))
                continue;
            float sx = (1 + p.X / p.W) * w * .5f;
            float sy = (1 - p.Y / p.W) * h * .5f;
            if (!float.IsFinite(sx) || !float.IsFinite(sy) || MathF.Abs(sx) > 1_000_000f || MathF.Abs(sy) > 1_000_000f)
                continue;
            // Orthographic W is constant. Reverse normalized depth for the same near-wins test.
            points[i] = new(sx, sy, camera.VerticalFovDegrees == null ? 1 - p.Z : 1 / p.W);
            valid[i] = true;
        }
        var depth = new float[checked(w * h)];
        var colors = new Vector3[checked(w * h)];
        var bg = frame.Options?.BackgroundColor is { } bgColor
            ? new Vector3(bgColor.X, bgColor.Y, bgColor.Z)
            : new Vector3(.89f, .92f, .94f);
        Array.Fill(colors, bg);
        var indices = mesh.Indices;
        for (int m = 0; m < mesh.Materials.Count; m++)
        {
            var material = mesh.Materials[m];
            var style = scene.Materials[m];
            var flags = frame.Materials[m];
            if (!flags.SurfaceEnabled || material.Diffuse.W <= 0) continue;
            bool both = style.DrawsBothSides(flags, Math.Min(1, material.Diffuse.W));
            var diffuse = material.DiffuseTexture < 0 || material.DiffuseTexture >= mesh.Textures.Count
                ? null : mesh.Textures[material.DiffuseTexture];
            var sphere = style.SphereTexture < 0 || style.SphereTexture >= mesh.Textures.Count
                ? null : mesh.Textures[style.SphereTexture];
            var host = OriginalStyleMath.ResolveHostColors(material, scene.Profile);
            for (int n = material.StartIndex; n < material.StartIndex + material.IndexCount; n += 3)
            {
                int ia = (int)indices[n], ib = (int)indices[n + 1], ic = (int)indices[n + 2];
                if (!valid[ia] || !valid[ib] || !valid[ic]) continue;
                var a = points[ia]; var b = points[ib]; var c = points[ic];
                var lo = Vector3.Min(a, Vector3.Min(b, c)); var hi = Vector3.Max(a, Vector3.Max(b, c));
                if (hi.X < 0 || lo.X >= w || hi.Y < 0 || lo.Y >= h) continue;
                var e0 = Edge.From(b, c); var e1 = Edge.From(c, a); var e2 = Edge.From(a, b);
                long area = e0.C + e1.C + e2.C;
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
                        float z = u * a.Z + v * b.Z + t * c.Z;
                        if (z < depth[k]) continue;
                        if (camera.VerticalFovDegrees != null)
                        {
                            u = u * a.Z / z; v = v * b.Z / z; t = t * c.Z / z;
                        }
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
        var output = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var rgb = Vector3.Zero;
                for (int dy = 0; dy < scale; dy++)
                    for (int dx = 0; dx < scale; dx++)
                        rgb += colors[(y * scale + dy) * w + x * scale + dx];
                rgb = Vector3.Clamp(rgb / (scale * scale), Vector3.Zero, Vector3.One) * 255 + new Vector3(.5f);
                int k = 4 * (y * width + x);
                output[k] = (byte)rgb.X; output[k + 1] = (byte)rgb.Y; output[k + 2] = (byte)rgb.Z; output[k + 3] = 255;
            }
        return output;
    }

    internal static void SaveRgbaPngAtomic(string path, int width, int height, ReadOnlySpan<byte> rgba)
    {
        Template.Require(width > 0 && height > 0 && width <= MaxPngDimension && height <= MaxPngDimension
            && rgba.Length == checked(width * height * 4), "invalid RGBA image buffer");
        string fullPath = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(fullPath) ?? throw new InvalidDataException("invalid output path");
        Template.Require(Directory.Exists(dir), "output directory does not exist");
        AssetPathSafety.RejectReparsePoints(dir);
        AssetPathSafety.RejectReparsePoints(fullPath);
        Template.Require(!Path.Exists(fullPath), "destination exists");

        var bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i];
            bgra[i + 3] = rgba[i + 3];
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4)));
        string temp = Path.Combine(dir, ".ydl-png-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
                stream.Flush(true);
            }
            AssetPathSafety.RejectReparsePoints(dir);
            AssetPathSafety.RejectReparsePoints(fullPath);
            Template.Require(!Path.Exists(fullPath), "destination exists");
            File.Move(temp, fullPath, overwrite: false);
        }
        finally
        {
            if (File.Exists(temp))
                try { File.Delete(temp); } catch { }
        }
    }
}
