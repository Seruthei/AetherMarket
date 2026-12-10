using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace AetherMarket.UI;

/// <summary>AetherMarket's logo.</summary>
internal static class GilCoin
{
    private static Vector4 Hex(uint rgb) => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

    /// <summary>
    /// AetherMarket's logo: an embossed gold coin drawn with ImGui, with
    /// a radial gold gradient, dark rim, dotted inner ring and a two-tone diamond in the middle.
    /// Proportions are a 64px canvas scaled to the radius.
    /// </summary>
    public static void Draw(ImDrawListPtr dl, Vector2 c, float radius)
    {
        float s = radius / 30f;
        var light = Hex(0xFFE9A0); var mid = Hex(0xF0B429); var edge = Hex(0xB8801A);

        // Radial gradient: light spot up-left (22,20 on the 64px canvas), mid at 60%, dark at the rim.
        var hi = c + new Vector2(-10, -12) * s;
        const int steps = 14;
        for (int i = 0; i < steps; i++)
        {
            float t = i / (float)(steps - 1);                   // 0 = rim, 1 = highlight
            float r = radius * (1 - t * 0.9f);
            var center = Vector2.Lerp(c, hi, t * 0.9f);
            var col = t < 0.4f ? Vector4.Lerp(edge, mid, t / 0.4f) : Vector4.Lerp(mid, light, (t - 0.4f) / 0.6f);
            dl.AddCircleFilled(center, r, Theme.U32(col), 32);
        }
        dl.AddCircle(c, radius, Theme.U32(Hex(0x8A5D10)), 40, Math.Max(1f, 3 * s));

        // Dotted inner ring (dash 3, gap 2.4 on the original).
        float ring = 22 * s;
        int dashes = 26;
        var dash = Theme.U32(Hex(0xFFF3C4));
        for (int i = 0; i < dashes; i++)
        {
            float a0 = i * MathF.Tau / dashes, a1 = a0 + MathF.Tau / dashes * (3f / 5.4f);
            dl.AddLine(c + new Vector2(MathF.Cos(a0), MathF.Sin(a0)) * ring,
                       c + new Vector2(MathF.Cos(a1), MathF.Sin(a1)) * ring, dash, Math.Max(1f, 2 * s));
        }

        // Diamond: dark gold with a brown edge, light gold inside.
        void Diamond(float r, uint fill, uint? stroke, float w)
        {
            var top = c + new Vector2(0, -r) * s; var right = c + new Vector2(r * .75f, 0) * s;
            var bottom = c + new Vector2(0, r) * s; var left = c + new Vector2(-r * .75f, 0) * s;
            dl.AddQuadFilled(top, right, bottom, left, fill);
            if (stroke is uint st) dl.AddQuad(top, right, bottom, left, st, w);
        }
        Diamond(16, Theme.U32(Hex(0xC78D1C)), Theme.U32(Hex(0x7A5410)), Math.Max(1f, 2.5f * s));
        Diamond(10, Theme.U32(light), null, 0);
    }
}
