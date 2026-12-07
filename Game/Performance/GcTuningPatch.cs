using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Threading;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

internal static class GcTuningPatch
{
    private delegate void DoUpdateOrig(Main main, ref GameTime gameTime);
    private delegate void DoUpdateHook(DoUpdateOrig orig, Main main, ref GameTime gameTime);
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);
    private delegate void FinishPlayWorldOrig();
    private delegate void SaveAndQuitOrig(object threadContext);
    private delegate void CheckDeadOrig(NPC npc);
    private delegate void CheckDeadHook(CheckDeadOrig orig, NPC npc);

    private const long MinForcedBoundaryIntervalMs = 1000;
    private const long MinSoftBoundaryIntervalMs = 5000;
    private const long MemoryPressureCheckIntervalMs = 30000;
    private const long EmergencyHeapFloorBytes = 1400L * 1024L * 1024L;

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object SyncLock = new();
    private static volatile bool _inActiveGameplay;
    private static bool _latencyModeSupported = true;
    private static long _lastCollectTickMs;
    private static long _lastPressureCheckTickMs;

    internal static bool IsInitialized
    {
        get
        {
            lock (SyncLock)
            {
                return Hooks.Count > 0;
            }
        }
    }

    public static int Initialize()
    {
        lock (SyncLock)
        {
            if (Hooks.Count > 0)
            {
                return 0;
            }
        }

        try
        {
            var lifecycleOrder = new DetourConfig("app.com.tmlpocket.perf.gc.lifecycle", priority: 900);
            var createdHooks = new List<IDisposable>
            {
                new Hook(Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)OnModContentLoad, lifecycleOrder),
                new Hook(Method(typeof(ModLoader), "Unload"), (UnloadHook)OnModLoaderUnload, lifecycleOrder),
                new Hook(Method(typeof(Main), "DoUpdate", typeof(GameTime).MakeByRefType()), (DoUpdateHook)OnMainDoUpdate),
                new Hook(Method(typeof(WorldGen), "FinishPlayWorld"), (Action<FinishPlayWorldOrig>)OnFinishPlayWorld),
                new Hook(Method(typeof(WorldGen), "SaveAndQuitCallBack", typeof(object)), (Action<SaveAndQuitOrig, object>)OnSaveAndQuit),
                new Hook(Method(typeof(NPC), "checkDead"), (CheckDeadHook)OnNpcCheckDead),
            };

            lock (SyncLock)
            {
                Hooks.AddRange(createdHooks);
                _inActiveGameplay = false;
                _latencyModeSupported = !GCSettings.IsServerGC;
                _lastCollectTickMs = 0;
            }

            Console.WriteLine(
                $"[MobilePerfGC] Ready: serverGC={GCSettings.IsServerGC}, initialLatency={GCSettings.LatencyMode}, sustainedLowLatencySupported={_latencyModeSupported}.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Console.WriteLine($"[MobilePerfGC] Initialization failed; rolled back: {ex}");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        lock (SyncLock)
        {
            RestoreInteractiveLocked("shutdown");
            toDispose = Hooks.AsEnumerable().Reverse().ToList();
            Hooks.Clear();
            _inActiveGameplay = false;
        }

        foreach (IDisposable hook in toDispose)
        {
            hook.Dispose();
        }
    }

    private static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            args,
            null)
        ?? throw new MissingMethodException(type.FullName, name);

    private static void OnModContentLoad(LoadOrig orig, CancellationToken token)
    {
        EnterBatchLatency("mod-load");
        try
        {
            orig(token);
        }
        finally
        {
            RestoreInteractive("mod-load");
        }

        if (!Main.dedServ)
        {
            bool needCompact = ShouldCompactAfterModLoad();
            RequestSafeBoundaryCollect("mod-load", force: true, compact: needCompact);
        }
    }

    private static bool OnModLoaderUnload(UnloadOrig orig)
    {
        bool hadLoadedMods = (ModLoader.Mods?.Length ?? 0) > 1;
        RestoreInteractive("mod-unload");
        bool result = orig();
        if (!Main.dedServ && hadLoadedMods)
        {
            RequestSafeBoundaryCollect("mod-unload", force: true, compact: true);
        }
        return result;
    }

    private static void OnMainDoUpdate(DoUpdateOrig orig, Main main, ref GameTime gameTime)
    {
        orig(main, ref gameTime);
        if (Main.dedServ)
        {
            return;
        }

        bool activeGameplay = !Main.gameMenu && !Main.gamePaused;
        if (activeGameplay == _inActiveGameplay)
        {
            if (activeGameplay)
            {
                CheckActiveGameplayMemoryPressure();
            }
            return;
        }

        bool shouldCollect = false;
        bool forceCollect = false;
        string? collectReason = null;

        lock (SyncLock)
        {
            if (activeGameplay != _inActiveGameplay)
            {
                _inActiveGameplay = activeGameplay;
                if (activeGameplay)
                {
                    EnterSustainedLowLatencyLocked();
                }
                else
                {
                    RestoreInteractiveLocked(Main.gameMenu ? "menu-transition" : "pause-transition");
                    shouldCollect = true;
                    forceCollect = Main.gameMenu;
                    collectReason = Main.gameMenu ? "menu-transition" : "pause-transition";
                }
            }
        }

        if (shouldCollect && collectReason is not null)
        {
            RequestSafeBoundaryCollect(collectReason, forceCollect);
        }
    }

    private static void OnFinishPlayWorld(FinishPlayWorldOrig orig)
    {
        orig();
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("world-load", force: true);
        }
    }

    private static void OnSaveAndQuit(SaveAndQuitOrig orig, object threadContext)
    {
        RestoreInteractive("world-exit");
        orig(threadContext);
        if (!Main.dedServ)
        {
            RequestSafeBoundaryCollect("world-exit", force: true, compact: true);
        }
    }

    private static void OnNpcCheckDead(CheckDeadOrig orig, NPC npc)
    {
        bool wasActiveBoss = !Main.dedServ && npc.boss && npc.active;
        orig(npc);
        if (wasActiveBoss && !npc.active)
        {
            RequestSafeBoundaryCollect("boss-death", force: false);
        }
    }

    private static void EnterSustainedLowLatencyLocked()
    {
        if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.SustainedLowLatency)
        {
            return;
        }

        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        }
        catch (InvalidOperationException ex)
        {
            _latencyModeSupported = false;
            Console.WriteLine($"[MobilePerfGC] SustainedLowLatency unsupported in current GC mode; disabled: {ex.Message}");
        }
    }

    private static void EnterBatchLatency(string reason)
    {
        lock (SyncLock)
        {
            _inActiveGameplay = false;
            if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.Batch)
            {
                return;
            }

            try
            {
                GCSettings.LatencyMode = GCLatencyMode.Batch;
            }
            catch (InvalidOperationException ex)
            {
                _latencyModeSupported = false;
                Console.WriteLine($"[MobilePerfGC] Batch latency mode unsupported ({reason}): {ex.Message}");
            }
        }
    }

    private static bool ShouldCompactAfterModLoad()
    {
        string? conserve = Environment.GetEnvironmentVariable("DOTNET_GCConserveMemory");
        if (!string.IsNullOrEmpty(conserve) && !string.Equals(conserve, "0", StringComparison.Ordinal))
        {
            return true;
        }

        GCMemoryInfo info = GC.GetGCMemoryInfo();
        if (info.HeapSizeBytes >= EmergencyHeapFloorBytes)
        {
            return true;
        }

        return info.TotalAvailableMemoryBytes > 0 &&
            info.HeapSizeBytes >= (info.TotalAvailableMemoryBytes / 100L) * 70L;
    }

    private static void RestoreInteractive(string reason)
    {
        lock (SyncLock)
        {
            _inActiveGameplay = false;
            RestoreInteractiveLocked(reason);
        }
    }

    private static void RestoreInteractiveLocked(string reason)
    {
        if (!_latencyModeSupported || GCSettings.LatencyMode == GCLatencyMode.Interactive)
        {
            return;
        }

        try
        {
            GCSettings.LatencyMode = GCLatencyMode.Interactive;
        }
        catch (InvalidOperationException ex)
        {
            _latencyModeSupported = false;
            Console.WriteLine($"[MobilePerfGC] Failed to restore Interactive latency mode ({reason}): {ex.Message}");
        }
    }

    private static void CheckActiveGameplayMemoryPressure()
    {
        if ((Main.GameUpdateCount % 1800u) != 0u)
        {
            return;
        }
        long now = Environment.TickCount64;
        if (now - _lastPressureCheckTickMs < MemoryPressureCheckIntervalMs)
        {
            return;
        }
        _lastPressureCheckTickMs = now;

        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long highThreshold = info.HighMemoryLoadThresholdBytes;
        // Android keeps system MemoryLoadBytes >=80% via Linux page cache; only intervene
        // when managed heap itself is genuinely large and system memory pressure is critical.
        if (highThreshold > 0 &&
            info.HeapSizeBytes >= EmergencyHeapFloorBytes &&
            info.MemoryLoadBytes >= (highThreshold / 100L) * 93L)
        {
            RequestSafeBoundaryCollect("high-memory-pressure", force: false);
        }
    }

    private static void RequestSafeBoundaryCollect(string reason, bool force, bool compact = false)
    {
        long now = Environment.TickCount64;
        long minInterval = force ? MinForcedBoundaryIntervalMs : MinSoftBoundaryIntervalMs;

        lock (SyncLock)
        {
            if (_lastCollectTickMs != 0 && now - _lastCollectTickMs < minInterval)
            {
                return;
            }
            _lastCollectTickMs = now;
        }

        if (compact)
        {
            // Single compacting Gen2+LOH pass at loading boundaries; avoids double stop-the-world stalls.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Console.WriteLine($"[MobilePerfGC] Triggered blocking compacting Gen2+LOH collect ({reason}); latency={GCSettings.LatencyMode}.");
            return;
        }

        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        Console.WriteLine($"[MobilePerfGC] Triggered non-blocking Gen2 optimized collect ({reason}); latency={GCSettings.LatencyMode}.");
    }
}
