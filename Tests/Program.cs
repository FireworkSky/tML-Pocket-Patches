using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Patches.Performance;
using MobileLauncher.Patches.Performance.PerfFixes;
using ReLogic.Content;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Tests;

internal static class Program
{
    private static int _passed;

    public static int Main()
    {
        TestAssemblyOwnership();
        TestLocalizedMessages();
        TestLazyTexturesScanner();
        TestLightingBudgetRestore();
        TestJitTierClassification();
        Console.WriteLine($"[Patches.Tests] ALL {_passed} CHECKS PASSED.");
        return 0;
    }

    private static void TestLocalizedMessages()
    {
        string english = PatchText.Format("en", "RoomOpened", "localhost", 7777);
        Assert(PatchText.Format(null, "RoomOpened", "localhost", 7777) == english, "Missing language defaults to English.");
        Assert(PatchText.Format("xx", "RoomOpened", "localhost", 7777) == english, "Unsupported language falls back to English.");
        foreach (string language in new[] { "zh", "ru", "es", "pt" })
        {
            string localized = PatchText.Format(language, "RoomOpened", "localhost", 7777);
            Assert(localized != english && localized.Contains("localhost") && localized.Contains("7777"),
                $"Room details must survive translation to {language}.");
        }
    }

    private static void TestAssemblyOwnership()
    {
        Assembly patches = typeof(PatchSession).Assembly;
        foreach (string patch in new[] { "LuminancePerfPatch", "CalamityPerfPatch", "InfernumPerfPatch", "NoxusBossPerfPatch" })
        {
            Type type = patches.GetType($"MobileLauncher.Patches.Performance.{patch}", throwOnError: true)!;
            Assert(type.GetMethod("Install", BindingFlags.Static | BindingFlags.NonPublic) != null,
                $"{patch} must retain its runtime installation entry point.");
        }
        Assert(patches.GetType("MobileLauncher.Patches.Performance.PerfFixes.ModPackFixesInnoVault") != null,
            "The InnoVault fixes must remain in the runtime assembly.");
        Assert(patches.GetType("MobileJoystick.StargazingTouch") == null, "Gameplay belongs in the launcher assembly.");
        Assert(patches.GetType("MobileLauncher.Patches.ModTargets.NoxusParticleIndices") != null,
            "Manifest entries must resolve in the patch runtime.");
        Assert(patches.GetManifestResourceNames().Contains("MobileLauncher.Patches.Mods.NoxusBoss.manifest.json"),
            "Bundled mod catalogs must remain embedded.");
    }

    private static void TestLazyTexturesScanner()
    {
        byte[] image = File.ReadAllBytes(typeof(Program).Assembly.Location);
        (List<int> pixelTokens, List<int> requestTokens) = LazyTexturesPatch.ScanAssemblyBytesForTest(image);

        int texLoadToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.LoadTextureProbe))!.MetadataToken;
        int fxLoadToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.LoadEffectProbe))!.MetadataToken;
        int pixelSwitchToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.PixelAccessAfterSwitchProbe))!.MetadataToken;
        int plainToken = typeof(ScannerFixture).GetMethod(nameof(ScannerFixture.PlainLoadProbe))!.MetadataToken;

        Assert(requestTokens.Contains(texLoadToken), "LoadTextureProbe should be detected as a Texture2D Request method.");
        Assert(!requestTokens.Contains(fxLoadToken), "LoadEffectProbe (Effect, not Texture2D) must be filtered out by MightBeTexture2DMethodSpec.");
        Assert(!requestTokens.Contains(plainToken), "PlainLoadProbe must not match RequestMethodTokens.");
        Assert(pixelTokens.Contains(pixelSwitchToken), "PixelAccessAfterSwitchProbe should be detected across InlineSwitch + 2-byte opcodes.");
        Assert(!pixelTokens.Contains(texLoadToken), "LoadTextureProbe must not match PixelMethodTokens.");
    }

    private static void TestLightingBudgetRestore()
    {
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(-1, 2) == 2, "Parked -1 must restore saved phase 2.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(0, 2) == 2, "End-of-frame incremented 0 must restore saved phase 2.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(0, 3) == 3, "End-of-frame incremented 0 must restore saved phase 3.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(1, 2) == 1, "Positive renderCount must not be overwritten.");
        Assert(LightingBudgetPatch.ComputeRestoredRenderCount(0, -1) == 0, "Unsaved (-1) must leave renderCount untouched.");
    }

    private static void TestJitTierClassification()
    {
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummySystem)) == ModLoadFastPathPatch.JitTier.UpfrontHot, "ModSystem must be UpfrontHot.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummyNpc)) == ModLoadFastPathPatch.JitTier.DeferredCombat, "ModNPC must be DeferredCombat.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummyProjectile)) == ModLoadFastPathPatch.JitTier.DeferredCombat, "ModProjectile must be DeferredCombat.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(DummyItem)) == ModLoadFastPathPatch.JitTier.DeferredCold, "ModItem must be DeferredCold.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(FakeParticleRenderer)) == ModLoadFastPathPatch.JitTier.UpfrontHot, "Particle helper must be UpfrontHot.");
        Assert(ModLoadFastPathPatch.ClassifyJitTier(typeof(PlainColdHelper)) == ModLoadFastPathPatch.JitTier.DeferredCold, "Plain helper must be DeferredCold.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Test assertion failed: {message}");
        }

        _passed++;
    }
}

internal static class ScannerFixture
{
    public static Asset<Texture2D> LoadTextureProbe() =>
        ModContent.Request<Texture2D>("FakeMod/Item", AssetRequestMode.AsyncLoad);

    public static Asset<Effect> LoadEffectProbe() =>
        ModContent.Request<Effect>("FakeMod/Shader", AssetRequestMode.AsyncLoad);

    public static int PlainLoadProbe(int x) => x + 1;

    public static int PixelAccessAfterSwitchProbe(Texture2D tex, int branch, Color[] buf)
    {
        int acc = branch switch
        {
            0 => 10,
            1 => 20,
            2 => 30,
            3 => 40,
            4 => 50,
            _ => 60,
        };
        bool same = acc == 30;
        if (same)
        {
            tex.GetData(buf);
        }

        return acc;
    }
}

internal sealed class DummySystem : ModSystem { }
internal sealed class DummyNpc : ModNPC { }
internal sealed class DummyProjectile : ModProjectile { }
internal sealed class DummyItem : ModItem { }
internal sealed class FakeParticleRenderer { }
internal sealed class PlainColdHelper { }
