using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using MobileLauncher.Bootstrap.Compatibility;

namespace MobileLauncher.Patches.Compatibility;

/// <summary>Falls back to the last supported display orientation when FNA rejects an SDL orientation.</summary>
internal static class OrientationCompatibility
{
    internal static void Install(List<IDisposable> hooks)
    {
        var platform = typeof(Microsoft.Xna.Framework.Game).Assembly
            .GetType("Microsoft.Xna.Framework.SDL2_FNAPlatform");
        var convert = platform?.GetMethod(
            "INTERNAL_ConvertOrientation",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (platform is null || convert is null)
        {
            Console.WriteLine(
                "[OrientationCompatibility] FNA SDL2_FNAPlatform.INTERNAL_ConvertOrientation not found; skipping");
            return;
        }

        var last = DisplayOrientation.Default;
        hooks.Add(new RuntimeMethodHook(convert, (args, next) =>
        {
            try
            {
                var result = (DisplayOrientation)next();
                last = result;
                return result;
            }
            catch (NotSupportedException)
            {
                return last;
            }
        }));
    }
}
