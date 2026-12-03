using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;

namespace OniFramework
{
	/// <summary>
	/// The NAVIGATOR rig (C27 §4.4, <c>--fw-navigator</c>): drives the Navigator window the way a
	/// player does, through the pause menu's real button and Klei's real key path, and checks
	/// what it shows against the live element table. Opt-in: does nothing without its flag.
	///
	/// A canvas with the game UI kept (<see cref="ShowsGameUi"/>): the window lives on the pause
	/// menu's canvas, so the run needs the game's own screens; a populated colony would add
	/// nothing the window reads. Its verdict survives a stopped clock because the subject is the
	/// pause menu, which stops the clock, and every check is static structure or UI state.
	///
	/// Lines: <c>NAVIGATOR: button=1 opened=1 build_ms=&lt;n&gt;</c>, <c>tiles=118 rows=&lt;n&gt;</c>,
	/// the vanilla and registered cards, <c>escape_closed=1 pause_active=1</c>, then the filter,
	/// grouping and "Open in codex" checks the later steps added, then the harness verdict. v2 adds
	/// the charts (<c>phase water</c>, <c>heating water</c>, <c>combustion methane</c>, <c>live cell</c>,
	/// <c>live pipe</c>) and a phase and a heating shot per UI scale; batch 2 the planet day
	/// (<c>day</c>) and the stacking ladder (<c>ladder</c>), with a day and a ladder shot per UI scale.
	/// </summary>
	internal sealed class NavigatorRig : RigHarness
	{
		internal const string Flag = "--fw-navigator";
		private const string Blueprint = "rigs/navigator.yaml";

		protected override string ModTag => "OniFramework";
		protected override string RigTag => "NAVIGATOR";
		protected override string BlueprintFile => Blueprint;
		protected override bool ShowsGameUi => true;
		protected override bool VerdictSurvivesAStoppedClock => true;

		/// <summary>Arms the rig and its canvas when <see cref="Flag"/> is on the command line.</summary>
		internal static void Arm(Harmony harmony)
		{
			if (!RigRegistry.AnyFlag(Flag))
			{
				return;
			}
			BlueprintRig.Install(harmony, "OniFramework", "NAVIGATOR", Flag, Blueprint, typeof(NavigatorRig));
			RigRegistry.Register<NavigatorRig>("OniFrameworkNavigatorRig", Flag);
		}

