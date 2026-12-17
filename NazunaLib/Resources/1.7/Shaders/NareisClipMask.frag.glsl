#version 450

// ============================================================================
// NareisLib 裁剪遮罩 shader（RimWorld 1.7 / Waylith 原生 GLSL）
//
// 支持最多 4 张遮罩叠加：只有所有遮罩都是白色的位置才保留（交集）。
// 描边画在合成后的边界上：任意一张遮罩在该像素附近出现黑色即视为边界。
//
// 参数（材质 / MaterialPropertyBlock）：
//   _ClipMask0..3  遮罩贴图，默认黑
//   _ClipParams.x 描边宽度（UV）
//   _ClipParams.y 生效的遮罩数量 0..4（0 = 完全不裁剪）
//
// _MaskTex 仍然是原版 CutoutComplex 的颜色遮罩语义（GraphicData.maskPath）。
// ============================================================================

layout(location = 0) in vec4 vColor;
layout(location = 1) in vec2 vUv;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color;       // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _MainTex_ST;  // @default = vec4(0.0, 0.0, 1.0, 1.0)
    vec4 _ColorTwo;    // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _ClipParams;  // @default = vec4(0.0, 0.0, 0.0, 0.0)
} uMaterial;

layout(set = 2, binding = 1) uniform sampler2D _MainTex;
layout(set = 2, binding = 2) uniform sampler2D _MaskTex;    // @default = black
layout(set = 2, binding = 3) uniform sampler2D _ClipMask0;  // @default = black
layout(set = 2, binding = 4) uniform sampler2D _ClipMask1;  // @default = black
layout(set = 2, binding = 5) uniform sampler2D _ClipMask2;  // @default = black
layout(set = 2, binding = 6) uniform sampler2D _ClipMask3;  // @default = black

float MaskGate(vec4 mask)
{
    return clamp(mask.a * 255.0, 0.0, 1.0);
}

float Clip0(vec2 uv) { return texture(_ClipMask0, clamp(uv, vec2(0.0), vec2(1.0))).r; }
float Clip1(vec2 uv) { return texture(_ClipMask1, clamp(uv, vec2(0.0), vec2(1.0))).r; }
float Clip2(vec2 uv) { return texture(_ClipMask2, clamp(uv, vec2(0.0), vec2(1.0))).r; }
float Clip3(vec2 uv) { return texture(_ClipMask3, clamp(uv, vec2(0.0), vec2(1.0))).r; }

bool Edge0(vec2 uv, float w)
{
    float mn = 1.0;
    mn = min(mn, Clip0(uv + vec2( w, 0.0)));
    mn = min(mn, Clip0(uv + vec2(-w, 0.0)));
    mn = min(mn, Clip0(uv + vec2(0.0,  w)));
    mn = min(mn, Clip0(uv + vec2(0.0, -w)));
    mn = min(mn, Clip0(uv + vec2( w,  w) * 0.70710678));
    mn = min(mn, Clip0(uv + vec2(-w,  w) * 0.70710678));
    mn = min(mn, Clip0(uv + vec2( w, -w) * 0.70710678));
    mn = min(mn, Clip0(uv + vec2(-w, -w) * 0.70710678));
    return mn < 0.5;
}

bool Edge1(vec2 uv, float w)
{
    float mn = 1.0;
    mn = min(mn, Clip1(uv + vec2( w, 0.0)));
    mn = min(mn, Clip1(uv + vec2(-w, 0.0)));
    mn = min(mn, Clip1(uv + vec2(0.0,  w)));
    mn = min(mn, Clip1(uv + vec2(0.0, -w)));
    mn = min(mn, Clip1(uv + vec2( w,  w) * 0.70710678));
    mn = min(mn, Clip1(uv + vec2(-w,  w) * 0.70710678));
    mn = min(mn, Clip1(uv + vec2( w, -w) * 0.70710678));
    mn = min(mn, Clip1(uv + vec2(-w, -w) * 0.70710678));
    return mn < 0.5;
}

bool Edge2(vec2 uv, float w)
{
    float mn = 1.0;
    mn = min(mn, Clip2(uv + vec2( w, 0.0)));
    mn = min(mn, Clip2(uv + vec2(-w, 0.0)));
    mn = min(mn, Clip2(uv + vec2(0.0,  w)));
    mn = min(mn, Clip2(uv + vec2(0.0, -w)));
    mn = min(mn, Clip2(uv + vec2( w,  w) * 0.70710678));
    mn = min(mn, Clip2(uv + vec2(-w,  w) * 0.70710678));
    mn = min(mn, Clip2(uv + vec2( w, -w) * 0.70710678));
    mn = min(mn, Clip2(uv + vec2(-w, -w) * 0.70710678));
    return mn < 0.5;
}

bool Edge3(vec2 uv, float w)
{
    float mn = 1.0;
    mn = min(mn, Clip3(uv + vec2( w, 0.0)));
    mn = min(mn, Clip3(uv + vec2(-w, 0.0)));
    mn = min(mn, Clip3(uv + vec2(0.0,  w)));
    mn = min(mn, Clip3(uv + vec2(0.0, -w)));
    mn = min(mn, Clip3(uv + vec2( w,  w) * 0.70710678));
    mn = min(mn, Clip3(uv + vec2(-w,  w) * 0.70710678));
    mn = min(mn, Clip3(uv + vec2( w, -w) * 0.70710678));
    mn = min(mn, Clip3(uv + vec2(-w, -w) * 0.70710678));
    return mn < 0.5;
}

void main()
{
    vec2 uv = vUv * uMaterial._MainTex_ST.zw + uMaterial._MainTex_ST.xy;
    vec4 f = texture(_MainTex, uv);

    float count = uMaterial._ClipParams.y;
    if (count > 0.5)
    {
        vec2 cuv = clamp(uv, vec2(0.0), vec2(1.0));

        // 交集：任意一张遮罩为黑就裁掉
        if (Clip0(cuv) < 0.5)
            discard;
        if (count > 1.5 && Clip1(cuv) < 0.5)
            discard;
        if (count > 2.5 && Clip2(cuv) < 0.5)
            discard;
        if (count > 3.5 && Clip3(cuv) < 0.5)
            discard;

        float w = uMaterial._ClipParams.x;
        // 本体已经透明的像素最后会被 discard，不需要算描边，
        // 跳过它们能省掉大量 8xN 次采样。
        if (w > 0.0 && f.a >= 0.5)
        {
            bool edge = false;
            if (Edge0(cuv, w))
                edge = true;
            if (!edge && count > 1.5 && Edge1(cuv, w))
                edge = true;
            if (!edge && count > 2.5 && Edge2(cuv, w))
                edge = true;
            if (!edge && count > 3.5 && Edge3(cuv, w))
                edge = true;

            if (edge)
            {
                outColor = vec4(0.0, 0.0, 0.0, 1.0);
                return;
            }
        }
    }

    // 以下与原版 CutoutComplex 完全一致，保证不裁剪时外观不变。
    vec4 colPower = texture(_MaskTex, uv);
    colPower.rg *= MaskGate(colPower);

    vec4 colMultiplier = colPower.r * (uMaterial._Color * vColor) + (1.0 - colPower.r);
    f *= colMultiplier;

    vec4 colTwoMultiplier = colPower.g * uMaterial._ColorTwo + (1.0 - colPower.g);
    f *= colTwoMultiplier;

    if (f.a < 0.5)
        discard;
    outColor = f;
}