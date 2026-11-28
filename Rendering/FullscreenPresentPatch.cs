using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

namespace MobileLauncher.Patches.Rendering;

internal static class FullscreenPresentPatch
{
    private readonly record struct PresentSizes(
        Point Surface, Point Backbuffer, Point Viewport, Point Preferred, Point Screen,
        Point? ScreenTarget, Point? TileTarget);

    private static PresentSizes? _lastPresentSizes;
    private static int _presentLogCount;

    internal static bool SynchronizeDrawableSize(IntPtr window, int width, int height)
    {
        if (window == IntPtr.Zero || width <= 0 || height <= 0)
            return false;

        SDL2.SDL.SDL_GL_GetDrawableSize(window, out int oldWidth, out int oldHeight);
        if (oldWidth == width && oldHeight == height)
            return false;

        // Android SDL2 reports its logical window size as the GL drawable size.
        // FNA3D must see the real Surface size to allocate a scaling backbuffer.
        SDL2.SDL.SDL_SetWindowSize(window, width, height);
        SDL2.SDL.SDL_GL_GetDrawableSize(window, out int newWidth, out int newHeight);
        bool changed = newWidth != oldWidth || newHeight != oldHeight;
        if (changed)
            Console.WriteLine($"[TModLoaderFullscreenPatch] SDL drawable synchronized: {oldWidth}x{oldHeight} -> {newWidth}x{newHeight}.");
        return changed;
    }

    public static void ResetPrefix(PresentationParameters presentationParameters)
    {
        if (SDL2.SDL.SDL_GetCurrentVideoDriver() == "Android" &&
            EglSurfaceSize.TryGetCurrentSurfaceSize(out int width, out int height))
        {
            SynchronizeDrawableSize(presentationParameters.DeviceWindowHandle, width, height);
        }
    }

    public static bool PresentPrefix(GraphicsDevice device, out bool presented)
    {
        presented = false;
        try
        {
            if (SDL2.SDL.SDL_GetCurrentVideoDriver() != "Android" ||
                !EglSurfaceSize.TryGetCurrentSurfaceSize(out int width, out int height))
            {
                return true;
            }

            var parameters = device.PresentationParameters;
            if (SynchronizeDrawableSize(parameters.DeviceWindowHandle, width, height))
            {
                // The initial device or a recreated Surface may precede a managed Reset.
                // Rebuild with the corrected drawable size, then redraw on the next frame.
                device.Reset(parameters);
                _lastPresentSizes = null;
                return false;
            }

            if (_presentLogCount < 20)
            {
                var viewport = device.Viewport;
                var manager = Main.graphics;
                var screenTarget = Main.screenTarget;
                var tileTarget = Main.instance?.tileTarget;
                var sizes = new PresentSizes(
                    new Point(width, height),
                    new Point(parameters.BackBufferWidth, parameters.BackBufferHeight),
                    new Point(viewport.Width, viewport.Height),
                    new Point(manager?.PreferredBackBufferWidth ?? -1, manager?.PreferredBackBufferHeight ?? -1),
                    new Point(Main.screenWidth, Main.screenHeight),
                    screenTarget is null ? null : new Point(screenTarget.Width, screenTarget.Height),
                    tileTarget is null ? null : new Point(tileTarget.Width, tileTarget.Height));
                if (sizes != _lastPresentSizes)
                {
                    _lastPresentSizes = sizes;
                    _presentLogCount++;
                    var scissor = device.ScissorRectangle;
                    Console.WriteLine(
                        $"[TModLoaderFullscreenPatch] Present surface={width}x{height}, " +
                        $"backbuffer={parameters.BackBufferWidth}x{parameters.BackBufferHeight}, " +
                        $"viewport={viewport.X},{viewport.Y} {viewport.Width}x{viewport.Height}, " +
                        $"scissor={scissor.Width}x{scissor.Height}, " +
                        $"preferred={sizes.Preferred.X}x{sizes.Preferred.Y}, " +
                        $"screen={sizes.Screen.X}x{sizes.Screen.Y}, " +
                        $"screenTarget={FormatSize(sizes.ScreenTarget)}, tileTarget={FormatSize(sizes.TileTarget)}."
                    );
                }
            }

            device.Present(null, new Rectangle(0, 0, width, height), parameters.DeviceWindowHandle);
            presented = true;
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TModLoaderFullscreenPatch] Fullscreen present failed; using FNA default: {ex.Message}");
            return true;
        }
    }

    private static string FormatSize(Point? size) => size is Point value ? $"{value.X}x{value.Y}" : "null";
}
