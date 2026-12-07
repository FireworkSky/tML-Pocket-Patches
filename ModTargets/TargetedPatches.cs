using System.Text.Json;
using MobileLauncher.Patches.Performance;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.ModTargets;

internal sealed class TargetedPatches : IDisposable
{
    private sealed record Target(string Id, string Mod, Version Version, Func<Mod, IDisposable?> Install);
    private delegate void LoadHook(Action<CancellationToken> next, CancellationToken token);
    private delegate bool UnloadHook(Func<bool> next);
    private readonly List<Target> targets = new();
    private readonly List<IDisposable> lifecycle = new();
    private readonly List<IDisposable> applied = new();

    internal static void Attach(List<IDisposable> session, HashSet<string> enabled)
    {
        if (enabled.Count == 0) return;
        var owner = new TargetedPatches();
        try
        {
            using var stream = typeof(TargetedPatches).Assembly.GetManifestResourceStream("patch-catalog.json")!;
            using var catalog = JsonDocument.Parse(stream);
            foreach (var item in catalog.RootElement.EnumerateArray())
            {
                string id = item.GetProperty("id").GetString()!;
                if (item.GetProperty("scope").GetString() != "mod" || !enabled.Contains(id)) continue;
                Func<Mod, IDisposable?> install = id switch
                {
                    "noxus-particle-indices" => NoxusParticleIndices.Install,
                    _ => throw new InvalidDataException($"Unknown bundled mod patch: {id}")
                };
                owner.targets.Add(new(id, item.GetProperty("targetMod").GetString()!,
                    Version.Parse(item.GetProperty("targetModVersion").GetString()!), install));
            }
            if (owner.targets.Count == 0) return;
            owner.lifecycle.Add(new Hook(PerfPatchManager.Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)owner.Load));
            owner.lifecycle.Add(new Hook(PerfPatchManager.Method(typeof(ModLoader), "Unload"), (UnloadHook)owner.Unload));
            session.Add(owner);
        }
        catch (Exception ex)
        {
            owner.Dispose();
            Console.WriteLine($"[ModPatches] Could not initialize targeted patches: {ex}");
        }
    }

    private void Load(Action<CancellationToken> next, CancellationToken token)
    {
        Clear(applied);
        next(token);
        foreach (var target in targets)
        {
            if (!ModLoader.TryGetMod(target.Mod, out var mod) || mod.Version != target.Version)
            {
                Console.WriteLine($"[ModPatches] Skipped {target.Id}: requires {target.Mod} {target.Version}.");
                continue;
            }
            try
            {
                var hook = target.Install(mod);
                if (hook != null) applied.Add(hook);
                Console.WriteLine($"[ModPatches] {target.Id}: {(hook != null ? "active" : "skipped (incompatible method)")}.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ModPatches] Skipped {target.Id}: {ex}");
            }
        }
    }

    private bool Unload(Func<bool> next)
    {
        Clear(applied);
        return next();
    }

    public void Dispose()
    {
        Clear(applied);
        Clear(lifecycle);
    }

    private static void Clear(List<IDisposable> hooks)
    {
        for (int i = hooks.Count - 1; i >= 0; i--) hooks[i].Dispose();
        hooks.Clear();
    }
}
