using System.Collections.Generic;
using HarmonyLib;
using ProcGen;
using UnityEngine;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// The starting-loadout column on a playstyle's world screen: what the player lands with,
	/// grouped, with the quantities read out of the world's own starting template.
	///
	/// <b>IT TAKES OVER A PANEL THAT WAS ALREADY THERE.</b> Klei's destination screen has two
	/// columns side by side -- the world list on the left, the selected asteroid's details on the
	/// right -- and a playstyle world has nothing to put in the right one, so until now it was
	/// switched off and its space stood empty. This class repurposes that panel instead: same
	/// frame, same heading, same width, same position inside a layout nobody has to re-derive.
	/// Cloning a fresh panel and placing it would mean guessing a layout that cannot be measured
	/// until it has already been laid out, which is the pitfall documented on
	/// <see cref="PlaystyleRegistry"/>.
	///
	/// <b>THE CLONE IS THE SACRIFICE, NOT THE PANEL.</b> Klei's
	/// <c>AsteroidDescriptorPanel.RefreshAsteroidLines</c> dereferences a selected-details panel
	/// every single time it redraws the world list, and ends by writing the whole cluster's
	/// details into it. So the panel cannot simply be deleted, and it cannot be kept either --
	/// anything this class draws into it would be wiped on the next refresh. A copy is therefore
	/// made to absorb those writes, and it is hidden the way a screen is hidden rather than
	/// switched off: alpha zero, out of the layout, still awake. A disabled GameObject would be a
	/// component whose <c>Awake</c> never ran, and Klei's refresh calls <c>ChangeState</c> on a
	/// toggle inside it.
	///
	/// <b>THE ROW ART IS KLEI'S OWN.</b> A descriptor panel carries two widget prefabs: a category
	/// with a heading, an icon and a <c>Contents</c> child, and a leaf with a name, an icon and a
	/// description line. That is exactly the shape a loadout wants, so nothing here authors a
	/// widget -- a group and any item that contains something become categories, everything else
	/// becomes a leaf, and the game's own spacing and fonts come along for free.
	/// </summary>
	internal class StartingLoadoutPanel
	{
		private readonly GameObject container;
		private readonly LocText header;
		private readonly GameObject categoryPrefab;
		private readonly GameObject itemPrefab;
		private readonly List<GameObject> rows = new List<GameObject>();
		private readonly List<Row> top = new List<Row>();

		/// <summary>A drawn row and the rows drawn under it.</summary>
		private class Row
		{
			internal GameObject Widget;
			internal LocText Label;
			internal string BaseText;
			internal bool Expanded = true;
			internal bool Foldable;
			internal readonly List<Row> Children = new List<Row>();
		}

		private StartingLoadoutPanel(GameObject container, LocText header, GameObject categoryPrefab,
			GameObject itemPrefab)
		{
			this.container = container;
			this.header = header;
			this.categoryPrefab = categoryPrefab;
			this.itemPrefab = itemPrefab;
		}

		/// <summary>
		/// Takes the selected-details section over, and hands back the panel that now stands in
		/// for it in Klei's refresh.
		/// </summary>
		/// <param name="section">The section transform, found by path on the screen.</param>
		/// <param name="panel">The descriptor panel inside it.</param>
		/// <param name="sacrifice">
		/// The copy that absorbs Klei's writes. Null if the take-over failed, in which case the
		/// caller should keep hiding the section and skip the loadout entirely.
		/// </param>
		/// <returns>The panel, or null if the section could not be taken over.</returns>
		internal static StartingLoadoutPanel TakeOver(Transform section, AsteroidDescriptorPanel panel,
			out AsteroidDescriptorPanel sacrifice)
		{
			sacrifice = null;
			if (section == null || panel == null)
			{
				return null;
			}
			if (!panel.transform.IsChildOf(section))
			{
				FrameworkLog.Warn("loadout: the selected-details panel is not inside the section"
					+ " this screen expected, so the loadout column was not built.");
				return null;
			}

			Traverse t = Traverse.Create(panel);
			GameObject categoryPrefab = t.Field("prefabTraitCategoryWidget").GetValue<GameObject>();
			GameObject itemPrefab = t.Field("prefabTraitWidget").GetValue<GameObject>();
			if (categoryPrefab == null || itemPrefab == null)
			{
				FrameworkLog.Warn("loadout: the descriptor panel has no row prefabs on it, so the"
					+ " loadout column was not built.");
				return null;
			}

			GameObject copy = CloneWithoutStealingMaterials(section.gameObject);
			if (copy == null)
			{
				return null;
			}
			copy.name = "Section - SelectedAsteroidDetails (absorber)";
			sacrifice = copy.GetComponentInChildren<AsteroidDescriptorPanel>(includeInactive: true);
			if (sacrifice == null)
			{
				FrameworkLog.Warn("loadout: the copied section has no descriptor panel on it, so"
					+ " the loadout column was not built.");
				Object.DestroyImmediate(copy);
				return null;
			}
			HideCompletely(copy);

			// The heading belongs to the section rather than to the panel, but that is an
			// observation about a prefab and not a guarantee, so it is moved to safety before the
			// panel's children are cleared out from under it.
			LocText header = panel.headerLabel;
			if (header != null && header.transform.IsChildOf(panel.transform))
			{
				header.transform.SetParent(section, worldPositionStays: false);
				header.transform.SetAsFirstSibling();
			}

			GameObject rowContainer = panel.gameObject;
			Object.DestroyImmediate(panel);
			for (int i = rowContainer.transform.childCount - 1; i >= 0; i--)
			{
				Object.DestroyImmediate(rowContainer.transform.GetChild(i).gameObject);
			}
			section.gameObject.SetActive(value: true);
			rowContainer.SetActive(value: true);

			if (PlaystyleRegistry.DumpLayout)
			{
				PlaystyleRegistry.Dump(section, "loadout section, after take-over");
				PlaystyleRegistry.Dump(categoryPrefab.transform, "loadout category widget prefab");
				PlaystyleRegistry.Dump(itemPrefab.transform, "loadout item widget prefab");
			}

			return new StartingLoadoutPanel(rowContainer, header, categoryPrefab, itemPrefab);
		}

		/// <summary>
		/// Draws a world's loadout, replacing whatever was drawn before.
		/// </summary>
		internal void Show(StartingLoadout loadout, ProcGen.World world)
		{
			Clear();
			if (container == null)
			{
				return;
			}
			if (loadout == null)
			{
				container.transform.parent.gameObject.SetActive(value: false);
				return;
			}
			container.transform.parent.gameObject.SetActive(value: true);
			if (header != null)
			{
				header.SetText(loadout.Header);
			}

			List<ResolvedGroup> groups = StartingLoadoutResolver.Resolve(loadout, world);
			if (!string.IsNullOrEmpty(loadout.Name))
			{
				Add(itemPrefab, loadout.Name, "", "", null, Color.white, depth: 0);
			}
			for (int i = 0; i < groups.Count; i++)
			{
				ResolvedGroup group = groups[i];
				Row header_ = Add(categoryPrefab, group.Title, "", "", group.Icon, Color.white,
					depth: 0);

				// The category widget's own Contents container is left empty and switched off.
				// Its children are laid out by rules this panel does not control and cannot
				// measure, and putting rows in it is what made the first version of this screen
				// draw every row on top of its neighbour.
				GameObject contents = ContentsOf(header_.Widget);
				if (contents != null)
				{
					contents.SetActive(value: false);
				}

				for (int j = 0; j < group.Rows.Count; j++)
				{
					AddRow(group.Rows[j], header_, depth: 1);
				}
				header_.Expanded = group.StartExpanded;
				Expandable(header_);
			}
			for (int i = 0; i < top.Count; i++)
			{
				Apply(top[i], visible: true);
			}
		}

		private void AddRow(ResolvedRow row, Row parent, int depth)
		{
			if (row == null)
			{
				return;
			}
			Row built = Add(itemPrefab, row.Label, row.Amount, row.Tooltip, row.Icon, row.IconColor,
				depth);
			parent.Children.Add(built);
			for (int i = 0; i < row.Children.Count; i++)
			{
				AddRow(row.Children[i], built, depth + 1);
			}
			if (built.Children.Count > 0)
			{
				Expandable(built);
			}
		}

		/// <summary>
		/// One row, instantiated into the one container Klei's own code stacks widgets in.
		///
		/// <b>THE LIST IS FLAT AND THE NESTING IS DRAWN, NOT BUILT.</b> Every row -- a group
		/// heading, an item, a thing inside an item -- is a direct child of the same container, in
		/// reading order, indented by its text. That is the whole reason this panel lays out at
		/// all: this container is where <c>AsteroidDescriptorPanel.SetTraitDescriptors</c> puts
		/// its own widgets, so it is the one parent in the screen that is known to stack them.
		/// Folding a group away hides its rows rather than reparenting them.
		/// </summary>
		private Row Add(GameObject prefab, string label, string amount, string tooltip, Sprite icon,
			Color iconColor, int depth)
		{
			string indented = (depth > 0) ? new string(' ', depth * 4) + label : label;
			GameObject widget = Build(prefab, container, indented, amount, tooltip, icon, iconColor);
			Row row = new Row();
			row.Widget = widget;
			HierarchyReferences refs = widget.GetComponent<HierarchyReferences>();
			row.Label = (refs != null) ? refs.TryGetReference<LocText>("NameLabel") : null;
			row.BaseText = (row.Label != null) ? row.Label.text : null;
			rows.Add(widget);
			if (depth == 0)
			{
				top.Add(row);
			}
			return row;
		}

		/// <summary>
		/// Makes a row's heading fold the rows under it away.
		///
		/// <b>THE CLICK TARGET IS THE HEADING TEXT, DELIBERATELY.</b> A row's own rectangle is the
		/// only part of it whose bounds are certain, and the text inside that rectangle is a
		/// graphic in its own right -- so it needs nothing built for it and it cannot overlap the
		/// rows it controls.
		/// </summary>
		private void Expandable(Row row)
		{
			if (row.Label == null)
			{
				return;
			}
			row.Label.raycastTarget = true;
			Button button = row.Label.gameObject.GetComponent<Button>();
			if (button == null)
			{
				button = row.Label.gameObject.AddComponent<Button>();
			}
			button.transition = Selectable.Transition.None;
			button.targetGraphic = row.Label;
			Row captured = row;
			button.onClick.AddListener(delegate
			{
				captured.Expanded = !captured.Expanded;
				Apply(captured, visible: true);
			});
			row.Foldable = true;
		}

		/// <summary>
		/// Shows or hides a row and everything under it. A row that was folded shut stays shut
		/// when its parent opens, which is why this walks the tree rather than switching a flat
		/// list on and off.
		/// </summary>
		private void Apply(Row row, bool visible)
		{
			if (row.Widget != null)
			{
				row.Widget.SetActive(visible);
			}
			if (row.Label != null && row.Foldable && row.BaseText != null)
			{
				row.Label.SetText(row.BaseText + (row.Expanded ? "  [-]" : "  [+]"));
			}
			for (int i = 0; i < row.Children.Count; i++)
			{
				Apply(row.Children[i], visible && row.Expanded);
			}
		}

		/// <summary>
		/// Instantiates one of Klei's widgets and fills in whichever of its references it has.
		/// Every lookup is a <c>TryGetReference</c>, because the miss path of
		/// <c>GetReference</c> is <c>Debug.LogError</c>, and this project treats that as a crash.
		/// </summary>
		private static GameObject Build(GameObject prefab, GameObject parent, string label,
			string amount, string tooltip, Sprite icon, Color iconColor)
		{
			GameObject widget = Util.KInstantiate(prefab, parent);
			widget.transform.localScale = Vector3.one;
			widget.SetActive(value: true);

			HierarchyReferences refs = widget.GetComponent<HierarchyReferences>();
			if (refs != null)
			{
				LocText name = refs.TryGetReference<LocText>("NameLabel");
				if (name != null)
				{
					name.SetText(string.IsNullOrEmpty(amount)
						? "<b>" + label + "</b>"
						: "<b>" + label + "</b>  " + amount);
				}
				Image image = refs.TryGetReference<Image>("Icon");
				if (image != null)
				{
					if (icon != null)
					{
						image.sprite = icon;
						image.color = iconColor;
						image.gameObject.SetActive(value: true);
					}
					else
					{
						image.gameObject.SetActive(value: false);
					}
				}
				LocText desc = refs.TryGetReference<LocText>("DescLabel");
				if (desc != null)
				{
					if (string.IsNullOrEmpty(tooltip))
					{
						desc.gameObject.SetActive(value: false);
					}
					else
					{
						desc.SetText(tooltip);
						desc.gameObject.SetActive(value: true);
					}
				}
			}
			ToolTip tip = widget.GetComponent<ToolTip>();
			if (tip != null)
			{
				if (string.IsNullOrEmpty(tooltip))
				{
					tip.enabled = false;
				}
				else
				{
					tip.SetSimpleTooltip(tooltip);
				}
			}
			return widget;
		}

		private static GameObject ContentsOf(GameObject widget)
		{
			HierarchyReferences refs = widget.GetComponent<HierarchyReferences>();
			if (refs == null)
			{
				return null;
			}
			RectTransform contents = refs.TryGetReference<RectTransform>("Contents");
			return (contents != null) ? contents.gameObject : null;
		}

		/// <summary>
		/// Makes a row's heading fold its contents away.
		///
		/// <b>THE CLICK TARGET IS THE HEADING TEXT, DELIBERATELY.</b> The widget root's own
		/// rectangle covers the contents as well as the heading, so a button there would fold the
		/// group up whenever the player clicked one of its children. The text is a graphic in its
		/// own right and needs nothing built for it, so it is both the obvious thing to click and
		/// the only part of the row whose bounds are certain.
		/// </summary>
		private static void Expandable(GameObject widget, GameObject contents, bool expanded)
		{
			if (contents == null)
			{
				return;
			}
			HierarchyReferences refs = widget.GetComponent<HierarchyReferences>();
			LocText name = (refs != null) ? refs.TryGetReference<LocText>("NameLabel") : null;
			if (name == null)
			{
				contents.SetActive(expanded);
				return;
			}

			bool[] open = new bool[1];
			open[0] = expanded;
			LocText label_ = name;
			System.Action apply = delegate
			{
				contents.SetActive(open[0]);
				string text = label_.text;
				int marker = text.LastIndexOf("  [");
				if (marker >= 0)
				{
					text = text.Substring(0, marker);
				}
				label_.SetText(text + (open[0] ? "  [-]" : "  [+]"));
			};

			name.raycastTarget = true;
			Button button = name.gameObject.GetComponent<Button>();
			if (button == null)
			{
				button = name.gameObject.AddComponent<Button>();
			}
			button.transition = Selectable.Transition.None;
			button.targetGraphic = name;
			button.onClick.AddListener(delegate
			{
				open[0] = !open[0];
				apply();
			});
			apply();
		}

		private void Clear()
		{
			for (int i = 0; i < rows.Count; i++)
			{
				if (rows[i] != null)
				{
					Object.Destroy(rows[i]);
				}
			}
			rows.Clear();
			top.Clear();
		}

		/// <summary>
		/// Copies a piece of UI without the copy destroying the original's art.
		///
		/// <c>KBatchedAnimCanvasRenderer.uiMat</c> is a plain public field, so a copy shares the
		/// original's material reference and then destroys it on its way to building its own.
		/// Blanking the field for the duration of the copy is what keeps the original intact --
		/// the same repair <see cref="PlaystyleRegistry"/> makes for the GAME MODE cards, applied
		/// here because a details section is not guaranteed to be free of anim renderers.
		/// </summary>
		private static GameObject CloneWithoutStealingMaterials(GameObject template)
		{
			KBatchedAnimCanvasRenderer[] renderers =
				template.GetComponentsInChildren<KBatchedAnimCanvasRenderer>(includeInactive: true);
			Material[] saved = new Material[renderers.Length];
			for (int i = 0; i < renderers.Length; i++)
			{
				saved[i] = renderers[i].uiMat;
				renderers[i].uiMat = null;
			}
			try
			{
				return Object.Instantiate(template, template.transform.parent,
					worldPositionStays: false);
			}
			finally
			{
				for (int i = 0; i < renderers.Length; i++)
				{
					if (renderers[i] != null)
					{
						renderers[i].uiMat = saved[i];
					}
				}
			}
		}

		/// <summary>
		/// Invisible, un-clickable and taking no space, but still alive and still running its own
		/// Awake. Anything less and Klei's refresh would be calling methods on components that
		/// never woke.
		/// </summary>
		private static void HideCompletely(GameObject go)
		{
			CanvasGroup group = go.GetComponent<CanvasGroup>() ?? go.AddComponent<CanvasGroup>();
			group.alpha = 0f;
			group.blocksRaycasts = false;
			group.interactable = false;
			LayoutElement layout = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
			layout.ignoreLayout = true;
		}
	}
}
