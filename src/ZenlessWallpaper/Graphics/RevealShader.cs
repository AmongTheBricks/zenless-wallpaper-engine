namespace ZenlessWallpaper.Graphics;

internal static class RevealShader
{
    internal const string Source = """
        cbuffer Params : register(b0)
        {
            float2 mousePx;
            float2 monitorPx;
            float radiusPx;
            float featherPx;
            float opacity;
            float pad;
            float4 nameRect;      // (x, y, w, h) physical px, top-left; w <= 0 = absent
            float4 factionRect;   // (x, y, w, h) physical px, top-left; w <= 0 = absent
            float4 tintColor;     // rgb tint from the character color
            float4 backgroundParams; // x = tint strength, y = tint width UV, z = enabled, w = texture available
            float4 backgroundExtra;  // x = blur radius in screen px, yzw reserved
            float4 bgGradTL;
            float4 bgGradTR;
            float4 bgGradBL;
            float4 bgGradBR;
            float4 bgParams;         // x = background mode, yzw reserved
        };

        Texture2D baseTex    : register(t0);
        Texture2D revealTex  : register(t1);
        Texture2D nameTex    : register(t2);
        Texture2D factionAltTex  : register(t3);
        Texture2D factionMainTex : register(t4);
        Texture2D backgroundTex  : register(t5);
        SamplerState samp    : register(s0);

        struct VSOut
        {
            float4 pos : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        VSOut VSMain(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
            o.uv = uv;
            return o;
        }

        float4 CompositeText(
            float4 color,
            Texture2D<float4> tex,
            float4 rect,
            float2 px)
        {
            if (rect.z <= 0.0 || rect.w <= 0.0)
            {
                return color;
            }

            int2 p = int2(px) - int2(rect.xy);
            if (p.x < 0 || p.y < 0 || p.x >= (int)rect.z || p.y >= (int)rect.w)
            {
                return color;
            }

            float4 t = tex.Load(int3(p, 0));
            // Text bitmaps are premultiplied BGRA.
            color.rgb = color.rgb * (1.0 - t.a) + t.rgb;
            return color;
        }

        float4 CompositeTextPair(
            float4 color,
            Texture2D<float4> altTex,
            Texture2D<float4> mainTex,
            float4 rect,
            float2 px,
            float blend)
        {
            if (rect.z <= 0.0 || rect.w <= 0.0)
            {
                return color;
            }

            int2 p = int2(px) - int2(rect.xy);
            if (p.x < 0 || p.y < 0 || p.x >= (int)rect.z || p.y >= (int)rect.w)
            {
                return color;
            }

            float4 alt = altTex.Load(int3(p, 0));
            float4 main = mainTex.Load(int3(p, 0));
            float4 t = lerp(alt, main, saturate(blend));
            color.rgb = color.rgb * (1.0 - t.a) + t.rgb;
            return color;
        }

        float3 SampleBackgroundBlurred(float2 uv)
        {
            float blurPx = max(backgroundExtra.x, 0.0);
            if (blurPx <= 0.001)
            {
                return backgroundTex.Sample(samp, uv).rgb;
            }

            float2 texel = blurPx / max(monitorPx, float2(1.0, 1.0));
            float3 c = backgroundTex.Sample(samp, uv).rgb * 4.0;
            c += backgroundTex.Sample(samp, uv + float2( texel.x, 0.0)).rgb * 2.0;
            c += backgroundTex.Sample(samp, uv + float2(-texel.x, 0.0)).rgb * 2.0;
            c += backgroundTex.Sample(samp, uv + float2(0.0,  texel.y)).rgb * 2.0;
            c += backgroundTex.Sample(samp, uv + float2(0.0, -texel.y)).rgb * 2.0;
            c += backgroundTex.Sample(samp, uv + float2( texel.x,  texel.y)).rgb;
            c += backgroundTex.Sample(samp, uv + float2(-texel.x,  texel.y)).rgb;
            c += backgroundTex.Sample(samp, uv + float2( texel.x, -texel.y)).rgb;
            c += backgroundTex.Sample(samp, uv + float2(-texel.x, -texel.y)).rgb;
            return c * (1.0 / 16.0);
        }

        float4 PS(VSOut i, float4 svPos : SV_Position) : SV_TARGET
        {
            float4 b = baseTex.Sample(samp, i.uv);
            float2 px = i.uv * monitorPx;
            float d = distance(px, mousePx);
            // featherPx is the blur half-width in physical px; solid inside radius-featherPx.
            float t = saturate((d - (radiusPx - featherPx)) / max(featherPx, 1e-3));
            float circle = 1.0 - (t * t * (3.0 - 2.0 * t));   // smooth S, zero slope at both ends
            circle = pow(circle, 1.35);                        // slightly more gradual than linear, reads as blur
            circle = saturate(circle * opacity);
            float revealAlpha = circle * revealTex.Sample(samp, i.uv).a;
            float4 r = revealTex.Sample(samp, i.uv);
            float3 c = lerp(b.rgb, r.rgb, revealAlpha);
            float4 color = float4(c, 1.0);

            // Static full-screen background. Independent of the cursor/reveal,
            // except that the cursor circle reveals the selected texture.
            if (backgroundParams.z > 0.5)
            {
                float3 bg = float3(0.050980392, 0.050980392, 0.050980392);
                float edge = min(i.uv.x, 1.0 - i.uv.x);
                float width = max(backgroundParams.y, 1e-4);
                float tint = 1.0 - smoothstep(0.0, width, edge);
                float3 edgeColor = tintColor.rgb * saturate(backgroundParams.x);
                bg = lerp(bg, edgeColor, tint);

                int mode = (int)bgParams.x;
                float3 inside = bg;
                if (mode == 1)
                {
                    inside = lerp(
                        bgGradTL.rgb,
                        bgGradBR.rgb,
                        (i.uv.x + i.uv.y) * 0.5);
                }
                else if (mode == 2)
                {
                    float3 top = lerp(bgGradTL.rgb, bgGradTR.rgb, i.uv.x);
                    float3 bottom = lerp(bgGradBL.rgb, bgGradBR.rgb, i.uv.x);
                    inside = lerp(top, bottom, i.uv.y);
                }
                else if (mode == 3 && backgroundParams.w > 0.5 && circle > 0.0)
                {
                    inside = SampleBackgroundBlurred(i.uv);
                }

                bg = lerp(bg, inside, circle);
                color = float4(bg, 1.0);
            }

            // Composite text after reveal/opacity math so it is never masked
            // or dimmed by the reveal effect.
            color = CompositeText(color, nameTex, nameRect, svPos.xy);
            color = CompositeTextPair(
                color,
                factionAltTex,
                factionMainTex,
                factionRect,
                svPos.xy,
                circle);
            color.a = 1.0;
            return color;
        }
        """;
}
