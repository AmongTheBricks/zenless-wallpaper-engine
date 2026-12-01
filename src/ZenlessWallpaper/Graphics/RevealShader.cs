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
            float hasCharacterFlag; // 1 = a real image-c0.png character sprite is loaded
            float4 nameRect;      // (x, y, w, h) physical px, top-left; w <= 0 = absent
            float4 factionRect;   // (x, y, w, h) physical px, top-left; w <= 0 = absent
            float4 tintColor;     // rgb tint from the character color
            float4 backgroundParams; // x = tint strength, y = tint width UV, z = enabled, w = texture available
            float4 backgroundExtra;  // x = blur radius in screen px, y = texture width px, z = texture height px, w reserved
            float4 bgGradTL;
            float4 bgGradTR;
            float4 bgGradBL;
            float4 bgGradBR;
            float4 bgParams;         // x = background mode, y = sprite texture width px,
                                     // z = sprite texture height px, w = 1 = image-c3.png available
            float4 scrollParams;     // x = name phase px, y = gap px, z = enabled, w = faction phase px
            float4 nameGrad0;        // name gradient start, straight RGBA
            float4 nameGrad1;        // name gradient end, straight RGBA
            float4 altGrad0;         // faction-alt gradient start, straight RGBA
            float4 altGrad1;         // faction-alt gradient end, straight RGBA
            float4 mainGrad0;        // faction-main gradient start, straight RGBA
            float4 mainGrad1;        // faction-main gradient end, straight RGBA
            float4 textGradParams;   // x/y/z = name/alt/main mode (0 solid, 1 horizontal, 2 diagonal), w = transition blend
            float4 layerParams;      // x = front layer (0/1/2), y = back layer (0/1/2),
                                     // z = mindscape texture width px, w = mindscape texture height px
            float4 layerAvail;       // x/y/z = image-c0/image-c3/image-c6 sprite available, w = mindscape texture available
        };

        Texture2D baseTex    : register(t0);
        Texture2D revealTex  : register(t1);
        Texture2D nameTex    : register(t2);
        Texture2D factionAltTex  : register(t3);
        Texture2D factionMainTex : register(t4);
        Texture2D backgroundTex  : register(t5);
        Texture2D<float4> c6Tex   : register(t6);
        Texture2D<float4> transitionTex : register(t7);
        Texture2D<float4> mindscapeTex  : register(t8);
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

        // Resolves the scrolled sample column for one text line. The helper
        // keeps the integer tex.Load path (no sampler/UV) and never divides
        // when the strip or period is degenerate.
        bool ResolveScrolledSample(
            float4 rect,
            float2 px,
            float phasePx,
            float shiftSign,
            out int2 sampleCoord)
        {
            sampleCoord = int2(0, 0);

            if (rect.z < 1.0 || (rect.z + scrollParams.y) < 1.0)
            {
                return false;
            }

            int pixelX = int2(px).x;
            int localY = int2(px).y - (int)rect.y;
            float period = rect.z + scrollParams.y;

            // Texture column T is displayed at screen x =
            // T + rect.x - shiftSign * phase. The gap after the strip is
            // [rect.z, period); gap pixels fall through to the background.
            float u0 = (float)pixelX - rect.x + shiftSign * phasePx;
            float u = u0 - floor(u0 / period) * period; // always [0, period)

            if (u >= rect.z)
            {
                return false;
            }

            if (localY < 0 || localY >= (int)rect.w)
            {
                return false;
            }

            sampleCoord = int2((int)floor(u), localY);
            return true;
        }

        // Colorizes a white premultiplied text texel from its screen position.
        // The gradient is anchored to the monitor: horizontal runs across the
        // monitor width, diagonal across width+height. Glyphs therefore slide
        // through a fixed gradient instead of carrying it along.
        float4 ApplyScreenGradient(
            float4 texel,
            float4 c0,
            float4 c1,
            float mode,
            float2 screenPx,
            float2 monitorPx)
        {
            if (mode < 0.5)
            {
                return float4(c0.rgb * texel.a * c0.a, texel.a * c0.a);
            }

            float t = mode < 1.5
                ? screenPx.x / max(monitorPx.x, 1.0)
                : (screenPx.x + screenPx.y) / max(monitorPx.x + monitorPx.y, 1.0);
            float4 g = lerp(c0, c1, saturate(t));
            return float4(g.rgb * texel.a * g.a, texel.a * g.a);
        }

        float4 CompositeText(
            float4 color,
            Texture2D<float4> tex,
            float4 rect,
            float2 px,
            float phasePx,
            float shiftSign)
        {
            if (rect.z <= 0.0 || rect.w <= 0.0)
            {
                return color;
            }

            if (scrollParams.z < 0.5)
            {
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

            int2 sampleCoord;
            if (!ResolveScrolledSample(rect, px, phasePx, shiftSign, sampleCoord))
            {
                return color;
            }

            float4 scrolled = tex.Load(int3(sampleCoord, 0));
            if (scrollParams.z >= 0.5)
            {
                scrolled = ApplyScreenGradient(
                    scrolled,
                    nameGrad0,
                    nameGrad1,
                    textGradParams.x,
                    px,
                    monitorPx);
            }

            color.rgb = color.rgb * (1.0 - scrolled.a) + scrolled.rgb;
            return color;
        }

        float4 CompositeTextPair(
            float4 color,
            Texture2D<float4> altTex,
            Texture2D<float4> mainTex,
            float4 rect,
            float2 px,
            float blend,
            float phasePx,
            float shiftSign)
        {
            if (rect.z <= 0.0 || rect.w <= 0.0)
            {
                return color;
            }

            if (scrollParams.z < 0.5)
            {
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

            int2 sampleCoord;
            if (!ResolveScrolledSample(rect, px, phasePx, shiftSign, sampleCoord))
            {
                return color;
            }

            // Both faction textures use the same wrapped column so the
            // alt-to-main circle blend stays aligned while scrolling. Clamp
            // per texture: rect.z is max(altWidth, mainWidth), so the narrower
            // strip must not be sampled past its own dimensions.
            uint aw, ah;
            altTex.GetDimensions(aw, ah);
            int ax = min(sampleCoord.x, max(0, (int)aw - 1));
            int ay = min(sampleCoord.y, max(0, (int)ah - 1));
            uint mw, mh;
            mainTex.GetDimensions(mw, mh);
            int mx = min(sampleCoord.x, max(0, (int)mw - 1));
            int my = min(sampleCoord.y, max(0, (int)mh - 1));
            float4 altScrolled = altTex.Load(int3(ax, ay, 0));
            float4 mainScrolled = mainTex.Load(int3(mx, my, 0));
            if (scrollParams.z >= 0.5)
            {
                altScrolled = ApplyScreenGradient(
                    altScrolled,
                    altGrad0,
                    altGrad1,
                    textGradParams.y,
                    px,
                    monitorPx);
                mainScrolled = ApplyScreenGradient(
                    mainScrolled,
                    mainGrad0,
                    mainGrad1,
                    textGradParams.z,
                    px,
                    monitorPx);
            }

            float4 scrolled = lerp(altScrolled, mainScrolled, saturate(blend));
            color.rgb = color.rgb * (1.0 - scrolled.a) + scrolled.rgb;
            return color;
        }

        // Aspect-preserving "cover" sample: scale uniformly so the image fills
        // the monitor and centre it.
        float3 SampleCover(Texture2D tex, float2 texSize, float2 uv, float2 svPosXY)
        {
            if (texSize.x > 0.0 && texSize.y > 0.0)
            {
                float cover = max(monitorPx.x / texSize.x, monitorPx.y / texSize.y);
                float2 bgSize = texSize * cover;
                float2 bgOrigin = (monitorPx - bgSize) * 0.5;
                float2 bgUV = saturate((svPosXY - bgOrigin) / bgSize);
                return tex.Sample(samp, bgUV).rgb;
            }

            return tex.Sample(samp, uv).rgb;
        }

        // Backdrop for one layer. layer 0 = C0 (gradient / background image),
        // 1 = C3 (dark base), 2 = C6 (mindscape image, falling back to C0 when
        // the mindscape texture is not available).
        float3 EvalLayerBg(
            int layer,
            float2 uv,
            float2 svPosXY,
            float3 plainBlack,
            float3 tintedBlackBg)
        {
            if (layer == 2)
            {
                if (layerAvail.w > 0.5)
                {
                    return SampleCover(mindscapeTex, layerParams.zw, uv, svPosXY);
                }

                layer = 0;
            }

            if (layer == 1)
            {
                return backgroundParams.z > 0.5 ? tintedBlackBg : plainBlack;
            }

            if (backgroundParams.z <= 0.5)
            {
                return plainBlack;
            }

            int mode = (int)bgParams.x;
            if (mode == 1 || mode == 2)
            {
                if (mode == 1)
                {
                    return lerp(
                        bgGradTL.rgb,
                        bgGradBR.rgb,
                        (uv.x + uv.y) * 0.5);
                }

                float3 top = lerp(bgGradTL.rgb, bgGradTR.rgb, uv.x);
                float3 bottom = lerp(bgGradBL.rgb, bgGradBR.rgb, uv.x);
                return lerp(top, bottom, uv.y);
            }

            if (mode == 4 && backgroundParams.w > 0.5)
            {
                return SampleCover(backgroundTex, backgroundExtra.yz, uv, svPosXY);
            }

            return tintedBlackBg;
        }

        bool HasLayerSprite(int layer)
        {
            if (layer == 0)
            {
                return layerAvail.x > 0.5;
            }

            if (layer == 1)
            {
                return layerAvail.y > 0.5;
            }

            if (layer == 2)
            {
                return layerAvail.z > 0.5;
            }

            return false;
        }

        float4 SampleLayerSprite(int layer, float2 sampleUV)
        {
            if (layer == 1)
            {
                return revealTex.Sample(samp, sampleUV);
            }

            if (layer == 2)
            {
                return c6Tex.Sample(samp, sampleUV);
            }

            return baseTex.Sample(samp, sampleUV);
        }

        float4 PS(VSOut i, float4 svPos : SV_Position) : SV_TARGET
        {
            float2 px = i.uv * monitorPx;
            float d = distance(px, mousePx);
            // featherPx is the blur half-width in physical px; solid inside radius-featherPx.
            float t = saturate((d - (radiusPx - featherPx)) / max(featherPx, 1e-3));
            float circle = 1.0 - (t * t * (3.0 - 2.0 * t));   // smooth S, zero slope at both ends
            circle = pow(circle, 1.35);                        // slightly more gradual than linear, reads as blur
            circle = saturate(circle * opacity);

            int frontLayer = (int)layerParams.x;
            int backLayer = (int)layerParams.y;

            // Static full-screen backdrop. Independent of the cursor/reveal,
            // except that the cursor circle reveals the selected Back layer.
            // When the background is disabled both layers fall back to an
            // opaque dark grey so the character sprite has something solid to
            // sit on.
            float3 plainBlack = float3(0.050980392, 0.050980392, 0.050980392);
            float3 tintedBlackBg = plainBlack;
            if (backgroundParams.z > 0.5)
            {
                float edge = min(i.uv.x, 1.0 - i.uv.x);
                float width = max(backgroundParams.y, 1e-4);
                float tint = 1.0 - smoothstep(0.0, width, edge);
                float3 edgeColor = tintColor.rgb * saturate(backgroundParams.x);
                tintedBlackBg = lerp(plainBlack, edgeColor, tint);
            }

            float3 frontBg = EvalLayerBg(
                frontLayer,
                i.uv,
                svPos.xy,
                plainBlack,
                tintedBlackBg);
            float3 backBg = frontLayer == backLayer
                ? frontBg
                : EvalLayerBg(
                    backLayer,
                    i.uv,
                    svPos.xy,
                    plainBlack,
                    tintedBlackBg);
            float3 bg = lerp(frontBg, backBg, circle);

            float4 color = float4(bg, 1.0);

            // The faction line sits behind the character layer; the name line
            // sits in front of it. Text is composited after the background so
            // it is never masked or dimmed by the reveal effect.
            // The faction variant follows the layer: C0 uses the alt strip,
            // C3/C6 use the main strip.
            // Top faction moves right as phase grows (shiftSign = -1);
            // bottom name moves left (shiftSign = +1).
            float frontFactionMain = (frontLayer >= 1) ? 1.0 : 0.0;
            float backFactionMain = (backLayer >= 1) ? 1.0 : 0.0;
            float factionBlend = lerp(frontFactionMain, backFactionMain, circle);
            color = CompositeTextPair(
                color,
                factionAltTex,
                factionMainTex,
                factionRect,
                svPos.xy,
                factionBlend,
                scrollParams.w,
                -1.0);

            // Character layer: the selected Front layer draws outside the
            // circle and the selected Back layer replaces it inside. Every
            // layer shares one canvas, so a fixed 20 source-pixel band is
            // cropped from the top and bottom. The cropped sprite is scaled to
            // the monitor height and centred both horizontally and vertically;
            // the excess sides bleed off-screen and are clipped. Sample only
            // inside the sprite rect so clamp-to-edge cannot smear the
            // transparent border across the screen.
            float2 spriteTexSize = bgParams.yz;
            float hasRevealFlag = bgParams.w;
            float cropPx = (spriteTexSize.y > 41.0) ? 20.0 : 0.0;
            float croppedTexH = max(spriteTexSize.y - 2.0 * cropPx, 1.0);
            float spriteScale = monitorPx.y / croppedTexH;
            float2 spriteSizePx = float2(spriteTexSize.x * spriteScale, croppedTexH * spriteScale);
            float2 spriteOriginPx = (monitorPx - spriteSizePx) * 0.5;
            float2 spriteUV = (svPos.xy - spriteOriginPx) / max(spriteSizePx, float2(1.0, 1.0));
            bool insideSprite = all(spriteUV >= 0.0) && all(spriteUV <= 1.0);
            bool spriteValid = insideSprite
                && hasCharacterFlag > 0.5
                && spriteTexSize.x > 0.0
                && spriteTexSize.y > 0.0;
            float3 spriteRgb = float3(0.0, 0.0, 0.0);
            float spriteAlpha = 0.0;
            if (spriteValid)
            {
                float safeInset = (cropPx > 0.0) ? 0.5 : 0.0;
                float vMin = cropPx / spriteTexSize.y;
                float vSpan = croppedTexH / spriteTexSize.y;
                float vLo = (cropPx + safeInset) / spriteTexSize.y;
                float vHi = (spriteTexSize.y - cropPx - safeInset) / spriteTexSize.y;
                float2 sampleUV = float2(
                    spriteUV.x,
                    clamp(vMin + spriteUV.y * vSpan, vLo, vHi));

                int frontSpriteLayer = frontLayer;
                if (!HasLayerSprite(frontSpriteLayer))
                {
                    // The selected Front layer has no sprite (for example
                    // Front=C6 without image-c6.png): fall back to the first
                    // available layer (C0 -> C3 -> C6) so the character stays
                    // visible outside the circle. DCompRevealOverlay mirrors
                    // this exact priority when choosing the reference rect.
                    if (HasLayerSprite(0))
                    {
                        frontSpriteLayer = 0;
                    }
                    else if (HasLayerSprite(1))
                    {
                        frontSpriteLayer = 1;
                    }
                    else if (HasLayerSprite(2))
                    {
                        frontSpriteLayer = 2;
                    }
                }

                int insideSpriteLayer = backLayer;
                if (!HasLayerSprite(frontSpriteLayer) && !HasLayerSprite(insideSpriteLayer))
                {
                    // Neither selected layer has a sprite: fall back to the
                    // first available layer (C0 -> C3 -> C6) on both sides so
                    // the character stays visible.
                    int fallbackLayer = -1;
                    if (HasLayerSprite(0))
                    {
                        fallbackLayer = 0;
                    }
                    else if (HasLayerSprite(1))
                    {
                        fallbackLayer = 1;
                    }
                    else if (HasLayerSprite(2))
                    {
                        fallbackLayer = 2;
                    }

                    frontSpriteLayer = fallbackLayer;
                    insideSpriteLayer = fallbackLayer;
                }

                float4 outside = HasLayerSprite(frontSpriteLayer)
                    ? SampleLayerSprite(frontSpriteLayer, sampleUV)
                    : float4(0.0, 0.0, 0.0, 0.0);
                float4 inside = HasLayerSprite(insideSpriteLayer)
                    ? SampleLayerSprite(insideSpriteLayer, sampleUV)
                    : outside;
                float mix = circle * hasRevealFlag;
                spriteRgb = lerp(outside.rgb, inside.rgb, mix);
                spriteAlpha = lerp(outside.a, inside.a, mix);
            }

            // Straight-alpha over an opaque destination; alpha stays 1.
            color.rgb = lerp(color.rgb, spriteRgb, spriteAlpha * (spriteValid ? 1.0 : 0.0));

            color = CompositeText(
                color,
                nameTex,
                nameRect,
                svPos.xy,
                scrollParams.x,
                1.0);

            // In-surface crossfade: w = 0 shows the captured outgoing frame,
            // w = 1 shows the live scene. Without a transition the dummy
            // 1x1 texture is bound and w stays 1, so this is a no-op.
            float transitionBlend = saturate(textGradParams.w);
            float4 previousFrame = transitionTex.Load(int3(svPos.xy, 0));
            color = lerp(previousFrame, color, transitionBlend);

            color.a = 1.0;
            return color;
        }
        """;
}