		protected override IEnumerator Run()
		{
			// 1. The pause menu through Klei's own toggle (what Escape on the map calls), then the
			//    Navigator entry pressed through its own KButton.
			//    RootMenu is ACTIVE on a kept-HUD canvas (HUD census, G5 IC10 runs); PauseScreen is a
			//    scene object no C# instantiates, so its presence is checked, not assumed.
			if (!Require(RootMenu.Instance != null, "RootMenu exists")) yield break;
			if (!Require(PauseScreen.Instance != null, "PauseScreen exists on this canvas")) yield break;
			RootMenu.Instance.TogglePauseScreen();
			yield return Checkpoint(1f);
			if (!Require(PauseScreen.Instance != null && PauseScreen.Instance.isActiveAndEnabled, "the pause menu is open")) yield break;
			var buttons = Traverse.Create(PauseScreen.Instance).Field("buttons").GetValue<IList<KButtonMenu.ButtonInfo>>();
			KButtonMenu.ButtonInfo entry = buttons?.FirstOrDefault(b => b.text == (string)NavigatorStrings.NAVIGATOR.PAUSE_BUTTON);
			bool hasButton = entry != null && entry.uibutton != null;
			Check(hasButton, "the pause menu lists a Navigator button with a live KButton");
			if (!hasButton) yield break;
			var watch = Stopwatch.StartNew();
			entry.uibutton.SignalClick(KKeyCode.Mouse0);
			watch.Stop();
			yield return Checkpoint(0.5f);
			NavigatorScreen screen = Navigator.Screen;
			bool opened = Navigator.IsOpen && screen != null;
			Log("NAVIGATOR: button=1 opened=" + (opened ? 1 : 0) + " build_ms=" + watch.ElapsedMilliseconds);
			if (!Require(opened, "pressing the button opened the window")) yield break;

			// 2. Every periodic tile and one row per ElementLoader element.
			int elements = ElementLoader.elements.Count;
			int planned = Catalog.PeriodicTable.Count(t => t.Status == CatalogStatus.Planned);
			int added = Catalog.PeriodicTable.Count(t => t.Status == CatalogStatus.Added);
			Log("NAVIGATOR: tiles=" + screen.Periodic.Tiles.Count + " rows=" + screen.Substances.SubstanceRowCount
				+ " elements=" + elements + " planned=" + planned + " added=" + added + " tally=\"" + NavigatorPeriodicView.Tally() + "\"");
			Check(screen.Periodic.Tiles.Count == 118, "118 periodic tiles");
			Check(screen.Substances.SubstanceRowCount == elements, "one substance row per ElementLoader element (" + elements + ")");

			// 3. A vanilla card through the route API.
			Check(Navigator.Open("element/Cu"), "Navigator.Open(\"element/Cu\") is a known route");
			yield return null;
			var copperIds = Catalog.BySymbol("Cu").Select(s => s.IdName).ToList();
			Element copper = ElementLoader.FindElementByHash(SimHashes.Copper);
			bool vanillaOk = screen.CardView.Header == "Copper"
				&& copperIds.Contains("Copper") && copperIds.Contains("MoltenCopper") && copperIds.Contains("CopperGas")
				&& screen.CardView.Shown != null && screen.CardView.Shown.Element.highTemp == copper.highTemp;
			Log("NAVIGATOR: card vanilla=" + screen.CardView.Header + " states=" + string.Join(",", copperIds.ToArray())
				+ " codex=" + (Navigator.CodexEntryOf(Catalog.Get(SimHashes.Copper)) ?? "none") + " ok=" + (vanillaOk ? 1 : 0));
			Check(vanillaOk, "the Copper card names Copper, its three states, and Copper's live highTemp");

			// 4. A registered card: Mod 2's Nitrogen.
			bool known = Navigator.Open("substance/Nitrogen");
			yield return null;
			CatalogSubstance nitrogen = Catalog.Get("Nitrogen");
			bool registeredOk = known && nitrogen != null && screen.CardView.Shown == nitrogen
				&& nitrogen.Status == CatalogStatus.Added && nitrogen.Source != Catalog.SourceVanilla
				&& screen.CardView.Headings.Contains("Material properties");
			Log("NAVIGATOR: card registered=" + (nitrogen != null ? NavigatorCard.Plain(nitrogen.Element.name) : "missing")
				+ " source=" + (nitrogen?.Source ?? "-") + " status=" + (nitrogen?.Status.ToString() ?? "-")
				+ " codex=" + (Navigator.CodexEntryOf(nitrogen) ?? "none")
				+ " sections=" + string.Join("|", screen.CardView.Headings.ToArray()) + " ok=" + (registeredOk ? 1 : 0));
			Check(registeredOk, "the Nitrogen card is ADDED, sourced to its mod, with the material properties block");

			// 4b. The ledger section: Oxygen's card lists the rows whose `elements` names it
			//     (9 in the data shipped with this build).
			Navigator.Open("substance/Oxygen");
			yield return null;
			int links = Catalog.Touching("Oxygen").Count;
			bool linksShown = screen.CardView.Headings.Contains("Systems and conversions");
			Log("NAVIGATOR: links oxygen=" + links + " section=" + (linksShown ? 1 : 0));
			Check(links == 9 && linksShown, "the Oxygen card lists the 9 ledger rows that name it");

			// 4c. The phase diagram (v2 batch 1, nav/V2-CHARTS-SCOPE.md) on Water's card: a pointer
			//     move sent as the event system sends one rides the curve, 373.15 K reads one
			//     atmosphere; the scale, unit and compare buttons pressed through their KButtons; the
			//     critical point dot (D8).
			Navigator.Open("substance/Water");
			yield return null;
			NavigatorCard card = screen.CardView;
			NavigatorChart phase = card.PhaseChart;
			NavigatorCharts.Curve curve = card.PhaseState?.Curve;
			if (!Require(phase != null && curve != null && card.LogButton != null && card.UnitsButton != null && card.CompareButton != null,
				"the Water card has a phase diagram with the registry's curve and its three buttons")) yield break;
			yield return null;
			UnityEngine.Vector2? atBoil = PointerMove(phase, 373.15f);
			string readout = phase.ReadoutText;
			bool cursorOk = atBoil is UnityEngine.Vector2 boil && UnityEngine.Mathf.Abs(boil.x - 373.15f) < 0.5f
				&& UnityEngine.Mathf.Abs(boil.y - 101.325f) < 3f && readout.Contains("kPa");
			bool criticalDot = phase.Dots.Any(d => d.Colour == NavigatorCharts.CriticalColour
				&& UnityEngine.Mathf.Abs(d.At.x - curve.CriticalK) < 0.01f && UnityEngine.Mathf.Abs(d.At.y - curve.CriticalKPa) < 0.01f);
			bool logBefore = phase.LogY;
			float topBefore = phase.YMax;
			card.LogButton.SignalClick(KKeyCode.Mouse0);
			yield return null;
			bool logAfter = phase.LogY;
			float topAfter = phase.YMax;
			card.LogButton.SignalClick(KKeyCode.Mouse0);
			yield return null;
			float logTop = logBefore ? topBefore : topAfter;
			float linearTop = logBefore ? topAfter : topBefore;
			bool scaleOk = logBefore != logAfter && phase.LogY == logBefore
				&& logTop == NavigatorCharts.LogTopKPa && UnityEngine.Mathf.Abs(linearTop - (curve.CriticalKPa + 1000f)) < 0.5f;
			card.UnitsButton.SignalClick(KKeyCode.Mouse0);
			yield return null;
			PointerMove(phase, 373.15f);
			string otherUnits = phase.ReadoutText;
			card.UnitsButton.SignalClick(KKeyCode.Mouse0);
			yield return null;
			PointerMove(phase, 373.15f);
			bool unitsOk = otherUnits.Contains("°C") != phase.ReadoutText.Contains("°C") && otherUnits.Contains("kPa");
			card.CompareButton.SignalClick(KKeyCode.Mouse0);
			yield return null;
			string compared = card.PhaseState.Compare?.Name;
			bool compareOk = compared != null && phase.Lines.Any(l => l.Colour == NavigatorCharts.CompareColour)
				&& phase.Lines.Any(l => l.Colour == NavigatorCharts.CurveColour);
			Log("NAVIGATOR: phase water cursor=" + (atBoil is UnityEngine.Vector2 at ? at.x.ToString("F2") + "," + at.y.ToString("F2") : "none")
				+ " readout=\"" + readout + "\" log_top=" + logTop.ToString("F0") + " linear_top=" + linearTop.ToString("F0")
				+ " other_units=\"" + otherUnits + "\" compare=" + (compared ?? "none")
				+ " critical=" + curve.CriticalK.ToString("F1") + "/" + curve.CriticalKPa.ToString("F0") + " dot=" + (criticalDot ? 1 : 0));
			Check(cursorOk, "the cursor at 373.15 K rides Water's curve at about 101.3 kPa");
			Check(criticalDot, "the critical point dot sits at the registry's critical point");
			Check(scaleOk, "the scale button flips log (top 60000 kPa) and linear (top critical + 1000 kPa)");
			Check(unitsOk, "the units button switches the readout between K and °C");
			Check(compareOk, "the compare button overlays a second registered curve");

			// 4d. Water's heating curve: each plateau is the registry's latent heat, as a flat step.
			NavigatorCharts.Heating heating = card.HeatingState;
			bool plateausOk = card.HeatingChart != null && heating != null && heating.Plateaus.Count == 2;
			var plateauText = new List<string>();
			foreach (NavigatorCharts.Plateau p in heating?.Plateaus ?? new List<NavigatorCharts.Plateau>())
			{
				float j = 0f;
				bool registered = p.Name == "melt" ? MaterialPropertyRegistry.TryGetLatentHeatOfFusionJPerKg(SimHashes.Water, out j)
					: p.Name == "boil" ? MaterialPropertyRegistry.TryGetLatentHeatOfVaporizationJPerKg(SimHashes.Water, out j)
					: MaterialPropertyRegistry.TryGetLatentHeatOfSublimationJPerKg(SimHashes.Water, out j);
				bool step = HasStep(heating, p.K, p.KJPerKg);
				plateausOk &= registered && j > 0f && UnityEngine.Mathf.Abs(p.KJPerKg - j / 1000f) < 0.01f && step;
				plateauText.Add(p.Name + "@" + p.K.ToString("F2") + "=" + p.KJPerKg.ToString("F1") + "/" + (j / 1000f).ToString("F1") + (step ? "" : "(no step)"));
			}
			Log("NAVIGATOR: heating water plateaus=" + string.Join(",", plateauText.ToArray()));
			Check(plateausOk, "Water's heating curve has two flat steps, each the registry's latent heat");

			// 4e. A fuel's combustion block: the heat shown is Combustion.Burn's for 1 kg.
			Navigator.Open("substance/Methane");
			yield return null;
			string heatShown = screen.CardView.ValueOf("Heat released");
			string heatExpected = null;
			if (Combustion.TryGet(SimHashes.Methane, out CombustionFuel fuel))
			{
				float need = Combustion.OxidiserNeededKg(fuel.Fuel, fuel.Oxidiser, 1f);
				heatExpected = NavigatorCard.Num((float)(Combustion.Burn(fuel, 1f, need).HeatJ / 1000.0)) + " kJ/kg";
			}
			bool combustionShown = screen.CardView.Headings.Contains("Combustion");
			Log("NAVIGATOR: combustion methane section=" + (combustionShown ? 1 : 0) + " heat=\"" + heatShown + "\" expected=\"" + heatExpected
				+ "\" ignites=\"" + screen.CardView.ValueOf("Auto-ignites above") + "\" products=\"" + screen.CardView.ValueOf("Products per kg") + "\"");
			Check(combustionShown && heatExpected != null && heatShown == heatExpected, "the Methane card's combustion heat is Combustion.Burn's");

			// 4f. The live reading (D12) and the pipe rating (D13 b), each selected through SelectTool
			//     before the card is drawn: a cell of the sealed O2 + CO2 room, then the oxygen pipe.
			int roomCell = Grid.XYToCell(6, 5);
			CellSelectionObject cellObject = UnityEngine.Object.FindObjectsByType<CellSelectionObject>(UnityEngine.FindObjectsSortMode.None).FirstOrDefault();
			bool cellSelected = false;
			if (cellObject != null)
			{
				// In the same frame as the select: the object's own Update follows the mouse until selected.
				UnityEngine.Vector3 pos = Grid.CellToPos(roomCell, 0f, 0f, 0f);
				pos.z = cellObject.transform.position.z;
				cellObject.transform.SetPosition(pos);
				SelectTool.Instance.Select(cellObject.GetComponent<KSelectable>());
				cellSelected = cellObject.SelectedCell == roomCell;
			}
			Navigator.Open("substance/Oxygen");
			yield return null;
			NavigatorCharts.Live cellLive = screen.CardView.PhaseState?.Live;
			bool cellDot = screen.CardView.PhaseChart != null && screen.CardView.PhaseChart.Dots.Any(d => d.Colour == NavigatorCharts.LiveColour);
			bool cellOk = cellSelected && cellLive != null && cellLive.Holds && cellLive.KPa is float roomKPa
				&& roomKPa > 60f && roomKPa < 120f && cellDot;
			Log("NAVIGATOR: live cell=" + roomCell + " selected=" + (cellSelected ? 1 : 0) + " holds=" + (cellLive?.Holds == true ? 1 : 0)
				+ " k=" + (cellLive?.K.ToString("F1") ?? "-") + " kpa=" + (cellLive?.KPa?.ToString("F1") ?? "-") + " dot=" + (cellDot ? 1 : 0)
				+ " caption=\"" + screen.CardView.PhaseCaption?.text + "\"");
			Check(cellOk, "a selected room cell marks oxygen's partial pressure (about 91 kPa) as the green dot");

			int pipeCell = Grid.XYToCell(22, 14);
			UnityEngine.GameObject pipe = Grid.Objects[pipeCell, (int)ObjectLayer.GasConduit];
			KSelectable pipeSelectable = pipe != null ? pipe.GetComponent<KSelectable>() : null;
			if (pipeSelectable != null)
			{
				SelectTool.Instance.Select(pipeSelectable);
			}
			Navigator.Open("substance/Oxygen");
			yield return null;
			NavigatorCharts.Live pipeLive = screen.CardView.PhaseState?.Live;
			float pipeMax = PipeNetworkFacade.MaxGasPipePressurePa / 1000f;
			bool pipeLine = screen.CardView.PhaseChart != null && screen.CardView.PhaseChart.Lines.Any(l => l.Colour == NavigatorCharts.PipeColour);
			bool pipeOk = pipeSelectable != null && pipeLive != null && pipeLive.PipeMaxKPa is float max && UnityEngine.Mathf.Abs(max - pipeMax) < 0.5f
				&& pipeLine && pipeLive.Holds && pipeLive.KPa is float pipeKPa && pipeKPa > 500f && pipeKPa < 1000f;
			Log("NAVIGATOR: live pipe=" + pipeCell + " found=" + (pipeSelectable != null ? 1 : 0) + " max_kpa=" + (pipeLive?.PipeMaxKPa?.ToString("F0") ?? "-")
				+ " holds=" + (pipeLive?.Holds == true ? 1 : 0) + " kpa=" + (pipeLive?.KPa?.ToString("F1") ?? "-") + " line=" + (pipeLine ? 1 : 0)
				+ " caption=\"" + screen.CardView.PhaseCaption?.text + "\"");
			Check(pipeOk, "a selected gas pipe draws its rated maximum and marks its oxygen at about 760 kPa");
			SelectTool.Instance.Select(null);

			// 4g. A planet's day (chart 8, batch 2) on the surface gas's card. The canvas becomes a
			//     planet through Register on its own world (the fallback record is evaluated with no world,
			//     so it has no sun and holds its night sink all cycle): Mod 3's Mars numbers, with BoundaryRate 0
			//     so the record it pushes moves no gas into the canvas. Day 293.15 K, night 220.15 K,
			//     2.47 kPa of CO2: under CO2's 517 kPa floor, so no condensation line is drawn.
			PlanetProfile mars = new PlanetProfile
			{
				NoonKelvin = 277.15f, MidnightKelvin = 246.15f, DayOffsetKelvin = 16f, NightOffsetKelvin = -26f,
				SolarAbsorptivity = 0.75f, SurfacePressureKPa = 2.47f, SurfaceElement = SimHashes.CarbonDioxide, BoundaryRate = 0f,
			};
			PlanetaryEnvironment.Register(ClusterManager.Instance.activeWorld, mars);
			Navigator.Open("substance/CarbonDioxide");
			yield return null;
			NavigatorCharts.Day day = screen.CardView.DayState;
			NavigatorChart dayChart = screen.CardView.DayChart;
			if (!Require(day != null && dayChart != null, "the Carbon Dioxide card has a day chart for the canvas planet")) yield break;
			float rise = (float)PlanetaryEnvironment.ReservoirRiseKelvin
				+ (float)PlanetaryEnvironment.LatentRiseKelvin(PlanetaryEnvironment.SimWorldIndex(ClusterManager.Instance.activeWorld));
			float dayMin = day.Points.Min(q => q.y), dayMax = day.Points.Max(q => q.y);
			bool rangeOk = UnityEngine.Mathf.Abs(dayMin - (220.15f + rise)) < 0.2f && UnityEngine.Mathf.Abs(dayMax - (293.15f + rise)) < 0.2f;
			bool linesOk = UnityEngine.Mathf.Abs(day.Gas.CriticalK - 266.31f) < 0.05f && UnityEngine.Mathf.Abs(day.FloorK - 217.82f) < 0.05f
				&& dayChart.Lines.Any(l => l.Colour == NavigatorCharts.CriticalColour) && dayChart.Lines.Any(l => l.Colour == NavigatorCharts.FreezeColour)
				&& !dayChart.Lines.Any(l => l.Colour == NavigatorCharts.CurveColour) && day.CondensesBelowK == null;
			float nowAt = UnityEngine.Mathf.Clamp(day.NowFraction, 0f, 1f) * 100f;
			int below = UnityEngine.Mathf.Min(UnityEngine.Mathf.FloorToInt(nowAt), 99);
			float onCurve = UnityEngine.Mathf.Lerp(day.Points[below].y, day.Points[below + 1].y, nowAt - below);
			bool dotOk = day.NowPushed && dayChart.Dots.Any(d => d.Colour == NavigatorCharts.LiveColour)
				&& UnityEngine.Mathf.Abs(day.NowK - onCurve) < 1f;
			// Late night is 220.15 K, where the registry curve needs about 589 kPa (Mars.cs's own figure).
			yield return null;
			PointerMove(dayChart, 0.95f);
			string dayReadout = dayChart.ReadoutText;
			bool readoutOk = dayReadout.Contains("liquefies at 58");
			string dayCaption = screen.CardView.DayCaption?.text ?? "";
			bool captionOk = dayCaption.Contains("2.47 kPa") && dayCaption.Contains("never condenses");
			Log("NAVIGATOR: day min=" + dayMin.ToString("F2") + " max=" + dayMax.ToString("F2") + " rise=" + rise.ToString("F2")
				+ " critical=" + day.Gas.CriticalK.ToString("F2") + " floor=" + day.FloorK.ToString("F2") + "@" + day.FloorKPa.ToString("F0")
				+ " now=" + day.NowFraction.ToString("F3") + "," + day.NowK.ToString("F2") + " curve=" + onCurve.ToString("F2") + " pushed=" + (day.NowPushed ? 1 : 0)
				+ " sunpath=" + (day.SunPath ? 1 : 0) + " readout=\"" + dayReadout + "\" caption=\"" + dayCaption + "\"");
			Check(rangeOk, "the day curve runs from the profile's 220.15 K night to its 293.15 K noon");
			Check(linesOk, "the day chart draws CO2's critical 266.31 K and its 517 kPa point at 217.82 K, and no condensation line");
			Check(dotOk, "the day chart's dot is the record the sim holds now, on the curve");
			Check(readoutOk && captionOk, "the day readout gives the pressure to liquefy at 220 K and the caption says the air never condenses");

			// 4h. The stacking ladder (chart 6, batch 2) on Oxygen's card: the sim's order is Klei's
			//     molarMass, so oxygen (15.9994, atomic) sits LIGHTER than steam (18.015), the reverse
			//     of real O2 at 32.00, and its rung says so.
			Navigator.Open("substance/Oxygen");
			yield return null;
			NavigatorCharts.Ladder ladder = screen.CardView.LadderState;
			if (!Require(ladder != null && screen.CardView.LadderShown != null, "the Oxygen card has a stacking ladder")) yield break;
			bool sorted = true;
			for (int i = 1; i < ladder.Rungs.Count; i++)
			{
				sorted &= ladder.Rungs[i - 1].KleiMolarMass <= ladder.Rungs[i].KleiMolarMass;
			}
			int oxygenAt = ladder.Rungs.FindIndex(r => r.Element.id == SimHashes.Oxygen);
			int steamAt = ladder.Rungs.FindIndex(r => r.Element.id == SimHashes.Steam);
			NavigatorCharts.Rung oxygenRung = oxygenAt >= 0 ? ladder.Rungs[oxygenAt] : default(NavigatorCharts.Rung);
			bool orderOk = sorted && oxygenAt == ladder.Subject && steamAt > oxygenAt
				&& ladder.Rungs.All(r => r.Element.IsGas) && ladder.Rungs.Count == ElementLoader.elements.Count(x => x.IsGas && !x.disabled);
			bool noteOk = oxygenRung.MolecularMass is float realO2 && UnityEngine.Mathf.Abs(realO2 - 31.9988f) < 0.01f
				&& screen.CardView.LadderShown.Any(r => r.Element.id == SimHashes.Oxygen) && screen.CardView.LadderShown.Count <= 9;
			Log("NAVIGATOR: ladder gases=" + ladder.Rungs.Count + " sorted=" + (sorted ? 1 : 0) + " oxygen=" + oxygenAt + " steam=" + steamAt
				+ " shown=" + string.Join(",", screen.CardView.LadderShown.Select(r => r.Element.id + ":" + r.KleiMolarMass.ToString("F3")).ToArray())
				+ " o2_real=" + (oxygenRung.MolecularMass?.ToString("F4") ?? "-"));
			Check(orderOk, "the ladder lists every gas by Klei molar mass, with oxygen under steam's 18.015");
			Check(noteOk, "oxygen's rung shows its real 31.9988 g/mol beside the 15.9994 the game sorts by");

			// 5. The filter and the grouping, on the Substances view the route left showing.
			screen.ApplyFilter("copper");
			int hits = screen.Substances.ApplyFilter("copper");
			screen.ApplyFilter("");
			screen.SetGrouping(NavigatorSubstancesView.Grouping.Category, true);
			var groups = screen.Substances.GroupTitles.ToList();
			Log("NAVIGATOR: filter copper=" + hits + " groups_by_category_hide_pure=" + groups.Count + " first=\"" + groups.FirstOrDefault() + "\"");
			Check(hits >= 3, "the filter matches Copper's substances");
			Check(groups.Count > 0, "grouping by category with pure elements hidden leaves groups");
			screen.SetGrouping(NavigatorSubstancesView.Grouping.State, false);

			// 6. Escape through KScreenManager, Klei's real key path: the window closes, the pause
			//    menu stays.
			var escape = new KButtonEvent(Global.GetInputManager().GetDefaultController(), InputEventType.KeyDown, Action.Escape);
			KScreenManager.Instance.OnKeyDown(escape);
			yield return Checkpoint(0.5f);
			bool closed = !Navigator.IsOpen;
			bool pauseActive = PauseScreen.Instance != null && PauseScreen.Instance.isActiveAndEnabled;
			Log("NAVIGATOR: escape_closed=" + (closed ? 1 : 0) + " pause_active=" + (pauseActive ? 1 : 0));
			Check(closed, "Escape closed the window");
			Check(pauseActive, "the pause menu is still open after Escape");

			// 6b. The layout at four UI scales, each a fresh build from the pause menu, held for the
			//     run script's capture (it shoots on each "NAVIGATOR: shot" line). The canvas's own
			//     unit size is what the layout sees, so on a 1080p window the UI scales 1 and 2
			//     give 1080p at the 100% and 200% options, and 0.665 and 1.33 give 4K's canvas
			//     (KCanvasScaler's 1.33 step x 1080/2160) at the same two; the 4K shots are that
			//     layout at 1080p pixel density.
			var scalers = UnityEngine.Object.FindObjectsByType<KCanvasScaler>(UnityEngine.FindObjectsSortMode.None);
			var userScales = scalers.Select(s => s.GetUserScale()).ToArray();
			//     The window fitting its canvas is not enough (run 20261010-193218: fits=1 at 1080p-200
			//     with the table's right half clipped and the tally under the grouping buttons), so the
			//     table is checked against its own pane and the header for clashes on both views.
			var configs = new[] { ("1080p-100", 1f), ("1080p-200", 2f), ("4k-100", 0.665f), ("4k-200", 1.33f) };
			int fitted = 0, tableFitted = 0, headersClear = 0, chartsClear = 0;
			foreach (var (label, scale) in configs)
			{
				foreach (KCanvasScaler scaler in scalers)
				{
					scaler.SetUserScale(scale);
				}
				Navigator.Discard();
				yield return null;
				Navigator.Open("elements");
				yield return null;
				screen = Navigator.Screen;
				var canvas = ((UnityEngine.RectTransform)screen.transform).rect;
				var body = screen.Body.rect;
				float tile = ((UnityEngine.RectTransform)screen.Periodic.Tiles[0].transform).rect.width;
				bool fits = body.width <= canvas.width && body.height <= canvas.height;
				fitted += fits ? 1 : 0;
				var table = screen.Periodic.TableSize;
				var pane = screen.Periodic.PaneSize;
				bool tableFits = table.x <= pane.x + 0.5f && table.y <= pane.y + 0.5f;
				tableFitted += tableFits ? 1 : 0;
				string periodicClash = screen.HeaderClash();
				Log("NAVIGATOR: shot " + label + "-periodic scale=" + scale.ToString("F3") + " canvas=" + canvas.width.ToString("F0") + "x" + canvas.height.ToString("F0")
					+ " body=" + body.width.ToString("F0") + "x" + body.height.ToString("F0") + " tile=" + tile.ToString("F0") + " fits=" + (fits ? 1 : 0)
					+ " table=" + table.x.ToString("F0") + "x" + table.y.ToString("F0") + " pane=" + pane.x.ToString("F0") + "x" + pane.y.ToString("F0")
					+ " table_fits=" + (tableFits ? 1 : 0) + " header=" + (periodicClash ?? "clear"));
				yield return Checkpoint(3f);
				Navigator.Open("substance/Oxygen");
				yield return null;
				string substancesClash = screen.HeaderClash();
				headersClear += periodicClash == null && substancesClash == null ? 1 : 0;
				Log("NAVIGATOR: shot " + label + "-card header=" + (substancesClash ?? "clear"));
				yield return Checkpoint(3f);
				// The charts on Water's card, each scrolled into view; labels settle two frames on.
				Navigator.Open("substance/Water");
				yield return null;
				screen.CardView.ScrollTo(screen.CardView.PhaseChart.rectTransform);
				yield return null;
				yield return null;
				string phaseClash = screen.CardView.PhaseChart.LabelClash();
				Log("NAVIGATOR: shot " + label + "-phase labels=" + (phaseClash ?? "clear"));
				yield return Checkpoint(3f);
				screen.CardView.ScrollTo(screen.CardView.HeatingChart.rectTransform);
				yield return null;
				yield return null;
				string heatingClash = screen.CardView.HeatingChart.LabelClash();
				Log("NAVIGATOR: shot " + label + "-heating labels=" + (heatingClash ?? "clear"));
				yield return Checkpoint(3f);
				Navigator.Open("substance/CarbonDioxide");
				yield return null;
				screen.CardView.ScrollTo(screen.CardView.DayChart.rectTransform);
				yield return null;
				yield return null;
				string dayClash = screen.CardView.DayChart.LabelClash();
				chartsClear += phaseClash == null && heatingClash == null && dayClash == null ? 1 : 0;
				Log("NAVIGATOR: shot " + label + "-day labels=" + (dayClash ?? "clear"));
				yield return Checkpoint(3f);
				Navigator.Open("substance/Oxygen");
				yield return null;
				screen.CardView.ScrollTo(screen.CardView.LadderTop);
				yield return null;
				yield return null;
				Log("NAVIGATOR: shot " + label + "-ladder");
				yield return Checkpoint(3f);
			}
			for (int i = 0; i < scalers.Length; i++)
			{
				scalers[i].SetUserScale(userScales[i]);
			}
			Navigator.Discard();
			yield return null;
			Check(fitted == configs.Length, "the window fits the canvas at all four UI scales");
			Check(tableFitted == configs.Length, "the periodic table fits its pane at all four UI scales");
			Check(headersClear == configs.Length, "no header controls overlap on either view at all four UI scales");
			Check(chartsClear == configs.Length, "no chart labels clash or overflow on Water's two charts and the day chart at all four UI scales");

			// 7. "Open in codex" from a card: the window and the pause menu close, the codex opens.
			Navigator.Open("substance/Copper");
			yield return null;
			bool codexOpened = Navigator.OpenCodex(Navigator.CodexEntryOf(Catalog.Get(SimHashes.Copper)));
			yield return Checkpoint(0.5f);
			bool codexShown = ManagementMenu.Instance != null && ManagementMenu.Instance.codexScreen != null
				&& ManagementMenu.Instance.codexScreen.gameObject.activeInHierarchy;
			Log("NAVIGATOR: open_codex=" + (codexOpened ? 1 : 0) + " codex_shown=" + (codexShown ? 1 : 0)
				+ " navigator_open=" + (Navigator.IsOpen ? 1 : 0));
			Check(codexOpened && codexShown && !Navigator.IsOpen, "Open in codex closed the window and showed the codex");
		}

