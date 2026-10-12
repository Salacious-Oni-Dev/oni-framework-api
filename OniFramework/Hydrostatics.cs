using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// One liquid cell as <see cref="Hydrostatics.TryProbe"/> reads it.
	/// </summary>
	public struct HydroProbe
	{
		/// <summary>Gauge pressure at the cell's FLOOR, Pa: standard gravity times the liquid mass
		/// resting on that floor, the cell's own included. A full water cell under three more reads
		/// 4 x 1000 x 9.81. No gas term: this model puts the pressure on a free surface at 0, so
		/// add the gas pressure above the surface yourself where it matters.</summary>
		public float PressurePa;
		/// <summary>The segment's free-surface height in game rows: the top cell's row plus its
		/// fill, min(mass / maxMass, 1). Compare with <c>Grid.CellToXY(cell).y</c>; the surface of
		/// a full top cell in row 40 reads 41.0.</summary>
		public float SurfaceLevel;
		/// <summary>True when the segment's full top cell sits under a solid or a
		/// liquid-impermeable cell. With the implicit solver
		/// (<see cref="SimTunable.HydroSolver"/> 1, the default) its pressure is built down from the
		/// top pressure the solve found, so <see cref="PressurePa"/> includes it; with the solver
		/// at 0 (H1) the body is held rigid and reads as if it were free.</summary>
		public bool Confined;
		/// <summary>Cells in the segment (one vertical run of liquid), its top included.</summary>
		public int SegmentCells;
		/// <summary>The TOTAL pressure at the cell's CENTRE, Pa: the gas pressure capping the
		/// column (pooled over the gas above it) plus gravity times every kilogram of solution
		/// above the centre, dissolved gas included. The sim computes it with the same helper its
		/// effervescence pass reads, so this is the pressure that decides whether the cell fizzes.
		/// A confined column (<see cref="Cap"/> Confined) reads
		/// <see cref="SimTunable.HydroReferencePa"/> plus its segment's solved top pressure as its
		/// surface term; on an older DLL or with the solver at 0 its
		/// surface term is 0.</summary>
		public float LocalPa;
		/// <summary>What capped the column <see cref="LocalPa"/> was read under.</summary>
		public HydroCap Cap;
	}

	/// <summary>What caps a liquid column, for <see cref="HydroProbe.LocalPa"/>
	/// (<c>ONI_FIZZ_CAP_*</c> in the SimDLL's C header).</summary>
	public enum HydroCap
	{
		/// <summary>Gas rests on the surface; the reading pools the gas column above it.</summary>
		Gas = 0,
		/// <summary>The cell above holds no gas (a gap the liquid just left); the reading is its
		/// neighbours' gas, the highest of the column above, left and right.</summary>
		Borrowed = 1,
		/// <summary>Real vacuum above: the surface reads 0 Pa.</summary>
		Vacuum = 2,
		/// <summary>A solid sits on the column. With the implicit solver its surface term is the
		/// reference pressure plus the solved top pressure (H2); otherwise 0.</summary>
		Confined = 3,
	}

	/// <summary>
	/// L2 LIQUID HYDROSTATICS: incompressible liquid with depth pressure, the SimDLL's
	/// <c>StepHydrostatic</c> (phases H1, H2 and H3). The public face of it.
	///
	/// PHASE H2: each connected body is levelled by ONE implicit solve per
	/// substep instead of H1's neighbour-to-neighbour relay, so a pool levels in seconds at any
	/// depth and never overshoots; a body under a ceiling transmits head (a U-tube under rock
	/// levels); a siphon flows, and breaks past about 10.3 m of water
	/// (<see cref="SimTunable.HydroReferencePa"/>); a sealed full body turns overfill into
	/// pressure through <see cref="SimTunable.HydroBulkModulus"/>. <see cref="ConfigureSolver"/>
	/// sets those rows; <see cref="SimTunable.HydroSolver"/> 0 restores H1.
	///
	/// WHAT THE MODE DOES. With it on, a liquid cell holds at most its element's
	/// <c>maxMass</c>, and every cell's floor carries the weight of the liquid above it,
	/// P = g * sum(m). Two bodies of the same liquid joined below their surfaces push
	/// through every face they share by the pressure difference at that height, so
	/// communicating vessels level, a siphon-free U-tube balances and a dam holds a real
	/// head. Vanilla instead stores 1% more mass in each cell than in the one above it, and
	/// that compressed mass is its only levelling force. Walls still break, and they break at
	/// the same depth as in vanilla: the break law is handed the head.
	///
	/// OFF BY DEFAULT. Everything is driven by the sim's tunable rows
	/// (<see cref="SimTunable.HydrostaticsEnabled"/> and the four <c>Hydro*</c> rows), not
	/// by a message, so this class is a thin, named wrapper over <see cref="SimTunables"/>.
	/// The rows are not saved, so a save opened without the mod that switched the mode on is
	/// a vanilla save. Set the mode from <see cref="SimExtRegistrar.Opening"/> to have it at
	/// the start of every load; a write with no sim running is
	/// <see cref="SimTunableResult.NoSim"/> and changes nothing.
	///
	/// THE READINGS. <see cref="PressureAtPa"/> reads a copy of the whole field
	/// (<c>SIM_ExtCopyHydroPressure</c>) taken at most <see cref="RefreshSeconds"/> ago, which
	/// is what a per-frame reader such as a vent or a bubble should use. <see cref="TryProbe"/>
	/// asks the sim about one cell directly and also returns the segment's surface and
	/// confinement; it takes the sim's barrier, so it is for a tooltip or a sensor, not a
	/// loop over cells. Both report nothing while the mode is off, never a field frozen at
	/// the moment it was switched off.
	///
	/// STATIONEERS has no depth pressure in world cells: <c>Atmosphere.LiquidPressureOffset</c>
	/// applies only to things and networks. Its liquids level by fill ratio,
	/// <c>EqualizeLiquidsToNeighbours</c>.
	///
	/// Needs the custom SimDLL with H3 (the readers) and the five tunable rows; on an older or
	/// stock DLL <see cref="Available"/> is false, every write returns
	/// <see cref="SimTunableResult.NoSuchTunable"/> or <see cref="SimTunableResult.Unavailable"/>,
	/// and every reading is 0 / false.
	/// </summary>
	public static class Hydrostatics
	{
		/// <summary>The stock tunable values, for a caller that wants to start from them.</summary>
		public const float StockConductance = 0.4516f;
		/// <summary>See <see cref="StockConductance"/>.</summary>
		public const float StockViscosityReference = 125f;
		/// <summary>See <see cref="StockConductance"/>.</summary>
		public const float StockLevelShare = 1f / 3f;
		/// <summary>See <see cref="StockConductance"/>.</summary>
		public const float StockMinFlowKg = 0.001f;
		/// <summary>See <see cref="StockConductance"/>. Water's bulk modulus, Pa.</summary>
		public const float StockBulkModulusPa = 2.2e9f;
		/// <summary>See <see cref="StockConductance"/>. One atmosphere, Pa.</summary>
		public const float StockReferencePa = 101325f;

		/// <summary>How old the copy <see cref="PressureAtPa"/> reads may be, in real seconds, before
		/// the next read refreshes it. 0.2 s is one sim tick at normal speed.</summary>
		public static float RefreshSeconds = 0.2f;

		private static float[] field;
		private static float fieldTakenAt = float.NegativeInfinity;
		private static bool readersMissing;
		private static bool readersChecked;
		private static bool warnedMissing;

		// ------------------------------------------------------------------ state

		/// <summary>
		/// True when the loaded SimDLL has the H3 readers and the <see cref="SimTunable.HydrostaticsEnabled"/>
		/// row. Says nothing about whether the mode is on; see <see cref="Enabled"/>.
		/// </summary>
		public static bool Available
		{
			get { return !ReadersMissing() && SimTunables.IsKnown(SimTunable.HydrostaticsEnabled); }
		}

		/// <summary>The live value of <see cref="SimTunable.HydrostaticsEnabled"/>: true while
		/// the sim is running L2. False on a DLL without the row.</summary>
		public static bool Enabled
		{
			get { return SimTunables.GetInt(SimTunable.HydrostaticsEnabled, 0) != 0; }
		}

		// ------------------------------------------------------------------ switching

		/// <summary>Switches L2 on. See the class remarks for when a write can land.</summary>
		public static SimTunableResult Enable(ExtOwner owner)
		{
			Invalidate();
			return SimTunables.Set(SimTunable.HydrostaticsEnabled, 1, owner);
		}

		/// <summary>Switches L2 off: the next substep runs vanilla's liquid flow.</summary>
		public static SimTunableResult Disable(ExtOwner owner)
		{
			Invalidate();
			return SimTunables.Set(SimTunable.HydrostaticsEnabled, 0, owner);
		}

		/// <summary>
		/// Sets the four flow rows in one call; a null leaves that row as it is. Stops at the
		/// first row the sim refuses and returns its result, so a caller learns which value was
		/// wrong (each row's range is in <see cref="SimTunables.TryDescribe"/>); the rows before
		/// it have landed.
		/// </summary>
		/// <param name="conductance">Face conductance, kg per Pa per second at the reference
		/// viscosity (<see cref="SimTunable.HydroConductance"/>). Higher levels faster; the
		/// viscosity cap and the levelling limit still bound it.</param>
		/// <param name="viscosityReference">The element viscosity the conductance is quoted at
		/// (<see cref="SimTunable.HydroViscosityReference"/>); each liquid's conductance scales by
		/// its own viscosity over this.</param>
		/// <param name="levelShare">Share of the mass that would level two segments that one
		/// substep may move between them (<see cref="SimTunable.HydroLevelShare"/>), 0..1.</param>
		/// <param name="minFlowKg">A face transfer smaller than this is dropped
		/// (<see cref="SimTunable.HydroMinFlowKg"/>).</param>
		/// <param name="owner">Who is writing.</param>
		public static SimTunableResult Configure(float? conductance, float? viscosityReference,
			float? levelShare, float? minFlowKg, ExtOwner owner)
		{
			SimTunableResult r = SimTunableResult.Applied;
			if (conductance.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroConductance, conductance.Value, owner)) != SimTunableResult.Applied)
			{
				return r;
			}
			if (viscosityReference.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroViscosityReference, viscosityReference.Value, owner))
					!= SimTunableResult.Applied)
			{
				return r;
			}
			if (levelShare.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroLevelShare, levelShare.Value, owner)) != SimTunableResult.Applied)
			{
				return r;
			}
			if (minFlowKg.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroMinFlowKg, minFlowKg.Value, owner)) != SimTunableResult.Applied)
			{
				return r;
			}
			return r;
		}

		/// <summary>
		/// Sets the phase H2 rows in one call; a null leaves that row as it is.
		/// Stops at the first row the sim refuses and returns its result (an older DLL answers
		/// <see cref="SimTunableResult.NoSuchTunable"/>); the rows before it have landed.
		/// </summary>
		/// <param name="implicitSolver">True (stock) for one implicit solve per connected body;
		/// false for H1's explicit pair relay (<see cref="SimTunable.HydroSolver"/>).</param>
		/// <param name="bulkModulusPa">A sealed full body's stiffness: pressure per unit of
		/// overfill volume over body volume (<see cref="SimTunable.HydroBulkModulus"/>).</param>
		/// <param name="referencePa">The siphon floor (a confined top never reads below minus
		/// this) and the surface term of confined effervescence
		/// (<see cref="SimTunable.HydroReferencePa"/>).</param>
		/// <param name="faceCap">True caps each face transfer at the liquid's viscosity per
		/// substep, as vanilla does (<see cref="SimTunable.HydroFaceCap"/>); stock false.</param>
		/// <param name="owner">Who is writing.</param>
		public static SimTunableResult ConfigureSolver(bool? implicitSolver, float? bulkModulusPa,
			float? referencePa, bool? faceCap, ExtOwner owner)
		{
			SimTunableResult r = SimTunableResult.Applied;
			if (implicitSolver.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroSolver, implicitSolver.Value ? 1 : 0, owner))
					!= SimTunableResult.Applied)
			{
				return r;
			}
			if (bulkModulusPa.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroBulkModulus, bulkModulusPa.Value, owner))
					!= SimTunableResult.Applied)
			{
				return r;
			}
			if (referencePa.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroReferencePa, referencePa.Value, owner))
					!= SimTunableResult.Applied)
			{
				return r;
			}
			if (faceCap.HasValue &&
				(r = SimTunables.Set(SimTunable.HydroFaceCap, faceCap.Value ? 1 : 0, owner))
					!= SimTunableResult.Applied)
			{
				return r;
			}
			return r;
		}

		/// <summary>
		/// Restores every Hydro row, <see cref="SimTunable.HydrostaticsEnabled"/> included, to the
		/// loaded DLL's defaults (off). The newer solver rows are skipped on an older DLL,
		/// which does not have them. Returns the first refusal, or Applied.
		/// </summary>
		public static SimTunableResult ResetToStock(ExtOwner owner)
		{
			Invalidate();
			SimTunable[] rows =
			{
				SimTunable.HydrostaticsEnabled, SimTunable.HydroConductance,
				SimTunable.HydroViscosityReference, SimTunable.HydroLevelShare, SimTunable.HydroMinFlowKg,
				SimTunable.HydroSolver, SimTunable.HydroSolveTolKg, SimTunable.HydroSolveMaxIters,
				SimTunable.HydroBulkModulus, SimTunable.HydroReferencePa, SimTunable.HydroFaceCap,
			};
			foreach (SimTunable row in rows)
			{
				if (row >= SimTunable.HydroSolver && !SimTunables.IsKnown(row))
				{
					continue;
				}
				SimTunableResult r = SimTunables.Reset(row, owner);
				if (r != SimTunableResult.Applied)
				{
					return r;
				}
			}
			return SimTunableResult.Applied;
		}

		// ------------------------------------------------------------------ readings

		/// <summary>
		/// Gauge pressure at the floor of <paramref name="cell"/>, Pa, from the field copy (at most
		/// <see cref="RefreshSeconds"/> old). 0 for a cell that is not liquid, for an invalid cell,
		/// and whenever the mode is off or the DLL lacks the reader. See <see cref="HydroProbe.PressurePa"/>.
		/// </summary>
		public static float PressureAtPa(int cell)
		{
			float pa;
			return TryGetPressure(cell, out pa) ? pa : 0f;
		}

		/// <summary>
		/// <see cref="PressureAtPa"/>, telling "no reading" (mode off, no reader, invalid cell)
		/// apart from a reading of 0 (a cell that is not liquid). True with a reading.
		/// </summary>
		public static bool TryGetPressure(int cell, out float pressurePa)
		{
			pressurePa = 0f;
			if (!Enabled || ReadersMissing())
			{
				return false;
			}
			if (field == null || Time.unscaledTime - fieldTakenAt >= RefreshSeconds)
			{
				if (!Refresh())
				{
					return false;
				}
			}
			if (cell < 0 || cell >= field.Length)
			{
				return false;
			}
			pressurePa = field[cell];
			return true;
		}

		/// <summary>
		/// Takes a fresh copy of the whole field now. False with the mode off, no sim, or no
		/// reader. <see cref="PressureAtPa"/> calls this itself when its copy is stale; call it
		/// directly only to read a substep you have just stepped.
		/// </summary>
		public static unsafe bool Refresh()
		{
			if (ReadersMissing())
			{
				return false;
			}
			try
			{
				int n = SIM_ExtCopyHydroPressure(null, 0);
				if (n <= 0)
				{
					field = null;
					return false;
				}
				if (field == null || field.Length != n)
				{
					field = new float[n];
				}
				fixed (float* p = field)
				{
					if (SIM_ExtCopyHydroPressure(p, n) != n)
					{
						field = null;
						return false;
					}
				}
				fieldTakenAt = Time.unscaledTime;
				return true;
			}
			catch (EntryPointNotFoundException)
			{
				MarkMissing();
				return false;
			}
			catch (DllNotFoundException)
			{
				MarkMissing();
				return false;
			}
		}

		/// <summary>
		/// One cell, asked of the sim directly: pressure, surface and confinement. True and a
		/// filled <paramref name="probe"/> for a cell in a liquid segment the last pass covered;
		/// false for any other cell, with the mode off, or without the reader. Takes the sim's
		/// barrier: one cell at a time, not a loop.
		/// </summary>
		public static unsafe bool TryProbe(int cell, out HydroProbe probe)
		{
			probe = default(HydroProbe);
			if (ReadersMissing())
			{
				return false;
			}
			NativeProbe raw;
			int r;
			try
			{
				r = SIM_ExtHydroProbe(cell, &raw);
			}
			catch (EntryPointNotFoundException)
			{
				MarkMissing();
				return false;
			}
			catch (DllNotFoundException)
			{
				MarkMissing();
				return false;
			}
			if (r != 1)
			{
				return false;
			}
			probe.PressurePa = raw.PressurePa;
			probe.SurfaceLevel = raw.SurfaceLevel;
			probe.Confined = raw.Confined != 0;
			probe.SegmentCells = raw.SegmentCells;
			probe.LocalPa = raw.LocalPa;
			probe.Cap = (HydroCap)raw.CapKind;
			return true;
		}

		// ------------------------------------------------------------------ census

		/// <summary>
		/// The sim's L2 census (<c>SIM_DebugHydrostaticCensus</c>). The first six are cumulative
		/// since the sim started; the next four describe the most recent region pass. The six
		/// after those are phase H2's and read 0 on an older DLL.
		/// </summary>
		public struct Census
		{
			/// <summary>Hydrostatic passes run (one per region per substep).</summary>
			public double Passes;
			/// <summary>Same-liquid faces that moved mass.</summary>
			public double FaceMoves;
			/// <summary>Kilograms moved across those faces.</summary>
			public double FluxKg;
			/// <summary>Kilograms of overfill the column step pushed up toward the surface.</summary>
			public double PushUpKg;
			/// <summary>Kilograms the column step pulled down to refill a drained cell.</summary>
			public double PullDownKg;
			/// <summary>Kilojoules the grid gained across the transfers (float rounding; the
			/// energy ledger's mover row is charged the same).</summary>
			public double EnergyResidualKJ;
			/// <summary>Vertical liquid runs in the last pass.</summary>
			public double Segments;
			/// <summary>Of those, runs whose full top cell is under a solid or liquid-impermeable cell.</summary>
			public double Confined;
			/// <summary>Mass above maxMass left in the region after the last pass, kg.</summary>
			public double OverfillHeldKg;
			/// <summary>The highest floor pressure in the last pass, Pa.</summary>
			public double MaxPressurePa;
			/// <summary>Connected bodies (segments joined by same-liquid faces) in the last pass.</summary>
			public double Bodies;
			/// <summary>Conjugate-gradient iterations the implicit solve has taken, cumulative.</summary>
			public double SolveIterations;
			/// <summary>The largest mass balance, kg, the solve left any segment with in the last pass.</summary>
			public double WorstResidualKg;
			/// <summary>Confined tops held at the siphon floor, cumulative: each is a column breaking.</summary>
			public double SiphonBreaks;
			/// <summary>Bodies with no free surface in the last pass, read through the bulk modulus.</summary>
			public double SealedBodies;
			/// <summary>The highest confined top pressure in the last pass, Pa (0 when none).</summary>
			public double MaxConfinedPa;
			/// <summary>Rounds the last pass applied its face fluxes in: 1 when every face moved under a quarter cell, up to 64 for a fast pipe.</summary>
			public double ApplyRounds;
		}

		private const int CensusFields = 17;
		private const int CensusFieldsH1 = 10;
		private static bool censusUnavailable;

		/// <summary>
		/// Reads the <see cref="Census"/>. False on a DLL without the export or with no sim;
		/// latched after a missing export so a poller does not throw repeatedly. Takes the
		/// sim's barrier.
		/// </summary>
		public static unsafe bool TryReadCensus(out Census census)
		{
			census = default(Census);
			if (censusUnavailable)
			{
				return false;
			}
			double[] v = new double[CensusFields];
			int n;
			try
			{
				fixed (double* p = v)
				{
					n = SIM_DebugHydrostaticCensus(p, v.Length);
				}
			}
			catch (EntryPointNotFoundException)
			{
				censusUnavailable = true;
				return false;
			}
			catch (DllNotFoundException)
			{
				censusUnavailable = true;
				return false;
			}
			if (n < CensusFieldsH1)
			{
				return false;
			}
			census.Passes = v[0];
			census.FaceMoves = v[1];
			census.FluxKg = v[2];
			census.PushUpKg = v[3];
			census.PullDownKg = v[4];
			census.EnergyResidualKJ = v[5];
			census.Segments = v[6];
			census.Confined = v[7];
			census.OverfillHeldKg = v[8];
			census.MaxPressurePa = v[9];
			// The export copies min(capacity, fields), so an older sim leaves these at 0.
			census.Bodies = v[10];
			census.SolveIterations = v[11];
			census.WorstResidualKg = v[12];
			census.SiphonBreaks = v[13];
			census.SealedBodies = v[14];
			census.MaxConfinedPa = v[15];
			census.ApplyRounds = v[16];
			return true;
		}

		// ------------------------------------------------------------------ the liquid vent

		/// <summary>
		/// The pressure at a liquid vent's outlet, Pa, above which the vent reports over pressure
		/// while the mode is on (<see cref="InstallVentPatch"/>). Stock 101,325 Pa, one atmosphere
		/// of head, about 10.3 m of water: Stationeers' powered vent ships its outward pressure
		/// limit at the same one atmosphere (<c>PoweredVent.ExternalPressure</c>, set to
		/// <c>Chemistry.OneAtmosphere</c>). Provisional: the rig calibrates it.
		/// </summary>
		public static float LiquidVentRatedPa = 101325f;

		private static bool ventPatched;

		/// <summary>
		/// Makes a submerged liquid vent push against the head instead of stopping at a full cell.
		///
		/// VANILLA: <c>Vent.IsValidOutputCell</c> passes a cell holding under
		/// <c>overpressureMass</c>, which is 1000 kg for the Liquid Vent. Vanilla compresses a
		/// pool, so a submerged outlet always holds 1000 kg or more and the vent stops the moment
		/// its cell fills. Under L2 no cell holds more than <c>maxMass</c>, so that test would
		/// read every submerged outlet as exactly full.
		///
		/// WITH THE MODE ON, a liquid vent's outlet is valid when its floor pressure
		/// (<see cref="PressureAtPa"/>) is under <see cref="LiquidVentRatedPa"/>. The vent then
		/// pours into a full cell, the kernel pushes the overfill up to the surface, and the vent
		/// stops only when the water above it is deeper than its rating. The vanilla gates are
		/// kept as they are: a solid outlet is blocked, and an entombed vent that is switched off
		/// is not valid. Gas vents and the mode off are untouched. Idempotent.
		/// </summary>
		public static void InstallVentPatch(Harmony harmony)
		{
			if (harmony == null)
			{
				throw new ArgumentNullException("harmony");
			}
			if (ventPatched)
			{
				return;
			}
			System.Reflection.MethodInfo target = AccessTools.Method(typeof(Vent), "IsValidOutputCell");
			if (target == null)
			{
				throw new InvalidOperationException(
					"Hydrostatics.InstallVentPatch could not find Vent.IsValidOutputCell. Without it "
					+ "a submerged liquid vent stops at every full cell under L2, so this throws rather "
					+ "than leave liquid vents that never run underwater.");
			}
			harmony.Patch(target, null, new HarmonyMethod(
				AccessTools.Method(typeof(Hydrostatics), "VentIsValidOutputCellPostfix")));
			ventPatched = true;
		}

		private static void VentIsValidOutputCellPostfix(Vent __instance, int output_cell, ref bool __result)
		{
			if (__instance == null || __instance.conduitType != ConduitType.Liquid || !Grid.IsValidCell(output_cell))
			{
				return;
			}
			float pa;
			if (!TryGetPressure(output_cell, out pa))
			{
				return;
			}
			bool gates = (__instance.structure == null || !__instance.structure.IsEntombed() || !__instance.Closed())
				&& !Grid.Solid[output_cell];
			__result = gates && pa < LiquidVentRatedPa;
		}

		// ------------------------------------------------------------------ internals

		private static void Invalidate()
		{
			fieldTakenAt = float.NegativeInfinity;
		}

		// Asked once per session, on the first reading or Available: a probe of cell -1 answers
		// 0 or -1 on a DLL that has the reader and throws on one that does not.
		private static unsafe bool ReadersMissing()
		{
			if (!readersChecked)
			{
				readersChecked = true;
				try
				{
					NativeProbe raw;
					SIM_ExtHydroProbe(-1, &raw);
				}
				catch (EntryPointNotFoundException)
				{
					MarkMissing();
				}
				catch (DllNotFoundException)
				{
					MarkMissing();
				}
			}
			return readersMissing;
		}

		private static void MarkMissing()
		{
			readersMissing = true;
			field = null;
			if (warnedMissing)
			{
				return;
			}
			warnedMissing = true;
			Debug.LogWarning("[OniFramework] Hydrostatics: this SimDLL has no L2 readers "
				+ "(SIM_ExtCopyHydroPressure / SIM_ExtHydroProbe), so liquid pressure readings are 0. "
				+ "Needs the custom SimDLL with hydrostatics H3.");
		}

		// abi/sim_ext_api.h OniHydroProbe, 24 bytes.
		[StructLayout(LayoutKind.Sequential)]
		private struct NativeProbe
		{
			public float PressurePa;
			public float SurfaceLevel;
			public int Confined;
			public int SegmentCells;
			public float LocalPa;
			public int CapKind;
		}

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_ExtCopyHydroPressure(float* buffer, int capacity);

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_ExtHydroProbe(int cell, NativeProbe* probe);

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_DebugHydrostaticCensus(double* buffer, int capacity);
	}
}
