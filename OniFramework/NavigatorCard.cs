using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace OniFramework
{
	/// <summary>
	/// The Navigator's card (C27 §1.4): for a periodic tile, the element line and one block per
	/// substance with that symbol; for a substance, that one block. Every number is read from the
	/// live <see cref="Element"/> when the card is drawn, never from a file. Rebuilt on each pick
	/// (some fifty objects); the list is a scroll rect with a vertical layout.
	///
	/// "Systems and conversions" lists the ledger rows whose <c>elements</c> field names the
	/// substance; "Open in codex" opens its codex page.
	///
	/// Charts (V2-CHARTS-SCOPE batch 1): a phase diagram and a heating curve once per family, and a
	/// combustion block for a fuel; one <see cref="NavigatorChart"/> each, filled by <see cref="NavigatorCharts"/>.
	/// </summary>
	internal sealed class NavigatorCard
	{
		private const float Width = NavigatorScreen.CardWidth - 20f;

		private readonly RectTransform content;
		private readonly KScrollRect scroll;
		private readonly Action<CatalogSubstance> openSubstance;

		/// <summary>The card's current header text (the rig reads it).</summary>
		internal string Header { get; private set; }

		/// <summary>The substance the card shows, or the first of the tile's (the rig reads it).</summary>
		internal CatalogSubstance Shown { get; private set; }

		private readonly List<string> headings = new List<string>();

		/// <summary>The section headings the card currently shows, in order (the rig reads them).</summary>
		internal IList<string> Headings => headings.AsReadOnly();

		private readonly Dictionary<string, string> values = new Dictionary<string, string>();

		/// <summary>The value of the card's first key/value row named <paramref name="key"/>, or null (the rig reads it).</summary>
		internal string ValueOf(string key) => values.TryGetValue(key, out string v) ? v : null;

		private const float ChartHeight = 220f;
		private const string PrefChartLog = "OniFramework.Navigator.ChartLog";
		private const string PrefChartCelsius = "OniFramework.Navigator.ChartCelsius";

		// Each chart's repopulate, so a scale or unit toggle redraws every chart on the card.
		private readonly List<System.Action> refreshers = new List<System.Action>();
		// Families already charted: a tile's states share one phase diagram and one heating curve.
		private readonly HashSet<int> charted = new HashSet<int>();

		/// <summary>The card's first phase diagram, its state, controls and caption (the rig reads them); null when none.</summary>
		internal NavigatorChart PhaseChart { get; private set; }
		internal NavigatorCharts.Phase PhaseState { get; private set; }
		internal KButton LogButton { get; private set; }
		internal KButton UnitsButton { get; private set; }
		internal KButton CompareButton { get; private set; }
		internal LocText PhaseCaption { get; private set; }

		/// <summary>The card's first heating curve and its numbers (the rig reads them); null when none.</summary>
		internal NavigatorChart HeatingChart { get; private set; }
		internal NavigatorCharts.Heating HeatingState { get; private set; }

		/// <summary>The card's planet-day chart, its numbers and caption (the rig reads them); null when none.</summary>
		internal NavigatorChart DayChart { get; private set; }
		internal NavigatorCharts.Day DayState { get; private set; }
		internal LocText DayCaption { get; private set; }

		/// <summary>The card's stacking ladder and the rungs it shows (the rig reads them); null when none.</summary>
		internal NavigatorCharts.Ladder LadderState { get; private set; }
		internal List<NavigatorCharts.Rung> LadderShown { get; private set; }
		internal RectTransform LadderTop { get; private set; }

		private static bool ChartLog
		{
			get => KPlayerPrefs.GetInt(PrefChartLog, 1) != 0;
			set => KPlayerPrefs.SetInt(PrefChartLog, value ? 1 : 0);
		}

		private static bool ChartCelsius
		{
			get => KPlayerPrefs.GetInt(PrefChartCelsius, 0) != 0;
			set => KPlayerPrefs.SetInt(PrefChartCelsius, value ? 1 : 0);
		}

		internal NavigatorCard(RectTransform parent, Action<CatalogSubstance> openSubstance)
		{
			this.openSubstance = openSubstance;
			content = NavigatorWidgets.ScrollArea(parent, "CardScroll", false, true, out scroll);
			NavigatorScreen.Stretch((RectTransform)content.parent);
			content.anchorMin = new Vector2(0f, 1f);
			content.anchorMax = new Vector2(1f, 1f);
			content.pivot = new Vector2(0.5f, 1f);
			content.offsetMin = new Vector2(10f, 0f);
			content.offsetMax = new Vector2(-10f, 0f);
			var layout = content.gameObject.AddComponent<VerticalLayoutGroup>();
			layout.childControlWidth = true;
			layout.childControlHeight = true;
			layout.childForceExpandWidth = true;
			layout.childForceExpandHeight = false;
			layout.spacing = 3f;
			layout.padding = new RectOffset(0, 0, 10, 10);
			content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
			Empty();
		}

		internal void Empty()
		{
			Clear();
			Header = null;
			Shown = null;
			Line("Pick a tile or a substance", 14f, NavigatorWidgets.DimTextColour, FontStyles.Italic);
		}

		internal void ShowTile(CatalogTile tile)
		{
			Clear();
			Header = tile.Name;
			Shown = tile.Substances.FirstOrDefault();
			HeaderRow(null, tile.Name, tile.Symbol, tile.Status, tile.Partial);
			Line("Z " + tile.Z + " · group " + (tile.Group > 0 ? tile.Group.ToString() : "f") + " · period " + tile.Period
				+ " · " + tile.Block + "-block", 12f, NavigatorWidgets.DimTextColour);
			if (tile.Substances.Count > 0)
			{
				StatesRow(tile.Substances);
			}
			if (tile.Plan != null)
			{
				Planned(tile.Plan, tile.Substances.Count > 0 ? tile.MorePlanned : null);
			}
			if (tile.Substances.Count == 0 && tile.Plan == null)
			{
				Line("Not in the game, and not planned.", 13f, NavigatorWidgets.DimTextColour);
			}
			foreach (CatalogSubstance sub in tile.Substances)
			{
				Divider();
				SubstanceBlock(sub, withHeader: true);
			}
			Divider();
			RouteButton("element/" + tile.Symbol);
			ScrollTop();
		}

		internal void ShowSubstance(CatalogSubstance sub)
		{
			Clear();
			Header = Plain(sub.Element.name);
			Shown = sub;
			HeaderRow(sub, Header, sub.Symbol ?? sub.Formula, sub.Status, sub.Partial);
			var siblings = sub.Symbol != null ? Catalog.BySymbol(sub.Symbol) : null;
			if (siblings != null && siblings.Count > 1)
			{
				StatesRow(siblings);
			}
			Divider();
			SubstanceBlock(sub, withHeader: false);
			Divider();
			CodexButton(Row(26f), sub, "Open in codex", 200f);
			if (sub.Symbol != null)
			{
				RouteButton("element/" + sub.Symbol);
			}
			ScrollTop();
		}

		/// <summary>A planned entry with no substance in the game yet (the Substances view's planned compounds).</summary>
		internal void ShowPlanned(CatalogPlanned plan)
		{
			Clear();
			Header = plan.Name ?? plan.Symbol;
			Shown = null;
			HeaderRow(null, Header, plan.Symbol != Header ? plan.Symbol : null, CatalogStatus.Planned, false);
			Planned(plan, null);
			ScrollTop();
		}

		// ---- blocks --------------------------------------------------------------------------

		private void SubstanceBlock(CatalogSubstance sub, bool withHeader)
		{
			Element e = sub.Element;
			if (withHeader)
			{
				var row = Row(24f);
				NavigatorWidgets.Icon(row, e, 22f);
				var name = NavigatorWidgets.Text(row, "Name", Plain(e.name) + "  (" + sub.StateName + ")", 14f, FontStyles.Bold);
				NavigatorWidgets.Flex(name.gameObject);
				CodexButton(row, sub, "Codex", 64f);
			}
			if (e.disabled)
			{
				Line("Disabled in this game (Klei ships it switched off)", 12f, NavigatorWidgets.StatusColour(CatalogStatus.Partial));
			}

			Heading("Phase");
			if (Has(e.lowTempTransitionTarget, e.id) || e.lowTempTransition != null)
			{
				KeyValue("Below " + Temp(e.lowTemp), "→ " + NameOf(e.lowTempTransition, e.lowTempTransitionTarget));
			}
			if (Has(e.highTempTransitionTarget, e.id) || e.highTempTransition != null)
			{
				KeyValue("Above " + Temp(e.highTemp), "→ " + NameOf(e.highTempTransition, e.highTempTransitionTarget));
			}
			if (Has(e.sublimateId, e.id))
			{
				KeyValue("Sublimates to", NameOf(null, e.sublimateId));
			}
			CatalogChain chain = sub.Chain;
			if (chain != null)
			{
				string verdict = chain.Closed ? "CLOSED" : chain.Issues.Any(i => i.StartsWith("one-way")) ? "ONE-WAY" : "DEAD-ENDS";
				KeyValue("Chain", verdict);
				Line(ChainLine(chain), 12f, NavigatorWidgets.DimTextColour, wrap: true);
				foreach (string issue in chain.Issues)
				{
					Line("• " + issue, 11f, NavigatorWidgets.DimTextColour, wrap: true);
				}
			}
			bool firstOfFamily = charted.Add(FamilyKey(e));
			bool phaseDrawn = firstOfFamily && PhaseSection(e);
			if (firstOfFamily)
			{
				DaySection(e);
			}

			Heading("Properties");
			KeyValue("Id", sub.IdName + "  (" + ((int)e.id).ToString(CultureInfo.InvariantCulture) + ")");
			KeyValue("Source", sub.Source);
			if (e.materialCategory.IsValid)
			{
				KeyValue("Category", e.materialCategory.Name);
			}
			KeyValue("Molar mass (Klei)", Num(e.molarMass) + " g/mol");
			KeyValue("Specific heat", Num(e.specificHeatCapacity) + " J/g/K");
			KeyValue("Conductivity", Num(e.thermalConductivity) + " W/m/K");
			if (e.oreTags != null && e.oreTags.Length > 0)
			{
				KeyValue("Tags", string.Join(", ", e.oreTags.Select(t => t.Name).ToArray()), wrap: true);
			}

			MaterialBlock(e.id);
			if (firstOfFamily)
			{
				HeatingSection(e, withUnits: !phaseDrawn);
			}
			LadderSection(e);
			CombustionBlock(e.id);
			SimAttributeBlock(e.id);

			Heading("Origin");
			var origin = Catalog.OriginOf(sub.IdName);
			if (origin != null)
			{
				KeyValue("Primary", (string)origin["primary"] ?? "?");
			}
			else
			{
				Line(sub.IsVanilla ? "Origins are not shipped in this build" : "Registered by " + sub.Source + "; not scanned",
					12f, NavigatorWidgets.DimTextColour);
			}
			string note = Catalog.NoteOf(sub.IdName);
			if (note != null)
			{
				Heading("Note");
				Line(note, 12f, NavigatorWidgets.TextColour, wrap: true);
			}
			LinksBlock(sub.IdName);
		}

		// The ledger rows that name this element. The Systems and Conversions tabs come
		// later, so a row copies its web route for now, as the brief's card spec says.
		private void LinksBlock(string elementId)
		{
			IList<CatalogLink> links = Catalog.Touching(elementId);
			if (links.Count == 0)
			{
				return;
			}
			Heading("Systems and conversions");
			foreach (CatalogLink link in links)
			{
				string route = link.Route;
				var row = Row(22f);
				var button = NavigatorWidgets.Button(row, "Link_" + link.Id, NavigatorWidgets.Hex("#23262c"), () =>
				{
					GUIUtility.systemCopyBuffer = route;
				});
				NavigatorWidgets.Flex(button.gameObject);
				var label = NavigatorWidgets.Text(button.transform, "Label",
					(link.Kind == "system" ? "System: " : "Conversion: ") + link.Name, 12f);
				label.rectTransform.anchorMin = Vector2.zero;
				label.rectTransform.anchorMax = Vector2.one;
				label.rectTransform.offsetMin = new Vector2(6f, 0f);
				label.rectTransform.offsetMax = new Vector2(-6f, 0f);
				var status = NavigatorWidgets.Text(row, "Status", link.Status ?? "", 11f, FontStyles.Normal, TextAlignmentOptions.Right);
				status.color = NavigatorWidgets.DimTextColour;
				NavigatorWidgets.Fixed(status.gameObject, 92f);
				NavigatorWidgets.Tooltip(button.gameObject, "Copies the web Navigator's route " + route);
			}
		}

		// ---- charts (V2-CHARTS-SCOPE batch 1) ------------------------------------------------------

		// Stationpedia's phase diagram (PhaseChangeDiagram, register D1-D15): scale and unit toggles,
		// and a cycle through the other registered gases for the overlay (D10). False when the family
		// has neither a curve nor a fixed transition.
		private bool PhaseSection(Element e)
		{
			NavigatorCharts.Phase phase = NavigatorCharts.PhaseOf(e);
			if (!NavigatorCharts.HasPhaseChart(phase))
			{
				return false;
			}
			Heading("Phase diagram");
			var row = Row(24f);
			var others = phase.Curve != null
				? NavigatorCharts.RegisteredCurves().Where(c => !phase.Family.Contains(c.Id)).ToList()
				: new List<NavigatorCharts.Curve>();
			int pick = -1;
			LocText logLabel = null, unitsLabel = null, compareLabel = null;
			System.Action refresh = null;
			KButton log = SmallButton(row, "ChartLog", 96f, out logLabel, () => { ChartLog = !ChartLog; RefreshCharts(); });
			NavigatorWidgets.Tooltip(log.gameObject, "Pressure axis: logarithmic (Stationpedia's) or linear up to the critical pressure");
			KButton units = SmallButton(row, "ChartUnits", 80f, out unitsLabel, () => { ChartCelsius = !ChartCelsius; RefreshCharts(); });
			KButton compare = null;
			if (others.Count > 0)
			{
				compare = SmallButton(row, "ChartCompare", 170f, out compareLabel, () =>
				{
					pick = pick + 1 >= others.Count ? -1 : pick + 1;
					refresh();
				});
				NavigatorWidgets.Tooltip(compare.gameObject, "Overlays another registered gas's curve; press again for the next, then none");
			}
			NavigatorChart chart = NavigatorChart.Create(content, "PhaseChart", ChartHeight);
			LocText caption = Line("", 11f, NavigatorWidgets.DimTextColour, wrap: true);
			refresh = () =>
			{
				phase.Compare = pick >= 0 ? others[pick] : null;
				caption.text = NavigatorCharts.PopulatePhase(chart, phase, ChartLog, ChartCelsius);
				logLabel.text = ChartLog ? "Scale: log" : "Scale: linear";
				unitsLabel.text = ChartCelsius ? "Units: °C" : "Units: K";
				if (compareLabel != null)
				{
					compareLabel.text = "Compare: " + (pick >= 0 ? others[pick].Name : "none");
				}
			};
			refreshers.Add(refresh);
			refresh();
			if (PhaseChart == null)
			{
				PhaseChart = chart;
				PhaseState = phase;
				LogButton = log;
				UnitsButton = units;
				CompareButton = compare;
				PhaseCaption = caption;
			}
			return true;
		}

		// Energy in against temperature at 1 atm: Klei's specific heats, the registry's latent heats.
		// The unit toggle appears here only when the family has no phase diagram above.
		private void HeatingSection(Element e, bool withUnits)
		{
			NavigatorCharts.Heating heating = NavigatorCharts.HeatingOf(e);
			if (heating == null)
			{
				return;
			}
			Heading("Heating curve");
			LocText unitsLabel = null;
			if (withUnits)
			{
				SmallButton(Row(24f), "ChartUnits", 80f, out unitsLabel, () => { ChartCelsius = !ChartCelsius; RefreshCharts(); });
			}
			NavigatorChart chart = NavigatorChart.Create(content, "HeatingChart", ChartHeight);
			LocText caption = Line("", 11f, NavigatorWidgets.DimTextColour, wrap: true);
			System.Action refresh = () =>
			{
				caption.text = NavigatorCharts.PopulateHeating(chart, e, heating, ChartCelsius);
				if (unitsLabel != null)
				{
					unitsLabel.text = ChartCelsius ? "Units: °C" : "Units: K";
				}
			};
			refreshers.Add(refresh);
			refresh();
			if (HeatingChart == null)
			{
				HeatingChart = chart;
				HeatingState = heating;
			}
		}

		// The active world's day against its surface gas's compression window (chart 8), on that gas's card.
		// Its units follow the phase diagram's button above, which every family with a curve has.
		private void DaySection(Element e)
		{
			NavigatorCharts.Day day = NavigatorCharts.DayOf(e);
			if (day == null)
			{
				return;
			}
			Heading("A day on " + day.WorldName);
			NavigatorChart chart = NavigatorChart.Create(content, "DayChart", ChartHeight);
			LocText caption = Line("", 11f, NavigatorWidgets.DimTextColour, wrap: true);
			System.Action refresh = () => caption.text = NavigatorCharts.PopulateDay(chart, day, ChartCelsius);
			refreshers.Add(refresh);
			refresh();
			DayChart = chart;
			DayState = day;
			DayCaption = caption;
		}

		// The sim's stacking order for this substance's state (chart 6): its four lighter and four heavier
		// neighbours by Klei molar mass, lightest on top, each a link to its own card.
		private const int LadderReach = 4;

		private void LadderSection(Element e)
		{
			NavigatorCharts.Ladder ladder = NavigatorCharts.LadderOf(e);
			if (ladder == null)
			{
				return;
			}
			Heading("Stacking order");
			LadderTop = (RectTransform)content.GetChild(content.childCount - 1);
			int from = Mathf.Max(0, ladder.Subject - LadderReach), to = Mathf.Min(ladder.Rungs.Count - 1, ladder.Subject + LadderReach);
			if (from > 0)
			{
				Line("↑ " + from.ToString(CultureInfo.InvariantCulture) + " lighter", 11f, NavigatorWidgets.DimTextColour);
			}
			var shown = new List<NavigatorCharts.Rung>();
			for (int i = from; i <= to; i++)
			{
				NavigatorCharts.Rung rung = ladder.Rungs[i];
				shown.Add(rung);
				var row = Row(20f, flexibleHeight: true);
				var mass = NavigatorWidgets.Text(row, "MolarMass", Num(rung.KleiMolarMass) + " g/mol", 12f);
				mass.color = NavigatorWidgets.DimTextColour;
				NavigatorWidgets.Fixed(mass.gameObject, 130f);
				string name = Plain(rung.Element.name);
				CatalogSubstance target = i == ladder.Subject ? null : Catalog.Get(rung.Element.id);
				if (target != null)
				{
					var button = NavigatorWidgets.Button(row, "Open_" + target.IdName, NavigatorWidgets.StatusBackground(target.Status), () => openSubstance(target));
					var label = NavigatorWidgets.Text(button.transform, "Label", name, 12f, FontStyles.Normal, TextAlignmentOptions.Center);
					NavigatorScreen.Stretch(label.rectTransform);
					NavigatorWidgets.Fixed(button.gameObject, Mathf.Min(150f, 18f + 7f * name.Length));
				}
				else
				{
					var self = NavigatorWidgets.Text(row, "Name", name, 12f, i == ladder.Subject ? FontStyles.Bold : FontStyles.Normal);
					NavigatorWidgets.Fixed(self.gameObject, Mathf.Min(150f, 18f + 7f * name.Length));
				}
				if (rung.MolecularMass is float molecular)
				{
					// The game's sort mass is the row's first column; the note adds only the real one, and wraps
					// rather than cutting off on a narrow card (4k at 200%).
					var note = NavigatorWidgets.Text(row, "Note", "real " + Num(molecular) + " g/mol", 11f);
					note.color = NavigatorWidgets.DimTextColour;
					note.textWrappingMode = TextWrappingModes.Normal;
					note.overflowMode = TextOverflowModes.Overflow;
					NavigatorWidgets.Flex(note.gameObject);
				}
			}
			int heavier = ladder.Rungs.Count - 1 - to;
			if (heavier > 0)
			{
				Line("↓ " + heavier.ToString(CultureInfo.InvariantCulture) + " heavier", 11f, NavigatorWidgets.DimTextColour);
			}
			Line(NavigatorCharts.LadderCaption(ladder), 11f, NavigatorWidgets.DimTextColour, wrap: true);
			LadderState = ladder;
			LadderShown = shown;
		}

		// The framework's combustion row (Combustion.Burn, arithmetic only) and the auto-ignition row,
		// shown when either names this element.
		private void CombustionBlock(SimHashes id)
		{
			bool burns = Combustion.TryGet(id, out CombustionFuel fuel);
			bool ignites = Ignition.TryGetAutoIgnition(id, out Ignition.AutoIgnitionRow auto);
			if (!burns && !ignites)
			{
				return;
			}
			Heading("Combustion");
			if (ignites)
			{
				KeyValue("Auto-ignites above", Temp(auto.AutoIgnitionK));
				KeyValue("Least to burn", Num(auto.MinKg) + " kg per cell");
			}
			if (burns)
			{
				var parts = new List<string>();
				if (fuel.Carbon > 0f) parts.Add("C " + Percent(fuel.Carbon));
				if (fuel.Hydrogen > 0f) parts.Add("H " + Percent(fuel.Hydrogen));
				if (fuel.Oxygen > 0f) parts.Add("O " + Percent(fuel.Oxygen));
				if (fuel.Sulfur > 0f) parts.Add("S " + Percent(fuel.Sulfur));
				if (fuel.Ash > 0f) parts.Add("ash " + Percent(fuel.Ash));
				KeyValue("Composition", string.Join(" · ", parts.ToArray()) + " by mass", wrap: true);
				float need = Combustion.OxidiserNeededKg(fuel.Fuel, fuel.Oxidiser, 1f);
				KeyValue("Oxidiser", NameOf(null, fuel.Oxidiser) + ", " + Num(need) + " kg per kg");
				BurnResult burn = Combustion.Burn(fuel, 1f, need);
				KeyValue("Heat released", Num((float)(burn.HeatJ / 1000.0)) + " kJ/kg");
				KeyValue("Heating value", Num(fuel.HeatingValueJPerKg / 1000f) + " kJ/kg before the game's scale", wrap: true);
				if (!burn.Extinguished)
				{
					var products = (burn.Products ?? new CombustionProduct[0]).Where(p => p.Kg >= ShownKg)
						.Select(p => NameOf(null, p.Element) + " " + Num(p.Kg) + " kg").ToList();
					if (burn.SootKg >= ShownKg) products.Add("soot " + Num(burn.SootKg) + " kg");
					if (burn.AshKg >= ShownKg) products.Add("ash " + Num(burn.AshKg) + " kg");
					KeyValue("Products per kg", string.Join(", ", products.ToArray()), wrap: true);
				}
				KeyValue("Flammability limits", "not modelled");
				KeyValue("Row from", fuel.Source ?? "?");
			}
		}

		// The smallest product mass the card lists: below it Num() prints "0 kg" (methane's oxygen and soot traces).
		private const float ShownKg = 0.0005f;

		private void RefreshCharts()
		{
			foreach (System.Action refresh in refreshers)
			{
				refresh();
			}
		}

		// A family's identity: its solid, else its liquid, else its gas, else the element itself.
		private static int FamilyKey(Element e)
		{
			NavigatorCharts.Family f = NavigatorCharts.FamilyOf(e);
			Element first = f.Solid ?? f.Liquid ?? f.Gas ?? e;
			return (int)first.id;
		}

		// Mod 2's registry, shown only when it holds a record for this id (SCHEMA.md material_properties).
		private void MaterialBlock(SimHashes id)
		{
			if (!MaterialPropertyRegistry.IsRegistered(id))
			{
				return;
			}
			Heading("Material properties");
			if (MaterialPropertyRegistry.TryGetMolecularMassGPerMol(id, out float m)) KeyValue("Molecular mass", Num(m) + " g/mol");
			if (MaterialPropertyRegistry.TryGetHeatCapacityRatio(id, out float g)) KeyValue("Heat capacity ratio", Num(g));
			if (MaterialPropertyRegistry.TryGetLiquidDensityKgPerM3(id, out float rho)) KeyValue("Liquid density", Num(rho) + " kg/m³");
			if (MaterialPropertyRegistry.TryGetLatentHeatOfVaporizationJPerKg(id, out float lv)) KeyValue("Latent heat, vaporisation", Num(lv / 1000f) + " kJ/kg");
			if (MaterialPropertyRegistry.TryGetLatentHeatOfFusionJPerKg(id, out float lf)) KeyValue("Latent heat, fusion", Num(lf / 1000f) + " kJ/kg");
			if (MaterialPropertyRegistry.TryGetLatentHeatOfSublimationJPerKg(id, out float ls)) KeyValue("Latent heat, sublimation", Num(ls / 1000f) + " kJ/kg");
			if (MaterialPropertyRegistry.TryGetFreezingTemperatureK(id, out float tf)) KeyValue("Freezes at", Temp(tf));
			if (MaterialPropertyRegistry.TryGetEvaporationTemperatureClampedK(id, 101325f, out float tb)) KeyValue("Boils at 1 atm", Temp(tb));
			if (MaterialPropertyRegistry.TryGetCriticalTemperatureK(id, out float tc)) KeyValue("Critical temperature", Temp(tc));
			if (MaterialPropertyRegistry.TryGetCanCondense(id, out bool cc)) KeyValue("Can condense", cc ? "yes" : "no");
		}

		// The SimDLL's per-element attributes, when the running SimDLL can enumerate them.
		private void SimAttributeBlock(SimHashes id)
		{
			if (!SimExtElementAttributes.CanEnumerate)
			{
				return;
			}
			bool any = false;
			foreach (SimExtElementAttributes.Descriptor d in SimExtElementAttributes.Describe())
			{
				string value = null;
				if (d.Type == ExtScalarType.Float32)
				{
					if (SimExtElementAttributes.TryReadFloat(d.DeclaredIndex, id, out float f)) value = Num(f);
				}
				else if (SimExtElementAttributes.TryReadInt(d.DeclaredIndex, id, out int n))
				{
					value = n.ToString(CultureInfo.InvariantCulture);
				}
				if (value == null)
				{
					continue;
				}
				if (!any)
				{
					Heading("SimDLL attributes");
					any = true;
				}
				KeyValue(d.Name, value);
			}
		}

		private void Planned(CatalogPlanned plan, IList<string> more)
		{
			Heading("Planned");
			if (more != null)
			{
				if (more.Count == 0)
				{
					return;
				}
				KeyValue("More states planned", string.Join(", ", more.ToArray()));
			}
			else
			{
				KeyValue("States", string.Join(", ", plan.StatesPlanned.ToArray()));
			}
			KeyValue("Target", plan.Target ?? "?");
			KeyValue("Group", plan.Group ?? "?");
			if (!string.IsNullOrEmpty(plan.Note))
			{
				Line(plan.Note, 12f, NavigatorWidgets.TextColour, wrap: true);
			}
		}

		// ---- rows ----------------------------------------------------------------------------

		private void HeaderRow(CatalogSubstance sub, string name, string symbol, CatalogStatus status, bool partial)
		{
			var row = Row(34f);
			if (sub != null)
			{
				NavigatorWidgets.Icon(row, sub.Element, 32f);
			}
			var title = NavigatorWidgets.Text(row, "Title", name + (symbol != null ? "  " + symbol : ""), 18f, FontStyles.Bold);
			NavigatorWidgets.Flex(title.gameObject);
			NavigatorWidgets.Chip(row, NavigatorWidgets.StatusLabel(status) + (partial && status == CatalogStatus.Added ? " + PARTIAL" : ""), status);
		}

		private void StatesRow(IList<CatalogSubstance> subs)
		{
			Heading("States");
			foreach (string state in new[] { "Solid", "Liquid", "Gas" })
			{
				var row = Row(22f);
				var key = NavigatorWidgets.Text(row, "State", state, 12f);
				key.color = NavigatorWidgets.DimTextColour;
				NavigatorWidgets.Fixed(key.gameObject, 60f);
				var have = subs.Where(s => s.StateName == state).ToList();
				if (have.Count == 0)
				{
					var none = NavigatorWidgets.Text(row, "None", "—", 12f);
					none.color = NavigatorWidgets.DimTextColour;
					NavigatorWidgets.Flex(none.gameObject);
				}
				foreach (CatalogSubstance s in have)
				{
					CatalogSubstance target = s;
					var button = NavigatorWidgets.Button(row, "Open_" + s.IdName, NavigatorWidgets.StatusBackground(s.Status), () => openSubstance(target));
					var label = NavigatorWidgets.Text(button.transform, "Label", Plain(s.Element.name), 12f, FontStyles.Normal, TextAlignmentOptions.Center);
					NavigatorScreen.Stretch(label.rectTransform);
					NavigatorWidgets.Fixed(button.gameObject, Mathf.Min(150f, 18f + 7f * Plain(s.Element.name).Length));
				}
			}
		}

		// "Open in codex" (card to codex): closes the window and the pause
		// menu and opens the substance's codex page. Greyed out when the codex has no page for it.
		private static void CodexButton(Transform row, CatalogSubstance sub, string text, float width)
		{
			string entry = Navigator.CodexEntryOf(sub);
			var button = NavigatorWidgets.Button(row, "OpenCodex", NavigatorWidgets.Hex("#2b2f36"), () => Navigator.OpenCodex(entry));
			var label = NavigatorWidgets.Text(button.transform, "Label", text, 12f, FontStyles.Normal, TextAlignmentOptions.Center);
			NavigatorScreen.Stretch(label.rectTransform);
			NavigatorWidgets.Fixed(button.gameObject, width);
			button.isInteractable = entry != null;
			NavigatorWidgets.Tooltip(button.gameObject, entry != null
				? "Closes the Navigator and the pause menu and opens this substance's codex page"
				: "The codex has no page for this substance in this game");
		}

		private void RouteButton(string route)
		{
			var row = Row(26f);
			var button = NavigatorWidgets.Button(row, "CopyRoute", NavigatorWidgets.Hex("#2b2f36"), () =>
			{
				GUIUtility.systemCopyBuffer = route;
			});
			var label = NavigatorWidgets.Text(button.transform, "Label", "Copy route  " + route, 12f, FontStyles.Normal, TextAlignmentOptions.Center);
			NavigatorScreen.Stretch(label.rectTransform);
			NavigatorWidgets.Fixed(button.gameObject, 200f);
			NavigatorWidgets.Tooltip(button.gameObject, "Copies the web Navigator's route, e.g. for a doc or a bug report");
		}



		private static KButton SmallButton(Transform row, string name, float width, out LocText label, System.Action onClick)
		{
			var button = NavigatorWidgets.Button(row, name, NavigatorWidgets.Hex("#2b2f36"), onClick);
			label = NavigatorWidgets.Text(button.transform, "Label", "", 12f, FontStyles.Normal, TextAlignmentOptions.Center);
			NavigatorScreen.Stretch(label.rectTransform);
			NavigatorWidgets.Fixed(button.gameObject, width);
			return button;
		}

		private void Heading(string text)
		{
			headings.Add(text);
			var label = Line(text.ToUpperInvariant(), 11f, NavigatorWidgets.Hex("#9aa4b2"), FontStyles.Bold);
			label.margin = new Vector4(0f, 6f, 0f, 0f);
		}

		private void KeyValue(string key, string value, bool wrap = false)
		{
			if (!values.ContainsKey(key))
			{
				values[key] = value;
			}
			var row = Row(18f, wrap);
			var k = NavigatorWidgets.Text(row, "Key", key, 12f);
			k.color = NavigatorWidgets.DimTextColour;
			NavigatorWidgets.Fixed(k.gameObject, 130f);
			var v = NavigatorWidgets.Text(row, "Value", value, 12f);
			if (wrap)
			{
				v.textWrappingMode = TextWrappingModes.Normal;
				v.overflowMode = TextOverflowModes.Overflow;
			}
			NavigatorWidgets.Flex(v.gameObject);
		}

		private LocText Line(string text, float size, Color colour, FontStyles style = FontStyles.Normal, bool wrap = false)
		{
			var label = NavigatorWidgets.Text(content, "Line", text, size, style);
			label.color = colour;
			if (wrap)
			{
				label.textWrappingMode = TextWrappingModes.Normal;
				label.overflowMode = TextOverflowModes.Overflow;
			}
			return label;
		}

		private void Divider()
		{
			var line = NavigatorWidgets.Rect(content, "Divider", NavigatorWidgets.Hex("#30343b"));
			line.gameObject.AddComponent<LayoutElement>().preferredHeight = 1f;
		}

		// A horizontal row: children laid out left to right, NavigatorWidgets.Fixed() or NavigatorWidgets.Flex() each.
		private Transform Row(float height, bool flexibleHeight = false)
		{
			var go = new GameObject("Row", typeof(RectTransform));
			go.transform.SetParent(content, false);
			var h = go.AddComponent<HorizontalLayoutGroup>();
			h.childControlWidth = true;
			h.childControlHeight = true;
			h.childForceExpandWidth = false;
			h.childForceExpandHeight = !flexibleHeight;
			h.spacing = 6f;
			h.childAlignment = TextAnchor.MiddleLeft;
			var le = go.AddComponent<LayoutElement>();
			le.minHeight = height;
			if (!flexibleHeight)
			{
				le.preferredHeight = height;
			}
			return go.transform;
		}



		private void Clear()
		{
			headings.Clear();
			values.Clear();
			refreshers.Clear();
			charted.Clear();
			PhaseChart = null;
			PhaseState = null;
			LogButton = UnitsButton = CompareButton = null;
			PhaseCaption = null;
			HeatingChart = null;
			HeatingState = null;
			DayChart = null;
			DayState = null;
			DayCaption = null;
			LadderState = null;
			LadderShown = null;
			LadderTop = null;
			for (int i = content.childCount - 1; i >= 0; i--)
			{
				var child = content.GetChild(i).gameObject;
				child.SetActive(false);
				UnityEngine.Object.Destroy(child);
			}
		}

		private void ScrollTop()
		{
			scroll.verticalNormalizedPosition = 1f;
		}

		/// <summary>Scrolls so <paramref name="target"/>'s top sits at the top of the view, as far as the list allows (the rig's shots).</summary>
		internal void ScrollTo(RectTransform target)
		{
			Canvas.ForceUpdateCanvases();
			float view = ((RectTransform)content.parent).rect.height;
			float slack = content.rect.height - view;
			if (slack <= 0f)
			{
				return;
			}
			// The content's pivot is its top edge, so a child's top is at a negative local y.
			Vector3 local = content.InverseTransformPoint(target.TransformPoint(new Vector3(0f, target.rect.yMax, 0f)));
			// Room above for the section's heading and button row.
			scroll.verticalNormalizedPosition = Mathf.Clamp01(1f - (-local.y - 60f) / slack);
		}

		// ---- formatting -----------------------------------------------------------------------

		private static bool Has(SimHashes target, SimHashes self) => target != 0 && target != self && target != SimHashes.Vacuum;

		private static string NameOf(Element known, SimHashes id)
		{
			Element e = known ?? ElementLoader.FindElementByHash(id);
			return e != null ? Plain(e.name) : id.ToString();
		}

		private static string Temp(float kelvin) => GameUtil.GetFormattedTemperature(kelvin);

		internal static string Num(float v) => v.ToString(Mathf.Abs(v) >= 100f ? "0.#" : "0.###", CultureInfo.InvariantCulture);

		private static string Percent(float fraction) => (fraction * 100f).ToString("0.#", CultureInfo.InvariantCulture) + "%";

		internal static string Plain(string s) => string.IsNullOrEmpty(s) ? s : global::STRINGS.UI.StripLinkFormatting(s);

		private static string ChainLine(CatalogChain chain)
		{
			var parts = new List<string>();
			for (int i = 0; i < chain.Nodes.Count; i++)
			{
				var sub = Catalog.Get(chain.Nodes[i]);
				parts.Add(sub != null ? Plain(sub.Element.name) : chain.Nodes[i] + " (not in game)");
				if (i < chain.Links.Count)
				{
					string link = chain.Links[i];
					parts.Add(link == "closed" ? "⇄" : link == "up" ? "→" : link == "down" ? "←" : "·");
				}
			}
			return string.Join(" ", parts.ToArray());
		}
	}
}