		// A pointer move at a data X on the chart's middle line, sent through ExecuteEvents as the
		// event system sends one; returns the cursor point the chart took.
		private static UnityEngine.Vector2? PointerMove(NavigatorChart chart, float dataX)
		{
			UnityEngine.Canvas root = chart.canvas.rootCanvas;
			UnityEngine.Camera camera = root.renderMode == UnityEngine.RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;
			var data = new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current)
			{
				position = chart.ScreenPointOf(dataX, camera),
				pointerCurrentRaycast = new UnityEngine.EventSystems.RaycastResult
				{
					gameObject = chart.gameObject,
					module = root.GetComponent<UnityEngine.UI.GraphicRaycaster>(),
				},
			};
			UnityEngine.EventSystems.ExecuteEvents.Execute(chart.gameObject, data, UnityEngine.EventSystems.ExecuteEvents.pointerMoveHandler);
			return chart.CursorPoint;
		}

		// True when the curve holds a flat step at temperature k exactly kj kJ/kg wide.
		private static bool HasStep(NavigatorCharts.Heating h, float k, float kj)
		{
			for (int i = 1; i < h.Points.Count; i++)
			{
				UnityEngine.Vector2 a = h.Points[i - 1], b = h.Points[i];
				if (UnityEngine.Mathf.Abs(a.y - k) < 0.01f && UnityEngine.Mathf.Abs(b.y - k) < 0.01f && UnityEngine.Mathf.Abs(b.x - a.x - kj) < 0.01f)
				{
					return true;
				}
			}
			return false;
		}
	}
}
