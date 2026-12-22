#ifndef VIDEO_LANCZOS2_FS
#define VIDEO_LANCZOS2_FS

#include "sh_Utils.h"
#include "sh_Masking.h"
#include "sh_yuv2rgb.h"
#include "sh_Resample.h"

layout(location = 2) in mediump vec2 v_TexCoord;

layout(location = 0) out vec4 o_Colour;

lowp vec4 wrappedResamplerRgb(vec2 wrappedCoord, vec4 texRect, int kernel)
{
    if (g_WrapModeS == 2 && (wrappedCoord.x < texRect[0] || wrappedCoord.x > texRect[2]) ||
        g_WrapModeT == 2 && (wrappedCoord.y < texRect[1] || wrappedCoord.y > texRect[3]))
        return vec4(0.0);

    lowp float y = resampleTexture(wrappedCoord, v_TexRect, m_TextureY, m_SamplerY, kernel).r;
    lowp float u = resampleTexture(wrappedCoord, v_TexRect, m_TextureU, m_SamplerU, kernel).r;
    lowp float v = resampleTexture(wrappedCoord, v_TexRect, m_TextureV, m_SamplerV, kernel).r;
    return vec4(yuvCoeff * (vec3(y, u, v) + offsets), 1.0);
}

void main(void)
{
    vec2 wrappedCoord = wrap(v_TexCoord, v_TexRect);
    o_Colour = getRoundedColor(wrappedResamplerRgb(wrappedCoord, v_TexRect, 2), wrappedCoord);
}

#endif
