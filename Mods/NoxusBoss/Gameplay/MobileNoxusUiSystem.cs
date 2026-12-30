using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

internal sealed class MobileNoxusUiSystem : MobileSystem
{
	private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

	private readonly List<IDisposable> hooks = new();
	private static Func<float> getDraedonAcceptanceOpacity;
	private static Func<bool> getSolynDialogVisible;
	private static Func<object, float> getSolynContinueHover;
	private static Action<object, float> setSolynContinueHover;
	private static Func<bool> getNoteActive;
	private static Func<TileEntity> getBookExchangeEntity;
	private static Func<TileEntity> getUniverseImagerEntity;
	private static Func<float> getHotbarCensorOpacity;
	private static Func<List<int>> getBlockedHotbarSlots;
	private static Func<Vector2, bool> overlayHit;
	private static GameInterfaceLayer draedonWrappedInner;
	private static LegacyGameInterfaceLayer draedonWrappedLayer;
	private static LegacyGameInterfaceLayer hotbarCensorLayer;

	[UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrawSelf")]
	private static extern bool InvokeNoxusLayerDrawSelf(GameInterfaceLayer layer);

	public override void PostSetupContent()
	{
		if (Main.dedServ || !ModLoader.TryGetMod("NoxusBoss", out Mod noxus) || noxus?.Code == null)
			return;
		Assembly asm = noxus.Code;

		Type acceptanceType = asm.GetType("NoxusBoss.Content.NPCs.Bosses.Draedon.DraedonDialogue.DraedonAcceptanceUISystem");
		getDraedonAcceptanceOpacity = StaticGetter<float>(acceptanceType, "Opacity");

		Type solynSystemType = asm.GetType("NoxusBoss.Core.Graphics.UI.SolynDialogue.SolynDialogSystem");
		getSolynDialogVisible = StaticGetter<bool>(solynSystemType, "Visible");

		Type solynManagerType = asm.GetType("NoxusBoss.Core.Graphics.UI.SolynDialogue.SolynDialogUIManager");
		if (solynManagerType != null) {
			PropertyInfo hoverProp = solynManagerType.GetProperty("ContinueButtonHoverTimer", Flags);
			MethodInfo renderContinue = solynManagerType.GetMethod("RenderContinueButton", Flags, null, new[] { typeof(Vector2) }, null);
			if (hoverProp?.GetMethod != null && hoverProp.SetMethod != null && hoverProp.PropertyType == typeof(float)
				&& renderContinue != null && !renderContinue.IsStatic && renderContinue.ReturnType == typeof(void)) {
				ParameterExpression objParam = Expression.Parameter(typeof(object), "self");
				ParameterExpression valParam = Expression.Parameter(typeof(float), "value");
				UnaryExpression typedSelf = Expression.Convert(objParam, solynManagerType);
				getSolynContinueHover = Expression.Lambda<Func<object, float>>(
					Expression.Property(typedSelf, hoverProp), objParam).Compile();
				setSolynContinueHover = Expression.Lambda<Action<object, float>>(
					Expression.Assign(Expression.Property(typedSelf, hoverProp), valParam), objParam, valParam).Compile();

				hooks.Add(new Hook(renderContinue, (Action<Action<object, Vector2>, object, Vector2>)HookRenderContinueButton));
			}
		}

		Type noteType = asm.GetType("NoxusBoss.Core.Graphics.UI.HandwrittenNote.HandwrittenNoteUI");
		getNoteActive = StaticGetter<bool>(noteType, "Active");

		getBookExchangeEntity = BindModSystemTileEntity(asm, "NoxusBoss.Core.Graphics.UI.Books.SolynBookExchangeUI");
		getUniverseImagerEntity = BindModSystemTileEntity(asm, "NoxusBoss.Core.Graphics.UI.GraphicalUniverseImager.UniverseImagerUI");

		Type censorType = asm.GetType("NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.HotbarUICensorSystem");
		getHotbarCensorOpacity = StaticGetter<float>(censorType, "CensorOpacity");
		getBlockedHotbarSlots = StaticGetter<List<int>>(censorType, "BlockedInventorySlotIndices");

		overlayHit = HitsNoxusOverlay;
		MobileExternalUiSystem.RegisterInteractiveOverlay(overlayHit);
	}

	private static Func<T> StaticGetter<T>(Type owner, string name)
	{
		MethodInfo getter = owner?.GetProperty(name, Flags)?.GetMethod;
		return getter?.IsStatic == true && getter.ReturnType == typeof(T) ? getter.CreateDelegate<Func<T>>() : null;
	}

	private static Func<TileEntity> BindModSystemTileEntity(Assembly asm, string systemTypeName)
	{
		Type systemType = asm.GetType(systemTypeName);
		if (systemType == null) return null;
		PropertyInfo prop = systemType.GetProperty("VisibleTileEntity", Flags);
		if (prop?.GetMethod == null || !typeof(TileEntity).IsAssignableFrom(prop.PropertyType)) return null;
		MethodInfo getInstance = typeof(ModContent).GetMethod(nameof(ModContent.GetInstance), BindingFlags.Public | BindingFlags.Static)
			?.MakeGenericMethod(systemType);
		object instance = getInstance?.Invoke(null, null);
		if (instance == null) return null;
		return Expression.Lambda<Func<TileEntity>>(
			Expression.Convert(Expression.Property(Expression.Constant(instance, systemType), prop), typeof(TileEntity))).Compile();
	}

	// RenderContinueButton requires ContinueButtonHoverTimer > 0 before honoring a click,
	// then decays it by -1 when not hovered. On touchscreens there is no prior hover frame,
	// so seed the timer right before single-tap dispatch (missed taps still decay back to 0).
	private static void HookRenderContinueButton(Action<object, Vector2> orig, object self, Vector2 position)
	{
		if (MobileTouchInput.UsingTouch && Main.mouseLeft && Main.mouseLeftRelease
			&& getSolynContinueHover != null && setSolynContinueHover != null
			&& getSolynContinueHover(self) <= 0f) {
			setSolynContinueHover(self, 0.15f);
		}
		orig(self, position);
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		if (Main.gameMenu || MobileJoystickConfig.Instance?.EnableMobileControls != true
			|| MobileJoystickInput.UseNativeInterface) return;

		// DraedonAcceptanceUISystem registers its layer with InterfaceScaleType.Game while drawing
		// in Main.ScreenSize pixels and hit-testing Main.MouseScreen. Run it unscaled so mobile zoom
		// never shifts the prompt away from its hitbox.
		int acceptanceIndex = layers.FindIndex(l => l.Active && l.Name == "Wrath of the Gods: Draedon Acceptance UI");
		if (acceptanceIndex >= 0 && layers[acceptanceIndex].ScaleType != InterfaceScaleType.None) {
			GameInterfaceLayer inner = layers[acceptanceIndex];
			if (!ReferenceEquals(inner, draedonWrappedLayer)) {
				draedonWrappedInner = inner;
				draedonWrappedLayer ??= new LegacyGameInterfaceLayer(inner.Name, DrawDraedonAcceptanceUnscaled, InterfaceScaleType.None);
				draedonWrappedLayer.Active = true;
				layers[acceptanceIndex] = draedonWrappedLayer;
				MobileExternalUiSystem.MarkModLayer(draedonWrappedLayer);
			}
		}

		// Mirror Nameless Deity's hotbar slot censor onto the mobile hotbar layer when active.
		if ((getHotbarCensorOpacity?.Invoke() ?? 0f) > 0f && !Main.playerInventory && !Main.LocalPlayer.ghost) {
			int hotbarIndex = layers.FindIndex(l => l.Active && l.Name == MobileJoystickSystem.HotbarLayerName);
			if (hotbarIndex >= 0) {
				hotbarCensorLayer ??= new LegacyGameInterfaceLayer("MobileJoystick: Noxus Hotbar Censor", DrawMobileHotbarCensor, InterfaceScaleType.None);
				hotbarCensorLayer.Active = true;
				layers.Insert(hotbarIndex + 1, hotbarCensorLayer);
			}
		}
	}

	private static bool DrawDraedonAcceptanceUnscaled()
		=> draedonWrappedInner == null || InvokeNoxusLayerDrawSelf(draedonWrappedInner);

	private static bool DrawMobileHotbarCensor()
	{
		float opacity = getHotbarCensorOpacity?.Invoke() ?? 0f;
		if (opacity <= 0f || Main.playerInventory || Main.LocalPlayer.ghost) return true;
		List<int> blocked = getBlockedHotbarSlots?.Invoke();
		if (blocked == null || blocked.Count == 0) return true;
		Texture2D pixel = TextureAssets.MagicPixel.Value;
		var hotbar = MobileJoystickLayout.CreateHotbarLayout(MobileJoystickConfig.Instance, PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
		ulong tickSeed = (Main.GameUpdateCount / 5UL) + 1UL;
		Color fill = new Color(16, 12, 24) * Math.Clamp(opacity * 0.92f, 0f, 1f);
		Color glitchA = new Color(215, 70, 255) * Math.Clamp(opacity * 0.45f, 0f, 1f);
		Color glitchB = new Color(75, 245, 255) * Math.Clamp(opacity * 0.45f, 0f, 1f);
		for (int i = 0; i < blocked.Count; i++) {
			int slot = blocked[i];
			if ((uint)slot >= MobileHotbarLayout.SlotCount) continue;
			Rectangle cell = hotbar.GetSlot(slot);
			if (cell.Width <= 0 || cell.Height <= 0) continue;
			Main.spriteBatch.Draw(pixel, cell, fill);
			ulong seed = (tickSeed + (ulong)slot * 31UL) << 7;
			int barY1 = cell.Y + (int)(Utils.RandomFloat(ref seed) * Math.Max(1, cell.Height - 4));
			int barY2 = cell.Y + (int)(Utils.RandomFloat(ref seed) * Math.Max(1, cell.Height - 4));
			Main.spriteBatch.Draw(pixel, new Rectangle(cell.X + 2, barY1, Math.Max(1, cell.Width - 4), 3), glitchA);
			Main.spriteBatch.Draw(pixel, new Rectangle(cell.X + 2, barY2, Math.Max(1, cell.Width - 4), 2), glitchB);
		}
		return true;
	}

	private static bool HitsNoxusOverlay(Vector2 point)
	{
		Point p = point.ToPoint();
		int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
		if (width <= 0 || height <= 0) return false;

		if ((getDraedonAcceptanceOpacity?.Invoke() ?? 0f) > 0.01f) {
			Vector2 center = new(width * 0.5f, height * 0.6f);
			Vector2 size = new(Math.Max(420f, width * 0.48f), Math.Max(100f, height * 0.16f));
			if (Utils.CenteredRectangle(center, size).Contains(p)) return true;
		}

		if (getSolynDialogVisible?.Invoke() == true) {
			float scale = Math.Max(width / 1920f, Math.Min(1f, width / 800f));
			Vector2 center = new(width * 0.5f, height * 0.75f);
			int halfW = (int)MathF.Ceiling(430f * scale);
			int top = Math.Max(0, (int)MathF.Floor(center.Y - 220f * scale));
			int bottom = Math.Min(height, (int)MathF.Ceiling(center.Y + 230f * scale));
			if (p.X >= center.X - halfW && p.X <= center.X + halfW && p.Y >= top && p.Y <= bottom)
				return true;
		}

		if (getNoteActive?.Invoke() == true)
			return true;

		if (getBookExchangeEntity?.Invoke() is TileEntity tent) {
			Vector2 worldBottom = tent.Position.ToVector2() * 16f + new Vector2(88f, -54f);
			if (HitsProjectedWorldBox(worldBottom + new Vector2(-280f, -270f), worldBottom + new Vector2(460f, 50f), p))
				return true;
		}

		if (getUniverseImagerEntity?.Invoke() is TileEntity imager) {
			Vector2 worldCenter = imager.Position.ToVector2() * 16f + new Vector2(16f, -142f);
			if (HitsProjectedWorldBox(worldCenter + new Vector2(-260f, -180f), worldCenter + new Vector2(260f, 180f), p))
				return true;
		}

		return false;
	}

	private static bool HitsProjectedWorldBox(Vector2 worldMin, Vector2 worldMax, Point screenPoint)
	{
		Vector2 a = MobileWorldInteraction.ToScreen(worldMin);
		Vector2 b = MobileWorldInteraction.ToScreen(worldMax);
		int minX = (int)MathF.Floor(Math.Min(a.X, b.X)) - 10;
		int minY = (int)MathF.Floor(Math.Min(a.Y, b.Y)) - 10;
		int maxX = (int)MathF.Ceiling(Math.Max(a.X, b.X)) + 10;
		int maxY = (int)MathF.Ceiling(Math.Max(a.Y, b.Y)) + 10;
		return screenPoint.X >= minX && screenPoint.X <= maxX && screenPoint.Y >= minY && screenPoint.Y <= maxY;
	}

	public override void OnWorldUnload()
	{
		draedonWrappedInner = null;
	}

	public override void Unload()
	{
		MobileExternalUiSystem.UnregisterInteractiveOverlay(overlayHit);
		overlayHit = null;
		foreach (var hook in hooks) hook.Dispose();
		hooks.Clear();
		draedonWrappedInner = null;
		draedonWrappedLayer = null;
		hotbarCensorLayer = null;
		getDraedonAcceptanceOpacity = null;
		getSolynDialogVisible = null;
		getSolynContinueHover = null;
		setSolynContinueHover = null;
		getNoteActive = null;
		getBookExchangeEntity = null;
		getUniverseImagerEntity = null;
		getHotbarCensorOpacity = null;
		getBlockedHotbarSlots = null;
	}
}
