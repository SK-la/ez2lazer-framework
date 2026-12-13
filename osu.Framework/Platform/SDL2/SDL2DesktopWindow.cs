// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Extensions.EnumExtensions;
using static SDL2.SDL;

namespace osu.Framework.Platform.SDL2
{
    internal class SDL2DesktopWindow : SDL2Window
    {
        public SDL2DesktopWindow(GraphicsSurfaceType surfaceType, string appName)
            : base(surfaceType, appName)
        {
        }

        protected override void UpdateWindowStateAndSize(WindowState state, Display display, DisplayMode displayMode)
        {
            SDL_WindowFlags currentWindowFlags = (SDL_WindowFlags)SDL_GetWindowFlags(SDLWindowHandle);
            bool switchingBetweenExclusiveFullscreenModes = state == WindowState.Fullscreen
                                                            && currentWindowFlags.HasFlagFast(SDL_WindowFlags.SDL_WINDOW_FULLSCREEN)
                                                            && !currentWindowFlags.HasFlagFast(SDL_WindowFlags.SDL_WINDOW_FULLSCREEN_DESKTOP);

            if (RuntimeInfo.OS != RuntimeInfo.Platform.macOS || switchingBetweenExclusiveFullscreenModes)
            {
                // this reset is required even on changing from one fullscreen resolution to another.
                // if it is not included, the GL context will not get the correct size.
                // this is mentioned by multiple sources as an SDL issue, which seems to resolve by similar means (see
                // https://discourse.libsdl.org/t/sdl-setwindowsize-does-not-work-in-fullscreen/20711/4).
                SDL_SetWindowBordered(SDLWindowHandle, SDL_bool.SDL_TRUE);
                SDL_SetWindowFullscreen(SDLWindowHandle, (uint)SDL_bool.SDL_FALSE);
                SDL_RestoreWindow(SDLWindowHandle);
            }

            base.UpdateWindowStateAndSize(state, display, displayMode);
        }
    }
}
