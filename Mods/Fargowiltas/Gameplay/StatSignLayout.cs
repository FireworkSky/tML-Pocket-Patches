using System;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent.UI.Elements;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private sealed class StatSignLayout
	{
		private const string SignId = "Fargowiltas.StatSign";
		private const string HitId = "Fargowiltas.StatSignHighlight";
		internal readonly UIState Root;
		private readonly FieldInfo iconField, highlightField;
		private readonly Asset<Texture2D> artwork, border;
		private readonly Rectangle signDefault, hitDefault;
		private UIImage sign;
		private UIImageButton hit;
		private bool placed, originalFit, originalIgnoresMouse;

		private StatSignLayout(UIState root, FieldInfo iconField, FieldInfo highlightField, Asset<Texture2D> artwork, Asset<Texture2D> border)
		{
			Root = root;
			this.iconField = iconField;
			this.highlightField = highlightField;
			this.artwork = artwork;
			this.border = border;
			sign = (UIImage)iconField.GetValue(root);
			hit = (UIImageButton)highlightField.GetValue(root);
			signDefault = new((int)sign.Left.Pixels, (int)sign.Top.Pixels, artwork.Width(), artwork.Height());
			hitDefault = new(signDefault.X + (int)hit.Left.Pixels, signDefault.Y + (int)hit.Top.Pixels, border.Width(), border.Height());
		}

		internal static StatSignLayout Register()
		{
			if (!ModLoader.TryGetMod("Fargowiltas", out var mod)) return null;
			object manager = mod.GetType().GetProperty("UserInterfaceManager", Flags)?.GetValue(null);
			if (manager == null || manager.GetType().GetField("StatButton", Flags)?.GetValue(manager) is not UIState root) return null;
			var icon = root.GetType().GetField("Icon", Flags);
			var highlight = root.GetType().GetField("IconHighlight", Flags);
			if (icon?.GetValue(root) is not UIImage image || image.Parent != root
				|| highlight?.GetValue(root) is not UIImageButton button || button.Parent != image
				|| manager.GetType().GetField("StatsButtonTexture", Flags)?.GetValue(manager) is not Asset<Texture2D> art
				|| manager.GetType().GetField("StatsButton_MouseOverTexture", Flags)?.GetValue(manager) is not Asset<Texture2D> border) return null;
			var layout = new StatSignLayout(root, icon, highlight, art, border);
			layout.RegisterPart(SignId, "FargoStatSign", art, layout.signDefault, () => layout.sign);
			layout.RegisterPart(HitId, "FargoStatSignHighlight", border, layout.hitDefault, () => layout.hit);
			return layout;
		}

		private void RegisterPart(string id, string label, Asset<Texture2D> texture, Rectangle native, Func<UIElement> element)
		{
			if (!ExternalUiLayoutRegistry.RegisterProfile(id, label, () => MobileMenuSystem.EditingMod("Fargowiltas"),
				() => Bounds(id, native), () => { }, canScale: true)) return;
			var adapter = ExternalUiLayoutRegistry.Find(id);
			adapter.NativeElement = element;
			adapter.DrawPreview = (batch, bounds) => batch.Draw(texture.Value, bounds, Color.White);
		}

		private static Rectangle Bounds(string id, Rectangle native)
		{
			var defaults = ScreenBounds(native.X, native.Y, native.Width, native.Height, Main.UIScale);
			return ClampStatSignBounds(defaults, PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight, ExternalUiLayoutRegistry.Layout(id));
		}

		private static Rectangle ClampStatSignBounds(Rectangle native, int width, int height, MobileInterfaceRegionLayout entry)
		{
			if (native.Width <= 0 || native.Height <= 0 || width <= 0 || height <= 0) return Rectangle.Empty;
			float entryScale = entry?.Scale ?? 1f;
			if (!float.IsFinite(entryScale) || entryScale <= 0f) entryScale = 1f;
			float scale = Math.Min(entryScale, Math.Min(width / (float)native.Width, height / (float)native.Height));
			int w = Math.Clamp((int)MathF.Round(native.Width * scale), 1, width);
			int h = Math.Clamp((int)MathF.Round(native.Height * scale), 1, height);
			int x = entry == null ? native.X : (int)MathF.Round(entry.CenterX * width) - w / 2;
			int y = entry == null ? native.Y : (int)MathF.Round(entry.CenterY * height) - h / 2;
			return new Rectangle(Math.Clamp(x, 0, width - w), Math.Clamp(y, 0, height - h), w, h);
		}

		private static void SetRect(UIElement element, float x, float y, float width, float height)
		{
			if (element.Left.Pixels == x && element.Top.Pixels == y && element.Width.Pixels == width && element.Height.Pixels == height) return;
			element.Left.Set(x, 0); element.Top.Set(y, 0);
			element.Width.Set(width, 0); element.Height.Set(height, 0);
			element.Recalculate();
		}

		private void Place(UIElement element, Rectangle pixels)
		{
			var origin = Root.GetInnerDimensions().Position();
			float ui = Main.UIScale;
			SetRect(element, pixels.X / ui - origin.X, pixels.Y / ui - origin.Y, pixels.Width / ui, pixels.Height / ui);
		}

		internal void Apply()
		{
			var current = (UIImage)iconField.GetValue(Root);
			if (current != sign) {
				Restore();
				sign = current;
				hit = (UIImageButton)highlightField.GetValue(Root);
			}
			if (MobileJoystickConfig.Instance?.EnableMobileControls != true || (ExternalUiLayoutRegistry.Layout(SignId) == null && ExternalUiLayoutRegistry.Layout(HitId) == null)) {
				Restore();
				return;
			}
			if (sign?.Parent != Root || hit == null || Main.UIScale <= 0) return;
			if (!placed) {
				if (hit.Parent != sign) return;
				// Fargo appends a fresh icon and highlight each time the same state activates.
				// Remove obsolete copies so none remain visible or clickable at the old location.
				foreach (var previous in Root.Children.OfType<UIImage>().Where(i => i != sign && i.Children.Any(c => c.GetType() == hit.GetType())).ToArray()) previous.Remove();
				originalFit = sign.ScaleToFit;
				originalIgnoresMouse = sign.IgnoresMouseInteraction;
				sign.ScaleToFit = sign.IgnoresMouseInteraction = true;
				Root.Append(hit); // Siblings can receive input outside each other's bounds.
				placed = true;
			}
			Place(sign, Bounds(SignId, signDefault));
			Place(hit, Bounds(HitId, hitDefault));
		}

		internal void Unload()
		{
			Restore();
			ExternalUiLayoutRegistry.Remove(SignId);
			ExternalUiLayoutRegistry.Remove(HitId);
		}

		internal void Restore()
		{
			if (!placed) return;
			placed = false;
			sign.ScaleToFit = originalFit;
			sign.IgnoresMouseInteraction = originalIgnoresMouse;
			sign.Append(hit);
			SetRect(hit, hitDefault.X - signDefault.X, hitDefault.Y - signDefault.Y, hitDefault.Width, hitDefault.Height);
			SetRect(sign, signDefault.X, signDefault.Y, signDefault.Width, signDefault.Height);
		}

		internal bool DrawHighlight(UIElement element, SpriteBatch batch)
		{
			if (!placed || element != hit) return false;
			// UIImageButton draws its texture at native size even after its hit area is resized.
			if (hit.IsMouseHovering) {
				batch.Draw(border.Value, hit.GetDimensions().ToRectangle(), Color.White);
				Main.LocalPlayer.mouseInterface = true;
				Main.hoverItemName = Terraria.Localization.Language.GetTextValue("Mods.Fargowiltas.UI.StatButton");
			}
			return true;
		}
	}

	private static StatSignLayout statSign;
}
