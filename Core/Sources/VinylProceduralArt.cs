namespace DJstudio.Core.Sources;

/// <summary>
/// Generates high-DPI anti-aliased RGBA32 procedural textures for the expanded lyric preview
/// (banding-free Gaussian ambient glow, vinyl drop-shadow/halo, and realistic micro-grooved vinyl disc).
/// </summary>
public static class VinylProceduralArt
{
    /// <summary>White radial Gaussian glow sprite (alpha reaches exact 0 at r = 1.0, zero banding).</summary>
    public static byte[] GenerateSoftGlowRgba(int size = 128)
    {
        var rgba = new byte[size * size * 4];
        var half = (size - 1) * 0.5f;
        for (var y = 0; y < size; y++)
        {
            var dy = (y - half) / half;
            for (var x = 0; x < size; x++)
            {
                var dx = (x - half) / half;
                var r2 = dx * dx + dy * dy;
                var idx = (y * size + x) * 4;
                rgba[idx] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                if (r2 >= 1f)
                {
                    rgba[idx + 3] = 0;
                    continue;
                }
                var r = MathF.Sqrt(r2);
                var edge = 1f - r;
                // Smooth bell curve that hits exact zero at r = 1 with zero hard edge.
                var a = MathF.Exp(-r2 * 2.8f) * (edge * edge * (3f - 2f * edge));
                rgba[idx + 3] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            }
        }
        return rgba;
    }

