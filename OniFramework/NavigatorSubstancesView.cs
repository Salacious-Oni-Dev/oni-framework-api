using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// The Navigator's Substances view (C27 §1.3): every row of <c>ElementLoader.elements</c>, each a
	/// 28 px button (icon, name, symbol or formula, status chip, a DISABLED chip for an element
	/// Klei ships switched off, which is listed but dimmed), grouped by state (default), by
	/// category (the element's <c>materialCategory</c>) or by origin, with the planned acid-base
	/// compounds as a last group. "Hide pure elements" leaves the substances that have no
	/// periodic tile, the web page's rail.
	///
	/// Rows are built once. Regrouping moves them (sibling order) and rebuilds only the group
	/// headers; the filter changes alpha only. Sim layers (smoke) have no runtime source the
	/// window can read yet, so they are not listed.
	/// </summary>
	internal sealed class NavigatorSubstancesView
	{
		internal enum Grouping { State, Category, Origin }

		private static readonly string[] StateOrder = { "Solid", "Liquid", "Gas", "Vacuum", "Void" };
		private const float DisabledAlpha = 0.55f;
		private static readonly Color RowFace = NavigatorWidgets.Hex("#202329");
		private static readonly Color HeadingColour = NavigatorWidgets.Hex("#9aa4b2");

		private sealed class Entry
		{
			internal CatalogSubstance Sub;
			internal CatalogPlanned Plan;
			internal GameObject Go;
			internal CanvasGroup Dim;
			internal string Search;
			internal string Name;
		}

		internal readonly RectTransform Root;
		private readonly RectTransform content;
		private readonly KScrollRect scroll;
		private readonly List<Entry> substanceRows = new List<Entry>();
		private readonly List<Entry> plannedRows = new List<Entry>();
		private readonly List<KeyValuePair<LocText, List<Entry>>> headers = new List<KeyValuePair<LocText, List<Entry>>>();
		private readonly Dictionary<LocText, string> headerTitles = new Dictionary<LocText, string>();
		private string query = string.Empty;

		internal Grouping GroupBy { get; private set; }
		internal bool HidePure { get; private set; }

		/// <summary>Substance rows built (the rig compares it with <c>ElementLoader.elements.Count</c>).</summary>
		internal int SubstanceRowCount => substanceRows.Count;

		/// <summary>Group headers currently shown, in order (the rig reads them).</summary>
		internal IEnumerable<string> GroupTitles => headers.Where(h => h.Key.gameObject.activeSelf).Select(h => headerTitles[h.Key]);

		internal NavigatorSubstancesView(Transform parent, Action<CatalogSubstance> onPickSubstance, Action<CatalogPlanned> onPickPlanned)
		{
			content = NavigatorWidgets.ScrollArea(parent, "SubstancesView", false, true, out scroll);
			Root = (RectTransform)content.parent;
			content.anchorMin = new Vector2(0f, 1f);
			content.anchorMax = new Vector2(1f, 1f);
			content.pivot = new Vector2(0.5f, 1f);
			content.offsetMin = new Vector2(4f, 0f);
			content.offsetMax = new Vector2(-8f, 0f);
			var layout = content.gameObject.AddComponent<VerticalLayoutGroup>();
			layout.childControlWidth = true;
			layout.childControlHeight = true;
			layout.childForceExpandWidth = true;
			layout.childForceExpandHeight = false;
			layout.spacing = 2f;
			layout.padding = new RectOffset(0, 0, 4, 10);
			content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

			foreach (CatalogSubstance sub in Catalog.Substances)
			{
				CatalogSubstance target = sub;
				var entry = new Entry { Sub = sub, Name = NavigatorCard.Plain(sub.Element.name), Search = SearchText(sub) };
				entry.Go = BuildRow(entry, sub.Element, sub.Symbol ?? sub.Formula, sub.Status, sub.Element.disabled,
					entry.Name + "\n" + sub.IdName + " · " + sub.StateName + " · " + sub.Source, () => onPickSubstance(target));
				entry.Dim = entry.Go.AddComponent<CanvasGroup>();
				substanceRows.Add(entry);
			}
			foreach (CatalogPlanned plan in Catalog.Planned.Where(p => p.Group == "acid-base"))
			{
				CatalogPlanned target = plan;
				string name = plan.Name ?? plan.Symbol;
				var entry = new Entry
				{
					Plan = plan,
					Name = name,
					Search = (name + " " + plan.Symbol + " " + plan.Note).ToLowerInvariant(),
				};
				entry.Go = BuildRow(entry, null, plan.Symbol != name ? plan.Symbol : null, CatalogStatus.Planned, false,
					name + "\nplanned" + (plan.Target != null ? " · " + plan.Target : ""), () => onPickPlanned(target));
				entry.Dim = entry.Go.AddComponent<CanvasGroup>();
				plannedRows.Add(entry);
			}
			Regroup(Grouping.State, false);
		}

		/// <summary>Lower-case text the filter matches: name, id, symbol, formula, state, category and note.</summary>
		internal static string SearchText(CatalogSubstance sub)
		{
			Element e = sub.Element;
			return string.Join(" ", new[]
			{
				NavigatorCard.Plain(e.name), sub.IdName, sub.Symbol, sub.Formula, sub.StateName, CategoryName(e), Catalog.NoteOf(sub.IdName),
			}.Where(s => !string.IsNullOrEmpty(s)).ToArray()).ToLowerInvariant();
		}

		/// <summary>"Metal Ore", "Liquid" ...: the element's material category, or null.</summary>
		internal static string CategoryName(Element e)
		{
			if (!e.materialCategory.IsValid)
			{
				return null;
			}
			string name = NavigatorCard.Plain(e.materialCategory.ProperName());
			return string.IsNullOrEmpty(name) ? e.materialCategory.Name : name;
		}

		/// <summary>Rebuilds the groups. Origin falls back to state when origins are not shipped.</summary>
		internal void Regroup(Grouping grouping, bool hidePure)
		{
			if (grouping == Grouping.Origin && Catalog.OriginBins.Count == 0)
			{
				grouping = Grouping.State;
			}
			GroupBy = grouping;
			HidePure = hidePure;
			foreach (var h in headers)
			{
				h.Key.gameObject.SetActive(false);
				UnityEngine.Object.Destroy(h.Key.gameObject);
			}
			headers.Clear();
			headerTitles.Clear();

			int index = 0;
			foreach (var group in Groups(grouping))
			{
				var heading = NavigatorWidgets.Text(content, "Group", "", 12f, FontStyles.Bold, TextAlignmentOptions.BottomLeft);
				heading.color = HeadingColour;
				heading.gameObject.AddComponent<LayoutElement>().preferredHeight = 26f;
				heading.transform.SetSiblingIndex(index++);
				headers.Add(new KeyValuePair<LocText, List<Entry>>(heading, group.Value));
				headerTitles[heading] = group.Key;
				foreach (Entry entry in group.Value)
				{
					entry.Go.transform.SetSiblingIndex(index++);
				}
			}
			foreach (Entry entry in substanceRows)
			{
				entry.Go.SetActive(!(hidePure && entry.Sub.Symbol != null));
			}
			RefreshHeaders();
			ApplyFilter(query);
			scroll.verticalNormalizedPosition = 1f;
		}

		/// <summary>
		/// Dims rows that do not match <paramref name="q"/> (lower case, trimmed; empty matches all)
		/// and returns how many shown rows match.
		/// </summary>
		internal int ApplyFilter(string q)
		{
			query = q ?? string.Empty;
			int hits = 0;
			foreach (Entry entry in substanceRows.Concat(plannedRows))
			{
				bool hit = query.Length == 0 || entry.Search.Contains(query);
				bool disabled = entry.Sub != null && entry.Sub.Element.disabled;
				entry.Dim.alpha = (hit ? 1f : NavigatorScreen.DimAlpha) * (disabled ? DisabledAlpha : 1f);
				if (hit && entry.Go.activeSelf)
				{
					hits++;
				}
			}
			return hits;
		}

		/// <summary>"216 substances · 66 pure elements · 18 disabled · 12 planned compounds".</summary>
		internal string Tally()
		{
			int pure = substanceRows.Count(r => r.Sub.Symbol != null);
			int disabled = substanceRows.Count(r => r.Sub.Element.disabled);
			return substanceRows.Count + " substances · " + pure + " pure elements · " + disabled + " disabled · "
				+ plannedRows.Count + " planned compounds";
		}

		// ---- grouping ------------------------------------------------------------------------

		private IEnumerable<KeyValuePair<string, List<Entry>>> Groups(Grouping grouping)
		{
			IEnumerable<IGrouping<string, Entry>> groups;
			switch (grouping)
			{
				case Grouping.Category:
					groups = substanceRows
						.OrderBy(r => CategoryName(r.Sub.Element) == null ? 1 : 0)
						.ThenBy(r => CategoryName(r.Sub.Element) ?? "", StringComparer.OrdinalIgnoreCase)
						.ThenBy(r => StateIndex(r.Sub))
						.ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
						.GroupBy(r => (CategoryName(r.Sub.Element) ?? "uncategorised") + " · " + r.Sub.StateName);
					break;
				case Grouping.Origin:
					var bins = Catalog.OriginBins;
					groups = substanceRows
						.OrderBy(r => BinIndex(bins, r.Sub))
						.ThenBy(r => StateIndex(r.Sub))
						.ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
						.GroupBy(r => (Catalog.OriginBin(r.Sub.IdName) ?? "not scanned") + " · " + r.Sub.StateName);
					break;
				default:
					groups = substanceRows
						.OrderBy(r => StateIndex(r.Sub))
						.ThenBy(r => CategoryName(r.Sub.Element) == null ? 1 : 0)
						.ThenBy(r => CategoryName(r.Sub.Element) ?? "", StringComparer.OrdinalIgnoreCase)
						.ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
						.GroupBy(r => r.Sub.StateName + " · " + (CategoryName(r.Sub.Element) ?? "uncategorised"));
					break;
			}
			foreach (var g in groups)
			{
				yield return new KeyValuePair<string, List<Entry>>(g.Key, g.ToList());
			}
			if (plannedRows.Count > 0)
			{
				yield return new KeyValuePair<string, List<Entry>>("Planned compounds",
					plannedRows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList());
			}
		}

		private static int StateIndex(CatalogSubstance sub)
		{
			int i = Array.IndexOf(StateOrder, sub.StateName);
			return i < 0 ? StateOrder.Length : i;
		}

		private static int BinIndex(IList<string> bins, CatalogSubstance sub)
		{
			int i = bins.IndexOf(Catalog.OriginBin(sub.IdName));
			return i < 0 ? bins.Count : i;
		}

		// A header reads "SOLID · METAL ORE (12)" with the count of rows still shown; a group
		// whose rows are all hidden is hidden with them.
		private void RefreshHeaders()
		{
			foreach (var h in headers)
			{
				int shown = h.Value.Count(r => r.Go.activeSelf);
				h.Key.text = headerTitles[h.Key].ToUpperInvariant() + "  (" + shown + ")";
				h.Key.gameObject.SetActive(shown > 0);
			}
		}

		// ---- rows ----------------------------------------------------------------------------

		private GameObject BuildRow(Entry entry, Element element, string formula, CatalogStatus status, bool disabled, string tip, System.Action onClick)
		{
			var button = NavigatorWidgets.Button(content, "Row_" + (entry.Sub != null ? entry.Sub.IdName : entry.Name), RowFace, onClick);
			var go = button.gameObject;
			go.AddComponent<LayoutElement>().preferredHeight = 28f;
			var row = go.AddComponent<HorizontalLayoutGroup>();
			row.childControlWidth = true;
			row.childControlHeight = true;
			row.childForceExpandWidth = false;
			row.childForceExpandHeight = true;
			row.spacing = 8f;
			row.padding = new RectOffset(6, 6, 3, 3);
			row.childAlignment = TextAnchor.MiddleLeft;

			if (element != null)
			{
				NavigatorWidgets.Icon(go.transform, element, 22f);
			}
			var name = NavigatorWidgets.Text(go.transform, "Name", entry.Name, 14f);
			NavigatorWidgets.Flex(name.gameObject);
			var id = NavigatorWidgets.Text(go.transform, "Formula", formula ?? "", 12f);
			id.color = NavigatorWidgets.DimTextColour;
			NavigatorWidgets.Fixed(id.gameObject, 96f);
			if (disabled)
			{
				NavigatorWidgets.Chip(go.transform, "DISABLED", CatalogStatus.Missing);
			}
			NavigatorWidgets.Chip(go.transform, NavigatorWidgets.StatusLabel(status), status);
			NavigatorWidgets.Tooltip(go, tip);
			return go;
		}
	}
}
