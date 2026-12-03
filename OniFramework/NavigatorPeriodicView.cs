using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// The Navigator's periodic table: 118 tiles on an 18-column grid, periods 1-7 on rows 1-7,
	/// the lanthanides and actinides on rows 9 and 10 with "57–71" and "89–103" placeholders at
	/// group 3 (the web page's <c>renderTable</c>). Each tile shows Z, the S·L·G marks of the
	/// states the game has, the symbol and the name, coloured by <see cref="CatalogStatus"/>.
	///
	/// Tile size is computed to fit the view: C27 §1.2 gave 64 px tiles (1206 px) beside a
	/// 380 px card, which is 1586 px in a 1400 px window. The step is the largest that fits the
	/// view's width (18 columns) and height (10 rows), at most 67; under a 48 step the tile's
	/// text shrinks with it rather than the table outgrowing its view (1080p at 200%
	/// UI: a 27 step in a 488 x 328 view, where the old 48 floor clipped 8 columns). Only a view
	/// under 20 per step scrolls, inside its own scroll rect; the window never does.
	/// </summary>
	internal sealed class NavigatorPeriodicView
	{
		private const float MinStep = 20f;
		private const float MaxStep = 67f;
		// The tile of a 48 step, the smallest drawn at full text size; a smaller tile scales its content.
		private const float DesignSize = 46f;

		internal readonly RectTransform Root;
		private readonly RectTransform content;
		internal readonly List<KButton> Tiles = new List<KButton>();
		private readonly List<KeyValuePair<CatalogTile, CanvasGroup>> dimmable = new List<KeyValuePair<CatalogTile, CanvasGroup>>();
		private readonly System.Action<CatalogTile> onPick;

		internal NavigatorPeriodicView(Transform parent, float viewWidth, float viewHeight, System.Action<CatalogTile> onPick)
		{
			this.onPick = onPick;
			content = NavigatorWidgets.ScrollArea(parent, "PeriodicView", true, true, out KScrollRect _);
			Root = (RectTransform)content.parent;
			float step = Mathf.Max(MinStep, Mathf.Min(Mathf.Floor(viewWidth / 18f), Mathf.Floor(viewHeight / 10f), MaxStep));
			float gap = step >= 60f ? 3f : 2f;
			float size = step - gap;
			content.sizeDelta = new Vector2(18f * step, 10f * step);
			foreach (CatalogTile tile in Catalog.PeriodicTable)
			{
				Tiles.Add(BuildTile(content, tile, (tile.Column - 1) * step, (tile.Row - 1) * step, size));
			}
			Placeholder(content, "57–71", 2f * step, 5f * step, size);
			Placeholder(content, "89–103", 2f * step, 6f * step, size);
		}

		/// <summary>The table's size; larger than <see cref="PaneSize"/> in either axis means clipped.</summary>
		internal Vector2 TableSize => content.sizeDelta;

		/// <summary>The size of the view the table is drawn in.</summary>
		internal Vector2 PaneSize => Root.rect.size;

		private KButton BuildTile(Transform parent, CatalogTile tile, float x, float y, float size)
		{
			float f = Mathf.Min(1f, size / DesignSize);
			Color edge = NavigatorWidgets.StatusColour(tile.Status);
			var border = NavigatorWidgets.Rect(parent, "Tile_" + tile.Symbol, edge);
			NavigatorWidgets.Place(border.rectTransform, x, y, size, size);
			if (tile.Status == CatalogStatus.Missing)
			{
				border.color = NavigatorWidgets.Hex("#3a3d42");
			}
			dimmable.Add(new KeyValuePair<CatalogTile, CanvasGroup>(tile, border.gameObject.AddComponent<CanvasGroup>()));
			var button = NavigatorWidgets.Button(border.transform, "Face", NavigatorWidgets.StatusBackground(tile.Status), () => onPick(tile));
			var face = (RectTransform)button.transform;
			float inset = tile.Status == CatalogStatus.Planned ? 2f : 1.5f;
			face.anchorMin = Vector2.zero;
			face.anchorMax = Vector2.one;
			face.offsetMin = new Vector2(inset, inset);
			face.offsetMax = new Vector2(-inset, -inset);

			float small = Mathf.Max(8f * f, size * 0.15f);
			var z = NavigatorWidgets.Text(face, "Z", tile.Z.ToString(), small);
			Anchor(z.rectTransform, 0f, 1f, 3f * f, -2f * f, size * 0.5f, small + 2f * f, new Vector2(0f, 1f));
			z.color = NavigatorWidgets.DimTextColour;

			var marks = NavigatorWidgets.Text(face, "States", StateMarks(tile), small, FontStyles.Normal, TextAlignmentOptions.Right);
			Anchor(marks.rectTransform, 1f, 1f, -3f * f, -2f * f, size * 0.5f, small + 2f * f, new Vector2(1f, 1f));
			marks.color = NavigatorWidgets.DimTextColour;

			var sym = NavigatorWidgets.Text(face, "Symbol", tile.Symbol, size * 0.34f, FontStyles.Bold, TextAlignmentOptions.Center);
			Anchor(sym.rectTransform, 0.5f, 0.5f, 0f, 2f * f, size, size * 0.42f, new Vector2(0.5f, 0.5f));
			if (tile.Status == CatalogStatus.Missing)
			{
				sym.color = NavigatorWidgets.StatusColour(CatalogStatus.Missing);
			}

			var name = NavigatorWidgets.Text(face, "Name", tile.Name, Mathf.Max(7f * f, size * 0.14f), FontStyles.Normal, TextAlignmentOptions.Center);
			Anchor(name.rectTransform, 0.5f, 0f, 0f, 2f * f, size - 4f * f, small + 2f * f, new Vector2(0.5f, 0f));
			name.color = NavigatorWidgets.DimTextColour;

			if (tile.Status == CatalogStatus.Added && tile.Partial)
			{
				var dot = NavigatorWidgets.Rect(face, "AlsoPartial", NavigatorWidgets.StatusColour(CatalogStatus.Partial));
				Anchor(dot.rectTransform, 1f, 0f, -3f * f, 3f * f, 6f * f, 6f * f, new Vector2(1f, 0f));
			}

			string tip = tile.Name + ", " + NavigatorWidgets.StatusLabel(tile.Status) + (tile.Partial ? ", partial" : "")
				+ (tile.MorePlanned.Count > 0 && tile.Status != CatalogStatus.Planned ? ", more states planned" : "");
			NavigatorWidgets.Tooltip(button.gameObject, tip);
			return button;
		}

		private static void Placeholder(Transform parent, string text, float x, float y, float size)
		{
			var box = NavigatorWidgets.Rect(parent, "Placeholder_" + text, NavigatorWidgets.Hex("#202327"));
			NavigatorWidgets.Place(box.rectTransform, x, y, size, size);
			var label = NavigatorWidgets.Text(box.transform, "Label", text, Mathf.Max(8f * Mathf.Min(1f, size / DesignSize), size * 0.17f), FontStyles.Normal, TextAlignmentOptions.Center);
			NavigatorScreen.Stretch(label.rectTransform);
			label.color = NavigatorWidgets.DimTextColour;
		}

		// "S·G": a letter for each state an ONI substance with this symbol has, a dot for each it lacks.
		private static string StateMarks(CatalogTile tile)
		{
			var have = new HashSet<string>(tile.Substances.Select(s => s.StateName));
			return (have.Contains("Solid") ? "S" : "·") + (have.Contains("Liquid") ? "L" : "·") + (have.Contains("Gas") ? "G" : "·");
		}

		private static void Anchor(RectTransform rt, float ax, float ay, float x, float y, float w, float h, Vector2 pivot)
		{
			rt.anchorMin = rt.anchorMax = new Vector2(ax, ay);
			rt.pivot = pivot;
			rt.anchoredPosition = new Vector2(x, y);
			rt.sizeDelta = new Vector2(w, h);
		}

		/// <summary>
		/// Dims every tile that does not match <paramref name="query"/> (lower case, trimmed; empty
		/// matches all) and returns how many match. Tiles stay clickable, as on the web page.
		/// </summary>
		internal int ApplyFilter(string query)
		{
			int hits = 0;
			foreach (var pair in dimmable)
			{
				bool hit = Matches(pair.Key, query);
				pair.Value.alpha = hit ? 1f : NavigatorScreen.DimAlpha;
				hits += hit ? 1 : 0;
			}
			return hits;
		}

		// Name, symbol and Z, and every name, id and formula of the tile's substances.
		private static bool Matches(CatalogTile tile, string query)
		{
			if (string.IsNullOrEmpty(query))
			{
				return true;
			}
			if (tile.Name.ToLowerInvariant().Contains(query) || tile.Symbol.ToLowerInvariant() == query || tile.Z.ToString() == query)
			{
				return true;
			}
			return tile.Substances.Any(s => NavigatorSubstancesView.SearchText(s).Contains(query));
		}

		/// <summary>"22 present · 31 planned · 65 missing", from the live tiles.</summary>
		internal static string Tally()
		{
			var t = Catalog.PeriodicTable;
			int planned = t.Count(x => x.Status == CatalogStatus.Planned);
			int missing = t.Count(x => x.Status == CatalogStatus.Missing);
			return (t.Count - planned - missing) + " present · " + planned + " planned · " + missing + " missing";
		}
	}
}
