using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// The Navigator window (see <see cref="Navigator"/>). Built once, on the first open, and kept:
	/// closing deactivates it, it is not destroyed, so the second open costs nothing.
	///
	/// A plain <c>KScreen</c> rather than a <c>KModalScreen</c> because <c>KScreen.Deactivate</c>
	/// destroys the object; this screen does what <c>KModalScreen</c> does (the dimmed modal
	/// background, consuming every key while on top, Escape closes) without that. Input:
	/// <c>KScreenManager</c> offers keys top of the stack first, sorted by
	/// <see cref="GetSortKey"/>; 101 sits above the pause menu's 100 whatever the push order.
	/// </summary>
	public sealed class NavigatorScreen : KScreen
	{
		// Reference size at 1080p (C27 §1.1); the canvas scaler handles 4K and the UI-scale option.
		internal const float RefWidth = 1400f;
		internal const float RefHeight = 860f;

		private RectTransform panel;
		private RectTransform modalBackground;
		private GameObject hiddenPausePanel;
		private bool paused;

		/// <summary>The window's content area under the title bar; views are built into it.</summary>
		internal RectTransform Body { get; private set; }

		internal static NavigatorScreen Create(GameObject parent)
		{
			if (parent == null)
			{
				return null;
			}
			var go = new GameObject("NavigatorScreen", typeof(RectTransform));
			go.SetActive(false);
			go.transform.SetParent(parent.transform, false);
			Stretch(go.GetComponent<RectTransform>());
			var screen = go.AddComponent<NavigatorScreen>();
			screen.Build();
			return screen;
		}

		public override float GetSortKey() => 101f;

		public override bool IsModal() => true;

		internal void Open()
		{
			if (isActiveAndEnabled)
			{
				return;
			}
			HidePauseMenu();
			Activate();
			KModalScreen.ResizeBackground(modalBackground);
			FitPanel();
			// Codex does the same: the wheel and the controller's sticks scroll the view under the pointer.
			ConsumeMouseScroll = true;
			if (SpeedControlScreen.Instance != null)
			{
				SpeedControlScreen.Instance.Pause(playSound: false);
				paused = true;
			}
			if (CameraController.Instance != null)
			{
				CameraController.Instance.DisableUserCameraControl = true;
			}
		}

		internal void Close()
		{
			if (!gameObject.activeSelf)
			{
				return;
			}
			if (KScreenManager.Instance != null)
			{
				KScreenManager.Instance.PopScreen(this);
			}
			gameObject.SetActive(false);
			if (paused && SpeedControlScreen.Instance != null)
			{
				SpeedControlScreen.Instance.Unpause(playSound: false);
			}
			paused = false;
			editingFilter = false;
			ShowPauseMenu();
		}

		/// <summary>Klei paths that deactivate a screen close this one instead of destroying it.</summary>
		public override void Deactivate() => Close();

		protected override void OnCleanUp()
		{
			// Scene teardown: nothing to restore, and KScreen.OnCleanUp would call Deactivate.
			if (KScreenManager.Instance != null)
			{
				KScreenManager.Instance.PopScreen(this);
			}
		}

		public override void OnKeyDown(KButtonEvent e)
		{
			// While the filter is being edited its keys reach it through Unity, not KButtonEvent:
			// swallow them here, and let Escape end the edit (the field reverts and deselects on
			// its own Escape, which may run first; the frame check stops that Escape closing).
			if (!e.Consumed && (editingFilter || filterEndFrame == Time.frameCount))
			{
				if (e.TryConsume(Action.Escape) && Filter != null && Filter.isFocused)
				{
					Filter.DeactivateInputField();
				}
				e.Consumed = true;
				return;
			}
			if (!e.Consumed)
			{
				if (e.TryConsume(Action.TogglePause) || e.TryConsume(Action.CycleSpeed))
				{
					KMonoBehaviour.PlaySound(GlobalAssets.GetSound("Negative"));
				}
				if (!e.Consumed && e.TryConsume(Action.Escape))
				{
					Close();
				}
				base.OnKeyDown(e);
			}
			e.Consumed = true;
		}

		public override void OnKeyUp(KButtonEvent e)
		{
			base.OnKeyUp(e);
			e.Consumed = true;
		}

		// ---- construction -----------------------------------------------------------------------

		private void Build()
		{
			// The dimmed full-screen background every Klei modal has; Klei's own builder.
			modalBackground = KModalScreen.MakeScreenModal(this);
			activateOnSpawn = false;

			panel = NavigatorWidgets.Panel(transform, "Panel");
			var title = NavigatorWidgets.Text(panel, "Title", NavigatorStrings.NAVIGATOR.TITLE, 20f, FontStyles.Bold);
			var titleRt = title.rectTransform;
			titleRt.anchorMin = new Vector2(0f, 1f);
			titleRt.anchorMax = new Vector2(1f, 1f);
			titleRt.pivot = new Vector2(0.5f, 1f);
			titleRt.offsetMin = new Vector2(16f, -40f);
			titleRt.offsetMax = new Vector2(-56f, -8f);

			var close = NavigatorWidgets.CloseButton(panel, Close);
			var closeRt = close.GetComponent<RectTransform>();
			closeRt.anchorMin = closeRt.anchorMax = new Vector2(1f, 1f);
			closeRt.pivot = new Vector2(1f, 1f);
			closeRt.anchoredPosition = new Vector2(-10f, -10f);
			closeRt.sizeDelta = new Vector2(28f, 28f);

			var body = new GameObject("Body", typeof(RectTransform));
			body.transform.SetParent(panel, false);
			Body = body.GetComponent<RectTransform>();
			Body.anchorMin = Vector2.zero;
			Body.anchorMax = Vector2.one;
			Body.offsetMin = new Vector2(12f, 12f);
			Body.offsetMax = new Vector2(-12f, -48f);

			FitPanel();
			BuildViews(panel.sizeDelta.x - 24f, panel.sizeDelta.y - 60f);
		}

		internal const float CardWidth = 340f;
		// The header's height: 66 for two rows, 98 when the Substances options take a third.
		private float headerHeight;
		private const float TallyX = 232f;
		// The Substances tally is ~380 wide at 13 pt (shots 20261010-193218), more with a match count.
		private const float TallyRoom = 460f;
		private const float OptionsWidth = 64f + 3f * 82f + 150f;
		private Rect legendBox;

		/// <summary>The alpha of a row or tile the filter does not match (the web page's <c>.dim</c>).</summary>
		internal const float DimAlpha = 0.28f;

		private const string PrefView = "OniFramework.Navigator.View";
		private const string PrefGroup = "OniFramework.Navigator.GroupBy";
		private const string PrefHidePure = "OniFramework.Navigator.HidePure";

		private static readonly Color TabFace = NavigatorWidgets.Hex("#24272d");
		private static readonly Color TabFaceOn = NavigatorWidgets.Hex("#3a4150");

		/// <summary>The window's views, in tab order; the route of each is its web name.</summary>
		internal enum View { Periodic, Substances }

		internal NavigatorPeriodicView Periodic { get; private set; }
		internal NavigatorSubstancesView Substances { get; private set; }
		internal RectTransform Card { get; private set; }
		internal NavigatorCard CardView { get; private set; }
		internal View Current { get; private set; }
		internal KInputTextField Filter { get; private set; }

		private KButton periodicTab;
		private KButton substancesTab;
		private LocText tally;
		private GameObject substanceOptions;
		private readonly Dictionary<NavigatorSubstancesView.Grouping, KButton> groupButtons =
			new Dictionary<NavigatorSubstancesView.Grouping, KButton>();
		private KButton hidePureButton;
		private string query = string.Empty;
		private bool editingFilter;
		private int filterEndFrame = -1;

		// Header row 1: the tabs, and the legend on the right. Row 2: the filter, the tally, and on
		// the Substances view its grouping and "Hide pure elements", which move to a row 3 of their
		// own when the body leaves the tally less than TallyRoom beside them (1080p at 200% UI).
		// Then the view on the left and the card on the right.
		private void BuildViews(float bodyWidth, float bodyHeight)
		{
			bool optionsOwnRow = bodyWidth < TallyX + TallyRoom + 8f + OptionsWidth;
			headerHeight = optionsOwnRow ? 98f : 66f;
			periodicTab = Tab("TabPeriodic", "Periodic table (" + Catalog.PeriodicTable.Count + ")", 0f, 190f, () => SetView(View.Periodic));
			substancesTab = Tab("TabSubstances", "Substances (" + Catalog.Substances.Count + ")", 196f, 170f, () => SetView(View.Substances));
			BuildLegend(bodyWidth);

			Filter = NavigatorWidgets.InputField(Body, "Filter", "Filter: name, symbol, formula", 13f);
			NavigatorWidgets.Place((RectTransform)Filter.transform, 0f, 36f, 220f, 26f);
			Filter.OnValueChangesPaused = () => ApplyFilter(Filter.text);
			Filter.onFocus = (System.Action)System.Delegate.Combine(Filter.onFocus, (System.Action)(() => editingFilter = true));
			Filter.onEndEdit.AddListener(_ =>
			{
				editingFilter = false;
				filterEndFrame = Time.frameCount;
			});
			tally = NavigatorWidgets.Text(Body, "Tally", "", 13f);
			NavigatorWidgets.Place(tally.rectTransform, TallyX, 40f, (optionsOwnRow ? bodyWidth : bodyWidth - OptionsWidth - 8f) - TallyX, 20f);
			tally.color = NavigatorWidgets.DimTextColour;
			BuildSubstanceOptions(bodyWidth, optionsOwnRow ? 68f : 36f);

			Periodic = new NavigatorPeriodicView(Body, Mathf.Max(200f, bodyWidth - CardWidth - 12f), Mathf.Max(100f, bodyHeight - headerHeight), OnPickTile);
			Substances = new NavigatorSubstancesView(Body, sub => CardView.ShowSubstance(sub), plan => CardView.ShowPlanned(plan));
			foreach (RectTransform view in new[] { Periodic.Root, Substances.Root })
			{
				view.anchorMin = new Vector2(0f, 0f);
				view.anchorMax = new Vector2(1f, 1f);
				view.pivot = new Vector2(0f, 1f);
				view.offsetMin = new Vector2(0f, 0f);
				view.offsetMax = new Vector2(-(CardWidth + 12f), -headerHeight);
			}

			Card = NavigatorWidgets.Rect(Body, "Card", NavigatorWidgets.Hex("#1b1d22")).rectTransform;
			Card.GetComponent<Image>().raycastTarget = true;
			Card.anchorMin = new Vector2(1f, 0f);
			Card.anchorMax = new Vector2(1f, 1f);
			Card.pivot = new Vector2(1f, 1f);
			Card.offsetMin = new Vector2(-CardWidth, 0f);
			Card.offsetMax = new Vector2(0f, -headerHeight);
			CardView = new NavigatorCard(Card, sub => CardView.ShowSubstance(sub));

			// The last view and grouping the player chose (C27 §2.6: a player preference, not save data).
			System.Enum.TryParse(KPlayerPrefs.GetString(PrefGroup, nameof(NavigatorSubstancesView.Grouping.State)), out NavigatorSubstancesView.Grouping group);
			SetGrouping(group, KPlayerPrefs.GetInt(PrefHidePure, 0) == 1);
			SetView(KPlayerPrefs.GetString(PrefView, "elements") == "substances" ? View.Substances : View.Periodic);
		}

		private KButton Tab(string name, string text, float x, float width, System.Action onClick)
		{
			var button = NavigatorWidgets.Button(Body, name, TabFace, onClick);
			NavigatorWidgets.Place((RectTransform)button.transform, x, 0f, width, 28f);
			var label = NavigatorWidgets.Text(button.transform, "Label", text, 15f, FontStyles.Bold, TextAlignmentOptions.Center);
			Stretch(label.rectTransform);
			return button;
		}

		private void BuildSubstanceOptions(float bodyWidth, float y)
		{
			substanceOptions = new GameObject("SubstanceOptions", typeof(RectTransform));
			substanceOptions.transform.SetParent(Body, false);
			NavigatorWidgets.Place((RectTransform)substanceOptions.transform, bodyWidth - OptionsWidth, y, OptionsWidth, 26f);
			var label = NavigatorWidgets.Text(substanceOptions.transform, "GroupByLabel", "Group by", 12f);
			label.color = NavigatorWidgets.DimTextColour;
			NavigatorWidgets.Place(label.rectTransform, 0f, 4f, 60f, 18f);
			float x = 64f;
			bool origins = Catalog.OriginBins.Count > 0;
			foreach (NavigatorSubstancesView.Grouping g in System.Enum.GetValues(typeof(NavigatorSubstancesView.Grouping)))
			{
				var grouping = g;
				var button = NavigatorWidgets.Button(substanceOptions.transform, "Group_" + g, TabFace, () => SetGrouping(grouping, Substances.HidePure));
				NavigatorWidgets.Place((RectTransform)button.transform, x, 0f, 78f, 26f);
				var text = NavigatorWidgets.Text(button.transform, "Label", g.ToString().ToLowerInvariant(), 12f, FontStyles.Normal, TextAlignmentOptions.Center);
				Stretch(text.rectTransform);
				if (g == NavigatorSubstancesView.Grouping.Origin && !origins)
				{
					button.isInteractable = false;
					NavigatorWidgets.Tooltip(button.gameObject, "Origins are not shipped in this build");
				}
				groupButtons[g] = button;
				x += 82f;
			}
			hidePureButton = NavigatorWidgets.Button(substanceOptions.transform, "HidePure", TabFace, () => SetGrouping(Substances.GroupBy, !Substances.HidePure));
			NavigatorWidgets.Place((RectTransform)hidePureButton.transform, x + 4f, 0f, 146f, 26f);
			var hide = NavigatorWidgets.Text(hidePureButton.transform, "Label", "Hide pure elements", 12f, FontStyles.Normal, TextAlignmentOptions.Center);
			Stretch(hide.rectTransform);
			NavigatorWidgets.Tooltip(hidePureButton.gameObject, "List only the substances with no periodic tile (compounds, minerals, foods)");
		}

		/// <summary>Shows one view; the card keeps what it shows.</summary>
		internal void SetView(View view)
		{
			Current = view;
			Periodic.Root.gameObject.SetActive(view == View.Periodic);
			Substances.Root.gameObject.SetActive(view == View.Substances);
			substanceOptions.SetActive(view == View.Substances);
			NavigatorWidgets.SetFace(periodicTab, view == View.Periodic ? TabFaceOn : TabFace);
			NavigatorWidgets.SetFace(substancesTab, view == View.Substances ? TabFaceOn : TabFace);
			KPlayerPrefs.SetString(PrefView, view == View.Substances ? "substances" : "elements");
			ApplyFilter(query);
		}

		internal void SetGrouping(NavigatorSubstancesView.Grouping grouping, bool hidePure)
		{
			Substances.Regroup(grouping, hidePure);
			foreach (var pair in groupButtons)
			{
				NavigatorWidgets.SetFace(pair.Value, pair.Key == Substances.GroupBy ? TabFaceOn : TabFace);
			}
			NavigatorWidgets.SetFace(hidePureButton, Substances.HidePure ? TabFaceOn : TabFace);
			KPlayerPrefs.SetString(PrefGroup, Substances.GroupBy.ToString());
			KPlayerPrefs.SetInt(PrefHidePure, Substances.HidePure ? 1 : 0);
			ApplyFilter(query);
		}

		// Both views are dimmed by the same query, as every web view is; the tally is the shown view's.
		internal void ApplyFilter(string text)
		{
			query = (text ?? string.Empty).Trim().ToLowerInvariant();
			int periodicHits = Periodic.ApplyFilter(query);
			int substanceHits = Substances.ApplyFilter(query);
			string baseTally = Current == View.Periodic ? NavigatorPeriodicView.Tally() : Substances.Tally();
			int hits = Current == View.Periodic ? periodicHits : substanceHits;
			tally.text = query.Length == 0 ? baseTally : baseTally + " · " + hits + (hits == 1 ? " match" : " matches");
		}

		/// <summary>
		/// Shows a route (the web page's hash routes, C27 §1.5): <c>elements</c> and
		/// <c>substances</c> pick a view; <c>element/Cu</c> opens a tile's card (symbol, any case);
		/// <c>substance/&lt;id&gt;</c> opens a substance's card (element id, any case). Systems and
		/// conversions have no tab yet. Returns false for a route this window cannot show.
		/// </summary>
		internal bool ShowRoute(string route)
		{
			string r = System.Uri.UnescapeDataString((route ?? string.Empty).Trim()).TrimStart('#');
			if (r.Length == 0)
			{
				return true;
			}
			int slash = r.IndexOf('/');
			string kind = (slash < 0 ? r : r.Substring(0, slash)).ToLowerInvariant();
			string id = slash < 0 ? null : r.Substring(slash + 1);
			switch (kind)
			{
				case "elements":
					SetView(View.Periodic);
					return true;
				case "substances":
					SetView(View.Substances);
					return true;
				case "element":
					var tile = Catalog.PeriodicTable.FirstOrDefault(t => string.Equals(t.Symbol, id, System.StringComparison.OrdinalIgnoreCase));
					if (tile == null)
					{
						return false;
					}
					SetView(View.Periodic);
					OnPickTile(tile);
					return true;
				case "substance":
					var sub = Catalog.Get(id) ?? Catalog.Substances.FirstOrDefault(s => string.Equals(s.IdName, id, System.StringComparison.OrdinalIgnoreCase));
					if (sub == null)
					{
						return false;
					}
					SetView(View.Substances);
					CardView.ShowSubstance(sub);
					return true;
				default:
					return false;
			}
		}

		private void BuildLegend(float bodyWidth)
		{
			var order = new[] { CatalogStatus.Vanilla, CatalogStatus.Added, CatalogStatus.Partial, CatalogStatus.Planned, CatalogStatus.Missing };
			float x = bodyWidth - order.Length * 86f;
			legendBox = new Rect(x, 5f, order.Length * 86f, 18f);
			foreach (var status in order)
			{
				var swatch = NavigatorWidgets.Rect(Body, "Legend_" + status, NavigatorWidgets.StatusBackground(status));
				NavigatorWidgets.Place(swatch.rectTransform, x, 7f, 14f, 14f);
				var edge = NavigatorWidgets.Rect(swatch.transform, "Edge", NavigatorWidgets.StatusColour(status));
				NavigatorWidgets.Place(edge.rectTransform, 0f, 10f, 14f, 4f);
				var label = NavigatorWidgets.Text(Body, "LegendLabel_" + status, NavigatorWidgets.StatusLabel(status), 11f);
				NavigatorWidgets.Place(label.rectTransform, x + 18f, 5f, 66f, 18f);
				x += 86f;
			}
		}

		/// <summary>
		/// Null when the shown view's header controls each lie inside the header, no two overlap,
		/// and the tally's text fits its box; else the first clash, named (the NAVIGATOR rig's
		/// header check: a window that fits its canvas can still overlap inside).
		/// </summary>
		internal string HeaderClash()
		{
			RectTransform t = tally.rectTransform;
			if (tally.preferredWidth > t.sizeDelta.x)
			{
				return "tally text " + tally.preferredWidth.ToString("F0") + " wider than its box " + t.sizeDelta.x.ToString("F0");
			}
			var boxes = new List<KeyValuePair<string, Rect>>
			{
				Box("periodic tab", periodicTab.transform),
				Box("substances tab", substancesTab.transform),
				new KeyValuePair<string, Rect>("legend", legendBox),
				Box("filter", Filter.transform),
				new KeyValuePair<string, Rect>("tally text", new Rect(t.anchoredPosition.x, -t.anchoredPosition.y, tally.preferredWidth, t.sizeDelta.y)),
			};
			if (substanceOptions.activeSelf)
			{
				boxes.Add(Box("substance options", substanceOptions.transform));
			}
			float width = Body.rect.width;
			for (int i = 0; i < boxes.Count; i++)
			{
				Rect a = boxes[i].Value;
				if (a.xMin < 0f || a.xMax > width + 0.5f || a.yMax > headerHeight)
				{
					return boxes[i].Key + " outside the header";
				}
				for (int j = i + 1; j < boxes.Count; j++)
				{
					if (a.Overlaps(boxes[j].Value))
					{
						return boxes[i].Key + " overlaps " + boxes[j].Key;
					}
				}
			}
			return null;
		}

		// A header control's box in body coordinates, y down (everything there is placed by Place).
		private static KeyValuePair<string, Rect> Box(string name, Transform transform)
		{
			var rt = (RectTransform)transform;
			return new KeyValuePair<string, Rect>(name, new Rect(rt.anchoredPosition.x, -rt.anchoredPosition.y, rt.sizeDelta.x, rt.sizeDelta.y));
		}

		private void OnPickTile(CatalogTile tile)
		{
			PickedTile = tile;
			CardView.ShowTile(tile);
		}

		/// <summary>The tile last clicked.</summary>
		internal CatalogTile PickedTile { get; private set; }

		// min(1400, 0.9 x canvas) by min(860, 0.9 x canvas), centred (C27 §2.3).
		private void FitPanel()
		{
			var root = (RectTransform)transform;
			Rect area = root.rect;
			float w = Mathf.Min(RefWidth, 0.9f * area.width);
			float h = Mathf.Min(RefHeight, 0.9f * area.height);
			panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f);
			panel.anchoredPosition = Vector2.zero;
			panel.sizeDelta = new Vector2(w > 0f ? w : RefWidth, h > 0f ? h : RefHeight);
		}

		// The pause menu hides its panel the same way when Options opens
		// (KModalButtonMenu.Hide: panelRoot scale 0), so its modal background and pause stay.
		private void HidePauseMenu()
		{
			hiddenPausePanel = null;
			if (PauseScreen.Instance == null || !PauseScreen.Instance.isActiveAndEnabled)
			{
				return;
			}
			var panelRoot = Traverse.Create(PauseScreen.Instance).Field("panelRoot").GetValue<GameObject>();
			if (panelRoot != null)
			{
				panelRoot.transform.localScale = Vector3.zero;
				hiddenPausePanel = panelRoot;
			}
		}

		private void ShowPauseMenu()
		{
			if (hiddenPausePanel != null)
			{
				hiddenPausePanel.transform.localScale = Vector3.one;
			}
			hiddenPausePanel = null;
		}

		internal static void Stretch(RectTransform rt)
		{
			rt.anchorMin = Vector2.zero;
			rt.anchorMax = Vector2.one;
			rt.offsetMin = Vector2.zero;
			rt.offsetMax = Vector2.zero;
		}
	}
}
