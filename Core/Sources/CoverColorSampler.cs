using System.Numerics;
using System.Runtime.InteropServices;

namespace DJstudio.Core.Sources;

/// <summary>
/// Extracts a dominant ambient RGB tint and a smooth Gaussian-blurred dark ambient backdrop
/// from JPEG/PNG/BMP album art using Windows GDI+ and fast multi-pass separable blur.
/// </summary>
public static class CoverColorSampler
{
    private const int PixelFormat32bppArgb = 0x26200A;
    private const uint ImageLockModeRead = 1;
    private const int InterpolationModeHighQualityBilinear = 6;

    private static readonly Lazy<bool> GdiPlusReady = new(() =>
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var input = new GdiplusStartupInput { GdiplusVersion = 1 };
            return GdiplusStartup(out _, ref input, nint.Zero) == 0;
        }
        catch (Exception) { return false; }
    });

    public static Vector4? SampleAmbientColor(byte[]? imageBytes) =>
        SampleAndBlur(imageBytes, blurSize: 0).Ambient;

    /// <summary>
    /// Decodes the image once via GDI+, computes a saturation-weighted ambient accent color,
    /// and optionally produces a smoothly blurred dark-blended RGBA32 backdrop texture.
    /// </summary>
    public static (Vector4? Ambient, byte[]? BlurredRgba, int BlurSize) SampleAndBlur(byte[]? imageBytes, int blurSize = 96)
    {
        if (imageBytes is not { Length: > 0 } || !GdiPlusReady.Value) return default;
        nint stream = nint.Zero;
        nint source = nint.Zero;
        nint scaled = nint.Zero;
        nint graphics = nint.Zero;
        var locked = false;
        var lockData = default(GpBitmapData);
        try
        {
            stream = SHCreateMemStream(imageBytes, (uint)imageBytes.Length);
            if (stream == nint.Zero) return default;
            if (GdipCreateBitmapFromStream(stream, out source) != 0 || source == nint.Zero) return default;
            if (GdipGetImageWidth(source, out var width) != 0 || GdipGetImageHeight(source, out var height) != 0 ||
                width == 0 || height == 0)
                return default;

            var targetSize = blurSize >= 16 ? Math.Clamp(blurSize, 16, 160) : 32;
            if (GdipCreateBitmapFromScan0(targetSize, targetSize, 0, PixelFormat32bppArgb, nint.Zero, out scaled) != 0 || scaled == nint.Zero)
                return default;
            if (GdipGetImageGraphicsContext(scaled, out graphics) != 0 || graphics == nint.Zero)
                return default;
            _ = GdipSetInterpolationMode(graphics, InterpolationModeHighQualityBilinear);
            if (GdipDrawImageRectI(graphics, source, 0, 0, targetSize, targetSize) != 0)
                return default;

            var rect = new GpRect { X = 0, Y = 0, Width = targetSize, Height = targetSize };
            if (GdipBitmapLockBits(scaled, ref rect, ImageLockModeRead, PixelFormat32bppArgb, ref lockData) != 0 || lockData.Scan0 == nint.Zero)
                return default;
            locked = true;

            var stride = Math.Abs(lockData.Stride);
            var raw = new byte[stride * targetSize];
            Marshal.Copy(lockData.Scan0, raw, 0, raw.Length);

            var ambient = ComputeAmbientFromBgra(raw, targetSize, targetSize, stride);
            if (blurSize < 16)
                return (ambient, null, 0);

            var blurred = BuildBlurredDarkBackdropRgba(raw, targetSize, stride);
            return (ambient, blurred, targetSize);
        }
        catch (Exception) { return default; }
        finally
        {
            if (locked && scaled != nint.Zero) GdipBitmapUnlockBits(scaled, ref lockData);
            if (graphics != nint.Zero) GdipDeleteGraphics(graphics);
            if (scaled != nint.Zero) GdipDisposeImage(scaled);
            if (source != nint.Zero) GdipDisposeImage(source);
            if (stream != nint.Zero) Marshal.Release(stream);
        }
    }

    private static Vector4? ComputeAmbientFromBgra(byte[] bgra, int width, int height, int stride)
    {
        double sumR = 0, sumG = 0, sumB = 0, sumW = 0;
        var step = Math.Max(1, width / 12);
        for (var y = 0; y < height; y += step)
        {
            var row = y * stride;
            for (var x = 0; x < width; x += step)
            {
                var i = row + x * 4;
                var a = bgra[i + 3] / 255f;
                if (a < 0.5f) continue;
                var b = bgra[i] / 255f;
                var g = bgra[i + 1] / 255f;
                var r = bgra[i + 2] / 255f;
                var max = MathF.Max(r, MathF.Max(g, b));
                var min = MathF.Min(r, MathF.Min(g, b));
                var sat = max - min;
                var lum = (max + min) * 0.5f;
                var lumFactor = lum < 0.08f ? 0.15f : lum > 0.94f ? 0.2f : 1f;
                var weight = (0.12f + sat * sat * 5.0f) * lumFactor;
                sumR += r * weight;
                sumG += g * weight;
                sumB += b * weight;
                sumW += weight;
            }
        }
        if (sumW <= 0.001) return null;

        var avgR = (float)(sumR / sumW);
        var avgG = (float)(sumG / sumW);
        var avgB = (float)(sumB / sumW);
        var peak = MathF.Max(avgR, MathF.Max(avgG, avgB));
        if (peak > 0.001f && peak < 0.42f)
        {
            var boost = 0.42f / peak;
            avgR = MathF.Min(1f, avgR * boost);
            avgG = MathF.Min(1f, avgG * boost);
            avgB = MathF.Min(1f, avgB * boost);
        }
        return new Vector4(Math.Clamp(avgR, 0.05f, 0.95f), Math.Clamp(avgG, 0.05f, 0.95f), Math.Clamp(avgB, 0.05f, 0.95f), 1f);
    }

    private static byte[] BuildBlurredDarkBackdropRgba(byte[] bgra, int size, int stride)
    {
        var count = size * size;
        var r = new float[count];
        var g = new float[count];
        var b = new float[count];
        var tmp = new float[count];

        for (var y = 0; y < size; y++)
        {
            var srcRow = y * stride;
            var dstRow = y * size;
            for (var x = 0; x < size; x++)
            {
                var si = srcRow + x * 4;
                var di = dstRow + x;
                b[di] = bgra[si] / 255f;
                g[di] = bgra[si + 1] / 255f;
                r[di] = bgra[si + 2] / 255f;
            }
        }

        // 3-pass separable box blur approximates a wide, silky Gaussian blur with zero banding.
        var radius = Math.Max(4, size / 8);
        for (var pass = 0; pass < 3; pass++)
        {
            BoxBlurChannel(r, tmp, size, radius);
            BoxBlurChannel(g, tmp, size, radius);
            BoxBlurChannel(b, tmp, size, radius);
        }

        // Blend smoothly into DJstudio Brio Dark card surface (#1F1F24 -> #232329) so white lyrics pop crisply.
        const float baseR = 0x21 / 255f;
        const float baseG = 0x20 / 255f;
        const float baseB = 0x28 / 255f;
        var rgba = new byte[count * 4];
        for (var y = 0; y < size; y++)
        {
            // Gentle vertical vignette toward the bottom player card for seamless integration.
            var vy = (float)y / Math.Max(1, size - 1);
            var colorStrength = float.Lerp(0.46f, 0.24f, vy * vy);
            var row = y * size;
            for (var x = 0; x < size; x++)
            {
                var di = row + x;
                // Mild saturation boost before dark blending so muted covers still cast warm atmosphere.
                var lum = r[di] * 0.299f + g[di] * 0.587f + b[di] * 0.114f;
                var sr = Math.Clamp(lum + (r[di] - lum) * 1.28f, 0f, 1f);
                var sg = Math.Clamp(lum + (g[di] - lum) * 1.28f, 0f, 1f);
                var sb = Math.Clamp(lum + (b[di] - lum) * 1.28f, 0f, 1f);

                var outR = float.Lerp(baseR, sr * 0.58f, colorStrength);
                var outG = float.Lerp(baseG, sg * 0.58f, colorStrength);
                var outB = float.Lerp(baseB, sb * 0.58f, colorStrength);

                var oi = di * 4;
                rgba[oi] = (byte)Math.Clamp((int)MathF.Round(outR * 255f), 0, 255);
                rgba[oi + 1] = (byte)Math.Clamp((int)MathF.Round(outG * 255f), 0, 255);
                rgba[oi + 2] = (byte)Math.Clamp((int)MathF.Round(outB * 255f), 0, 255);
                rgba[oi + 3] = 255;
            }
        }
        return rgba;
    }

    private static void BoxBlurChannel(float[] data, float[] tmp, int size, int radius)
    {
        var inv = 1f / (radius * 2 + 1);
        // Horizontal pass.
        for (var y = 0; y < size; y++)
        {
            var row = y * size;
            var acc = data[row] * (radius + 1);
            for (var k = 1; k <= radius; k++)
                acc += data[row + Math.Min(k, size - 1)];
            for (var x = 0; x < size; x++)
            {
                tmp[row + x] = acc * inv;
                var addX = Math.Min(x + radius + 1, size - 1);
                var subX = Math.Max(x - radius, 0);
                acc += data[row + addX] - data[row + subX];
            }
        }
        // Vertical pass.
        for (var x = 0; x < size; x++)
        {
            var acc = tmp[x] * (radius + 1);
            for (var k = 1; k <= radius; k++)
                acc += tmp[Math.Min(k, size - 1) * size + x];
            for (var y = 0; y < size; y++)
            {
                data[y * size + x] = acc * inv;
                var addY = Math.Min(y + radius + 1, size - 1);
                var subY = Math.Max(y - radius, 0);
                acc += tmp[addY * size + x] - tmp[subY * size + x];
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GpRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GpBitmapData
    {
        public uint Width;
        public uint Height;
        public int Stride;
        public int PixelFormat;
        public nint Scan0;
        public nuint Reserved;
    }

    [DllImport("shlwapi.dll")]
    private static extern nint SHCreateMemStream(byte[] pInit, uint cbInit);

    [DllImport("gdiplus.dll")]
    private static extern int GdiplusStartup(out nuint token, ref GdiplusStartupInput input, nint output);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromStream(nint stream, out nint bitmap);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSetInterpolationMode(nint graphics, int interpolationMode);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDrawImageRectI(nint graphics, nint image, int x, int y, int width, int height);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeleteGraphics(nint graphics);

    [DllImport("gdiplus.dll")]
    private static extern int GdipBitmapLockBits(nint bitmap, ref GpRect rect, uint flags, int format, ref GpBitmapData lockedBitmapData);

    [DllImport("gdiplus.dll")]
    private static extern int GdipBitmapUnlockBits(nint bitmap, ref GpBitmapData lockedBitmapData);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageWidth(nint image, out uint width);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageHeight(nint image, out uint height);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDisposeImage(nint image);
}
