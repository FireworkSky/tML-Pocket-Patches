using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using Terraria.GameContent;

namespace MobileLauncher.Patches.Compatibility;

internal static class ItemStackFontFallback
{
    internal static void Install(List<IDisposable> hooks)
    {
        var font = typeof(DynamicSpriteFont);
        var getCharData = font.GetMethod("GetCharacterData", BindingFlags.NonPublic | BindingFlags.Instance);
        var isSupported = font.GetMethod(nameof(DynamicSpriteFont.IsCharacterSupported));
        if (getCharData == null || isSupported == null) return;
        // Drawing, measurement and word wrapping all use this lookup. Only intercept its miss path.
        hooks.Add(new ILHook(getCharData, il =>
        {
            var cursor = new ILCursor(il);
            if (!cursor.TryGotoNext(instruction => instruction.MatchLdfld<DynamicSpriteFont>("_defaultCharacterData")))
                return;
            cursor.Remove();
            cursor.Emit(OpCodes.Ldarg_1);
            cursor.EmitDelegate<Func<DynamicSpriteFont, char, DynamicSpriteFont.SpriteCharacterData>>(
                (face, character) => TryFallback(face, character, out var glyph) ? glyph : face.DefaultCharacterData);
        }));
        hooks.Add(new Hook(isSupported,
            (Func<Func<DynamicSpriteFont, char, bool>, DynamicSpriteFont, char, bool>)
            ((original, face, character) => original(face, character) || TryFallback(face, character, out _))));
    }

    private static bool TryFallback(DynamicSpriteFont face, char character, out DynamicSpriteFont.SpriteCharacterData glyph)
    {
        glyph = default;
        return ReferenceEquals(face, FontAssets.ItemStack?.Value) &&
            FontAssets.MouseText?.Value is { } fallback && fallback.SpriteCharacters.TryGetValue(character, out glyph);
    }
}
