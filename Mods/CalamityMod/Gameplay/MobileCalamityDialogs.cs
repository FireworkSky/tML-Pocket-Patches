using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileCalamityUiSystem
{
	private static Func<object, bool> getAbleToSelectExoMech;
	private static Func<object, int> getViewedChargerId, getViewedFactoryId;
	private static Func<int> getCodebreakerTileId;
	private static Func<bool> getCodebreakerComms, getPopupAnyActive;
	private static Func<object> getActivePopup;
	private static Func<object, bool> getPopupIsActive;
	private static Func<float> getCodebreakerScale;
	private static Func<Vector2> getCodebreakerCenter;
	private static Asset<Texture2D> codebreakerDecrypterTex, codebreakerContactTex;
	private static Rectangle exoSelectionBounds;
	private static int codebreakerScrollFinger = -1;
	private static float codebreakerScrollLastY, codebreakerScrollRemainder;
	private static Func<Vector2, bool> dialogOverlayHit;
	private static GameInterfaceLayer exoWrappedInner;
	private static LegacyGameInterfaceLayer exoWrappedLayer;

	[UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrawSelf")]
	private static extern bool InvokeCalamityLayerDrawSelf(GameInterfaceLayer layer);

	private void RegisterDialogOverlays(Mod calamity)
	{
		getAbleToSelectExoMech = MemberGetter<bool>(calamityPlayerType, "AbleToSelectExoMech");
		getViewedChargerId = MemberGetter<int>(calamityPlayerType, "CurrentlyViewedChargerID");
		getViewedFactoryId = MemberGetter<int>(calamityPlayerType, "CurrentlyViewedFactoryID");

		Type codebreaker = calamity.Code.GetType("CalamityMod.UI.DraedonSummoning.CodebreakerUI");
		if (codebreaker != null) {
			getCodebreakerTileId = StaticGetter<int>(codebreaker, "ViewedTileEntityID");
			getCodebreakerComms = StaticGetter<bool>(codebreaker, "DisplayingCommunicationText");
			getCodebreakerScale = StaticGetter<float>(codebreaker, "GeneralScale");
			MethodInfo centerGetter = codebreaker.GetProperty("BackgroundCenter", Flags)?.GetMethod;
			if (centerGetter?.IsStatic == true && centerGetter.ReturnType == typeof(Vector2)) {
				getCodebreakerCenter = centerGetter.CreateDelegate<Func<Vector2>>();
				hooks.Add(new Hook(centerGetter, (Func<Func<Vector2>, Vector2>)HookCodebreakerCenter));
			}
			ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonSummoning/DraedonDecrypterBackground", out codebreakerDecrypterTex);
			ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonSummoning/DraedonContactPanel", out codebreakerContactTex);
		}

		Type popupManager = calamity.Code.GetType("CalamityMod.UI.PopupGUIManager");
		if (popupManager != null) {
			getPopupAnyActive = StaticGetter<bool>(popupManager, "AnyGUIsActive");
			PropertyInfo activeGuiProp = popupManager.GetProperty("GetActiveGUI", Flags);
			if (activeGuiProp?.GetMethod?.IsStatic == true) {
				getActivePopup = () => activeGuiProp.GetValue(null);
				getPopupIsActive = MemberGetter<bool>(activeGuiProp.PropertyType, "Active");
			}
		}

		dialogOverlayHit = HitsCalamityDialogOverlay;
		MobileExternalUiSystem.RegisterInteractiveOverlay(dialogOverlayHit);
	}

	private static Func<T> StaticGetter<T>(Type owner, string name)
	{
		MethodInfo getter = owner?.GetProperty(name, Flags)?.GetMethod;
		return getter?.IsStatic == true && getter.ReturnType == typeof(T) ? getter.CreateDelegate<Func<T>>() : null;
	}

	private static bool AbleToSelectExoMech() => PlayerFlag(getAbleToSelectExoMech);

	private static Vector2 HookCodebreakerCenter(Func<Vector2> orig)
	{
		Vector2 native = orig();
		if (!MobileInventorySystem.Active || getCodebreakerComms?.Invoke() == true)
			return native;
		int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
		if (width <= 0 || height <= 0) return native;
		float scale = getCodebreakerScale?.Invoke() ?? 1f;
		Vector2 size = (codebreakerDecrypterTex?.IsLoaded == true ? codebreakerDecrypterTex.Value.Size() : new Vector2(400f, 360f)) * scale;
		// Place the Codebreaker panel in the open center/right viewport instead of behind the left inventory grid.
		float halfW = size.X * 0.5f, halfH = size.Y * 0.5f;
		float targetX = Math.Clamp(width * 0.62f, halfW + 12f, Math.Max(halfW + 12f, width - halfW - 12f));
		float targetY = Math.Clamp(height * 0.5f, halfH + 12f, Math.Max(halfH + 12f, height - halfH - 12f));
		return new Vector2(targetX, targetY);
	}

	internal static ExternalUiTransform ComputeExoSelectionTransform(
		Vector2 playerTopWorld,
		Vector2 screenPosition,
		int viewportWidth,
		int viewportHeight,
		float gameplayScale,
		Vector2 playerTopScreen,
		out Rectangle interactiveBounds)
	{
		if (viewportWidth <= 0 || viewportHeight <= 0) {
			interactiveBounds = Rectangle.Empty;
			return ExternalUiTransform.Identity;
		}
		// Calamity, Infernum, and Wrath of the Machines all anchor the 3 mech icons just above LocalPlayer.Top - screenPosition.
		Vector2 nativeAnchor = playerTopWorld - screenPosition + new Vector2(0f, -24f);
		float maxScaleX = viewportWidth / 340f;
		float maxScaleY = viewportHeight / 260f;
		float maxScale = Math.Clamp(Math.Min(maxScaleX, maxScaleY), 0.5f, 1.85f);
		float scale = Math.Clamp(gameplayScale, Math.Min(1.1f, maxScale), maxScale);
		float marginX = Math.Min(viewportWidth * 0.5f, 145f * scale);
		float marginTop = Math.Min(viewportHeight * 0.35f, 125f * scale);
		float marginBottom = Math.Max(marginTop, viewportHeight * 0.66f);
		Vector2 desiredScreenAnchor = new(
			Math.Clamp(playerTopScreen.X, marginX, viewportWidth - marginX),
			Math.Clamp(playerTopScreen.Y - 24f * scale, marginTop, marginBottom));
		var transform = new ExternalUiTransform(scale, desiredScreenAnchor - nativeAnchor * scale);
		interactiveBounds = transform.Bounds(nativeAnchor - new Vector2(145f, 80f), new Vector2(290f, 150f));
		return transform;
	}

	private void ModifyDialogLayers(List<GameInterfaceLayer> layers)
	{
		bool selectingExo = AbleToSelectExoMech();
		if (!selectingExo) exoSelectionBounds = Rectangle.Empty;

		if (!selectingExo || MobileJoystickConfig.Instance?.EnableMobileControls != true
			|| MobileJoystickInput.UseNativeInterface || Main.gameMenu) return;

		int exoIndex = layers.FindIndex(l => l.Active && l.Name == "Exo Mech Selection");
		if (exoIndex < 0) return;

		GameInterfaceLayer inner = layers[exoIndex];
		if (!ReferenceEquals(inner, exoWrappedLayer)) {
			exoWrappedInner = inner;
			exoWrappedLayer ??= new LegacyGameInterfaceLayer("Exo Mech Selection", DrawExoSelectionWrapped, InterfaceScaleType.None);
			exoWrappedLayer.Active = true;
			layers[exoIndex] = exoWrappedLayer;
			MobileExternalUiSystem.MarkModLayer(exoWrappedLayer);
		}
	}

	private static bool DrawExoSelectionWrapped()
	{
		GameInterfaceLayer inner = exoWrappedInner;
		if (inner == null) return true;
		if (!AbleToSelectExoMech()) {
			exoSelectionBounds = Rectangle.Empty;
			return InvokeCalamityLayerDrawSelf(inner);
		}

		Vector2 playerTopScreen = MobileWorldInteraction.ToScreen(Main.LocalPlayer.Top);
		ExternalUiTransform transform = ComputeExoSelectionTransform(
			Main.LocalPlayer.Top,
			Main.screenPosition,
			PlayerInput.RealScreenWidth,
			PlayerInput.RealScreenHeight,
			MobileUiScale.GameplayLayerScale,
			playerTopScreen,
			out Rectangle bounds);
		exoSelectionBounds = bounds;

		if (!MobileItemDrawing.Begun(Main.spriteBatch))
			return InvokeCalamityLayerDrawSelf(inner);

		using var drawState = new MobileItemDrawing(Main.spriteBatch, transform.Matrix);
		MobileItemDrawing.RestartWithTransform(Main.spriteBatch, transform.Matrix);
		using var pointer = new MobileModPopupTouch.PointerScope.LayerCoordinates(transform, 1f);
		return InvokeCalamityLayerDrawSelf(inner);
	}

	private static Rectangle ComputeCodebreakerCommsBounds()
	{
		int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
		if (width <= 0 || height <= 0) return Rectangle.Empty;
		float scale = getCodebreakerScale?.Invoke() ?? 1f;
		Vector2 size = (codebreakerContactTex?.IsLoaded == true ? codebreakerContactTex.Value.Size() : new Vector2(640f, 400f)) * scale * 1.4f;
		return Utils.CenteredRectangle(new Vector2(width * 0.5f, height * 0.5f), size);
	}

	private static bool HasActiveModalPopup()
	{
		if (getActivePopup != null && getPopupIsActive != null)
			return getActivePopup() is object gui && getPopupIsActive(gui);
		return getPopupAnyActive?.Invoke() == true;
	}

	public override void PostUpdateInput()
	{
		UpdateCodebreakerTouchScroll();
	}

	private static void UpdateCodebreakerTouchScroll()
	{
		bool commsOpen = Main.playerInventory && !Main.gameMenu && MobileTouchInput.UsingTouch
			&& (getCodebreakerTileId?.Invoke() ?? -1) != -1 && getCodebreakerComms?.Invoke() == true;
		Rectangle commsBounds = commsOpen ? ComputeCodebreakerCommsBounds() : Rectangle.Empty;
		if (!commsOpen || commsBounds.IsEmpty) {
			codebreakerScrollFinger = -1;
			codebreakerScrollRemainder = 0f;
			return;
		}

		List<MobileTouchContact> touches = MobileTouchInput.GetState();
		if (codebreakerScrollFinger >= 0) {
			bool stillPresent = false;
			for (int i = 0; i < touches.Count; i++) {
				MobileTouchContact touch = touches[i];
				if (touch.Id != codebreakerScrollFinger) continue;
				stillPresent = !touch.IsReleased;
				if (stillPresent) {
					float dy = touch.Position.Y - codebreakerScrollLastY;
					codebreakerScrollLastY = touch.Position.Y;
					codebreakerScrollRemainder += dy;
					const float pixelsPerNotch = 24f;
					int notches = (int)(codebreakerScrollRemainder / pixelsPerNotch);
					if (notches != 0) {
						codebreakerScrollRemainder -= notches * pixelsPerNotch;
						MobileMouseButtons.Scroll(notches);
					}
				}
				break;
			}
			if (!stillPresent) {
				codebreakerScrollFinger = -1;
				codebreakerScrollRemainder = 0f;
			}
			return;
		}

		for (int i = 0; i < touches.Count; i++) {
			MobileTouchContact touch = touches[i];
			if (touch.State != TouchPhase.Pressed || !commsBounds.Contains(touch.Position.ToPoint())) continue;
			codebreakerScrollFinger = touch.Id;
			codebreakerScrollLastY = touch.Position.Y;
			codebreakerScrollRemainder = 0f;
			break;
		}
	}

	private static bool HitsCalamityDialogOverlay(Vector2 point)
	{
		Point p = point.ToPoint();
		if (AbleToSelectExoMech() && !exoSelectionBounds.IsEmpty && exoSelectionBounds.Contains(p))
			return true;

		if (HasActiveModalPopup())
			return true;

		if (Main.playerInventory) {
			int codebreakerId = getCodebreakerTileId?.Invoke() ?? -1;
			if (codebreakerId != -1) {
				if (getCodebreakerComms?.Invoke() == true) {
					if (ComputeCodebreakerCommsBounds().Contains(p)) return true;
				}
				else {
					float scale = getCodebreakerScale?.Invoke() ?? 1f;
					Vector2 center = getCodebreakerCenter?.Invoke() ?? new Vector2(500f, PlayerInput.RealScreenHeight * 0.5f + 115f);
					Vector2 size = (codebreakerDecrypterTex?.IsLoaded == true ? codebreakerDecrypterTex.Value.Size() : new Vector2(400f, 360f)) * scale;
					Rectangle bounds = Utils.CenteredRectangle(center, size);
					bounds.Inflate(16, 16);
					if (bounds.Contains(p)) return true;
				}
			}

			if (HitsWorldTileEntitySlots(getViewedChargerId, new Vector2(-12f, -90f), new Vector2(54f, 12f), p))
				return true;
			if (HitsWorldTileEntitySlots(getViewedFactoryId, new Vector2(-12f, -42f), new Vector2(58f, 16f), p))
				return true;
		}
		return false;
	}

	private static bool HitsWorldTileEntitySlots(Func<object, int> getTileEntityId, Vector2 worldMinOffset, Vector2 worldMaxOffset, Point screenPoint)
	{
		if (getTileEntityId == null || CalamityPlayer is not object player) return false;
		int id = getTileEntityId(player);
		if (id < 0 || !TileEntity.ByID.TryGetValue(id, out TileEntity te)) return false;
		Vector2 baseWorld = te.Position.ToWorldCoordinates(0f, 0f);
		Vector2 a = MobileWorldInteraction.ToScreen(baseWorld + worldMinOffset);
		Vector2 b = MobileWorldInteraction.ToScreen(baseWorld + worldMaxOffset);
		int minX = (int)MathF.Floor(Math.Min(a.X, b.X)) - 8;
		int minY = (int)MathF.Floor(Math.Min(a.Y, b.Y)) - 8;
		int maxX = (int)MathF.Ceiling(Math.Max(a.X, b.X)) + 8;
		int maxY = (int)MathF.Ceiling(Math.Max(a.Y, b.Y)) + 8;
		return screenPoint.X >= minX && screenPoint.X <= maxX && screenPoint.Y >= minY && screenPoint.Y <= maxY;
	}

	private static void ClearDialogState()
	{
		exoSelectionBounds = Rectangle.Empty;
		exoWrappedInner = null;
		codebreakerScrollFinger = -1;
		codebreakerScrollRemainder = 0f;
	}

	private static void UnloadDialogOverlays()
	{
		MobileExternalUiSystem.UnregisterInteractiveOverlay(dialogOverlayHit);
		dialogOverlayHit = null;
		ClearDialogState();
		exoWrappedLayer = null;
		getAbleToSelectExoMech = null;
		getViewedChargerId = getViewedFactoryId = null;
		getCodebreakerTileId = null;
		getCodebreakerComms = getPopupAnyActive = null;
		getActivePopup = null;
		getPopupIsActive = null;
		getCodebreakerScale = null;
		getCodebreakerCenter = null;
		codebreakerDecrypterTex = codebreakerContactTex = null;
	}
}
