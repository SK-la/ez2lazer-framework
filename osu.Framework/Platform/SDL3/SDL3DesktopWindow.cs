// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Extensions.EnumExtensions;
using SDL;
using static SDL.SDL3;

namespace osu.Framework.Platform.SDL3
{
    internal class SDL3DesktopWindow : SDL3Window
    {
        public SDL3DesktopWindow(GraphicsSurfaceType surfaceType, string appName)
            : base(surfaceType, appName)
        {
        }

        protected override unsafe void UpdateWindowStateAndSize(WindowState state, Display display, DisplayMode displayMode)
        {
            bool currentlyFullscreen = SDL_GetWindowFlags(SDLWindowHandle).HasFlagFast(SDL_WindowFlags.SDL_WINDOW_FULLSCREEN);
            bool currentlyExclusive = currentlyFullscreen && SDL_GetWindowFullscreenMode(SDLWindowHandle) != null;
            bool targetIsFullscreen = state is WindowState.Fullscreen or WindowState.FullscreenBorderless;

            bool needsReset = RuntimeInfo.OS != RuntimeInfo.Platform.macOS
                              || (state == WindowState.Fullscreen && currentlyExclusive)
                              || (currentlyFullscreen && !targetIsFullscreen);

            if (needsReset)
            {
                // this reset is required even on changing from one fullscreen resolution to another.
                // if it is not included, the GL context will not get the correct size.
                // this is mentioned by multiple sources as an SDL issue, which seems to resolve by similar means (see
                // https://discourse.libsdl.org/t/sdl-setwindowsize-does-not-work-in-fullscreen/20711/4).
                SDL_SetWindowBordered(SDLWindowHandle, true).LogErrorIfFailed();
                SDL_SetWindowFullscreen(SDLWindowHandle, false).LogErrorIfFailed();
                SDL_RestoreWindow(SDLWindowHandle).LogErrorIfFailed();
            }

            base.UpdateWindowStateAndSize(state, display, displayMode);
        }
    }
}