    /// <summary>
    /// Non-rotating vinyl outer drop-shadow + translucent lavender glass halo ring.
    /// Normalized coordinates: disc rim sits at r = 0.72, glass halo outer rim at r = 0.80, shadow fades to 0 by r = 1.0.
    /// </summary>
    public static byte[] GenerateVinylShadowHaloRgba(int size = 384)
    {
        var rgba = new byte[size * size * 4];
        var half = (size - 1) * 0.5f;
        const float discR = 0.72f;
        const float haloR = 0.80f;
        var px = 1f / half;

        for (var y = 0; y < size; y++)
        {
            var ny = (y - half) / half;
            for (var x = 0; x < size; x++)
            {
                var nx = (x - half) / half;
                var r = MathF.Sqrt(nx * nx + ny * ny);

                // Soft downward-offset Gaussian drop shadow under the vinyl halo.
                var sy = ny - 0.045f;
                var sr = MathF.Sqrt(nx * nx + sy * sy);
                var shadowT = Math.Clamp((sr - haloR * 0.86f) / (0.24f), 0f, 1f);
                var shadowA = sr <= haloR * 0.86f
                    ? 0.50f
                    : 0.50f * MathF.Exp(-shadowT * shadowT * 4.2f) * (1f - shadowT);
                // Fade shadow cleanly to zero before texture edge.
                var borderFade = 1f - SmoothStep(0.92f, 1.0f, r);
                shadowA *= borderFade;

                // Translucent lavender glass halo ring (0.70..0.80) + crisp AA 1.5px rim at haloR.
                var insideHalo = 1f - SmoothStep(haloR - px * 1.5f, haloR + px * 1.5f, r);
                var haloFillA = insideHalo * 0.075f;
                var haloRimDist = MathF.Abs(r - haloR);
                var haloRimA = (1f - SmoothStep(px * 0.8f, px * 2.4f, haloRimDist)) * 0.22f;

                // Subtle inner ambient rim glow right around discR.
                var innerGlow = MathF.Exp(-MathF.Pow((r - discR) / 0.045f, 2f)) * 0.09f;

                // Composite shadow (black) under lavender halo (156, 138, 255).
                var lavA = Math.Clamp(haloFillA + haloRimA + innerGlow, 0f, 1f);
                var outA = lavA + shadowA * (1f - lavA);
                var idx = (y * size + x) * 4;
                if (outA <= 0.001f)
                {
                    rgba[idx + 3] = 0;
                    continue;
                }
                // Straight alpha RGBA output.
                var w = lavA / outA;
                rgba[idx] = (byte)Math.Clamp((int)MathF.Round(156f * w), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp((int)MathF.Round(138f * w), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp((int)MathF.Round(255f * w), 0, 255);
                rgba[idx + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
            }
        }
        return rgba;
    }

    /// <summary>
    /// High-DPI rotating black vinyl disc (r = 0..0.985 with smooth AA rim, zero center hole)
    /// featuring fine realistic micro-grooves, subtle tonal bands, and dual conic specular reflections.
    /// </summary>
    public static byte[] GenerateVinylDiscRgba(int size = 512)
    {
        var rgba = new byte[size * size * 4];
        var half = (size - 1) * 0.5f;
        const float outerR = 0.985f;
        const float coverRimR = 0.635f;
        var px = 1f / half;

        for (var y = 0; y < size; y++)
        {
            var ny = (y - half) / half;
            for (var x = 0; x < size; x++)
            {
                var nx = (x - half) / half;
                var r = MathF.Sqrt(nx * nx + ny * ny);
                var idx = (y * size + x) * 4;
                var edgeAlpha = 1f - SmoothStep(outerR - px * 1.8f, outerR + px * 1.2f, r);
                if (edgeAlpha <= 0.001f)
                {
                    rgba[idx + 3] = 0;
                    continue;
                }

                // Base deep matte-black vinyl color (#101014).
                float cr = 16f, cg = 16f, cb = 20f;

                if (r > coverRimR)
                {
                    var grooveBand = SmoothStep(coverRimR + 0.015f, coverRimR + 0.045f, r) *
                                     (1f - SmoothStep(outerR - 0.045f, outerR - 0.015f, r));

                    // Fine micro-grooves + broader vinyl track sheen bands.
                    var fine = 0.5f + 0.5f * MathF.Sin(r * 215f);
                    var mid = 0.5f + 0.5f * MathF.Sin(r * 58f + 1.1f);
                    var grooveLift = (fine * 5.5f + mid * 4.5f) * grooveBand;
                    cr += grooveLift * 0.92f;
                    cg += grooveLift * 0.90f;
                    cb += grooveLift * 1.12f;

                    // Dual opposite conic-gradient specular light reflections (lavender + cool white).
                    var angle = MathF.Atan2(ny, nx);
                    var d1 = WrapAngleDelta(angle - 0.65f);
                    var d2 = WrapAngleDelta(angle - (0.65f + MathF.PI));
                    var sheen1 = MathF.Exp(-(d1 * d1) / 0.14f) * grooveBand;
                    var sheen2 = MathF.Exp(-(d2 * d2) / 0.12f) * grooveBand;

                    // Lavender reflection (matches DJstudio highlight #9C8AFF).
                    cr += sheen1 * 34f + sheen2 * 18f;
                    cg += sheen1 * 28f + sheen2 * 18f;
                    cb += sheen1 * 58f + sheen2 * 24f;

                    // Subtle outer beveled vinyl rim highlight.
                    var rimGlow = MathF.Exp(-MathF.Pow((r - (outerR - 0.008f)) / 0.014f, 2f));
                    cr += rimGlow * 32f;
                    cg += rimGlow * 30f;
                    cb += rimGlow * 46f;
                }

                // Crisp dark collar + subtle lavender sheen right outside the circular cover boundary.
                var collar = MathF.Exp(-MathF.Pow((r - (coverRimR + 0.006f)) / 0.010f, 2f));
                cr += collar * 18f;
                cg += collar * 16f;
                cb += collar * 30f;

                rgba[idx] = (byte)Math.Clamp((int)MathF.Round(cr), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp((int)MathF.Round(cg), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp((int)MathF.Round(cb), 0, 255);
                rgba[idx + 3] = (byte)Math.Clamp((int)MathF.Round(edgeAlpha * 255f), 0, 255);
            }
        }
        return rgba;
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float WrapAngleDelta(float a)
    {
        while (a > MathF.PI) a -= MathF.Tau;
        while (a < -MathF.PI) a += MathF.Tau;
        return a;
    }
}
