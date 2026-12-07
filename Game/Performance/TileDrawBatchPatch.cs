using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// TileBatch.Begin binds the effect and buffers used by subsequent raw world draws.
/// Keep that setup in its original order, including when the tile batch is empty.
/// Avoids the <see cref="GraphicsDevice.GetVertexBuffers"/> allocation inside
/// <see cref="TileBatch"/> flush loops, and skips empty <c>SpriteSortMode.Immediate</c> /
/// deferred batches in <see cref="TileDrawing"/> (all IL edits guarded by <see cref="IlConflictGuard"/>).
/// </summary>
public static class TileDrawBatchPatch
{
    private const BindingFlags AnyFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void TileDrawingNoArgOrig(TileDrawing self);
    private delegate void TileDrawingNoArgHook(TileDrawingNoArgOrig orig, TileDrawing self);

    private delegate void TileDrawingDrawCustomOrig(TileDrawing self, bool solidLayer);
    private delegate void TileDrawingDrawCustomHook(TileDrawingDrawCustomOrig orig, TileDrawing self, bool solidLayer);

    private static Func<GraphicsDevice, VertexBufferBinding[]>? _getVertexBufferBindings;
    private static Func<GraphicsDevice, int>? _getVertexBufferCount;

    private static Func<TileDrawing, Dictionary<Point, int>>? _getHatRackPositions;
    private static Func<TileDrawing, Dictionary<Point, int>>? _getDisplayDollPositions;
    private static Func<TileDrawing, int[]>? _getSpecialsCount;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.TileBatching)
        {
            return created;
        }

        try
        {
            var hookOrder = new DetourConfig("app.com.tmlpocket.perf.tilebatch", priority: 900);
            int vbHooks = 0;
            int tileDrawingHooks = 0;

            if (TryEnsureVertexBufferAccessors())
            {
                GuardedHookResult drawBatchResult = IlConflictGuard.TryInstallILHook(
                    "TileBatch.DrawBatchVertexBuffer",
                    PerfPatchManager.Method(typeof(TileBatch), "DrawBatch"),
                    TryApplyZeroAllocVertexBufferLookup,
                    config: hookOrder);
                if (drawBatchResult.Hook is not null)
                {
                    created.Add(drawBatchResult.Hook);
                    vbHooks++;
                }

                GuardedHookResult sortedDrawBatchResult = IlConflictGuard.TryInstallILHook(
                    "TileBatch.SortedDrawBatchVertexBuffer",
                    PerfPatchManager.Method(typeof(TileBatch), "SortedDrawBatch"),
                    TryApplyZeroAllocVertexBufferLookup,
                    config: hookOrder);
                if (sortedDrawBatchResult.Hook is not null)
                {
                    created.Add(sortedDrawBatchResult.Hook);
                    vbHooks++;
                }
            }

            if (TryEnsureTileDrawingAccessors())
            {
                MethodInfo hatRacksMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawEntities_HatRacks");
                GuardedHookResult hatRackResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyHatRacks",
                    hatRacksMethod,
                    TryApplySkipEmptyHatRacks,
                    fallback: () => new Hook(hatRacksMethod, (TileDrawingNoArgHook)OnDrawEntitiesHatRacksFallback, hookOrder),
                    config: hookOrder);
                if (hatRackResult.Hook is not null)
                {
                    created.Add(hatRackResult.Hook);
                    tileDrawingHooks++;
                }

                MethodInfo displayDollsMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawEntities_DisplayDolls");
                GuardedHookResult displayDollResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyDisplayDolls",
                    displayDollsMethod,
                    TryApplySkipEmptyDisplayDolls,
                    fallback: () => new Hook(displayDollsMethod, (TileDrawingNoArgHook)OnDrawEntitiesDisplayDollsFallback, hookOrder),
                    config: hookOrder);
                if (displayDollResult.Hook is not null)
                {
                    created.Add(displayDollResult.Hook);
                    tileDrawingHooks++;
                }

                MethodInfo drawCustomMethod = PerfPatchManager.Method(typeof(TileDrawing), "DrawCustom", typeof(bool));
                GuardedHookResult drawCustomResult = IlConflictGuard.TryInstallILHook(
                    "TileDrawing.SkipEmptyDrawCustom",
                    drawCustomMethod,
                    TryApplySkipEmptyDrawCustom,
                    fallback: () => new Hook(drawCustomMethod, (TileDrawingDrawCustomHook)OnDrawCustomFallback, hookOrder),
                    config: hookOrder);
                if (drawCustomResult.Hook is not null)
                {
                    created.Add(drawCustomResult.Hook);
                    tileDrawingHooks++;
                }
            }

            Console.WriteLine(
                $"[MobilePerfTileBatch] Active: zeroAllocVb={vbHooks}/2, emptyPassGuards={tileDrawingHooks}/3.");
            return created;
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                created[i].Dispose();
            }

            throw;
        }
    }

    internal static VertexBufferBinding[] GetBoundVertexBuffers(GraphicsDevice device)
    {
        // Preserve the empty result when no vertex buffers are bound.
        return _getVertexBufferCount!(device) == 0
            ? Array.Empty<VertexBufferBinding>()
            : _getVertexBufferBindings!(device);
    }

    internal static bool HasHatRacks(TileDrawing self)
    {
        Dictionary<Point, int>? map = _getHatRackPositions?.Invoke(self);
        return map is null || map.Count > 0;
    }

    internal static bool HasDisplayDolls(TileDrawing self)
    {
        Dictionary<Point, int>? map = _getDisplayDollPositions?.Invoke(self);
        return map is null || map.Count > 0;
    }

    internal static bool HasCustomSpecialDraws(TileDrawing self, bool solidLayer)
    {
        int[]? counts = _getSpecialsCount?.Invoke(self);
        int index = solidLayer ? 14 : 13;
        return counts is null || (uint)index >= (uint)counts.Length || counts[index] > 0;
    }

    internal static bool TryApplyZeroAllocVertexBufferLookup(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(
                MoveType.Before,
                i => i.MatchLdarg(0),
                i => i.MatchLdfld(typeof(TileBatch), "_graphicsDevice"),
                i => i.MatchCallvirt(typeof(GraphicsDevice), nameof(GraphicsDevice.GetVertexBuffers)),
                i => i.MatchLdcI4(0),
                i => i.OpCode == CecilOpCodes.Ldelema,
                i => i.MatchCall(typeof(VertexBufferBinding), "get_VertexBuffer")))
        {
            return false;
        }

        // Replace only the array copy. The original code still reads binding zero.
        cursor.Index += 2;
        cursor.Next!.OpCode = CecilOpCodes.Call;
        cursor.Next.Operand = il.Import(PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(GetBoundVertexBuffers), typeof(GraphicsDevice)));
        return true;
    }

    internal static bool TryApplySkipEmptyHatRacks(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasHatRacks), typeof(TileDrawing)),
            passArg1: false);

    internal static bool TryApplySkipEmptyDisplayDolls(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasDisplayDolls), typeof(TileDrawing)),
            passArg1: false);

    internal static bool TryApplySkipEmptyDrawCustom(ILContext il) =>
        TryEmitEmptyGuardAtEntry(
            il,
            PerfPatchManager.Method(typeof(TileDrawBatchPatch), nameof(HasCustomSpecialDraws), typeof(TileDrawing), typeof(bool)),
            passArg1: true);

    private static bool TryEmitEmptyGuardAtEntry(ILContext il, MethodInfo predicate, bool passArg1)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        var cursor = new ILCursor(il);
        if (!IlConflictGuard.HasExpectedPattern(
                il,
                i => i.MatchCallvirt(typeof(SpriteBatch), nameof(SpriteBatch.Begin))))
        {
            return false;
        }

        ILLabel continueLabel = cursor.DefineLabel();
        cursor.Index = 0;
        cursor.MoveAfterLabels();
        cursor.Emit(CecilOpCodes.Ldarg_0);
        if (passArg1)
        {
            cursor.Emit(CecilOpCodes.Ldarg_1);
        }

        cursor.Emit(CecilOpCodes.Call, il.Import(predicate));
        cursor.Emit(CecilOpCodes.Brtrue, continueLabel);
        cursor.Emit(CecilOpCodes.Ret);
        cursor.MarkLabel(continueLabel);
        return true;
    }

    private static void OnDrawEntitiesHatRacksFallback(TileDrawingNoArgOrig orig, TileDrawing self)
    {
        if (HasHatRacks(self))
        {
            orig(self);
        }
    }

    private static void OnDrawEntitiesDisplayDollsFallback(TileDrawingNoArgOrig orig, TileDrawing self)
    {
        if (HasDisplayDolls(self))
        {
            orig(self);
        }
    }

    private static void OnDrawCustomFallback(TileDrawingDrawCustomOrig orig, TileDrawing self, bool solidLayer)
    {
        if (HasCustomSpecialDraws(self, solidLayer))
        {
            orig(self, solidLayer);
        }
    }

    private static bool TryEnsureVertexBufferAccessors()
    {
        FieldInfo? bindings = typeof(GraphicsDevice).GetField("vertexBufferBindings", AnyFlags);
        FieldInfo? count = typeof(GraphicsDevice).GetField("vertexBufferCount", AnyFlags);
        if (bindings?.FieldType != typeof(VertexBufferBinding[]) || count?.FieldType != typeof(int))
        {
            return false;
        }

        _getVertexBufferBindings = CreateInstanceFieldGetter<GraphicsDevice, VertexBufferBinding[]>(bindings);
        _getVertexBufferCount = CreateInstanceFieldGetter<GraphicsDevice, int>(count);
        return _getVertexBufferBindings is not null && _getVertexBufferCount is not null;
    }

    private static bool TryEnsureTileDrawingAccessors()
    {
        if (_getHatRackPositions is not null &&
            _getDisplayDollPositions is not null &&
            _getSpecialsCount is not null)
        {
            return true;
        }

        FieldInfo? hatRackField = typeof(TileDrawing).GetField("_hatRackTileEntityPositions", AnyFlags);
        FieldInfo? displayDollField = typeof(TileDrawing).GetField("_displayDollTileEntityPositions", AnyFlags);
        FieldInfo? specialsCountField = typeof(TileDrawing).GetField("_specialsCount", AnyFlags);

        if (hatRackField is null || displayDollField is null || specialsCountField is null)
        {
            return false;
        }

        _getHatRackPositions = CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(hatRackField);
        _getDisplayDollPositions = CreateInstanceFieldGetter<TileDrawing, Dictionary<Point, int>>(displayDollField);
        _getSpecialsCount = CreateInstanceFieldGetter<TileDrawing, int[]>(specialsCountField);
        return _getHatRackPositions is not null &&
            _getDisplayDollPositions is not null &&
            _getSpecialsCount is not null;
    }

    private static Func<TOwner, TField>? CreateInstanceFieldGetter<TOwner, TField>(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"GetField_{typeof(TOwner).Name}_{field.Name}",
                typeof(TField),
                new[] { typeof(TOwner) },
                typeof(TOwner),
                skipVisibility: true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(EmitOpCodes.Ldarg_0);
            il.Emit(EmitOpCodes.Ldfld, field);
            il.Emit(EmitOpCodes.Ret);
            return dm.CreateDelegate<Func<TOwner, TField>>();
        }
        catch
        {
            return null;
        }
    }
}
