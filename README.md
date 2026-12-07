# Bundled tML Android patches

Adapted from the user-supplied `D:/RotatingartLauncher/patches` on 2026-11-16. Upstream: RotatingartLauncher, GPL-3.0; full license in LICENSE. The mobile gameplay adaptations under Mods/*/Gameplay derive from MobileJoystick by yu, as credited in the launcher’s THIRD_PARTY_NOTICES.md. Upstream originals are unchanged.

| Upstream patch | Version | Launcher integration |
| --- | --- | --- |
| TModLoaderPatch | 1.2.0 | Existing Bootstrap imported-resource, social, logging, URL and platform adapters; no second base DLL |
| TModLoaderTouchPatch | 1.0.14 | Touch/: MonoMod-owned FNA polling, stable finger identity, Terraria pointer and cursor suppression |
| TModLoaderFullscreenPatch | 1.1.2 | Rendering/: EGL surface/drawable sync, fullscreen swap and actual first-frame notification |
| TModLoaderFrameRatePatch | 0.1.1 | FrameRate/: guarded native accumulator edits, 120 FPS foreground pacing, reload lifecycle; optional |
| MobileServerPatch | 0.1.0 | Hosting/: required experimental adapter with an exact upstream MVID guard, rollback and integrated host lifecycle |
| ConsolePatch | 1.0.3 | Compatibility/: supported console properties, colors, clear/read-key/signal compatibility |

Harmony prefixes use the launcher's RuntimeMethodHook/MonoMod owner. The hosting adapter initializes on every launch and falls back to client mode if the game assembly is unsupported. The optional frame-rate adapter retains its rollback behavior. The launcher loads adapters from the fixed APK assembly path. Configuration changes apply on the next game launch.

The upstream console ReadLine infinite wait and custom stdin transport were deliberately excluded: this launcher has no stdin pipe. Existing logger/encoding ownership remains in Bootstrap. No upstream hash-verification bypass or desktop folder browser is installed; the launcher's Steam ownership gate and own file browser remain authoritative. Unrelated Everest/SMAPI/MonoGame patches are outside this tML migration.

Compile against a precompiled tML release using scripts/build/prepare-game-references.ps1. The project never copies game references to output. No game source build is involved. Preserve this notice and LICENSE with redistributed patch binaries.

## Game patches

**Settings → Game patches** lists the base game and mod support separately. Each mod has its own directory and manifest under `Mods/<internal mod name>/`. [Game/manifest.json](Game/manifest.json) describes game-wide functionality. The Android catalog is generated from these manifests. The runtime embeds the mod manifests and matches the loaded mod before installing optional hooks.

- `Game/` contains tModLoader, Terraria and FNA adapters.
- `Mods/*/Gameplay/` contains integrations that compile into the launcher's gameplay assembly, sharing the touch, inventory and HUD types. Existing automatic adapters follow their target mod. A separately switchable gameplay system declares its full type name in `gameplaySystem`, with `required: false` and an explicit `defaultEnabled`. Optional managed features have separate IDs and switches. For example, [NoxusBoss](Mods/NoxusBoss/manifest.json) has separately switchable stargazing controls (enabled by default) and a particle index cache (disabled by default) for version 1.2.31.
- `Mods/*/Runtime/` contains managed hooks. A bundled optional hook declares its fully qualified `entryPoint` and exact `targetModVersion`. Its internal static `Install(Mod)` returns a disposable hook.
- [Runtime](Runtime) handles target matching, installation after content loading, teardown before unloading, source compilation and diagnostics. [Sdk](Sdk/Patch.cs) defines the external patch API.

### Import a patch

Choose **Import patch** in Game patches. Format-1 JSON remains available for launch arguments. For code, import the [single-file example](Examples/Lifecycle.cs) directly, or import a ZIP with a `.tmlpatch` extension. Imported code belongs to the active instance. Each feature starts disabled. Review its source before enabling it. It runs with the game's access to local files and saves. Reimporting a changed package requires a fresh selection and confirmation.

**Single C# file.** Use an assembly attribute with literal strings for package ID, display name, version and fully qualified entry type. To target a mod, append its internal name and optionally its exact version. The entry type must implement `IPocketPatch` and provide a public parameterless constructor. Release hooks and event handlers in `Dispose()`.

**Package.** Place `manifest.json` at the ZIP root, alongside the listed sources. This example uses the source from the single-file example.

```json
{
  "format": 2,
  "apiVersion": 1,
  "id": "example.lifecycle",
  "name": "Lifecycle example",
  "version": "1.0.0",
  "author": "Example",
  "description": "Logs when the patch is loaded or unloaded.",
  "scope": "game",
  "sources": ["Lifecycle.cs"],
  "patches": [
    {"id": "log", "name": "Log lifecycle", "entryPoint": "Example.Lifecycle"}
  ]
}
```

For a precompiled assembly, replace `sources` with `"assembly": "Lifecycle.dll"` and build against [the SDK project](Sdk/Pocket.Patches.Abstractions.csproj). A package can contain multiple features. Each feature can specify its own sources or assembly when the package has no payload default. Use relative paths with ASCII letters, digits, periods, underscores, hyphens and directory separators. Limits are 16 MiB compressed and unpacked, 128 archive entries and 64 features.

For mod patches set `scope` to `mod`, set package-level `targetMod` to the internal mod name, and optionally set a feature's `targetModVersions` to an array of exact versions. Empty or omitted versions match any loaded version. Optional `targetVersion` restricts tModLoader to a dotted version or version prefix. Changes take effect at the next launch. Features are applied again after in-game content reloads.

The first source patch needs the launcher's downloadable .NET reference pack. The game supplies Roslyn. The compiler can reference tModLoader, FNA, ReLogic, RuntimeDetour, the SDK and the targeted mod. It caches successful compilations per instance using the source, compiler and reference contents. Check the feature's last-run status and game log for target mismatches and compiler messages, including source paths and line numbers.

### Patch settings

Open the settings button on a patch in the launcher. A feature in a .tmlpatch manifest may declare a `settings` array. Each field has a unique `key`, a display `label`, a `type` and a typed `default`. Use `boolean` for switches, `integer` with inclusive `min` and `max` for numbers, or `choice` with a `choices` array of strings. A standalone .cs file can declare the same array in a single `// pocket-settings: [...]` line as shown in [Lifecycle.cs](Examples/Lifecycle.cs).

Saved values belong to the active instance and feature. A changed code package starts with the new revision’s defaults. At installation the launcher supplies the validated values as the JSON object `context.Settings`. For example, read an integer with `context.Settings.GetProperty("budget").GetInt32()`. Older packages receive an empty object. Editing settings does not enable external code.
