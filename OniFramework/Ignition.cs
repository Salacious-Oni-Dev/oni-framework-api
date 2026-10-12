using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>Where the candidates of an <see cref="Ignition"/> step came from.</summary>
	public enum IgnitionScanSource
	{
		/// <summary>No step has run yet.</summary>
		None,

		/// <summary>The SimDLL's <c>sim.autoignition</c> stream.</summary>
		Native,

		/// <summary>A managed walk of the grid, on a SimDLL without the stream.</summary>
		Managed,
	}

	/// <summary>
	/// GAS THAT CATCHES FIRE. (The smoke system this builds on came from an idea by Kaz.)
	///
	/// <see cref="Combustion.BurnAt"/> burns what a caller hands it. This decides WHEN a fuel gas in
	/// the world burns, and how much, and hands that to <c>BurnAt</c>, so a gas fire and a wood fire
	/// are one code path with one ledger.
	///
	/// <b>THE RULE IS STATIONEERS'</b> (<c>Atmosphere.TryCombust</c>, run for every
	/// atmosphere every tick): an atmosphere burns when it is <b>Sparked</b>, or its fuel is above
	/// that fuel's <b>auto-ignition temperature</b> (Stationeers'
	/// auto-ignition check: CH4 and H2 573.15 K, alcohol 673.15 K, over one mole), and it holds fuel AND
	/// oxidiser. An inflamed atmosphere sparks every world neighbour it mixes gas into
	///, which is how a flame front walks; the Sparked flag lives one tick
	/// (<c>_sparked = false</c> inside TryCombust).
	///
	/// <b>THE ONE STRUCTURAL CHANGE</b>: an ONI cell holds one element, so the
	/// "atmosphere holding fuel and oxidiser" is a FUEL-GAS CELL WITH AN OXIDISER IN ONE OF ITS EIGHT
	/// NEIGHBOURS. The burn happens at that interface, drawing oxygen through <c>BurnAt</c>'s flood.
	/// For the same reason a spark at a cell reaches the fuel cells touching it (its 3x3): a spark
	/// thrown into the air beside a methane pocket is a spark at the interface. Spread is the same
	/// rule applied to a burning cell's four ORTHOGONAL neighbours, the cells ONI gas exchanges
	/// with: each is sparked, and each spark reaches the fuel touching it. So a front crosses a
	/// one-cell gap of oxygen -- which is what a mixed region looks like on ONI's grid, since gases
	/// do not stay layered (measured: a test's methane layer was blotches through the
	/// oxygen within six seconds, and a neighbour-only spread stalled after two cells). A burning
	/// cell does not spark itself (Stationeers' does not either): it stays lit because its burning
	/// neighbours spark it back, or because its own products made it hot enough to auto-ignite.
	///
	/// <b>RATE</b> (as in Stationeers for fuel beside oxidiser; a PREMIXED cell flashes instead, see
	/// <see cref="PremixedFlashes"/>): Stationeers' <c>GetCombustionMultiplierCurved</c>
	///, literally, <c>clamp(0.05 + 1 / (0.002 x)^1.6, 0, 1) / 5</c> with
	/// <c>x = T + 273.15</c> (Stationeers adds <c>ZeroDegrees</c> to a temperature already in kelvin;
	/// kept as written). That is a fraction per Stationeers tick of 0.5 s (GameManager
	/// <c>DefaultTickSpeedMs</c>); here it is compounded over the real game time between steps,
	/// <c>1 - (1 - r)^(dt / 0.5)</c>, so the burn does not depend on ONI's tick length. The fraction
	/// applies to the reactable fuel, <c>min(fuel, oxygen / need)</c>, as Stationeers' Combust does.
	///
	/// <b>WHERE THE CANDIDATES COME FROM.</b> Sparked cells and burning cells' neighbours are a short
	/// list kept here. Auto-ignition needs every hot fuel cell in the world: on a SimDLL with the
	/// <c>sim.autoignition</c> stream (0.50) the sim publishes them once a frame; on an older one a
	/// managed walk of the grid does it, one array read per cell. The native list is the reason the
	/// stream exists; the walk is the fallback.
	///
	/// <b>MATTER CLOSES.</b> The fuel is drawn with vanilla's <c>SimMessages.ConsumeMass</c> (radius 1,
	/// the cell alone), burned with what actually came back, and returned to the cell if the burn
	/// went out (<c>BurnAt</c> takes no fuel itself). One draw per cell in flight at a time.
	///
	/// <b>DETERMINISM.</b> Nothing here draws from a random stream; candidates are acted on in cell
	/// order, so two runs that agree on the grid agree on the fires.
	///
	/// <b>MIXED CELLS BURN TOO.</b> A burn's products land in its own cell, and under the
	/// promote-and-mix gas policy that makes the cell a mixture -- methane, CO2 and pollutant in one
	/// cell, which is Stationeers' atmosphere exactly. Fuel and oxidiser are therefore read from a
	/// cell's mixture when it has one (<see cref="GasMixtureFacade.ReadComposition"/>), and the draw is
	/// the same <c>ConsumeMass</c>, which takes one species out of a promoted cell. Skipping mixtures
	/// was measured to kill every fire after its first burn (in one test: six burns, then
	/// out). <see cref="MixtureBurns"/> counts these.
	///
	/// Liquid fuels are not burned yet.
	///
	/// Opt-in: <see cref="Install"/>. Game thread only.
	/// </summary>
	public static class Ignition
	{
		/// <summary><c>ext::kStreamAutoIgnition</c>.</summary>
		public const string AutoIgnitionStream = "sim.autoignition";

		/// <summary><c>ext::kAttrAutoIgnitionK</c>.</summary>
		public const string AutoIgnitionKAttribute = "sim.autoignition_k";

		/// <summary><c>ext::kAttrAutoIgnitionMinKg</c>.</summary>
		public const string AutoIgnitionMinKgAttribute = "sim.autoignition_min_kg";

		/// <summary><c>ext::kAttrOxidiser</c>.</summary>
		public const string OxidiserAttribute = "sim.oxidiser";

		/// <summary>Bytes per <c>sim.autoignition</c> record (<c>AutoIgnitionCandidate</c>).</summary>
		public const int RecordBytes = 16;

		/// <summary>Seconds of game time per Stationeers atmospherics tick, the time base of
		/// <see cref="RatePerStationeersTick"/>.</summary>
		public const float StationeersTickSeconds = 0.5f;

		/// <summary>The fuel mass, kg, that reads as fully combustible in
		/// <see cref="Combustibility"/>. Visual scale only. Default 0.5.</summary>
		public static float CombustibilityFullKg = 0.5f;

		/// <summary>Below this a burn is not started, kg. Keeps a cell from issuing draws for
		/// micrograms. Default 1e-4.</summary>
		public static float MinBurnKg = 1e-4f;

		/// <summary>Oxygen flood depth handed to <see cref="Combustion.BurnAt"/>. Default 3: two
		/// flood steps from the fuel cell, so the diagonal oxygen the ignition test counts is oxygen
		/// the burn can draw (depth 2 reaches only the orthogonal four; an early test returned
		/// fuel from burns that found their oxygen diagonal).</summary>
		public static byte OxygenRadius = 3;

		/// <summary>
		/// Whether every OTHER lit <see cref="Combustion.BurnAt"/> burn -- a campfire, a furnace, any
		/// mod's fire -- sparks its cell (so the fuel gas around it). Stationeers' burning things
		/// spark their atmosphere too. Default true. Ignition's own burns spread by
		/// the orthogonal rule instead and are not counted here.
		/// </summary>
		public static bool SparkFromBurns = true;

		/// <summary>
		/// Whether a PREMIXED cell -- fuel and oxidiser in one mixed cell -- burns its whole
		/// reactable mix in one step instead of at Stationeers' curved rate. Default true.
		///
		/// A deliberate change from Stationeers for premixed cells: at its rate, premixed flames
		/// burn far too long in ONI. Stationeers burns at most a fifth of the reactable mix
		/// per 0.5 s tick, slower the hotter it gets, so a hot premixed pocket decays over tens of
		/// seconds; real premixed gas deflagrates. Fuel beside oxidiser (a diffusion flame, e.g. a
		/// burner at a vent) keeps the Stationeers rate.
		/// </summary>
		public static bool PremixedFlashes = true;

		/// <summary>
		/// Whether a cell sparks its orthogonal neighbours the step its fuel draw is ISSUED, instead
		/// of the step its burn result comes back from the sim (about three steps later). Default
		/// true: one hop per Sim200ms step, each hop reaching a 3x3, so a front crosses about ten
		/// cells a second.
		///
		/// A deliberate change from Stationeers: at its pace a flame front takes far too long to
		/// propagate in ONI. Stationeers' <c>Atmosphere.GiveAtmospheresMixInWorld</c> marks
		/// an inflamed atmosphere's mix neighbours <c>Sparked</c> and they burn on the next 0.5 s
		/// atmos tick: one cell per tick, about two cells a second -- what the result-driven path
		/// gave here (1.87 cells/s live). A draw the sim later returns unburned still sparked its
		/// neighbours; they light only if they have fuel and oxidiser themselves.
		/// </summary>
		public static bool SpreadAtDraw = true;

		/// <summary>
		/// Whether steps run. False holds every fire where it is: no new draws, waiting sparks are
		/// dropped, burns already in flight still complete. A rig closing its books, or a mod that
		/// wants fire off for a while. Default true.
		/// </summary>
		public static bool Enabled = true;

		/// <summary>One fuel gas's auto-ignition row.</summary>
		public struct AutoIgnitionRow
		{
			/// <summary>The fuel GAS.</summary>
			public SimHashes Fuel;

			/// <summary>It ignites on its own ABOVE this, K (strict, as Stationeers' <c>&gt;</c>).</summary>
			public float AutoIgnitionK;

			/// <summary>The least fuel a cell must hold to burn at all, kg (Stationeers' one mole,
			/// converted by the registering mod).</summary>
			public float MinKg;
		}

		/// <summary>An ignition: a cell's first lit burn after a step it did not burn in.</summary>
		public struct IgnitionEvent
		{
			public int Cell;
			public SimHashes Fuel;

			/// <summary>True when it caught by temperature alone, false when it was sparked.</summary>
			public bool Auto;

			/// <summary>The cell's temperature when its draw was issued, K.</summary>
			public float TemperatureK;
		}

		private static readonly Dictionary<SimHashes, AutoIgnitionRow> rows =
			new Dictionary<SimHashes, AutoIgnitionRow>();
		private static readonly Dictionary<SimHashes, float> oxidisers =
			new Dictionary<SimHashes, float>();

		// Per element index, rebuilt when the table or the element list changes.
		private static float[] autoK = new float[0];
		private static float[] minKg = new float[0];
		private static float[] oxidiserWeight = new float[0];
		private static bool[] isFuelGas = new bool[0];
		private static bool lookupDirty = true;

		// Sparks thrown since the last step (by sources and by this tick's burns), consumed by it.
		private static readonly HashSet<int> sparkedNext = new HashSet<int>();
		// Cells whose burn came back lit since the last step: they spark their neighbours.
		private static readonly HashSet<int> litSinceStep = new HashSet<int>();
		// Each cell's step of its last lit burn. A burn's result lands about two steps after its draw
		// (the fuel draw, then the oxygen draw, each a frame), so "burning" is "lit within
		// BurningWindowSteps", not "lit last step" -- the first live run with mixtures counted every
		// one of its 583 draws as a fresh ignition under the one-step rule.
		private static readonly Dictionary<int, long> lastLitStep = new Dictionary<int, long>();
		private static readonly List<int> staleLit = new List<int>();
		private static long stepIndex;
		private const int BurningWindowSteps = 4;
		private static int burningCount;
		private static readonly HashSet<int> burningNow = new HashSet<int>();
		// Cells with a fuel draw or burn in flight.
		private static readonly HashSet<int> inFlight = new HashSet<int>();
		// Candidates this step that were sparked (by a source or a burning neighbour), as opposed
		// to found hot by the auto-ignition scan. Labels the Ignited event only.
		private static readonly HashSet<int> sparkedSet = new HashSet<int>();
		private static readonly List<int> candidates = new List<int>();
		private static readonly HashSet<int> candidateSet = new HashSet<int>();

		private static bool installed;
		private static int streamIdx = -1;
		private static long subscribedAtTick = -1;
		private static bool strideWarned;
		private static float lastStepTime = -1f;
		private static Game owner;
		private static Action<global::Sim.MassConsumedCallback, object> drawnCallback;

		private sealed class Draw
		{
			public int Cell;
			public SimHashes Fuel;
			public bool Auto;
			public float TemperatureK;
		}

		/// <summary>
		/// Raised for every <see cref="Spark"/> call, with the cell and its
		/// <see cref="Combustibility"/> -- for a visual's spark burst. Spread between burning cells
		/// does not raise it. A handler that throws is logged. Game thread.
		/// </summary>
		public static event Action<int, float> Sparked;

		/// <summary>Raised when a cell's burn comes back lit and the cell was not burning the step
		/// before. A handler that throws is logged. Game thread.</summary>
		public static event Action<IgnitionEvent> Ignited;

		/// <summary>Whether <see cref="Install"/> has run.</summary>
		public static bool Installed
		{
			get { return installed; }
		}

		/// <summary>Where the last step's auto-ignition candidates came from.</summary>
		public static IgnitionScanSource ScanSource { get; private set; }

		/// <summary>Cells with a lit burn in the last few steps (a burn's result lands about two
		/// steps after it starts).</summary>
		public static int BurningCells
		{
			get { return burningCount; }
		}

		/// <summary>Fuel draws in flight.</summary>
		public static int PendingDraws
		{
			get { return inFlight.Count; }
		}

		/// <summary>Every <see cref="Spark"/> call since <see cref="ResetTotals"/>.</summary>
		public static long Sparks { get; private set; }

		/// <summary><see cref="Ignited"/> events since <see cref="ResetTotals"/>.</summary>
		public static long Ignitions { get; private set; }

		/// <summary>Fuel draws issued since <see cref="ResetTotals"/>.</summary>
		public static long DrawsIssued { get; private set; }

		/// <summary>Fuel taken out of the world to burn, kg, since <see cref="ResetTotals"/>.</summary>
		public static double FuelDrawnKg { get; private set; }

		/// <summary>Drawn fuel put back because its burn went out, kg.</summary>
		public static double FuelReturnedKg { get; private set; }

		/// <summary>Returned fuel sent to a neighbouring gas cell because the draw's own cell had
		/// turned liquid or solid while the draw was in flight.</summary>
		public static long ReturnsRedirected { get; private set; }

		/// <summary>Returned fuel with no gas or vacuum cell within two of its draw: sent to the
		/// draw's cell anyway, where the sim may delete it. Should stay 0.</summary>
		public static long ReturnsBlocked { get; private set; }

		/// <summary>Cells the last step considered (sparked, spread and auto together).</summary>
		public static int LastCandidates { get; private set; }

		/// <summary>Auto-ignition candidates the last step saw.</summary>
		public static int LastAutoCandidates { get; private set; }

		/// <summary>Fuel draws issued against a mixed (promoted) cell's fuel species, since
		/// <see cref="ResetTotals"/>.</summary>
		public static long MixtureBurns { get; private set; }

		/// <summary><c>sim.autoignition</c> records the sim dropped for want of room.</summary>
		public static long DroppedRecords { get; private set; }

		/// <summary>
		/// Arm ignition. Installs <see cref="Combustion"/> (which it burns through) and the per-tick
		/// binder, and pushes the auto-ignition table to the sim at every opening. Idempotent; call
		/// from a mod's OnLoad with its Harmony instance.
		/// </summary>
		public static void Install(Harmony harmony)
		{
			if (installed)
			{
				return;
			}
			Combustion.Install(harmony);
			SimExtRegistrar.Install(harmony);
			SimExtRegistrar.Opening += PushToSim;
			SimExtFrame.Bound += Step;
			Combustion.Burned += OnBurned;
			if (!oxidisers.ContainsKey(SimHashes.Oxygen))
			{
				oxidisers[SimHashes.Oxygen] = 1f;
			}
			installed = true;
		}

		/// <summary>
		/// Add or replace <paramref name="fuel"/>'s auto-ignition row. The fuel must be a GAS with a
		/// <see cref="Combustion"/> row, or it never burns (logged at the first step that meets it).
		/// Pushed to the sim at the next opening, and at once if a sim is running.
		/// </summary>
		public static void SetAutoIgnition(SimHashes fuel, float autoIgnitionK, float minKg)
		{
			if (!(autoIgnitionK > 0f) || float.IsInfinity(autoIgnitionK) || !(minKg >= 0f))
			{
				FrameworkLog.Error("Ignition.SetAutoIgnition(" + fuel + "): needs K > 0 and minKg >= 0");
				return;
			}
			rows[fuel] = new AutoIgnitionRow { Fuel = fuel, AutoIgnitionK = autoIgnitionK, MinKg = minKg };
			lookupDirty = true;
			PushToSim();
		}

		/// <summary>
		/// Mark <paramref name="element"/> as an oxidiser with weight <paramref name="weight"/>
		/// (0 removes it). Oxygen is one at <see cref="Install"/>. <see cref="Combustion"/> burns with
		/// oxygen only, so another oxidiser lets a cell ignite but the burn draws oxygen; a later
		/// slice ranks them.
		/// </summary>
		public static void SetOxidiser(SimHashes element, float weight)
		{
			if (weight > 0f && !float.IsInfinity(weight))
			{
				oxidisers[element] = weight;
			}
			else
			{
				oxidisers.Remove(element);
			}
			lookupDirty = true;
			PushToSim();
		}

		/// <summary>Every auto-ignition row.</summary>
		public static IEnumerable<AutoIgnitionRow> AutoIgnitionRows
		{
			get { return rows.Values; }
		}

		/// <summary><paramref name="fuel"/>'s auto-ignition row, if it has one.</summary>
		public static bool TryGetAutoIgnition(SimHashes fuel, out AutoIgnitionRow row)
		{
			return rows.TryGetValue(fuel, out row);
		}

		/// <summary>
		/// Throw a spark at <paramref name="cell"/>: on the next step, every fuel-gas cell in its 3x3
		/// with an oxidiser beside it burns. One step's life, as Stationeers' flag.
		/// <paramref name="source"/> is for logs and handlers; not interpreted.
		/// </summary>
		public static void Spark(int cell, string source = null)
		{
			if (!Grid.IsValidCell(cell))
			{
				return;
			}
			CheckOwner();
			sparkedNext.Add(cell);
			Sparks++;
			Action<int, float> h = Sparked;
			if (h == null)
			{
				return;
			}
			try
			{
				h(cell, Combustibility(cell));
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Ignition: a Sparked handler threw (source " + source + "): " + e);
			}
		}

		/// <summary>Whether <paramref name="cell"/> has a spark waiting for the next step.</summary>
		public static bool IsSparked(int cell)
		{
			CheckOwner();
			return sparkedNext.Contains(cell);
		}

		/// <summary>Whether <paramref name="cell"/> had a lit burn in the last few steps.</summary>
		public static bool IsBurning(int cell)
		{
			CheckOwner();
			long at;
			return lastLitStep.TryGetValue(cell, out at) && stepIndex - at <= BurningWindowSteps;
		}

		/// <summary>
		/// How close the air around <paramref name="cell"/> is to a flash, 0..1: in its 5x5, the
		/// fuel gas that has oxygen to burn with, <c>min(fuel, oxygen / need)</c> for the most
		/// plentiful fuel, over <see cref="CombustibilityFullKg"/>. What a visual scales its sparks
		/// by; the burn itself never reads it.
		/// </summary>
		public static float Combustibility(int cell)
		{
			if (!Grid.IsValidCell(cell))
			{
				return 0f;
			}
			EnsureLookup();
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			float oxygen = 0f;
			float bestFuel = 0f;
			int bestIdx = -1;
			// Totals for the first two fuel elements met; a third in one 5x5 is ignored. Two is
			// already rare, and a per-call map is not worth it for a visual.
			int idxA = -1, idxB = -1;
			float kgA = 0f, kgB = 0f;
			for (int dy = -2; dy <= 2; dy++)
			{
				for (int dx = -2; dx <= 2; dx++)
				{
					int c = Grid.XYToCell(x + dx, y + dy);
					if (!Grid.IsValidCell(c))
					{
						continue;
					}
					if (Grid.Solid[c])
					{
						continue;
					}
					oxygen += OxidiserAt(c);
					int e;
					float m;
					bool unusedMixed;
					if (FuelAt(c, out e, out m, out unusedMixed) || (e >= 0 && m > 0f))
					{
						if (idxA < 0 || idxA == e)
						{
							idxA = e;
							kgA += m;
						}
						else if (idxB < 0 || idxB == e)
						{
							idxB = e;
							kgB += m;
						}
					}
				}
			}
			if (idxA >= 0)
			{
				bestIdx = kgB > kgA ? idxB : idxA;
				bestFuel = Mathf.Max(kgA, kgB);
			}
			if (bestIdx < 0 || !(oxygen > 0f))
			{
				return 0f;
			}
			float need = Combustion.OxygenNeededKg(ElementLoader.elements[bestIdx].id, 1f);
			float reactable = need > 0f ? Mathf.Min(bestFuel, oxygen / need) : bestFuel;
			float full = CombustibilityFullKg > 0f ? CombustibilityFullKg : 0.5f;
			return Mathf.Clamp01(reactable / full);
		}

		/// <summary>
		/// Stationeers' <c>GetCombustionMultiplierCurved</c> at <paramref name="temperatureK"/>: the
		/// fraction of the reactable mix that burns in one 0.5 s Stationeers tick, 0..0.2.
		/// </summary>
		public static float RatePerStationeersTick(float temperatureK)
		{
			double x = temperatureK + 273.15;
			if (!(x > 0.0))
			{
				return 0.2f;
			}
			double r = 0.05 + 1.0 / Math.Pow(0.002 * x, 1.6);
			return (float)(Math.Max(0.0, Math.Min(1.0, r)) / 5.0);
		}

		/// <summary><see cref="RatePerStationeersTick"/> compounded over
		/// <paramref name="seconds"/> of game time.</summary>
		public static float FractionOver(float temperatureK, float seconds)
		{
			if (!(seconds > 0f))
			{
				return 0f;
			}
			float r = RatePerStationeersTick(temperatureK);
			return 1f - Mathf.Pow(1f - r, seconds / StationeersTickSeconds);
		}

		/// <summary>Zero the counters, for a rig starting its window.</summary>
		public static void ResetTotals()
		{
			Sparks = 0;
			Ignitions = 0;
			DrawsIssued = 0;
			FuelDrawnKg = 0.0;
			FuelReturnedKg = 0.0;
			ReturnsRedirected = 0;
			ReturnsBlocked = 0;
			MixtureBurns = 0;
			DroppedRecords = 0;
		}

		// ------------------------------------------------------------------------------- the step

		private static void Step()
		{
			if (Game.Instance == null || GameClock.Instance == null)
			{
				return;
			}
			CheckOwner();
			if (!Enabled)
			{
				sparkedNext.Clear();
				litSinceStep.Clear();
				lastLitStep.Clear();
				burningCount = 0;
				lastStepTime = -1f;
				return;
			}
			EnsureLookup();
			float now = GameClock.Instance.GetTime();
			float dt = lastStepTime < 0f ? 0.2f : now - lastStepTime;
			lastStepTime = now;
			if (!(dt > 0f))
			{
				return;
			}
			dt = Mathf.Min(dt, 1f);

			// The burns that came back lit since the last step become this step's burning set and
			// spark their orthogonal neighbours.
			burningNow.Clear();
			foreach (int c in litSinceStep)
			{
				burningNow.Add(c);
			}
			litSinceStep.Clear();

			candidates.Clear();
			candidateSet.Clear();

			foreach (int c in burningNow)
			{
				// The orthogonal neighbours are sparked; a spark reaches its 3x3. Together that is
				// the 5x5 less its corners.
				SparkReach(Grid.CellAbove(c));
				SparkReach(Grid.CellBelow(c));
				SparkReach(Grid.CellLeft(c));
				SparkReach(Grid.CellRight(c));
			}
			foreach (int s in sparkedNext)
			{
				SparkReach(s);
			}
			sparkedNext.Clear();

			sparkedSet.Clear();
			for (int i = 0; i < candidates.Count; i++)
			{
				sparkedSet.Add(candidates[i]);
			}
			CollectAutoIgnition();
			candidates.Sort();
			LastCandidates = candidates.Count;

			for (int i = 0; i < candidates.Count; i++)
			{
				TryBurn(candidates[i], dt);
			}

			stepIndex++;
			staleLit.Clear();
			foreach (KeyValuePair<int, long> kv in lastLitStep)
			{
				if (stepIndex - kv.Value > BurningWindowSteps)
				{
					staleLit.Add(kv.Key);
				}
			}
			for (int i = 0; i < staleLit.Count; i++)
			{
				lastLitStep.Remove(staleLit[i]);
			}
			burningCount = lastLitStep.Count;
		}

		private static void SparkReach(int cell)
		{
			if (!Grid.IsValidCell(cell))
			{
				return;
			}
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			for (int dy = -1; dy <= 1; dy++)
			{
				for (int dx = -1; dx <= 1; dx++)
				{
					AddCandidate(Grid.XYToCell(x + dx, y + dy));
				}
			}
		}

		private static void AddCandidate(int cell)
		{
			if (Grid.IsValidCell(cell) && candidateSet.Add(cell))
			{
				candidates.Add(cell);
			}
		}

		private static void CollectAutoIgnition()
		{
			LastAutoCandidates = 0;
			if (rows.Count == 0)
			{
				return;
			}
			if (TryNativeCandidates())
			{
				ScanSource = IgnitionScanSource.Native;
				return;
			}
			ScanSource = IgnitionScanSource.Managed;
			int n = Grid.CellCount;
			for (int c = 0; c < n; c++)
			{
				int e = Grid.ElementIdx[c];
				if (e >= isFuelGas.Length || !isFuelGas[e])
				{
					continue;
				}
				float m = Grid.Mass[c];
				if (!(m > 0f) || m < minKg[e] || !(Grid.Temperature[c] > autoK[e]))
				{
					continue;
				}
				AddCandidate(c);
				LastAutoCandidates++;
			}
		}

		private static bool TryNativeCandidates()
		{
			if (streamIdx < 0)
			{
				streamIdx = SimExtEventStreams.Find(AutoIgnitionStream);
				if (streamIdx < 0)
				{
					return false;
				}
			}
			SimExtFrame.PublishedStream stream;
			if (!SimExtFrame.TryGetStream(AutoIgnitionStream, out stream))
			{
				// Subscription lands two binds later, and a re-initialised sim forgets it. Until the
				// stream shows up, the managed walk covers the gap.
				if (subscribedAtTick < 0 || SimExtFrame.TickId - subscribedAtTick > 4)
				{
					SimExtEventStreams.Subscribe(streamIdx, true);
					subscribedAtTick = SimExtFrame.TickId;
				}
				return false;
			}
			if (!stream.IsCurrent)
			{
				// Bound but no record table this frame (a frame that ran no substep). Nothing new
				// can be hot that was not hot a frame ago, and it burned then.
				return true;
			}
			if (stream.Stride != RecordBytes)
			{
				if (!strideWarned)
				{
					strideWarned = true;
					FrameworkLog.Error("Ignition: " + AutoIgnitionStream + " has stride " + stream.Stride
						+ ", expected " + RecordBytes + ". Falling back to the managed scan.");
				}
				return false;
			}
			DroppedRecords += stream.Dropped;
			for (int i = 0; i < stream.Count; i++)
			{
				int o = i * RecordBytes;
				int cell = Marshal.ReadInt32(stream.Data, o);
				if (!Grid.IsValidCell(cell))
				{
					continue;
				}
				AddCandidate(cell);
				LastAutoCandidates++;
			}
			return true;
		}

		private static void TryBurn(int cell, float dt)
		{
			if (inFlight.Contains(cell) || Grid.Solid[cell])
			{
				return;
			}
			int e;
			float fuelKg;
			bool mixed;
			if (!FuelAt(cell, out e, out fuelKg, out mixed))
			{
				return;
			}
			float oxygen = OxygenAround(cell);
			if (!(oxygen > 0f))
			{
				return;
			}
			SimHashes fuel = ElementLoader.elements[e].id;
			float need = Combustion.OxygenNeededKg(fuel, 1f);
			float reactable = need > 0f ? Mathf.Min(fuelKg, oxygen / need) : fuelKg;
			float t = Grid.Temperature[cell];
			// PREMIXED FLASHES (a deliberate change from Stationeers): a cell holding fuel and
			// oxidiser together burns its whole reactable mix this step. Fuel that only touches
			// oxidiser next door keeps Stationeers' curve -- a steady burner flame.
			bool premixed = mixed && OxidiserInMixture(cell) > 0f;
			float kg = premixed && PremixedFlashes ? reactable : reactable * FractionOver(t, dt);
			if (!(kg >= MinBurnKg))
			{
				return;
			}
			if (drawnCallback == null)
			{
				drawnCallback = OnFuelDrawn;
			}
			var draw = new Draw { Cell = cell, Fuel = fuel, Auto = !sparkedSet.Contains(cell),
				TemperatureK = t };
			var handle = Game.Instance.massConsumedCallbackManager.Add(drawnCallback, draw, "Ignition");
			inFlight.Add(cell);
			DrawsIssued++;
			if (mixed)
			{
				MixtureBurns++;
			}
			SimMessages.ConsumeMass(cell, fuel, kg, 1, handle.index);
			if (SpreadAtDraw && SparkFromBurns)
			{
				// Sparked next step; each reaches its 3x3 (see SpreadAtDraw).
				sparkedNext.Add(Grid.CellAbove(cell));
				sparkedNext.Add(Grid.CellBelow(cell));
				sparkedNext.Add(Grid.CellLeft(cell));
				sparkedNext.Add(Grid.CellRight(cell));
			}
		}

		private static float OxygenAround(int cell)
		{
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			float sum = 0f;
			for (int dy = -1; dy <= 1; dy++)
			{
				for (int dx = -1; dx <= 1; dx++)
				{
					if (dx == 0 && dy == 0)
					{
						continue;
					}
					int c = Grid.XYToCell(x + dx, y + dy);
					if (!Grid.IsValidCell(c))
					{
						continue;
					}
					sum += OxidiserAt(c);
				}
			}
			// Stationeers' own case: oxidiser in the same atmosphere.
			return sum + OxidiserInMixture(cell);
		}

		private static readonly ushort[] species = new ushort[GasMixtureFacade.MaxSpeciesPerCell];
		private static readonly float[] speciesKg = new float[GasMixtureFacade.MaxSpeciesPerCell];

		// The cell's burnable fuel: its most plentiful fuel-gas species if it is a mixture, else its
		// element; at or over that fuel's minimum.
		private static bool FuelAt(int cell, out int fuelIdx, out float fuelKg, out bool mixed)
		{
			fuelIdx = -1;
			fuelKg = 0f;
			int n = GasMixtureFacade.ReadComposition(cell, species, speciesKg);
			mixed = n > 0;
			if (mixed)
			{
				for (int i = 0; i < n; i++)
				{
					int s = species[i];
					if (s < isFuelGas.Length && isFuelGas[s] && speciesKg[i] > fuelKg)
					{
						fuelIdx = s;
						fuelKg = speciesKg[i];
					}
				}
			}
			else
			{
				int e = Grid.ElementIdx[cell];
				if (e < isFuelGas.Length && isFuelGas[e])
				{
					fuelIdx = e;
					fuelKg = Grid.Mass[cell];
				}
			}
			return fuelIdx >= 0 && fuelKg > 0f && fuelKg >= minKg[fuelIdx];
		}

		// Oxidiser mass in a cell: its mixture's oxidiser species, or its element.
		private static float OxidiserAt(int cell)
		{
			int n = GasMixtureFacade.ReadComposition(cell, species, speciesKg);
			if (n > 0)
			{
				float sum = 0f;
				for (int i = 0; i < n; i++)
				{
					int s = species[i];
					if (s < oxidiserWeight.Length && oxidiserWeight[s] > 0f)
					{
						sum += speciesKg[i];
					}
				}
				return sum;
			}
			int e = Grid.ElementIdx[cell];
			return e < oxidiserWeight.Length && oxidiserWeight[e] > 0f ? Grid.Mass[cell] : 0f;
		}

		private static float OxidiserInMixture(int cell)
		{
			return GasMixtureFacade.ReadComposition(cell, species, speciesKg) > 0 ? OxidiserAt(cell) : 0f;
		}

		private static void OnFuelDrawn(global::Sim.MassConsumedCallback cb, object data)
		{
			var draw = data as Draw;
			if (draw == null)
			{
				return;
			}
			if (!ReferenceEquals(owner, Game.Instance))
			{
				return;
			}
			float drawn = cb.mass > 0f ? cb.mass : 0f;
			if (!(drawn > 0f))
			{
				inFlight.Remove(draw.Cell);
				return;
			}
			FuelDrawnKg += drawn;
			float t = cb.temperature > 0f ? cb.temperature : draw.TemperatureK;
			bool sent = Combustion.BurnAt(draw.Cell, draw.Fuel, drawn, t, OxygenRadius, r =>
			{
				inFlight.Remove(draw.Cell);
				if (r.Extinguished)
				{
					Return(draw.Cell, draw.Fuel, drawn, t);
					return;
				}
				litSinceStep.Add(draw.Cell);
				bool fresh = !lastLitStep.ContainsKey(draw.Cell);
				lastLitStep[draw.Cell] = stepIndex;
				if (fresh)
				{
					Ignitions++;
					RaiseIgnited(new IgnitionEvent
					{
						Cell = draw.Cell,
						Fuel = draw.Fuel,
						Auto = draw.Auto,
						TemperatureK = draw.TemperatureK,
					});
				}
			});
			if (!sent)
			{
				inFlight.Remove(draw.Cell);
				Return(draw.Cell, draw.Fuel, drawn, t);
			}
		}

		// Combustion raises Burned before a burn's own callback, so one of Ignition's burns still
		// has its cell in flight here and is told apart by that.
		private static void OnBurned(int cell, BurnResult r)
		{
			if (!SparkFromBurns || r.Extinguished || inFlight.Contains(cell) || !Grid.IsValidCell(cell))
			{
				return;
			}
			CheckOwner();
			sparkedNext.Add(cell);
		}

		private static void Return(int cell, SimHashes fuel, float kg, float temperatureK)
		{
			FuelReturnedKg += kg;
			// The cell the fuel was drawn from may have turned liquid (or solid) while the draw was
			// in flight -- DOUSE floods a burning box. A gas added into a liquid cell that cannot
			// displace it is deleted by the sim (AddIntoBlockedCell), so the fuel goes back into
			// the nearest gas or vacuum cell instead, upward first.
			int target = ReturnCell(cell);
			if (target < 0)
			{
				ReturnsBlocked++;
				target = cell;
			}
			else if (target != cell)
			{
				ReturnsRedirected++;
			}
			SimMessages.AddRemoveSubstance(target, fuel, CellEventLogger.Instance.ExhaustSimUpdate, kg,
				temperatureK, byte.MaxValue, 0);
		}

		// Shared with Combustion, whose products and refunded oxygen are gas adds too.
		internal static bool TakesGas(int c)
		{
			return Grid.IsValidCell(c) && !Grid.Solid[c] && !Grid.IsLiquid(c);
		}

		// The draw's own cell if it still takes gas; else the nearest cell within two that does,
		// rows above before the row and the rows below; -1 if none.
		internal static int ReturnCell(int cell)
		{
			if (TakesGas(cell))
			{
				return cell;
			}
			int x, y;
			Grid.CellToXY(cell, out x, out y);
			for (int r = 1; r <= 2; r++)
			{
				for (int dy = r; dy >= -r; dy--)
				{
					for (int dx = -r; dx <= r; dx++)
					{
						if (System.Math.Max(System.Math.Abs(dx), System.Math.Abs(dy)) != r)
						{
							continue;
						}
						int c = Grid.XYToCell(x + dx, y + dy);
						if (TakesGas(c))
						{
							return c;
						}
					}
				}
			}
			return -1;
		}

		private static void RaiseIgnited(IgnitionEvent ev)
		{
			Action<IgnitionEvent> h = Ignited;
			if (h == null)
			{
				return;
			}
			try
			{
				h(ev);
			}
			catch (Exception e)
			{
				FrameworkLog.Error("Ignition: an Ignited handler threw: " + e);
			}
		}

		// ------------------------------------------------------------------------- table + sim push

		private static void EnsureLookup()
		{
			int n = ElementLoader.elements != null ? ElementLoader.elements.Count : 0;
			if (!lookupDirty && isFuelGas.Length == n)
			{
				return;
			}
			autoK = new float[n];
			minKg = new float[n];
			oxidiserWeight = new float[n];
			isFuelGas = new bool[n];
			for (int i = 0; i < n; i++)
			{
				Element el = ElementLoader.elements[i];
				AutoIgnitionRow row;
				if (rows.TryGetValue(el.id, out row))
				{
					CombustionFuel unused;
					if (!el.IsGas || !Combustion.TryGet(el.id, out unused))
					{
						FrameworkLog.Warn("Ignition: " + el.id + " has an auto-ignition row but is "
							+ (el.IsGas ? "not a Combustion fuel" : "not a gas") + "; it will not burn");
					}
					else
					{
						isFuelGas[i] = true;
						autoK[i] = row.AutoIgnitionK;
						minKg[i] = row.MinKg;
					}
				}
				float w;
				if (oxidisers.TryGetValue(el.id, out w))
				{
					oxidiserWeight[i] = w;
				}
			}
			lookupDirty = false;
		}

		private static void PushToSim()
		{
			int k = SimExtElementAttributes.Find(AutoIgnitionKAttribute);
			int m = SimExtElementAttributes.Find(AutoIgnitionMinKgAttribute);
			int o = SimExtElementAttributes.Find(OxidiserAttribute);
			if (k < 0 || m < 0 || o < 0)
			{
				// An older SimDLL, or no sim yet. The managed scan covers the first case; the
				// opening push covers the second.
				return;
			}
			foreach (AutoIgnitionRow row in rows.Values)
			{
				SimExtElementAttributes.SetFloat(k, row.Fuel, row.AutoIgnitionK);
				SimExtElementAttributes.SetFloat(m, row.Fuel, row.MinKg);
			}
			foreach (KeyValuePair<SimHashes, float> kv in oxidisers)
			{
				SimExtElementAttributes.SetFloat(o, kv.Key, kv.Value);
			}
		}

		// A new Game is a new world: no spark, fire or draw crosses into it.
		private static void CheckOwner()
		{
			if (ReferenceEquals(owner, Game.Instance))
			{
				return;
			}
			owner = Game.Instance;
			sparkedNext.Clear();
			litSinceStep.Clear();
			lastLitStep.Clear();
			burningCount = 0;
			burningNow.Clear();
			inFlight.Clear();
			lastStepTime = -1f;
			subscribedAtTick = -1;
			streamIdx = -1;
		}
	}
}
