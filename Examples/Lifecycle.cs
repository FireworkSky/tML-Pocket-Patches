using System;
using Pocket.Patches;

[assembly: PocketPatch("example.lifecycle", "Patch lifecycle", "1.0.0", "Example.Lifecycle")]

namespace Example;

public sealed class Lifecycle : IPocketPatch
{
    public void Install(PatchContext context) => Console.WriteLine($"[Lifecycle] Loaded for {context.Game.GetName().Name}");
    public void Dispose() => Console.WriteLine("[Lifecycle] Unloaded");
}
