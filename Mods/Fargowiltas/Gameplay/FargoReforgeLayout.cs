using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameInput;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
	private FieldInfo fargoReforgePanel, fargoReforgeSlot;
	private MethodInfo fargoHandleItem;
	private Action handleReforgeDrop;
	private readonly FargoPlacement reforgePlace = new(), reforgeSlotPlace = new();

	private void BindFargoReforge(Assembly mutant)
	{
		RestoreFargoReforge();
		fargoReforgePanel = fargoReforgeSlot = null;
		fargoHandleItem = null;
		var state = mutant?.GetType("Fargowiltas.Common.Systems.AutoReforgeUI");
		if (state == null || !typeof(UIState).IsAssignableFrom(state)) return;
		const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		var panel = state.GetField("BackPanel", flags);
		var slot = state.GetField("ItemSlotPanel", flags);
		if (panel == null || slot == null || !typeof(UIElement).IsAssignableFrom(panel.FieldType)
			|| !typeof(UIElement).IsAssignableFrom(slot.FieldType)) return;
		fargoReforgePanel = panel;
		fargoReforgeSlot = slot;
		var handle = slot.FieldType.GetMethod("HandleItem", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
		if (handle?.ReturnType == typeof(void) && !handle.ContainsGenericParameters) fargoHandleItem = handle;
	}

	// Fargo intercepts the NPC button before Terraria sets InReforgeMenu.
	private bool FargoReforgeVisible => reforgePlace.Element?.Parent is UIState state
		&& reforgePlace.Interface.CurrentState == state && reforgeSlotPlace.Element?.Parent == state;

	private void RestoreFargoReforge()
	{
		reforgePlace.Restore();
		reforgeSlotPlace.Restore();
		handleReforgeDrop = null;
	}

	private bool PlaceFargoReforge(UserInterface ui, UIState state)
	{
		if (!Active || fargoReforgePanel.GetValue(state) is not UIElement panel || panel.Parent != state
			|| fargoReforgeSlot.GetValue(state) is not UIElement slot || slot.Parent != state) {
			RestoreFargoReforge();
			return false;
		}
		var inventory = new MobileInventoryLayout(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
		float scale = Math.Max(.01f, Main.UIScale);
		var size = panel.GetOuterDimensions();
		// The savings text starts 70 UI units above the panel. The item slot is
		// a sibling of the panel, while the hammer and prefix list are its children.
		var position = inventory.ReforgeWindowPosition(new Vector2(size.Width, size.Height + 70), scale);
		position.Y += 70;
		reforgePlace.Move(ui, panel, position);
		if (reforgeSlotPlace.Element != slot) handleReforgeDrop = fargoHandleItem?.CreateDelegate<Action>(slot);
		reforgeSlotPlace.Move(ui, slot, position + new Vector2(6));
		return true;
	}

	// This slot polls the native mouse in DrawSelf and has no LeftClick handler.
	// Let Fargo validate the item and rebuild its own prefix list exactly once.
	private bool TryFargoReforgeDrop(MobileExternalUiSystem.StorageHit target)
	{
		if (!FargoReforgeVisible || target.Slot != reforgeSlotPlace.Element || handleReforgeDrop == null) return false;
		using var viewport = new MobileUiScale.ViewportScope(target.Scale);
		NativeTouchClick(() => {
			Main.mouseX = (int)target.Point.X;
			Main.mouseY = (int)target.Point.Y;
			handleReforgeDrop();
		});
		return true;
	}
}
