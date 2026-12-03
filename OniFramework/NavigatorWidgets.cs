using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// The Navigator's widget builder (by design our own small builder cloning Klei
	/// prefabs, no PLib). Donors are the pause menu's own parts, read once: its panel frame, its
	/// close button and its menu-button prefab. Text is a <c>LocText</c> in the game's current
	/// font (<c>Localization.FontAsset</c>, so a language with its own font gets it).
	///
	/// Every text is created on an inactive object and given an empty <c>key</c> before it
	/// wakes: <c>LocText.Awake</c> looks its key up in <c>Strings</c>, and a null key is not
	/// empty. <c>allowOverride</c> keeps Awake from applying a style over the size and colour set
	/// here.
	/// </summary>
	internal static class NavigatorWidgets
	{
		internal static readonly Color TextColour = new Color(0.93f, 0.94f, 0.96f);
		internal static readonly Color DimTextColour = new Color(0.62f, 0.65f, 0.70f);
		private static readonly Color PanelFallback = new Color(0.16f, 0.17f, 0.21f, 0.98f);

		private static GameObject PausePanelRoot =>
			PauseScreen.Instance != null ? Traverse.Create(PauseScreen.Instance).Field("panelRoot").GetValue<GameObject>() : null;

		/// <summary>A window panel with the pause menu's frame (sprite, slicing, colour) when it can be read.</summary>
		internal static RectTransform Panel(Transform parent, string name)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.transform.SetParent(parent, false);
			var image = go.AddComponent<Image>();
			Image donor = PausePanelRoot != null ? PausePanelRoot.GetComponent<Image>() : null;
			if (donor != null && donor.sprite != null)
			{
				image.sprite = donor.sprite;
				image.type = donor.type;
				image.color = donor.color;
				image.material = donor.material;
			}
			else
			{
				image.color = PanelFallback;
			}
			image.raycastTarget = true;
			return go.GetComponent<RectTransform>();
		}

		/// <summary>A plain rectangle, for tile faces, chips and dividers.</summary>
		internal static Image Rect(Transform parent, string name, Color colour)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.transform.SetParent(parent, false);
			var image = go.AddComponent<Image>();
			image.color = colour;
			image.raycastTarget = false;
			return image;
		}

		internal static LocText Text(Transform parent, string name, string text, float size,
			FontStyles style = FontStyles.Normal, TextAlignmentOptions align = TextAlignmentOptions.Left)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.SetActive(false);
			go.transform.SetParent(parent, false);
			var label = go.AddComponent<LocText>();
			label.key = "";
			label.allowOverride = true;
			label.textStyleSetting = null;
			if (Localization.FontAsset != null)
			{
				label.font = Localization.FontAsset;
			}
			label.fontSize = size;
			label.fontStyle = style;
			label.color = TextColour;
			label.alignment = align;
			label.textWrappingMode = TextWrappingModes.NoWrap;
			label.overflowMode = TextOverflowModes.Ellipsis;
			label.raycastTarget = false;
			label.text = text ?? string.Empty;
			go.SetActive(true);
			return label;
		}

		// ---- status colours: the web page's dark-theme tokens (navigator.html :root dark set) ----

		internal static Color Hex(string hex)
		{
			ColorUtility.TryParseHtmlString(hex, out Color c);
			return c;
		}

		internal static Color StatusColour(CatalogStatus status)
		{
			switch (status)
			{
				case CatalogStatus.Vanilla: return Hex("#6cc28a");
				case CatalogStatus.Added: return Hex("#6fa8ee");
				case CatalogStatus.Partial: return Hex("#e0b24c");
				case CatalogStatus.Planned: return Hex("#b794f0");
				default: return Hex("#8b9097");
			}
		}

		internal static Color StatusBackground(CatalogStatus status)
		{
			switch (status)
			{
				case CatalogStatus.Vanilla: return Hex("#1d3426");
				case CatalogStatus.Added: return Hex("#1b2d44");
				case CatalogStatus.Partial: return Hex("#3a2f14");
				case CatalogStatus.Planned: return Hex("#2c2140");
				default: return Hex("#24272b");
			}
		}

		internal static string StatusLabel(CatalogStatus status) => status.ToString().ToUpperInvariant();

		private static readonly System.Collections.Generic.Dictionary<Color, ColorStyleSetting> styles =
			new System.Collections.Generic.Dictionary<Color, ColorStyleSetting>();

		/// <summary>
		/// Klei's button colour asset for a face colour: inactive is the colour, hover and press
		/// lighter. One instance per colour, shared by every button that uses it.
		/// </summary>
		internal static ColorStyleSetting Style(Color face)
		{
			if (!styles.TryGetValue(face, out ColorStyleSetting style) || style == null)
			{
				style = ScriptableObject.CreateInstance<ColorStyleSetting>();
				style.inactiveColor = face;
				style.hoverColor = Color.Lerp(face, Color.white, 0.18f);
				style.activeColor = Color.Lerp(face, Color.white, 0.30f);
				style.disabledColor = Color.Lerp(face, Color.black, 0.35f);
				style.disabledActiveColor = style.disabledColor;
				style.disabledhoverColor = style.disabledColor;
				styles[face] = style;
			}
			return style;
		}

		/// <summary>
		/// A Klei button: a <c>KImage</c> face driven by a <c>ColorStyleSetting</c> and a
		/// <c>KButton</c> with Klei's default click and hover sounds (<c>ButtonSoundPlayer</c>).
		/// <c>KButton</c> dereferences its sound player and extra-image array unguarded, so both
		/// are set here.
		/// </summary>
		internal static KButton Button(Transform parent, string name, Color face, System.Action onClick)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.transform.SetParent(parent, false);
			var bg = go.AddComponent<KImage>();
			bg.colorStyleSetting = Style(face);
			bg.color = face;
			bg.raycastTarget = true;
			var button = go.AddComponent<KButton>();
			button.bgImage = bg;
			button.additionalKImages = new KImage[0];
			button.soundPlayer = new ButtonSoundPlayer();
			bg.ApplyColorStyleSetting();
			if (onClick != null)
			{
				button.onClick += onClick;
			}
			return button;
		}

		/// <summary>Klei's hover tooltip.</summary>
		internal static void Tooltip(GameObject go, string text)
		{
			var tip = go.GetComponent<ToolTip>();
			if (tip == null)
			{
				tip = go.AddComponent<ToolTip>();
			}
			tip.SetSimpleTooltip(text);
		}

		/// <summary>
		/// A scroll area: a <c>KScrollRect</c> (so Klei's screen routes the wheel and the
		/// controller to it) over a masked viewport. Returns the content rect, top-left anchored.
		/// </summary>
		internal static RectTransform ScrollArea(Transform parent, string name, bool horizontal, bool vertical, out KScrollRect scroll)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.transform.SetParent(parent, false);
			var hit = go.AddComponent<Image>();
			hit.color = new Color(0f, 0f, 0f, 0.001f);
			go.AddComponent<RectMask2D>();
			var content = new GameObject("Content", typeof(RectTransform)).GetComponent<RectTransform>();
			content.SetParent(go.transform, false);
			content.anchorMin = content.anchorMax = content.pivot = new Vector2(0f, 1f);
			content.anchoredPosition = Vector2.zero;
			scroll = go.AddComponent<KScrollRect>();
			scroll.content = content;
			scroll.viewport = go.GetComponent<RectTransform>();
			scroll.horizontal = horizontal;
			scroll.vertical = vertical;
			scroll.movementType = ScrollRect.MovementType.Clamped;
			scroll.scrollSensitivity = 40f;
			scroll.inertia = false;
			return content;
		}

		/// <summary>Recolours a <see cref="Button"/> face (a selected tab or toggle).</summary>
		internal static void SetFace(KButton button, Color face)
		{
			var bg = (KImage)button.bgImage;
			bg.colorStyleSetting = Style(face);
			bg.ApplyColorStyleSetting();
		}

		/// <summary>
		/// A one-line text field: Klei's <c>KInputTextField</c> (the codex search box's type, which
		/// also opens Steam's gamepad keyboard on focus) over a masked text area. Its text is a
		/// plain <c>TextMeshProUGUI</c>: <c>LocText</c> rewrites what it is given (link and hotkey
		/// parsing), which an input field must not have. Built inactive so the field wakes with
		/// its parts set.
		/// </summary>
		internal static KInputTextField InputField(Transform parent, string name, string placeholder, float size)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.SetActive(false);
			go.transform.SetParent(parent, false);
			var bg = go.AddComponent<Image>();
			bg.color = Hex("#121418");
			var area = new GameObject("TextArea", typeof(RectTransform)).GetComponent<RectTransform>();
			area.SetParent(go.transform, false);
			area.anchorMin = Vector2.zero;
			area.anchorMax = Vector2.one;
			area.offsetMin = new Vector2(8f, 2f);
			area.offsetMax = new Vector2(-8f, -2f);
			area.gameObject.AddComponent<RectMask2D>();
			var hint = Text(area, "Placeholder", placeholder, size, FontStyles.Italic);
			hint.color = DimTextColour;
			NavigatorScreen.Stretch(hint.rectTransform);
			var textGo = new GameObject("Text", typeof(RectTransform));
			textGo.transform.SetParent(area, false);
			var text = textGo.AddComponent<TextMeshProUGUI>();
			if (Localization.FontAsset != null)
			{
				text.font = Localization.FontAsset;
			}
			text.fontSize = size;
			text.color = TextColour;
			text.textWrappingMode = TextWrappingModes.NoWrap;
			text.alignment = TextAlignmentOptions.Left;
			NavigatorScreen.Stretch(text.rectTransform);
			var field = go.AddComponent<KInputTextField>();
			field.textViewport = area;
			field.textComponent = text;
			field.placeholder = hint;
			field.targetGraphic = bg;
			field.fontAsset = text.font;
			field.pointSize = size;
			field.caretWidth = 2;
			field.lineType = TMP_InputField.LineType.SingleLine;
			field.characterLimit = 40;
			go.SetActive(true);
			return field;
		}

		/// <summary>
		/// The element's UI sprite as the codex and the resources panel draw it
		/// (<c>Def.GetUISprite</c>: the ui kanim symbol tinted by its colour). Nothing is added
		/// when the element has no drawable art.
		/// </summary>
		internal static void Icon(Transform row, Element e, float size)
		{
			Tuple<Sprite, Color> ui = null;
			try
			{
				ui = Def.GetUISprite(e);
			}
			catch (System.Exception)
			{
				// An element whose art cannot be drawn has no icon; the row still shows.
			}
			if (ui == null || ui.first == null)
			{
				return;
			}
			var go = new GameObject("Icon", typeof(RectTransform));
			go.transform.SetParent(row, false);
			var image = go.AddComponent<Image>();
			image.sprite = ui.first;
			image.color = ui.second;
			image.preserveAspect = true;
			image.raycastTarget = false;
			Fixed(go, size);
		}

		/// <summary>A status-coloured chip ("VANILLA", "PLANNED", ...) in a horizontal row.</summary>
		internal static GameObject Chip(Transform row, string text, CatalogStatus status)
		{
			var chip = Rect(row, "Chip", StatusBackground(status));
			var label = Text(chip.transform, "Label", text, 11f, FontStyles.Bold, TextAlignmentOptions.Center);
			label.color = StatusColour(status);
			NavigatorScreen.Stretch(label.rectTransform);
			Fixed(chip.gameObject, 12f + 7.5f * text.Length);
			return chip.gameObject;
		}

		/// <summary>A fixed-width child of a horizontal layout row.</summary>
		internal static void Fixed(GameObject go, float width)
		{
			var le = go.AddComponent<LayoutElement>();
			le.minWidth = le.preferredWidth = width;
			le.flexibleWidth = 0f;
		}

		/// <summary>A child of a horizontal layout row that takes the remaining width.</summary>
		internal static void Flex(GameObject go)
		{
			var le = go.AddComponent<LayoutElement>();
			le.flexibleWidth = 1f;
			le.minWidth = 40f;
		}

		/// <summary>Places <paramref name="rt"/> at a top-left offset with a fixed size.</summary>
		internal static void Place(RectTransform rt, float x, float y, float w, float h)
		{
			rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
			rt.anchoredPosition = new Vector2(x, -y);
			rt.sizeDelta = new Vector2(w, h);
		}

		/// <summary>
		/// The pause menu's own close button, cloned, with its click replaced. A plain "X" text
		/// button when the pause menu cannot be read.
		/// </summary>
		internal static GameObject CloseButton(Transform parent, System.Action onClick)
		{
			KButton donor = PauseScreen.Instance != null
				? Traverse.Create(PauseScreen.Instance).Field("closeButton").GetValue<KButton>()
				: null;
			GameObject go;
			KButton button;
			if (donor != null)
			{
				go = Object.Instantiate(donor.gameObject, parent, false);
				go.name = "Close";
				go.SetActive(true);
				button = go.GetComponent<KButton>();
				button.ClearOnClick();
			}
			else
			{
				go = new GameObject("Close", typeof(RectTransform));
				go.transform.SetParent(parent, false);
				var bg = go.AddComponent<KImage>();
				bg.color = new Color(0.35f, 0.2f, 0.25f);
				button = go.AddComponent<KButton>();
				button.bgImage = bg;
				var x = Text(go.transform, "X", "X", 16f, FontStyles.Bold, TextAlignmentOptions.Center);
				NavigatorScreen.Stretch(x.rectTransform);
			}
			button.onClick += onClick;
			return go;
		}
	}
}
