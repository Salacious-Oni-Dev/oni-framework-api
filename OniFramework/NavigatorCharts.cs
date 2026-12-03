using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// The Navigator v2 charts as data adapters onto the one <see cref="NavigatorChart"/> widget
	/// (phase diagram, heating curve; the combustion card is
	/// rows in <see cref="NavigatorCard"/>). Each adapter reads existing surfaces only and adds
	/// nothing public.
	/// </summary>
	internal static class NavigatorCharts
	{
		// Stationpedia's ranges (PhaseChangeDiagram): X 0..700 K; log Y to a fixed 60000 kPa; linear
		// Y to the critical pressure + 1000 kPa.
		internal const float MaxGraphK = 700f;
		internal const float LogTopKPa = 60000f;
		internal const float LogBottomKPa = 1f;
		private const float LinearHeadroomKPa = 1000f;
		private const int Resolution = 100;

		internal static readonly Color CurveColour = NavigatorWidgets.Hex("#6fa8ee");
		internal static readonly Color FreezeColour = NavigatorWidgets.Hex("#7fd0ff");
		internal static readonly Color CriticalColour = NavigatorWidgets.Hex("#ffd166");
		internal static readonly Color CompareColour = NavigatorWidgets.Hex("#e0b24c");
		internal static readonly Color LiveColour = NavigatorWidgets.Hex("#6cc28a");
		internal static readonly Color PipeColour = NavigatorWidgets.Hex("#e06c6c");
		private static readonly Color RegionColour = new Color(1f, 1f, 1f, 0.45f);

		// ---- families ----------------------------------------------------------------------------

		/// <summary>A substance's solid, liquid and gas along Klei's transitions; any may be null.</summary>
		internal struct Family
		{
			internal Element Solid, Liquid, Gas;

			internal bool Contains(SimHashes id) =>
				(Solid != null && Solid.id == id) || (Liquid != null && Liquid.id == id) || (Gas != null && Gas.id == id);
		}

		internal static Family FamilyOf(Element e)
		{
			var f = new Family();
			for (Element cur = e; cur != null && !Assigned(f, cur); cur = cur.lowTempTransition)
			{
				Assign(ref f, cur);
			}
			for (Element cur = e.highTempTransition; cur != null && !Assigned(f, cur); cur = cur.highTempTransition)
			{
				Assign(ref f, cur);
			}
			return f;
		}

		private static bool Assigned(Family f, Element e) =>
			e.IsSolid ? f.Solid != null : e.IsLiquid ? f.Liquid != null : e.IsGas ? f.Gas != null : true;

		private static void Assign(ref Family f, Element e)
		{
			if (e.IsSolid) f.Solid = e;
			else if (e.IsLiquid) f.Liquid = e;
			else if (e.IsGas) f.Gas = e;
		}

		// ---- the phase curve (registry) --------------------------------------------------------

		/// <summary>A registered family's vapour curve: the registry's numbers in K and kPa.</summary>
		internal sealed class Curve
		{
			internal SimHashes Id;
			internal string Name;
			internal float FreezeK, CriticalK, CriticalKPa, ArmstrongKPa;

			/// <summary>Stationpedia's <c>CalculateY</c>: the Armstrong floor below freezing,
			/// the clamped saturation pressure up to the critical temperature, nothing above.</summary>
			internal float? PressureKPa(float k)
			{
				if (k > CriticalK)
				{
					return null;
				}
				if (k < FreezeK)
				{
					return ArmstrongKPa;
				}
				return MaterialPropertyRegistry.TryGetSaturationPressureClampedPa(Id, k, out float pa) ? pa / 1000f : (float?)null;
			}
		}

		/// <summary>The registry curve for a family member, or null when the family has none.</summary>
		internal static Curve CurveOf(Element e)
		{
			if (e == null || !MaterialPropertyRegistry.TryGet(e.id, out MaterialProperties props)
				|| !MaterialPropertyRegistry.TryGetFreezingTemperatureK(e.id, out float tf)
				|| !MaterialPropertyRegistry.TryGetCriticalTemperatureK(e.id, out float tc)
				|| !MaterialPropertyRegistry.TryGetSaturationPressureClampedPa(e.id, tf, out _))
			{
				return null;
			}
			Family f = FamilyOf(e);
			Element named = f.Gas ?? f.Liquid ?? e;
			return new Curve
			{
				Id = e.id,
				Name = NavigatorCard.Plain(named.name),
				FreezeK = tf,
				CriticalK = tc,
				CriticalKPa = props.CriticalPointPressurePa / 1000f,
				ArmstrongKPa = (float)(SimTunables.GetDouble(SimTunable.ArmstrongLimitPa, 6300.0) / 1000.0),
			};
		}

		/// <summary>Every registered family once, by its gas, for the comparison control.</summary>
		internal static List<Curve> RegisteredCurves()
		{
			var list = new List<Curve>();
			foreach (Element e in ElementLoader.elements)
			{
				if (e.IsGas && !e.disabled && MaterialPropertyRegistry.IsRegistered(e.id))
				{
					Curve c = CurveOf(e);
					if (c != null)
					{
						list.Add(c);
					}
				}
			}
			list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
			return list;
		}

		// ---- live reading -------------------------------------------------------------

		/// <summary>What the selected cell or pipe says about one family, read when the card is drawn.</summary>
		internal sealed class Live
		{
			internal float K;
			/// <summary>The family's partial pressure (a gas pipe or a mixture cell), the pipe's
			/// pressure (a liquid pipe), or null when there is no pressure reading.</summary>
			internal float? KPa;
			internal string Where;
			/// <summary>The selected pipe type's burst rating, kPa, when a pipe is selected.</summary>
			internal float? PipeMaxKPa;
			internal string PipeName;
			internal bool Holds;
		}

		/// <summary>The current selection (<c>SelectTool</c>, read only) as a reading for <paramref name="f"/>; null when nothing readable is selected.</summary>
		internal static Live ReadSelection(Family f)
		{
			KSelectable selected = SelectTool.Instance != null ? SelectTool.Instance.selected : null;
			if (selected == null)
			{
				return null;
			}
			var conduit = selected.GetComponent<Conduit>();
			if (conduit != null && (conduit.type == ConduitType.Gas || conduit.type == ConduitType.Liquid))
			{
				bool gas = conduit.type == ConduitType.Gas;
				var live = new Live
				{
					Where = gas ? "selected gas pipe" : "selected liquid pipe",
					PipeName = gas ? "gas pipe" : "liquid pipe",
					PipeMaxKPa = (gas ? PipeNetworkFacade.MaxGasPipePressurePa : PipeNetworkFacade.MaxLiquidPipePressurePa) / 1000f,
				};
				if (PipeNetworkFacade.TryGetNetworkState(conduit.Cell, gas ? PipeContentType.Gas : PipeContentType.Liquid, out PipeNetworkState state))
				{
					foreach (PipeSpecies s in state.Contents)
					{
						if (s.ElementIdx >= 0 && s.ElementIdx < ElementLoader.elements.Count && f.Contains(ElementLoader.elements[s.ElementIdx].id))
						{
							live.Holds = true;
							live.K = state.TemperatureK;
							live.KPa = (gas ? state.PressurePa * s.MoleFraction : state.PressurePa) / 1000f;
							break;
						}
					}
				}
				return live;
			}
			var cellObject = selected.GetComponent<CellSelectionObject>();
			if (cellObject == null || !Grid.IsValidCell(cellObject.SelectedCell))
			{
				return null;
			}
			int cell = cellObject.SelectedCell;
			var reading = new Live { Where = "selected cell" };
			if (GasMixtureFacade.TryGetTemperature(cell, out float k))
			{
				var ids = new ushort[GasMixtureFacade.MaxSpeciesPerCell];
				var masses = new float[GasMixtureFacade.MaxSpeciesPerCell];
				int n = GasMixtureFacade.ReadComposition(cell, ids, masses);
				for (int i = 0; i < n; i++)
				{
					if (ids[i] < ElementLoader.elements.Count && f.Contains(ElementLoader.elements[ids[i]].id)
						&& GasMixtureFacade.TryComputePressure(new int[] { ids[i] }, new[] { masses[i] }, k, PipeNetworkFacade.LiveCellVolumeM3, out float pa))
					{
						reading.Holds = true;
						reading.K = k;
						reading.KPa = pa / 1000f;
						return reading;
					}
				}
				return reading;
			}
			Element e = Grid.Element[cell];
			if (e != null && f.Contains(e.id) && Grid.Mass[cell] > 0f)
			{
				reading.Holds = true;
				reading.K = Grid.Temperature[cell];
			}
			return reading;
		}

		// ---- phase diagram ---------------------------------------------------------------------

		/// <summary>The phase diagram's state: its subject, the overlay picked, and what it read.</summary>
		internal sealed class Phase
		{
			internal Element Subject;
			internal Family Family;
			internal Curve Curve;
			internal Curve Compare;
			internal Live Live;
			internal float FixedMaxK = MaxGraphK;
		}

		internal static Phase PhaseOf(Element e)
		{
			var phase = new Phase { Subject = e, Family = FamilyOf(e), Curve = CurveOf(e) };
			if (phase.Curve == null)
			{
				float top = 0f;
				foreach (float k in FixedTransitions(phase.Family).Keys)
				{
					top = Mathf.Max(top, k);
				}
				// Klei's fixed points can lie past Stationpedia's 700 K (copper melts at 1357 K):
				// the axis grows to show them.
				phase.FixedMaxK = Mathf.Max(MaxGraphK, Mathf.Ceil(top * 1.1f / 100f) * 100f);
			}
			phase.Live = ReadSelection(phase.Family);
			return phase;
		}

		/// <summary>True when the chart can say anything: a curve, or at least one fixed transition.</summary>
		internal static bool HasPhaseChart(Phase p) => p.Curve != null || FixedTransitions(p.Family).Count > 0;

		// A family's pressure-independent transitions (Klei's lowTemp/highTemp), K -> name.
		private static SortedDictionary<float, string> FixedTransitions(Family f)
		{
			var map = new SortedDictionary<float, string>();
			if (f.Solid != null && f.Liquid != null && f.Solid.highTemp > 0f)
			{
				map[f.Solid.highTemp] = "melts";
			}
			if (f.Liquid != null && f.Gas != null && f.Liquid.highTemp > 0f)
			{
				map[f.Liquid.highTemp] = "boils";
			}
			if (f.Solid != null && f.Gas != null && f.Liquid == null && f.Solid.highTemp > 0f)
			{
				map[f.Solid.highTemp] = "sublimes";
			}
			return map;
		}

		internal static string Temp(float k, bool celsius) =>
			celsius ? Mathf.CeilToInt(k - 273.15f).ToString(CultureInfo.InvariantCulture) + " °C"
				: Mathf.CeilToInt(k).ToString(CultureInfo.InvariantCulture) + " K";

		private static string KPaTick(float v) =>
			v >= 1000f ? (v / 1000f).ToString("0.#", CultureInfo.InvariantCulture) + "k" : v.ToString("0.#", CultureInfo.InvariantCulture);

		/// <summary>
		/// Fills <paramref name="chart"/> with <paramref name="p"/>. Returns the caption the card shows
		/// under it (what the reading means, or why a line is missing).
		/// </summary>
		internal static string PopulatePhase(NavigatorChart chart, Phase p, bool log, bool celsius)
		{
			chart.ClearContent();
			Curve c = p.Curve;
			chart.XMin = 0f;
			chart.XMax = c != null ? MaxGraphK : p.FixedMaxK;
			chart.LogY = log;
			chart.YMin = log ? LogBottomKPa : 0f;
			chart.YMax = log ? LogTopKPa : (c != null ? c.CriticalKPa : 6000f) + LinearHeadroomKPa;
			chart.XTitle = celsius ? "°C" : "K";
			chart.YTitle = "kPa";
			chart.XTick = v => celsius ? Mathf.RoundToInt(v - 273.15f).ToString(CultureInfo.InvariantCulture) : v.ToString("0", CultureInfo.InvariantCulture);
			chart.YTick = KPaTick;
			var captions = new List<string>();
			if (c != null)
			{
				DrawCurve(chart, c, CurveColour, 3f);
				if (p.Compare != null)
				{
					DrawCurve(chart, p.Compare, CompareColour, 2f);
					captions.Add("Compared with " + p.Compare.Name + " (orange).");
				}
				else
				{
					RegionLabels(chart, c);
				}
				chart.Ride = k =>
				{
					float? kpa = c.PressureKPa(k);
					return new Vector2(k, kpa ?? chart.YMax);
				};
				chart.Readout = v => Temp(v.x, celsius) + "  " + (v.x > c.CriticalK || v.y > LogTopKPa
					? "∞ kPa" : v.y.ToString("0.0", CultureInfo.InvariantCulture) + " kPa");
			}
			else
			{
				SortedDictionary<float, string> fixedPoints = FixedTransitions(p.Family);
				float previous = 0f;
				string[] states = StatesAlong(p.Family);
				int i = 0;
				foreach (KeyValuePair<float, string> t in fixedPoints)
				{
					chart.Vertical(t.Key, chart.YMin, chart.YMax, FreezeColour, 2f);
					chart.Label(new Vector2(t.Key, Mid(chart, chart.YMax, 0.85f)), t.Value + " " + Temp(t.Key, celsius), FreezeColour, TextAlignmentOptions.Left);
					if (i < states.Length)
					{
						chart.Label(new Vector2((previous + t.Key) / 2f, Mid(chart, chart.YMax, 0.5f)), states[i], RegionColour);
					}
					previous = t.Key;
					i++;
				}
				if (i < states.Length)
				{
					chart.Label(new Vector2((previous + chart.XMax) / 2f, Mid(chart, chart.YMax, 0.5f)), states[i], RegionColour);
				}
				chart.Ride = k => new Vector2(k, Mid(chart, chart.YMax, 0.5f));
				chart.Readout = v => Temp(v.x, celsius) + "  " + StateAt(p.Family, fixedPoints, v.x) + " at any pressure";
				captions.Add(NavigatorCard.Plain(p.Subject.name) + "'s transitions do not depend on pressure in this game (Klei's fixed points).");
			}
			Live live = p.Live;
			if (live != null)
			{
				if (live.PipeMaxKPa is float max)
				{
					// the selected pipe type's constant rating. A gas pipe's 60.8 MPa lies just
					// above the log axis's 60000 kPa top, so it is drawn at the edge and labelled.
					chart.Horizontal(Mathf.Min(max, chart.YMax), PipeColour, 1.5f, true);
					string above = max > chart.YMax ? " ↑" : "";
					chart.Label(new Vector2(chart.XMax, Mid(chart, Mathf.Min(max, chart.YMax), 0.92f)),
						live.PipeName + " max " + (max / 1000f).ToString("0.0#", CultureInfo.InvariantCulture) + " MPa" + above, PipeColour, TextAlignmentOptions.Right);
				}
				if (!live.Holds)
				{
					captions.Add("The " + live.Where + " holds no " + NavigatorCard.Plain(p.Subject.name) + ".");
				}
				else if (live.KPa is float kpa)
				{
					chart.AddDot(new Vector2(live.K, kpa), LiveColour, 9f);
					captions.Add("Green dot: the " + live.Where + ", " + Temp(live.K, celsius) + ", " + kpa.ToString("0.0", CultureInfo.InvariantCulture)
						+ " kPa" + (live.Where.Contains("liquid") ? "" : " partial") + ".");
				}
				else
				{
					chart.Vertical(live.K, chart.YMin, chart.YMax, LiveColour, 1.5f, true);
					captions.Add("Green line: the " + live.Where + " at " + Temp(live.K, celsius) + " (no pressure reading for it).");
				}
			}
			else
			{
				captions.Add("Select a cell or a pipe before opening the Navigator to mark it here.");
			}
			chart.Redraw();
			return string.Join(" ", captions.ToArray());
		}

		// Stationpedia's curve (RenderGraphCurve): 100 samples over 0..700 K, plus the exact
		// points at the freezing and critical temperatures, rising off the top at the critical point.
		private static void DrawCurve(NavigatorChart chart, Curve c, Color colour, float width)
		{
			NavigatorChart.Line line = chart.AddLine(colour, width);
			bool frozenDone = false;
			for (int i = 0; i <= Resolution; i++)
			{
				float k = MaxGraphK * i / Resolution;
				if (!frozenDone && k >= c.FreezeK)
				{
					line.Points.Add(new Vector2(c.FreezeK, c.ArmstrongKPa));
					line.Points.Add(new Vector2(c.FreezeK, c.PressureKPa(c.FreezeK) ?? c.ArmstrongKPa));
					frozenDone = true;
				}
				if (k > c.CriticalK)
				{
					break;
				}
				float? kpa = c.PressureKPa(k);
				if (kpa.HasValue && k != c.FreezeK)
				{
					line.Points.Add(new Vector2(k, kpa.Value));
				}
			}
			if (c.CriticalK <= MaxGraphK)
			{
				line.Points.Add(new Vector2(c.CriticalK, c.CriticalKPa));
				line.Points.Add(new Vector2(c.CriticalK, chart.YMax));
				chart.AddDot(new Vector2(c.CriticalK, c.CriticalKPa), CriticalColour, 8f);
			}
			// RenderFreezeLine: vertical from the curve at freezing to the top.
			chart.Vertical(c.FreezeK, c.PressureKPa(c.FreezeK) ?? c.ArmstrongKPa, chart.YMax, colour == CurveColour ? FreezeColour : colour, 2f);
		}

		// PositionMatterStateLabels, approximately: solid left of the freeze line, liquid above the
		// curve, gas below it.
		private static void RegionLabels(NavigatorChart chart, Curve c)
		{
			float midK = (c.FreezeK + Mathf.Min(c.CriticalK, MaxGraphK)) / 2f;
			float curve = c.PressureKPa(midK) ?? chart.YMax;
			chart.Label(new Vector2(c.FreezeK / 2f, Mid(chart, chart.YMax, 0.6f)), "Solid", RegionColour);
			chart.Label(new Vector2(midK, Between(chart, curve, chart.YMax)), "Liquid", RegionColour);
			chart.Label(new Vector2(midK, Between(chart, chart.YMin, curve)), "Gas", RegionColour);
		}

		// A Y value a fraction of the way up from the bottom, in the chart's own scale.
		private static float Mid(NavigatorChart chart, float top, float fraction) =>
			chart.LogY ? Mathf.Pow(10f, Mathf.Lerp(Mathf.Log10(chart.YMin), Mathf.Log10(top), fraction)) : Mathf.Lerp(chart.YMin, top, fraction);

		private static float Between(NavigatorChart chart, float a, float b) =>
			chart.LogY ? Mathf.Sqrt(Mathf.Max(a, chart.YMin) * Mathf.Max(b, chart.YMin)) : (a + b) / 2f;

		private static string[] StatesAlong(Family f)
		{
			var list = new List<string>();
			if (f.Solid != null) list.Add("Solid");
			if (f.Liquid != null) list.Add("Liquid");
			if (f.Gas != null) list.Add("Gas");
			return list.ToArray();
		}

		private static string StateAt(Family f, SortedDictionary<float, string> fixedPoints, float k)
		{
			string[] states = StatesAlong(f);
			int i = 0;
			foreach (float t in fixedPoints.Keys)
			{
				if (k < t)
				{
					break;
				}
				i++;
			}
			return states.Length == 0 ? "" : states[Mathf.Min(i, states.Length - 1)].ToLowerInvariant();
		}

		// ---- heating curve ---------------------------------------------------------------------

		/// <summary>One plateau on the heating curve: a transition and its latent heat, kJ/kg (0 when none is registered).</summary>
		internal struct Plateau
		{
			internal string Name;
			internal float K;
			internal float KJPerKg;
		}

		/// <summary>The heating curve's numbers, for the chart and the rig.</summary>
		internal sealed class Heating
		{
			internal readonly List<Vector2> Points = new List<Vector2>();   // (kJ/kg, K)
			internal readonly List<Plateau> Plateaus = new List<Plateau>();
			internal bool Registered;
		}

		/// <summary>
		/// Heating at 1 atm from below the first transition to above the last: Klei's specific heat
		/// per phase for the slopes, the registry's latent heats for the plateaus. Null when
		/// the family has no transition to draw.
		/// </summary>
		internal static Heating HeatingOf(Element e)
		{
			Family f = FamilyOf(e);
			var phases = new List<Element>();
			if (f.Solid != null) phases.Add(f.Solid);
			if (f.Liquid != null) phases.Add(f.Liquid);
			if (f.Gas != null) phases.Add(f.Gas);
			if (phases.Count < 2)
			{
				return null;
			}
			var h = new Heating { Registered = MaterialPropertyRegistry.IsRegistered(e.id) };
			var at = new List<Plateau>();
			for (int i = 1; i < phases.Count; i++)
			{
				Element below = phases[i - 1], above = phases[i];
				var plateau = new Plateau { K = below.highTemp };
				float j = 0f;
				if (below.IsSolid && above.IsLiquid)
				{
					plateau.Name = "melt";
					MaterialPropertyRegistry.TryGetLatentHeatOfFusionJPerKg(e.id, out j);
				}
				else if (below.IsLiquid)
				{
					plateau.Name = "boil";
					// A registered liquid boils on its curve; at 1 atm that is the registry's point.
					if (MaterialPropertyRegistry.TryGetEvaporationTemperatureClampedK(e.id, 101325f, out float boil))
					{
						plateau.K = boil;
					}
					MaterialPropertyRegistry.TryGetLatentHeatOfVaporizationJPerKg(e.id, out j);
				}
				else
				{
					plateau.Name = "sublime";
					MaterialPropertyRegistry.TryGetLatentHeatOfSublimationJPerKg(e.id, out j);
				}
				plateau.KJPerKg = Mathf.Max(0f, j / 1000f);
				at.Add(plateau);
			}
			float k0 = Mathf.Max(1f, at[0].K - 60f);
			float energy = 0f;
			float k = k0;
			h.Points.Add(new Vector2(0f, k0));
			for (int i = 0; i < phases.Count; i++)
			{
				float to = i < at.Count ? at[i].K : at[at.Count - 1].K + 60f;
				// Klei's specific heat is J/g/K, which is kJ/kg/K.
				energy += phases[i].specificHeatCapacity * Mathf.Max(0f, to - k);
				k = Mathf.Max(k, to);
				h.Points.Add(new Vector2(energy, k));
				if (i < at.Count)
				{
					energy += at[i].KJPerKg;
					if (at[i].KJPerKg > 0f)
					{
						h.Points.Add(new Vector2(energy, k));
					}
					h.Plateaus.Add(at[i]);
				}
			}
			return h;
		}

		/// <summary>Fills <paramref name="chart"/> with a heating curve; returns the caption.</summary>
		internal static string PopulateHeating(NavigatorChart chart, Element subject, Heating h, bool celsius)
		{
			chart.ClearContent();
			chart.LogY = false;
			chart.XMin = 0f;
			chart.XMax = Mathf.Max(1f, h.Points[h.Points.Count - 1].x);
			chart.YMin = h.Points[0].y;
			chart.YMax = h.Points[h.Points.Count - 1].y;
			chart.XTitle = "kJ/kg added";
			chart.YTitle = celsius ? "°C" : "K";
			chart.XTick = v => v.ToString("0", CultureInfo.InvariantCulture);
			chart.YTick = v => celsius ? Mathf.RoundToInt(v - 273.15f).ToString(CultureInfo.InvariantCulture) : v.ToString("0", CultureInfo.InvariantCulture);
			NavigatorChart.Line line = chart.AddLine(CurveColour, 3f);
			line.Points.AddRange(h.Points);
			float e = 0f;
			int next = 1;
			foreach (Plateau p in h.Plateaus)
			{
				// The plateau starts where the curve first reaches its temperature.
				while (next < h.Points.Count && h.Points[next].y < p.K - 1e-3f)
				{
					next++;
				}
				e = next < h.Points.Count ? h.Points[next].x : e;
				string text = p.Name + " " + Temp(p.K, celsius) + (p.KJPerKg > 0f ? ", " + p.KJPerKg.ToString("0", CultureInfo.InvariantCulture) + " kJ/kg" : "");
				chart.Label(new Vector2(e + p.KJPerKg / 2f, p.K + (chart.YMax - chart.YMin) * 0.07f), text, FreezeColour);
			}
			chart.Ride = x => new Vector2(x, TemperatureAt(h, x));
			chart.Readout = v => v.x.ToString("0", CultureInfo.InvariantCulture) + " kJ/kg  " + Temp(v.y, celsius);
			chart.Redraw();
			bool anyLatent = h.Plateaus.Exists(p => p.KJPerKg > 0f);
			return anyLatent
				? "At 1 atm. Flat steps are latent heat, billed in pipes, tanks and planetary freezes; world tiles skip it (Klei's 1.5 K overshoot)."
				: "At 1 atm. No latent heat for " + NavigatorCard.Plain(subject.name) + " in this game: Klei's transitions carry none, so the curve has no flat steps.";
		}

		/// <summary>The heating curve's temperature after <paramref name="kjPerKg"/> is added.</summary>
		internal static float TemperatureAt(Heating h, float kjPerKg)
		{
			for (int i = 1; i < h.Points.Count; i++)
			{
				Vector2 a = h.Points[i - 1], b = h.Points[i];
				if (kjPerKg <= b.x)
				{
					return b.x - a.x < 1e-6f ? b.y : Mathf.Lerp(a.y, b.y, (kjPerKg - a.x) / (b.x - a.x));
				}
			}
			return h.Points[h.Points.Count - 1].y;
		}

		// ---- a planet's day (chart 8, batch 2) ----------------------------------------------------

		internal static readonly Color DayColour = NavigatorWidgets.Hex("#f0a35e");

		/// <summary>One cycle of the active world's ambient against its surface gas's compression window.</summary>
		internal sealed class Day
		{
			internal string WorldName;
			internal PlanetProfile Profile;
			internal Curve Gas;
			internal bool SunPath;
			internal readonly List<Vector2> Points = new List<Vector2>();   // (fraction of the cycle, K)
			internal float NowFraction, NowK;
			internal bool NowPushed;
			internal float FloorKPa, FloorK;
			// Set only when the surface pressure itself clears the liquid floor: the air condenses below it.
			internal float? CondensesBelowK;
		}

		/// <summary>
		/// The day chart for the family of the active world's surface gas, or null when the world is
		/// no registered planet, the family is not its surface gas, or the gas has no registry curve.
		/// </summary>
		internal static Day DayOf(Element e)
		{
			WorldContainer world = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorld : null;
			if (world == null || !PlanetaryEnvironment.TryGetProfile(world, out PlanetProfile profile)
				|| !FamilyOf(e).Contains(profile.SurfaceElement))
			{
				return null;
			}
			Element gas = ElementLoader.FindElementByHash(profile.SurfaceElement);
			Curve c = CurveOf(gas);
			if (c == null || !MaterialPropertyRegistry.TryGet(gas.id, out MaterialProperties props)
				|| !MaterialPropertyRegistry.TryGetEvaporationTemperatureK(gas.id, props.MinLiquidPressurePa, out float floorK))
			{
				return null;
			}
			// The world PushProfile evaluates: the world itself when it has its own profile, null for
			// the fallback record (PushProfile(int.MinValue, -1, null, ...)), whose sun is then the
			// fallback orbit's or none -- a fallback-only world holds its night sink all cycle.
			WorldContainer src = PlanetaryEnvironment.HasOwnProfile(world) ? world : null;
			var d = new Day
			{
				WorldName = NavigatorCard.Plain(world.GetProperName()),
				Profile = profile,
				Gas = c,
				SunPath = OniFramework.SunPath.TryGetOrbit(src, out PlanetOrbit orbit),
				FloorKPa = props.MinLiquidPressurePa / 1000f,
				FloorK = floorK,
			};
			// The sim's own condensation test on a pure surface cell (CondensationAllowed, physics.h):
			// the pressure clears the floor, then the cell is colder than the clamped curve there.
			float surfacePa = profile.SurfacePressureKPa * 1000f;
			if (surfacePa >= props.MinLiquidPressurePa
				&& MaterialPropertyRegistry.TryGetEvaporationTemperatureClampedK(gas.id, surfacePa, out float condenseK))
			{
				d.CondensesBelowK = condenseK;
			}
			double now = OniFramework.SunPath.CurrentTimeInCycles();
			double start = Math.Floor(now);
			for (int i = 0; i <= Resolution; i++)
			{
				float f = i / (float)Resolution;
				d.Points.Add(new Vector2(f, AmbientAt(src, profile, d.SunPath, orbit, start + f)));
			}
			d.NowFraction = (float)(now - start);
			d.NowPushed = PlanetaryEnvironment.TryGet(world, out WorldEnvironment env);
			d.NowK = d.NowPushed ? env.SinkKelvin : AmbientAt(src, profile, d.SunPath, orbit, now);
			return d;
		}

		// PlanetaryEnvironment.PushProfile's evaluation at any time of the cycle: the sun path's elevation
		// where the world has one, else the sun fraction vanilla's TimeOfDay.UpdateSunlightIntensity forms
		// (sin over the daytime share of the cycle, 0 at night, on a world with no sunlight trait and for
		// the fallback record, which PushProfile builds with no world).
		private static float AmbientAt(WorldContainer world, PlanetProfile profile, bool sunPath, PlanetOrbit orbit, double cycles)
		{
			if (sunPath)
			{
				return PlanetaryEnvironment.ForWorld(world, profile, OniFramework.SunPath.Evaluate(orbit, cycles)).SinkKelvin;
			}
			float day = GameClock.Instance != null ? GameClock.Instance.GetDaytimeDurationInPercentage() : 0.875f;
			float x = (float)(cycles - Math.Floor(cycles)) / day;
			float sun = x >= 1f || world == null || world.sunlight <= 0 ? 0f : Mathf.Sin(x * Mathf.PI);
			return PlanetaryEnvironment.ForWorld(world, profile, sun).SinkKelvin;
		}

		// A guide line's label, on the side of the line the curve is not on, centred where the curve is
		// farthest from it (noon under the critical line on a Mars day), so the curve never runs through it.
		private static void GuideLabel(NavigatorChart chart, Day d, float y, float pad, string text, Color colour)
		{
			Vector2 far = d.Points[0];
			foreach (Vector2 p in d.Points)
			{
				if (Mathf.Abs(p.y - y) > Mathf.Abs(far.y - y))
				{
					far = p;
				}
			}
			chart.Label(new Vector2(far.x, far.y > y ? y - pad * 0.45f : y + pad * 0.45f), text, colour);
		}

		/// <summary>Fills <paramref name="chart"/> with a planet's day; returns the caption.</summary>
		internal static string PopulateDay(NavigatorChart chart, Day d, bool celsius)
		{
			chart.ClearContent();
			chart.LogY = false;
			chart.XMin = 0f;
			chart.XMax = 1f;
			float lo = Mathf.Min(d.FloorK, d.NowK), hi = Mathf.Max(d.Gas.CriticalK, d.NowK);
			foreach (Vector2 p in d.Points)
			{
				lo = Mathf.Min(lo, p.y);
				hi = Mathf.Max(hi, p.y);
			}
			float pad = Mathf.Max(5f, (hi - lo) * 0.12f);
			chart.YMin = lo - pad;
			chart.YMax = hi + pad;
			chart.XTitle = "share of the current cycle";
			chart.YTitle = celsius ? "°C" : "K";
			chart.XTick = v => v.ToString("0.##", CultureInfo.InvariantCulture);
			chart.YTick = v => celsius ? Mathf.RoundToInt(v - 273.15f).ToString(CultureInfo.InvariantCulture) : v.ToString("0", CultureInfo.InvariantCulture);
			string gas = d.Gas.Name;
			chart.Horizontal(d.Gas.CriticalK, CriticalColour);
			GuideLabel(chart, d, d.Gas.CriticalK, pad, "liquefiable below " + Temp(d.Gas.CriticalK, celsius), CriticalColour);
			chart.Horizontal(d.FloorK, FreezeColour);
			GuideLabel(chart, d, d.FloorK, pad, Num(d.FloorKPa) + " kPa below " + Temp(d.FloorK, celsius), FreezeColour);
			if (d.CondensesBelowK is float condenseK)
			{
				chart.Horizontal(condenseK, CurveColour, 2f, dashed: false);
			}
			NavigatorChart.Line line = chart.AddLine(DayColour, 3f);
			line.Points.AddRange(d.Points);
			chart.AddDot(new Vector2(d.NowFraction, d.NowK), LiveColour);
			chart.Ride = x => new Vector2(x, AmbientOf(d, x));
			chart.Readout = v => v.x.ToString("0.00", CultureInfo.InvariantCulture) + "  " + Temp(v.y, celsius) + "  " + NeedOf(d, v.y);
			chart.Redraw();
			string surface = Num(d.Profile.SurfacePressureKPa) + " kPa of " + gas;
			string phase = d.CondensesBelowK is float k
				? "At " + surface + " the air itself condenses below " + Temp(k, celsius) + " (the blue line)."
				: "At " + surface + " the air never condenses or freezes out by itself: the sim changes no " + gas + " phase under " + Num(d.FloorKPa) + " kPa.";
			return d.WorldName + ": the ambient over this cycle, " + (d.SunPath ? "from its sun path" : "from the vanilla sun") + "; the dot is "
				+ (d.NowPushed ? "the value the sim holds now. " : "now. ") + phase
				+ " A compressor liquefies it while the ambient is under " + Temp(d.Gas.CriticalK, celsius) + ".";
		}

		private static float AmbientOf(Day d, float x)
		{
			float i = Mathf.Clamp(x, 0f, 1f) * Resolution;
			int a = Mathf.Min(Mathf.FloorToInt(i), Resolution - 1);
			return Mathf.Lerp(d.Points[a].y, d.Points[a + 1].y, i - a);
		}

		// What it takes to liquefy the gas at temperature k: the registry's clamped saturation pressure.
		private static string NeedOf(Day d, float k)
		{
			if (k >= d.Gas.CriticalK)
			{
				return "no liquid at any pressure";
			}
			return MaterialPropertyRegistry.TryGetSaturationPressureClampedPa(d.Gas.Id, k, out float pa)
				? "liquefies at " + Num(pa / 1000f) + " kPa"
				: "";
		}

		private static string Num(float v) => NavigatorCard.Num(v);

		// ---- the stacking ladder (chart 6; by design, the sim's molarMass order) ---

		/// <summary>One element on the ladder: Klei's molar mass, which the sim sorts by, and the
		/// registry's molecular mass where it differs (Klei's diatomics carry the ATOMIC figure).</summary>
		internal struct Rung
		{
			internal Element Element;
			internal float KleiMolarMass;
			internal float? MolecularMass;
		}

		/// <summary>Every enabled element of the subject's state, lightest first, as the sim stacks them.</summary>
		internal sealed class Ladder
		{
			internal readonly List<Rung> Rungs = new List<Rung>();
			internal int Subject;
			internal bool Liquid;
		}

		/// <summary>
		/// The ladder for a gas or a liquid, or null for anything else. The sim's only cross-element
		/// ordering is <c>DoDensityDisplacement</c> in the sim: a cell swaps with the
		/// one below when both are the same state and its <c>Element.molarMass</c> is strictly larger;
		/// <c>GasShuffle</c>'s downward candidate uses the same test. Mass, density and temperature
		/// never order two different elements.
		/// </summary>
		internal static Ladder LadderOf(Element e)
		{
			if (e == null || !(e.IsGas || e.IsLiquid))
			{
				return null;
			}
			var l = new Ladder { Liquid = e.IsLiquid };
			foreach (Element x in ElementLoader.elements)
			{
				if (x.disabled || x.IsGas != e.IsGas || x.IsLiquid != e.IsLiquid)
				{
					continue;
				}
				float? molecular = null;
				if (MaterialPropertyRegistry.TryGetMolecularMassGPerMol(x.id, out float m)
					&& Mathf.Abs(m - x.molarMass) > 0.01f * Mathf.Max(x.molarMass, 1e-3f))
				{
					molecular = m;
				}
				l.Rungs.Add(new Rung { Element = x, KleiMolarMass = x.molarMass, MolecularMass = molecular });
			}
			l.Rungs.Sort((a, b) => a.KleiMolarMass != b.KleiMolarMass
				? a.KleiMolarMass.CompareTo(b.KleiMolarMass)
				: string.CompareOrdinal(NavigatorCard.Plain(a.Element.name), NavigatorCard.Plain(b.Element.name)));
			l.Subject = l.Rungs.FindIndex(r => r.Element == e);
			return l.Subject >= 0 ? l : null;
		}

		/// <summary>The ladder's caption.</summary>
		internal static string LadderCaption(Ladder l)
		{
			string what = l.Liquid ? "liquid" : "gas";
			return "How the sim stacks one " + what + " on another: a cell sinks through the " + what + " below only when its Klei molar mass is "
				+ "strictly larger. Density, mass and temperature never reorder two different " + (l.Liquid ? "liquids" : "gases (within one gas the hotter cell rises)")
				+ ", and equal molar masses never swap." + (l.Liquid ? "" : " Gas cells of a sealed room the mixture layer owns are not swapped at all.");
		}
	}
}
