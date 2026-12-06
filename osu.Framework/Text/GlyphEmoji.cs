// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Text;

namespace osu.Framework.Text
{
    internal static class GlyphEmoji
    {
        public static bool PrefersColourPresentation(int codepoint)
        {
            if (!Rune.IsValid(codepoint))
                return false;

            return codepoint switch
            {
                0x00A9 or 0x00AE or 0x203C or 0x2049 => true,
                >= 0x2300 and <= 0x23FF => true,
                >= 0x2600 and <= 0x27BF => true,
                >= 0x2B05 and <= 0x2B07 => true,
                0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 => true,
                >= 0x1F000 and <= 0x1FAFF => true,
                _ => false,
            };
        }
    }
}
