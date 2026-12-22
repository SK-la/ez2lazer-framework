#ifndef TEXTURE_LANCZOS2_FS
#define TEXTURE_LANCZOS2_FS

#include "sh_Utils.h"
#include "sh_Masking.h"
#include "sh_Resample.h"

layout(location = 2) in mediump vec2 v_TexCoord;

layout(set = 0, binding = 0) uniform lowp texture2D m_Texture;
layout(set = 0, binding = 1) uniform lowp sampler m_Sampler;

layout(location = 0) out vec4 o_Colour;

void main(void)
{
    vec2 wrappedCoord = wrap(v_TexCoord, v_TexRect);
    o_Colour = getRoundedColor(wrappedResampler(wrappedCoord, v_TexRect, m_Texture, m_Sampler, 2), wrappedCoord);
}

#endif
