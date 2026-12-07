using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileCalamityUiSystem
{
	private sealed record CodebreakerApi(PropertyInfo ViewedId, PropertyInfo Center, PropertyInfo Scale, PropertyInfo InDialog,
		FieldInfo Count, FieldInfo Bloody, FieldInfo Countdown, FieldInfo HeldSchematic, MethodInfo CellClick, MethodInfo SchematicClick,
		int VeinType, Asset<Texture2D> Background, Asset<Texture2D> Slot, Asset<Texture2D> SchematicSlot);
	private static CodebreakerApi computerApi;
	private static bool consumedComputerClick;

	private void RegisterCodebreaker(Mod calamity)
	{
		Type ui = calamity.Code.GetType("CalamityMod.UI.DraedonSummoning.CodebreakerUI");
		Type entity = calamity.Code.GetType("CalamityMod.TileEntities.TECodebreaker");
		if (ui == null || entity == null) return;
		var draw = ui.GetMethod("Draw", Flags, null, new[] { typeof(SpriteBatch) }, null);
		var viewedId = ui.GetProperty("ViewedTileEntityID", Flags);
		var center = ui.GetProperty("BackgroundCenter", Flags);
		var scale = ui.GetProperty("GeneralScale", Flags);
		var inDialog = ui.GetProperty("DisplayingCommunicationText", Flags);
		var count = entity.GetField("InputtedCellCount", Flags);
		var bloody = entity.GetField("ContainsBloodyVein", Flags);
		var countdown = entity.GetField("DecryptionCountdown", Flags);
		var heldSchematic = entity.GetField("HeldSchematicID", Flags);
		var cellClick = ui.GetMethod("HandleCellSlotInteractions", Flags, null, new[] { entity, typeof(Item), typeof(Vector2), typeof(Vector2) }, null);
		var schematicClick = ui.GetMethod("HandleSchematicSlotInteractions", Flags, null, new[] { entity, typeof(Vector2), typeof(Vector2) }, null);
		if (draw?.IsStatic != true || draw.ReturnType != typeof(void) || viewedId?.PropertyType != typeof(int)
			|| center?.PropertyType != typeof(Vector2) || scale?.PropertyType != typeof(float) || inDialog?.PropertyType != typeof(bool)
			|| count?.FieldType != typeof(int) || bloody?.FieldType != typeof(bool) || countdown?.FieldType != typeof(int)
			|| cellClick?.IsStatic != true || cellClick.ReturnType != typeof(void)) return;
		if (!ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonSummoning/DraedonDecrypterBackground", out var background)
			|| !ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonsArsenal/PowerCellSlot_Empty", out var slot)
			|| !calamity.TryFind<ModItem>("BloodyVein", out var vein)) return;
		ModContent.RequestIfExists<Texture2D>("CalamityMod/UI/DraedonSummoning/EncryptedSchematicSlotBackground", out var schematicSlot);
		computerApi = new(viewedId, center, scale, inDialog, count, bloody, countdown, heldSchematic, cellClick, schematicClick,
			vein.Type, background, slot, schematicSlot);
		hooks.Add(new Hook(draw, (Action<Action<SpriteBatch>, SpriteBatch>)DrawCodebreaker));
	}

	private static bool TryGetCodebreakerSlot(Vector2 pointer, out TileEntity entity, out bool schematic)
	{
		entity = null;
		schematic = false;
		var api = computerApi;
		if (api == null || !MobileInventorySystem.Active || !Main.hasFocus || Main.mapFullscreen || Main.LocalPlayer.channel || Main.LocalPlayer.dead
			|| MobileExternalUiSystem.BlocksInventory(pointer)) return false;
		int id = (int)api.ViewedId.GetValue(null);
		if (id < 0 || !TileEntity.ByID.TryGetValue(id, out entity) || !api.Count.DeclaringType.IsInstanceOfType(entity)
			|| (bool)api.InDialog.GetValue(null)) return false;
		Vector2 worldCenter = new(entity.Position.X * 16 + 40, entity.Position.Y * 16 + 64);
		if (Vector2.DistanceSquared(Main.LocalPlayer.Center, worldCenter) > 270f * 270f) return false;
		// CodebreakerUI draws on a None-scale layer and includes UIScale in GeneralScale.
		float scale = (float)api.Scale.GetValue(null);
		Vector2 center = (Vector2)api.Center.GetValue(null) + (new Vector2(60f) - api.Background.Value.Size() * .5f) * scale;
		if (Utils.CenteredRectangle(center, api.Slot.Value.Size() * scale).Contains(pointer.ToPoint())) return true;
		if (api.SchematicClick?.IsStatic != true || api.SchematicClick.ReturnType != typeof(void) || api.HeldSchematic?.FieldType != typeof(int)
			|| api.SchematicSlot == null) return false;
		center.Y += 70f * scale;
		schematic = Utils.CenteredRectangle(center, api.SchematicSlot.Value.Size() * scale).Contains(pointer.ToPoint());
		return schematic;
	}

	private static bool UseCodebreakerSlot(TileEntity entity, bool schematic, Item source, int amount, bool sourceAllowed)
	{
		consumedComputerClick = true;
		var api = computerApi;
		if (!sourceAllowed || source == null || (int)api.Countdown.GetValue(entity) > 0) return true;
		Item cursor = Main.mouseItem;
		bool fromBag = !ReferenceEquals(cursor, source);
		Item[] inventory = Main.LocalPlayer.inventory;
		int index = fromBag ? Array.FindIndex(inventory, item => ReferenceEquals(item, source)) : -1;
		if (fromBag && (index < 0 || !cursor.IsAir || source.IsAir)) return true;

		// Calamity swaps the entire cursor item. For a split swap, only offer
		// an explicitly selected single item from the bag, leaving the cursor
		// available for the schematic that comes out of the dock.
		int heldBefore = 0;
		bool splitSwap = false;
		if (schematic && source.stack > 1) {
			heldBefore = (int)api.HeldSchematic.GetValue(entity);
			if (heldBefore != 0) {
				if (!fromBag || amount != 1) return true;
				splitSwap = true;
			}
			amount = 1;
		}
		bool split = amount > 0 && amount < source.stack;
		bool left = Main.mouseLeft, release = Main.mouseLeftRelease;
		Item offered = null;
		try {
			offered = split ? ItemLoader.TransferWithLimit(source, amount) : source;
			Main.mouseItem = offered;
			Main.mouseLeft = Main.mouseLeftRelease = true;
			// The real touch has already hit this slot. Its native handler compares
			// its rectangle with MouseScreenArea; avoid moving the global pointer.
			Vector2 center = Main.MouseScreen, area = new Vector2(2f);
			if (schematic) api.SchematicClick.Invoke(null, new object[] { entity, center, area });
			else {
				int type = (bool)api.Bloody.GetValue(entity) ? api.VeinType : powerCellType;
				var stored = new Item(type) { stack = (int)api.Count.GetValue(entity) };
				api.CellClick.Invoke(null, new object[] { entity, stored, center, area });
			}
		} finally {
			Main.mouseLeft = left;
			Main.mouseLeftRelease = release;
			if (split) {
				if (!Main.mouseItem.IsAir) {
					// An unchanged offer is a rejection. Never merge a displaced
					// schematic into the source stack.
					if (splitSwap && offered != null && (!ReferenceEquals(Main.mouseItem, offered)
						|| (int)api.HeldSchematic.GetValue(entity) != heldBefore)) cursor = Main.mouseItem;
					else source.stack += Main.mouseItem.stack;
				}
			} else if (fromBag) inventory[index] = Main.mouseItem;
			if (split || fromBag) Main.mouseItem = cursor;
		}
		Recipe.FindRecipes();
		return true;
	}

	private static void DrawCodebreaker(Action<SpriteBatch> orig, SpriteBatch batch)
	{
		bool consumed = consumedComputerClick;
		consumedComputerClick = false;
		if (!consumed && !MobileInventorySystem.HasItemGesture) { orig(batch); return; }
		bool left = Main.mouseLeft;
		try { Main.mouseLeft = false; orig(batch); }
		finally { Main.mouseLeft = left; }
	}
}
