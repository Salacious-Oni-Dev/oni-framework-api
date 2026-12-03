using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace OniFramework
{
	/// <summary>
	/// The managed half of the gas-mixture layer: several gases in one cell. The game keeps
	/// seeing one dominant element per cell through <c>GameDataUpdate</c>, whose layout is the
	/// game's and is not extended; this class is how a mod reads and changes the full mixture.
	///
	/// A Harmony patch on a vanilla read like <c>Grid.Element[cell]</c> can call
	/// <see cref="TryGetDominant"/> first; a gas-mixture-active cell substitutes the answer
	/// from here instead of the normal vanilla array, and every other cell falls straight
	/// through to vanilla behavior unchanged.
	///
	/// Unlike <see cref="ThermalMassBonus"/>, which reuses Klei's own
	/// <c>Sim.SIM_HandleMessage</c> P/Invoke (already public in Assembly-CSharp) because it
	/// only ever sends a message, this reads a return value back -- something no vanilla
	/// message does -- so it needs its own <c>SimDLL</c> binding rather than reusing Klei's.
	///
	/// <b>ON A VANILLA SimDLL EVERY READ HERE DEGRADES SILENTLY.</b> Klei's DLL exports none of
	/// these symbols, so the first call raises <see cref="EntryPointNotFoundException"/>; this
	/// class catches it, latches <see cref="Available"/> to false, says so once, and every read
	/// answers "no mixture state for this cell" from then on -- the same answer those methods
	/// already give for a cell the mixture layer does not own, and the same contract the rest of
	/// this assembly keeps. A caller never has to catch it: a lookup polled every frame on a
	/// stock install would otherwise throw once per frame.
	///
	/// <b>The pure functions are the exception, deliberately.</b>
	/// <see cref="CombineTemperature"/>, <see cref="AdiabaticFillTemperature"/>,
	/// <see cref="EqualizeSingleSpeciesMass"/>, <see cref="LiquidVolumeFromMass"/>,
	/// <see cref="EqualizeLiquidVolumeMass"/> and <see cref="ComputePhaseChangeStep"/> return a
	/// physical quantity, not a lookup, so there is no value they could return that means "no
	/// answer" -- 0 K and 0 kg are answers a caller would use. They therefore THROW
	/// <see cref="InvalidOperationException"/> naming the missing export, rather than inventing a
	/// number. Check <see cref="Available"/> once before using them; do not wrap them in a try.
	/// </summary>
	public static class GasMixtureFacade
	{
		// ------------------------------------------------------------------ availability
		//
		// One latch for the whole class rather than one per export: they are all added by the
		// same DLL in the same build, so "SIM_GasComposition is missing" and "SIM_GasPressure is
		// missing" are never separately true, and a per-export latch would mean each one has to
		// throw once before it stops.

		private static bool unavailable;
		private static bool warned;

		/// <summary>
		/// Whether this SimDLL has the gas-mixture exports at all. True until a call has actually
		/// failed -- an export cannot be probed for without calling it, the same shape
		/// <see cref="SimVersion"/> and the extension-registry facades use. (Contrast
		/// <see cref="SimExtPhases.Available"/>, which can answer by asking, because its exports
		/// take no barrier and are legal before a world exists. These are not.)
		///
		/// <b>Check this before calling the pure functions</b> -- they throw rather than invent a
		/// number. The per-cell reads need no check; they answer "no mixture state" on their own.
		/// </summary>
		public static bool Available
		{
			get { return !unavailable; }
		}

		/// <summary>
		/// Latch, and say so ONCE. Once per frame for the rest of the session is how the defect
		/// this replaces presented, so the log line is deliberately not per call.
		/// </summary>
		private static void MarkUnavailable(string export)
		{
			unavailable = true;
			if (!warned)
			{
				warned = true;
				FrameworkLog.Warn("GasMixtureFacade: this SimDLL does not export " + export
					+ ", so it is not the custom SimDLL. Every gas-mixture read now answers 'no "
					+ "mixture state' for the rest of the session, and the pure functions "
					+ "(CombineTemperature, AdiabaticFillTemperature, EqualizeSingleSpeciesMass, "
					+ "LiquidVolumeFromMass, EqualizeLiquidVolumeMass, ComputePhaseChangeStep) "
					+ "throw. Check GasMixtureFacade.Available before calling those.");
			}
		}

		/// <summary>
		/// The SimDLL was not resolvable at all -- a different fact from "this DLL has no
		/// gas-mixture exports", so it is reported and NOT latched: caching it would answer
		/// unavailable for the rest of the session on the strength of one bad moment.
		/// <see cref="SimVersion"/> makes the same argument about its own null.
		/// </summary>
		private static void ReportMissingLibrary(DllNotFoundException e)
		{
			if (!warned)
			{
				warned = true;
				FrameworkLog.Warn("GasMixtureFacade: could not reach the SimDLL: " + e.Message
					+ ". Not latched -- this is retried on the next call.");
			}
		}

		/// <summary>
		/// What a pure function throws instead of returning a number it does not have.
		/// </summary>
		private static InvalidOperationException NoExport(string export)
		{
			return new InvalidOperationException(
				"GasMixtureFacade." + export + " needs the custom SimDLL; this install has the "
				+ "stock one, which does not export it. This method computes a physical quantity, "
				+ "so it has no 'no answer' return value -- check GasMixtureFacade.Available "
				+ "first and take your own path when it is false.");
		}

		// Not part of the game's own Sim class bindings: an export only the replacement SimDLL
		// has, declared here because nothing in the game declares it.
		[DllImport("SimDLL")]
		private static extern ushort SIM_GasDominantElement(int cellIdx, out float outMass);

		/// <summary>
		/// The mixture never holds more than this many species per cell (gas_mixture_abi.h's
		/// <c>kMaxSpeciesPerCell</c>) -- fixed so the reads here can use stack-allocated buffers
		/// instead of allocating on every call.
		///
		/// Public because <see cref="ReadComposition"/> asks the CALLER for buffers, and a caller
		/// cannot size them without this. It is a compile-time constant on the native side, so a
		/// buffer sized by it is sized correctly for the life of the process.
		/// </summary>
		public const int MaxSpeciesPerCell = 8;

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_GasComposition(int cellIdx, ushort* outSpecies, float* outMass, int maxSlots);

		/// <summary>
		/// The species holding the most mass in <paramref name="cell"/>'s gas mixture, or
		/// <c>false</c> if the cell holds no gas-mixture state at all -- the signal a caller
		/// should read as "fall back to the normal vanilla value for this cell."
		/// </summary>
		/// <param name="cell">A game cell index, e.g. from <c>Grid.PosToCell</c> -- the same
		/// space every other per-cell sim call in this framework already uses.</param>
		/// <param name="elementIdx">The ElementTable index of the dominant species, valid
		/// only when this returns <c>true</c>.</param>
		/// <param name="totalMassKg">The TOTAL mass across every species in the mixture, not
		/// just the dominant one's share -- what a vanilla mass reader actually wants to see.
		/// Zero when this returns <c>false</c>.</param>
		public static bool TryGetDominant(int cell, out ushort elementIdx, out float totalMassKg)
		{
			ushort result;
			if (unavailable)
			{
				elementIdx = 0;
				totalMassKg = 0f;
				return false;
			}
			try
			{
				result = SIM_GasDominantElement(cell, out totalMassKg);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_GasDominantElement");
				elementIdx = 0;
				totalMassKg = 0f;
				return false;
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				elementIdx = 0;
				totalMassKg = 0f;
				return false;
			}
			if (result == 0xFFFF)
			{
				elementIdx = 0;
				totalMassKg = 0f;
				return false;
			}
			elementIdx = result;
			return true;
		}

		/// <summary>
		/// One species' share of a cell's gas mixture -- what <see cref="TryGetComposition"/>
		/// returns per entry.
		/// </summary>
		public readonly struct GasComponent
		{
			public readonly ushort ElementIdx;
			public readonly float MassKg;

			public GasComponent(ushort elementIdx, float massKg)
			{
				ElementIdx = elementIdx;
				MassKg = massKg;
			}
		}

		/// <summary>
		/// Every species actually occupying <paramref name="cell"/>'s gas mixture, not just
		/// the dominant one -- what <see cref="TryGetDominant"/> collapses to a single winner.
		/// This is the one that can actually show real mixing: two Gas Element Sensors in one
		/// mixing room, one over O2 and one over CO2, only look "mixed" here, not through
		/// TryGetDominant alone. Returns an empty array (not null) if the cell holds no
		/// gas-mixture state.
		/// </summary>
		public static unsafe GasComponent[] TryGetComposition(int cell)
		{
			if (unavailable)
			{
				return System.Array.Empty<GasComponent>();
			}
			ushort* species = stackalloc ushort[MaxSpeciesPerCell];
			float* mass = stackalloc float[MaxSpeciesPerCell];
			int count;
			try
			{
				count = SIM_GasComposition(cell, species, mass, MaxSpeciesPerCell);
			}
			catch (EntryPointNotFoundException)
			{
				// THE SITE THAT PROVED THIS CLASS NEEDED A LATCH. Its caller is an overlay
				// Update(), so on a stock SimDLL it threw once per frame -- 1989 times in an
				// eight-second run -- and Unity logged every one as an unhandled exception.
				MarkUnavailable("SIM_GasComposition");
				return System.Array.Empty<GasComponent>();
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				return System.Array.Empty<GasComponent>();
			}
			if (count <= 0)
			{
				return System.Array.Empty<GasComponent>();
			}
			var result = new GasComponent[count];
			for (int i = 0; i < count; i++)
			{
				result[i] = new GasComponent(species[i], mass[i]);
			}
			return result;
		}

		/// <summary>
		/// The same answer as <see cref="TryGetComposition"/> WITHOUT ALLOCATING: fills the
		/// caller's own buffers and returns how many slots were written. 0 means the cell holds
		/// no gas-mixture state, which is the same "fall back to vanilla" signal the empty array
		/// carries.
		///
		/// <b>Why this exists.</b> <see cref="TryGetComposition"/> allocates a
		/// <see cref="GasComponent"/> array on every call, by design -- it is the convenient
		/// shape and most callers ask about one cell. A per-tick sweep over several cells pays
		/// that once per cell per tick, and in ONI allocation rather than CPU time is what causes
		/// visible stutter: the freeze is Mono GC, and the only lever a mod has is how often a
		/// collection happens. A caller in a <c>Sim200ms</c> that already owns its scratch arrays
		/// should use this one and keep the arrays as fields.
		///
		/// <paramref name="species"/> and <paramref name="massKg"/> must each hold at least
		/// <see cref="MaxSpeciesPerCell"/> entries; anything shorter is refused with 0 rather
		/// than partially filled, since a caller that sized its buffer wrong wants to find out
		/// rather than to silently read a truncated composition as the whole of one.
		/// </summary>
		public static unsafe int ReadComposition(int cell, ushort[] species, float[] massKg)
		{
			if (unavailable || species == null || massKg == null
				|| species.Length < MaxSpeciesPerCell || massKg.Length < MaxSpeciesPerCell)
			{
				return 0;
			}
			ushort* speciesBuffer = stackalloc ushort[MaxSpeciesPerCell];
			float* massBuffer = stackalloc float[MaxSpeciesPerCell];
			int count;
			try
			{
				count = SIM_GasComposition(cell, speciesBuffer, massBuffer, MaxSpeciesPerCell);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_GasComposition");
				return 0;
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				return 0;
			}
			if (count <= 0)
			{
				return 0;
			}
			if (count > MaxSpeciesPerCell)
			{
				// The DLL cannot exceed the cap it was handed, but clamping costs nothing and a
				// caller's buffer is the thing that would be overrun if it ever did.
				count = MaxSpeciesPerCell;
			}
			for (int i = 0; i < count; i++)
			{
				species[i] = speciesBuffer[i];
				massKg[i] = massBuffer[i];
			}
			return count;
		}

		/// <summary>
		/// How many mass, mole or temperature arguments <see cref="Inject"/>, <see cref="RemoveVanillaMass"/>,
		/// <see cref="ConvertToVanilla"/>, <see cref="AddToGasRun"/> and <see cref="RemoveFromGasRun"/> have refused
		/// because they were NaN or infinite. Nothing is sent for a refused call.
		///
		/// Why: every native write that books emitted energy guards its own division, so a NaN can only come in as
		/// an argument. A cell that reads NaN pressure stalls every vent and pump that uses it as a port pressure. A NaN
		/// that reaches the sim spreads through every blend it touches, so it is refused here, at the send, and
		/// the first refusal of each kind logs its caller's stack so the sender is named.
		/// </summary>
		public static int NonFiniteRefusedCount { get; private set; }

		private static readonly HashSet<string> nonFiniteLogged = new HashSet<string>();

		private static bool RefuseNonFinite(string op, int cell, float amount, float temperatureK)
		{
			if (!float.IsNaN(amount) && !float.IsInfinity(amount)
				&& !float.IsNaN(temperatureK) && !float.IsInfinity(temperatureK))
			{
				return false;
			}
			NonFiniteRefusedCount++;
			string caller = new System.Diagnostics.StackTrace(1, false).ToString();
			if (nonFiniteLogged.Add(op + "|" + caller))
			{
				Debug.LogWarning("[OniFramework] NONFINITE-REFUSED " + op + " cell=" + cell + " amount=" + amount
					+ " temperatureK=" + temperatureK + " (refusal " + NonFiniteRefusedCount + "); caller:\n" + caller);
			}
			return true;
		}

		/// <summary>
		/// Adds <paramref name="massKg"/> of vanilla element <paramref name="speciesIdx"/>
		/// (an ElementTable index, not a SimHashes id -- see abi/sim_abi_ext.h) into
		/// <paramref name="cell"/>'s gas mixture, additive to whatever the cell's normal
		/// PhaseEntry mass already holds. The first call any world ever makes activates
		/// mixing for that world.
		///
		/// <paramref name="temperatureK"/> is the temperature the incoming mass arrives at --
		/// blended natively into the cell's one shared PhaseEntry.temperature field,
		/// mass-weighted against whatever the cell already holds. It is required because a cell
		/// that has never held any vanilla mass (a sealed vacuum tank, for example) sits at
		/// vanilla's 0 K for massless cells, and gas injected at 0 K reads back 0 Pa from
		/// <see cref="TryGetPressure"/> (P = nRT/V) however much of it there is. Pass the temperature of whatever real gas the injected mass is
		/// meant to represent -- typically <c>Grid.Temperature</c> at the source cell it came
		/// from.
		///
		/// Unlike <see cref="TryGetDominant"/>, this only ever sends a message and reads
		/// nothing back, so it reuses Klei's own <c>Sim.SIM_HandleMessage</c> P/Invoke --
		/// same pattern as <see cref="ThermalMassBonus.Set"/>.
		/// </summary>
		public static unsafe void Inject(int cell, int speciesIdx, float massKg, float temperatureK)
		{
			if (RefuseNonFinite("Inject", cell, massKg, temperatureK))
			{
				return;
			}
			byte[] payload = new byte[16];
			Buffer.BlockCopy(BitConverter.GetBytes(cell), 0, payload, 0, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(speciesIdx), 0, payload, 4, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(massKg), 0, payload, 8, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(temperatureK), 0, payload, 12, 4);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.InjectGasSpecies, payload.Length, msg);
			}
		}

		/// <summary>
		/// Whether the loaded SimDLL implements <see cref="ModifyCellEnergy"/>'s message
		/// (<c>kModifyMixtureCellEnergy</c>). Read from the DLL's own message table,
		/// so a stock or older SimDLL answers false rather than silently dropping the heat.
		/// </summary>
		public static bool ModifyCellEnergyAvailable
		{
			get
			{
				if (modifyCellEnergyKnown == 0)
				{
					modifyCellEnergyKnown =
						SimExtMessages.IndexOfId(OniExtMessages.ModifyMixtureCellEnergy) >= 0 ? 1 : -1;
				}
				return modifyCellEnergyKnown > 0;
			}
		}

		// 0 not yet asked, 1 implemented, -1 not. The table cannot change while the DLL is loaded.
		private static int modifyCellEnergyKnown;

		/// <summary>
		/// Adds <paramref name="kilojoules"/> (negative cools) to <paramref name="cell"/>'s one
		/// shared temperature, priced against the heat capacity of EVERYTHING the cell holds: its
		/// vanilla PhaseEntry's m*c when that element has a phase, plus every gas-mixture slot's.
		///
		/// Use it wherever heat has to reach gas that may live in the mixture layer. Klei's
		/// <c>SimMessages.ModifyEnergy</c> refuses a cell whose element has no phase, and a
		/// promoted room's cells read Vacuum with no mass, so ModifyEnergy into a promoted room
		/// deletes the heat (booked as <c>cell_energy_refused</c>). Found by the sprinkler test:
		/// the falling-liquid exchange could neither heat nor cool the gas under the
		/// spray.
		///
		/// Unlike ModifyEnergy there is no ceiling argument. The sim clamps the result to
		/// 1..10000 K. What the cell cannot take -- the clamp's cut, or everything when it holds no
		/// more than 1 g in both layers -- was booked as <c>cell_energy_refused</c> and deleted by
		/// older SimDLLs. Now it goes to the cell's gas neighbours and then
		/// into the cell's carry for its next payment; see <see cref="EnergyLedgerFacade.Snapshot.OnizHandedKJ"/>
		/// and <see cref="EnergyLedgerFacade.Snapshot.OnizCarriedKJ"/>. Only the PhaseEntry's share is booked as
		/// <c>cell_energy_msg</c>: the mixture layer is outside the vanilla energy ledger. Runs
		/// Klei's state transition on the PhaseEntry, as ModifyEnergy does. Queued: it lands at
		/// the next drain, before that drain's ModifyEnergy and ModifyCell messages.
		///
		/// Returns false, and sends nothing, when the SimDLL does not implement the message
		/// (<see cref="ModifyCellEnergyAvailable"/>) or the amount is not finite.
		/// </summary>
		public static unsafe bool ModifyCellEnergy(int cell, float kilojoules)
		{
			if (!ModifyCellEnergyAvailable || float.IsNaN(kilojoules) || float.IsInfinity(kilojoules))
			{
				return false;
			}
			byte[] payload = new byte[8];
			Buffer.BlockCopy(BitConverter.GetBytes(cell), 0, payload, 0, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(kilojoules), 0, payload, 4, 4);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.ModifyMixtureCellEnergy, payload.Length, msg);
			}
			return true;
		}

		/// <summary>
		/// Takes <paramref name="massKg"/> out of <paramref name="cell"/>'s vanilla PhaseEntry
		/// mass (whatever single element already occupies that cell), clamped natively so the
		/// cell's mass can never go negative -- a removal request for more than the cell holds
		/// just empties it. The symmetric counterpart to <see cref="Inject"/>; on its own this
		/// only ever takes mass away, it does not add it anywhere.
		/// </summary>
		public static unsafe void RemoveVanillaMass(int cell, float massKg)
		{
			if (RefuseNonFinite("RemoveVanillaMass", cell, massKg, 1f))
			{
				return;
			}
			byte[] payload = new byte[8];
			Buffer.BlockCopy(BitConverter.GetBytes(cell), 0, payload, 0, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(massKg), 0, payload, 4, 4);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.RemoveVanillaMass, payload.Length, msg);
			}
		}

		/// <summary>
		/// A conserving transfer: injects <paramref name="massKg"/> of vanilla element
		/// <paramref name="speciesIdx"/> into <paramref name="cell"/>'s gas mixture, then takes
		/// the same amount back out of that cell's vanilla PhaseEntry. Nothing appears,
		/// nothing vanishes -- it only moves from the single-element vanilla layer into the
		/// multi-species one. Prefer this over calling <see cref="Inject"/> alone whenever the
		/// mass being injected is meant to represent real atmosphere already sitting in the
		/// cell (as opposed to e.g. a debug/test seed that has no vanilla mass to take from).
		/// </summary>
		public static void ConvertFromVanilla(int cell, int speciesIdx, float massKg)
		{
			// Same-cell transfer -- the cell's own current vanilla temperature is exactly
			// right to carry over (see Inject's temperatureK doc comment).
			Inject(cell, speciesIdx, massKg, Grid.Temperature[cell]);
			RemoveVanillaMass(cell, massKg);
		}

		/// <summary>
		/// The reverse of <see cref="ConvertFromVanilla"/>: removes up to <paramref
		/// name="massKg"/> of <paramref name="speciesIdx"/> from <paramref name="cell"/>'s gas
		/// mixture and adds however much actually came out to that cell's own vanilla
		/// PhaseEntry -- <paramref name="temperatureK"/> is the temperature to merge in (the
		/// mixture layer has no per-species temperature of its own to offer; callers typically
		/// pass the cell's current <c>Grid.Temperature[cell]</c>).
		///
		/// Unlike <see cref="ConvertFromVanilla"/> (two separate messages, safe because the
		/// add side -- Inject -- has no cap to violate), this is ONE atomic native message,
		/// not a RemoveVanillaMass-style pair: two separate messages here would let a caller
		/// asking for more than the mixture actually holds have the removal clamp down while
		/// a naive addition still added the full requested amount, creating mass. The native handler removes first
		/// and only ever adds however much actually came out, so that gap can't exist here by
		/// construction. Refused destinations (e.g. a solid occupying the cell) refund the
		/// removed amount back into the mixture rather than losing it, so this is conserving
		/// on every path, not just the common one.
		/// </summary>
		public static unsafe void ConvertToVanilla(int cell, int speciesIdx, float massKg, float temperatureK)
		{
			if (RefuseNonFinite("ConvertToVanilla", cell, massKg, temperatureK))
			{
				return;
			}
			byte[] payload = new byte[16];
			Buffer.BlockCopy(BitConverter.GetBytes(cell), 0, payload, 0, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(speciesIdx), 0, payload, 4, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(massKg), 0, payload, 8, 4);
			Buffer.BlockCopy(BitConverter.GetBytes(temperatureK), 0, payload, 12, 4);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.ConvertToVanillaMass, payload.Length, msg);
			}
		}

		/// <summary>
		/// Promotes whichever room currently contains <paramref name="cell"/> from
		/// vanilla-owned to mixture-owned (<c>kPromoteRoom</c>). If the mixture layer isn't
		/// active for this world yet, the native handler activates it first, so this is safe to
		/// call even before any gas has been injected.
		///
		/// Once promoted, the ordinary gas kernels (conduction, gas pressure, gas displacement and
		/// the emitters) leave the room's cells alone; the caller converts the room's ordinary gas
		/// into the mixture. The replacement SimDLL's GAS-MIXTURES document describes the liquid
		/// gate and persistence. Promote-only; there is no demote call.
		///
		/// Message effects are deferred one tick (same latency every <c>ext::</c> message here
		/// has), so a promotion sent this frame is not observable until the next.
		/// </summary>
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		public static unsafe void PromoteRoom(int cell)
		{
			ProbePromote("PromoteRoom", cell, "sent");
			byte[] payload = new byte[4];
			Buffer.BlockCopy(BitConverter.GetBytes(cell), 0, payload, 0, 4);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.PromoteRoom, payload.Length, msg);
			}
		}

		/// <summary>What <see cref="PromoteRoomWithGas"/> did.</summary>
		public enum PromoteWithGasResult
		{
			/// <summary>The loaded SimDLL does not export <c>SIM_PromoteRoomWithGas</c> (stock, or
			/// an older custom one). Nothing was sent; nothing changed.</summary>
			Unavailable = -2,

			/// <summary>The cell is in no room: no world, an invalid cell, or a solid one.</summary>
			NoRoom = -1,

			/// <summary>The room was already promoted. Nothing was touched.</summary>
			AlreadyPromoted = 0,

			/// <summary>The room was promoted now, its vanilla gas moved into the mixture.</summary>
			Promoted = 1,

			/// <summary>Refused: the room reaches its world's top row on a world with a live
			/// atmosphere boundary, so it is the open planet's air, which is never promoted
			/// (native -2). Nothing was touched. A building outdoors on a planet gets this every
			/// time it asks; the planet's air is vanilla gas there.</summary>
			RefusedOpenPlanet = -3,
		}

		// THE PROMOTE PROBE: a promotion that no log ties to a caller cannot be traced. One line per distinct (call, caller,
		// cell), capped, naming the cell, its world and the managed method that asked -- the caller
		// is the frame above the public entry point, which is why those entry points are NoInlining.
		private static readonly HashSet<string> promoteSeen = new HashSet<string>();
		private static int promoteLines;
		private const int PromoteLineCap = 400;

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		private static void ProbePromote(string kind, int cell, string result)
		{
			if (promoteLines >= PromoteLineCap)
			{
				return;
			}
			string caller = "?";
			try
			{
				System.Reflection.MethodBase m = new System.Diagnostics.StackFrame(2, false).GetMethod();
				if (m != null)
				{
					caller = (m.DeclaringType != null ? m.DeclaringType.FullName + "." : "") + m.Name;
				}
			}
			catch (Exception)
			{
				caller = "?";
			}
			if (!promoteSeen.Add(kind + "|" + caller + "|" + cell + "|" + result))
			{
				return;
			}
			promoteLines++;
			int world = -1;
			int x = -1, y = -1;
			if (Grid.IsValidCell(cell))
			{
				world = Grid.WorldIdx[cell];
				Grid.CellToXY(cell, out x, out y);
			}
			FrameworkLog.Info("PROMOTE " + kind + " cell=" + cell + " world=" + world + " xy=" + x + "," + y
				+ " caller=" + caller + " result=" + result
				+ (promoteLines == PromoteLineCap ? " (line cap reached; no more PROMOTE lines)" : ""));
		}

		[DllImport("SimDLL")]
		private static extern int SIM_PromoteRoomWithGas(int cellIdx, out float outMovedKg);

		// Its own latch, not the facade's: an older custom SimDLL has every other
		// gas-mixture export, and one missing symbol must not switch them all off.
		private static bool promoteWithGasUnavailable;

		/// <summary>
		/// Whether the loaded SimDLL exports <c>SIM_PromoteRoomWithGas</c>. True until
		/// a call has actually failed, the same shape as <see cref="Available"/>.
		/// </summary>
		public static bool PromoteRoomWithGasAvailable
		{
			get { return !unavailable && !promoteWithGasUnavailable; }
		}

		/// <summary>
		/// Promotes the room <paramref name="cell"/> is in AND moves that room's vanilla gas into the
		/// mixture, NOW: the native half of <see cref="BlockedGasAddPolicy.PromoteAndMix"/>, on
		/// request (<c>SIM_PromoteRoomWithGas</c>).
		///
		/// Use it BEFORE adding a different gas to a vanilla room when the add must mix. Under the
		/// policy, an add is only "blocked" when Klei's <c>AddGas</c> cannot displace the gas
		/// already there, and in a room of one gas it nearly always can: a gram of flame gas sent
		/// into an oxygen cell moves the cell's whole 80 g of oxygen into the next cell and takes
		/// the cell at its own temperature (seen in a campfire test).
		/// Promoted first, the same add takes the mixture path and blends by heat capacity.
		///
		/// SYNCHRONOUS, unlike <see cref="PromoteRoom"/>: one sim-thread rendezvous (WaitIdle), and
		/// the room is promoted when this returns, so gas queued afterwards lands in it. Vanilla's
		/// published grid (<c>Grid.Mass</c>, <c>Grid.Element</c>) still shows the absorbed gas for
		/// one more frame, so a caller deciding from the grid may call once more than needed; that
		/// call answers <see cref="PromoteWithGasResult.AlreadyPromoted"/> and touches nothing.
		/// Not for per-frame polling: the first call per room is O(cells in the room).
		/// </summary>
		/// <param name="movedKg">The vanilla gas absorbed, kg; 0 unless <see cref="PromoteWithGasResult.Promoted"/>.</param>
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		public static PromoteWithGasResult PromoteRoomWithGas(int cell, out float movedKg)
		{
			movedKg = 0f;
			if (!PromoteRoomWithGasAvailable)
			{
				return PromoteWithGasResult.Unavailable;
			}
			try
			{
				int r = SIM_PromoteRoomWithGas(cell, out movedKg);
				PromoteWithGasResult result = r > 0 ? PromoteWithGasResult.Promoted
					: r == 0 ? PromoteWithGasResult.AlreadyPromoted
					: r == -2 ? PromoteWithGasResult.RefusedOpenPlanet
					: PromoteWithGasResult.NoRoom;
				ProbePromote("PromoteRoomWithGas", cell, result.ToString());
				return result;
			}
			catch (EntryPointNotFoundException)
			{
				promoteWithGasUnavailable = true;
				FrameworkLog.Warn("GasMixtureFacade: this SimDLL does not export SIM_PromoteRoomWithGas "
					+ "so PromoteRoomWithGas answers Unavailable until the game restarts; "
					+ "the other gas-mixture exports are unaffected.");
				movedKg = 0f;
				return PromoteWithGasResult.Unavailable;
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				movedKg = 0f;
				return PromoteWithGasResult.Unavailable;
			}
		}

		/// <summary>
		/// <see cref="PromoteRoom"/> with the room's air taken in: the room is promoted and every
		/// gas cell's vanilla mass moves into its mixture slot in the same sim step, so the room
		/// keeps its air instead of reading empty. This is
		/// what a building that makes its room a mixture room should send (the Steam Room's Sauna).
		/// Idempotent. Deferred one tick like every ext message.
		/// On an older SimDLL the id is unknown and the sim refuses it; nothing happens.
		/// </summary>
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
		public static unsafe void PromoteRoomAndAbsorb(int cell)
		{
			ProbePromote("PromoteRoomAndAbsorb", cell, "sent");
			byte[] payload = BitConverter.GetBytes(cell);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.PromoteRoomAbsorb, payload.Length, msg);
			}
		}

		/// <summary>
		/// What a gas add does when it has nowhere to go. The native values are
		/// <c>OniBlockedGasAddPolicy</c> in <c>abi/sim_ext_api.h</c>.
		/// </summary>
		public enum BlockedGasAddPolicy
		{
			/// <summary>Klei's own <c>AddIntoBlockedCell</c>: the smaller of the two masses (the
			/// incoming gas, or the pocket in its way) is deleted. The default.</summary>
			Vanilla = 0,

			/// <summary>The blocked cell's room is promoted, every gas cell of that room is moved
			/// out of vanilla's grid into the room's mixture, and the incoming gas is mixed into
			/// the blocked cell at its own temperature. Nothing is deleted.</summary>
			PromoteAndMix = 1,
		}

		/// <summary>
		/// The policy last sent with <see cref="SetBlockedGasAddPolicy"/>, or
		/// <see cref="BlockedGasAddPolicy.Vanilla"/> if nothing has sent one. What managed code
		/// asked for, not a read back from the sim: a caller that adds a different gas into an
		/// occupied cell (<see cref="FallingLiquidExchange"/>'s vapour) checks it before relying on
		/// the add being promoted rather than deleted.
		/// </summary>
		public static BlockedGasAddPolicy BlockedGasAddPolicySent { get; private set; }

		/// <summary>
		/// Sets what a blocked <c>ModifyCell</c> gas add does
		/// (<c>ext::kSetBlockedGasAddPolicy</c>). A gas add is blocked when the
		/// target cell holds a DIFFERENT gas that cannot be displaced and none of the left, right
		/// or up neighbours is vacuum or already that gas. Vanilla then deletes the smaller mass,
		/// so a 200 g bubble popping onto a 20 g pocket of another gas loses 40 g.
		///
		/// Covers the <c>ModifyCell</c> path only (<c>SimMessages.ModifyMass</c>, so bubble pops
		/// and a dupe's exhaled breath), and gas only: a blocked liquid add still deletes. With
		/// <see cref="BlockedGasAddPolicy.PromoteAndMix"/> the promotion is real and
		/// permanent -- it is <see cref="PromoteRoom"/>, plus the room's gas moved into the mixture
		/// natively in the same step, so a room promoted this way does not read as empty the way
		/// a bare <see cref="PromoteRoom"/> would. A room is everything connected by open cells,
		/// so one blocked breath can promote a large space.
		///
		/// Kept on the sim, not the world, so it survives a load; not saved, so send it once per
		/// session. Queued like every ext message, but it drains before <c>ModifyCell</c>, so an
		/// add sent in the same frame already sees the new policy.
		/// </summary>
		public static unsafe void SetBlockedGasAddPolicy(BlockedGasAddPolicy policy)
		{
			BlockedGasAddPolicySent = policy;
			byte[] payload = BitConverter.GetBytes((int)policy);
			fixed (byte* msg = payload)
			{
				global::Sim.SIM_HandleMessage(OniExtMessages.SetBlockedGasAddPolicy, payload.Length, msg);
			}
			blockedGasAddPolicy = policy;
		}

		private static BlockedGasAddPolicy blockedGasAddPolicy = BlockedGasAddPolicy.Vanilla;

		/// <summary>
		/// The policy last sent with <see cref="SetBlockedGasAddPolicy"/> since the game started:
		/// <see cref="BlockedGasAddPolicy.Vanilla"/> until something sends one. A mirror of what
		/// was SENT, not a read of the sim (the sim has no read for it); since every sender goes
		/// through <see cref="SetBlockedGasAddPolicy"/>, the two agree. The send is queued but
		/// drains before <c>ModifyCell</c>, so an add sent after a change already sees it.
		/// <see cref="Combustion"/> asks it to decide whether a burn's products may be spread
		/// over cells holding other gases.
		/// </summary>
		public static BlockedGasAddPolicy CurrentBlockedGasAddPolicy
		{
			get { return blockedGasAddPolicy; }
		}

		// Not part of Klei's ABI, but not gameplay-hot either: `SIM_DebugRoomOwned` does a full
		// `WaitIdle()` sim-thread rendezvous every call (sim/simdll.cpp), so this is fine for a
		// dupe's 200ms breathing tick but would be the wrong choice for
		// anything polled per-frame.
		[DllImport("SimDLL")]
		private static extern int SIM_DebugRoomOwned(int cellIdx);

		/// <summary>
		/// Whether <paramref name="cell"/>'s room has been promoted (see <see cref="PromoteRoom"/>). <c>false</c> for a cell with no room at all (volume-fractions
		/// never activated, or the cell isn't open) as well as for an ordinary vanilla-owned room --
		/// callers that only care "should I read the facade instead of vanilla for this cell"
		/// want exactly that collapse, not a three-way result.
		/// </summary>
		public static bool IsRoomOwned(int cell)
		{
			return DebugRoomOwnedRaw(cell) == 1;
		}

		/// <summary>
		/// The raw, three-way answer <see cref="IsRoomOwned"/> collapses to a bool: -1 (cell has
		/// no room at all -- volume-fractions never activated for this world, OR this cell was not
		/// open when the room graph was last built -- these two cases are NOT currently
		/// distinguishable from outside the DLL), 0 (a real, recognized room, still vanilla-owned),
		/// or 1 (promoted). Added specifically to diagnose a live report: a room dug out
		/// AFTER volume-fractions already activated elsewhere in the same world is invisible to the
		/// room graph (`BuildRoomGraph` runs once, at first activation, and is never rebuilt), so
		/// `PromoteRoom` on a cell in it silently no-ops (`SetRoomOwned`'s own `room_id &lt; 0`
		/// guard) -- from outside the DLL this looks identical to "nothing has gone wrong yet,"
		/// which is exactly why this diagnostic exists: -1 here, even right after calling
		/// <see cref="PromoteRoom"/>, is the smoking gun for that specific bug.
		/// </summary>
		public static int DebugRoomOwnedRaw(int cell)
		{
			// -1 already means "this cell has no room at all", which is exactly the right answer
			// for a DLL that has no room graph because it has no mixture layer.
			if (unavailable)
			{
				return -1;
			}
			try
			{
				return SIM_DebugRoomOwned(cell);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_DebugRoomOwned");
				return -1;
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				return -1;
			}
		}

		[DllImport("SimDLL")]
		private static extern unsafe int SIM_GasMassBatchQuery(int* cellIndices, int count, byte* outOwned, ushort* outDominant, float* outMass);

		[DllImport("SimDLL")]
		private static extern float SIM_GasPressure(int cellIdx);

		[DllImport("SimDLL")]
		private static extern float SIM_GasTemperature(int cellIdx);

		/// <summary>
		/// <paramref name="cell"/>'s total gas-mixture pressure in Pa (PV=nRT, Dalton's law summed
		/// across every species present -- <c>sim/gas_mixture.h</c>'s own <c>CellPressure</c>,
		/// published here for the first time instead of staying trapped inside the mixing kernel).
		/// Returns <c>false</c> if the cell holds no gas-mixture state at all (mirrors
		/// <see cref="TryGetDominant"/>'s "fall back to vanilla" collapse) -- 0 Pa is a real,
		/// legitimate reading for an occupied-but-cold or massless mixture, so it can't double as
		/// the "no data" sentinel the way it does for a mass total.
		///
		/// Every cell shares the same fixed placeholder volume (<c>gas_mixture.h</c>'s
		/// <c>kCellVolumeM3</c> -- there is no real per-cell volume field yet), which is exactly
		/// what makes this the right read for a compressor/tank mechanic: two cells holding
		/// different moles at comparable temperatures are directly pressure-comparable, so packing
		/// more mass into one fixed-volume cell than a normal room cell would ever hold reads as a
		/// real, visible pressure spike -- concentration standing in for compression.
		/// </summary>
		public static bool TryGetPressure(int cell, out float pressurePa)
		{
			float result;
			if (unavailable)
			{
				pressurePa = 0f;
				return false;
			}
			try
			{
				result = SIM_GasPressure(cell);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_GasPressure");
				pressurePa = 0f;
				return false;
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				pressurePa = 0f;
				return false;
			}
			if (result < 0f)
			{
				pressurePa = 0f;
				return false;
			}
			pressurePa = result;
			return true;
		}

		// Its own latch, NOT <see cref="unavailable"/>: an older SimDLL lacks only this
		// export, and latching the whole facade on it would switch every mixture read off on a
		// DLL that answers all of them.
		private static bool temperatureUnavailable;

		/// <summary>
		/// The mixture cell's one shared temperature, in K.
		/// The game's own <c>Grid.Temperature</c> cannot give it: a promoted cell reads vacuum in the
		/// vanilla grid. False for a cell holding no mixture, a bad cell, no sim, or an older DLL.
		/// Takes the sim's barrier.
		/// </summary>
		public static bool TryGetTemperature(int cell, out float temperatureK)
		{
			temperatureK = 0f;
			if (unavailable || temperatureUnavailable)
			{
				return false;
			}
			float result;
			try
			{
				result = SIM_GasTemperature(cell);
			}
			catch (EntryPointNotFoundException)
			{
				temperatureUnavailable = true;
				return false;
			}
			catch (DllNotFoundException e)
			{
				ReportMissingLibrary(e);
				return false;
			}
			if (result < 0f)
			{
				return false;
			}
			temperatureK = result;
			return true;
		}

		/// <summary>
		/// Relative humidity of <paramref name="species"/> in a mixture cell: its PARTIAL pressure
		/// over its saturation pressure at the cell's temperature, <c>p_i / P_sat(T)</c>.
		/// 1.0 is the dew point: at or above it
		/// the sim's mixture condensation rains the excess out, so a settled room reads at most
		/// about 1. This is the number a humidity sensor reads.
		///
		/// The partial pressure is the sim's own formula (<see cref="TryComputePressure"/> over the
		/// one species), the saturation pressure the registry's curve
		/// (<see cref="MaterialPropertyRegistry.TryGetSaturationPressurePa"/>), and the temperature
		/// <see cref="TryGetTemperature"/>. A mixture cell that holds none of the species reads 0
		/// and returns true. False for a cell with no mixture state (a vanilla cell has no
		/// humidity in this sense: its one gas is all there is), an unregistered species, or an
		/// older DLL.
		/// </summary>
		public static bool TryGetRelativeHumidity(int cell, SimHashes species, out float relativeHumidity)
		{
			relativeHumidity = 0f;
			ushort[] ids = new ushort[MaxSpeciesPerCell];
			float[] masses = new float[MaxSpeciesPerCell];
			int count = ReadComposition(cell, ids, masses);
			if (count <= 0 || !TryGetTemperature(cell, out float temperatureK) || temperatureK <= 0f)
			{
				return false;
			}
			if (!MaterialPropertyRegistry.TryGetSaturationPressurePa(species, temperatureK, out float saturationPa)
				|| saturationPa <= 0f)
			{
				return false;
			}
			for (int i = 0; i < count; i++)
			{
				int idx = ids[i];
				if (idx < 0 || idx >= ElementLoader.elements.Count || ElementLoader.elements[idx].id != species)
				{
					continue;
				}
				if (!TryComputePressure(new[] { idx }, new[] { masses[i] }, temperatureK,
					PipeNetworkFacade.LiveCellVolumeM3, out float partialPa))
				{
					return false;
				}
				relativeHumidity = partialPa / saturationPa;
				return true;
			}
			return true;
		}

		/// <summary>
		/// Real internal volume of ONE gas conduit tile, in m^3: Stationeers' pipe volume, 10 L.
		///
		/// The volume decides whether pressure limits mean anything: 1 kg of Oxygen at 300 K reads
		/// 78 kPa in 1000 L but 7.79 MPa in 10 L, and Stationeers' own gas-pipe burst limit is
		/// 60.8 MPa (see <see cref="PipeNetworkFacade.MaxGasPipePressurePa"/>).
		///
		/// Public because a mod's own container has to equalize against a pipe at the SAME
		/// volume this facade prices it at, and a hand-copied duplicate drifts.
		/// </summary>
		public const float GasConduitVolumeM3 = 0.01f;

		/// <summary>
		/// Real internal volume of ONE liquid conduit tile, in m^3 -- Stationeers' liquid pipe
		/// volume, 20 L. Public for the same reason as <see cref="GasConduitVolumeM3"/>.
		/// </summary>
		public const float LiquidConduitVolumeM3 = 0.02f;

		[DllImport("SimDLL")]
		private static extern unsafe float SIM_ComputeGasPressure(ushort* species, float* massKg, int count, float temperatureK, float volumeM3);

		/// <summary>
		/// Real pressure (Pa) for an arbitrary container that has no cell of its own -- a tank,
		/// a pipe, or any other custom storage a mod builds. Same native formula
		/// <see cref="TryGetPressure"/>/<c>CellPressure</c> use, generalized off any particular
		/// cell (<c>gas::PressureFromMoles</c>/<c>MolesFromSpeciesList</c>,
		/// <c>sim/gas_mixture.h</c>'s <c>SIM_ComputeGasPressure</c> export). This is the ONE
		/// place in the framework that P/Invokes it -- exposed so a mod's own container never has
		/// to hand-copy the P=nRT/V formula and drift from the sim's.
		///
		/// <paramref name="speciesElementIdx"/>/<paramref name="massKg"/> are parallel arrays
		/// (ElementLoader.elements indices, the same convention <see cref="GasComponent.ElementIdx"/>
		/// already uses elsewhere in this facade). Returns <c>false</c> for null/mismatched/empty
		/// arrays, a non-positive volume, or a mass list that sums to zero moles -- 0 Pa is a
		/// real, legitimate answer this can't also mean "no data."
		/// </summary>
		public static unsafe bool TryComputePressure(int[] speciesElementIdx, float[] massKg, float temperatureK, float volumeM3, out float pressurePa)
		{
			pressurePa = 0f;
			if (speciesElementIdx == null || massKg == null || speciesElementIdx.Length == 0 ||
				speciesElementIdx.Length != massKg.Length)
			{
				return false;
			}
			int count = speciesElementIdx.Length;
			ushort[] species = new ushort[count];
			for (int i = 0; i < count; i++)
			{
				species[i] = (ushort)speciesElementIdx[i];
			}
			if (unavailable)
			{
				return false;
			}
			fixed (ushort* speciesPtr = species)
			fixed (float* massPtr = massKg)
			{
				float result;
				try
				{
					result = SIM_ComputeGasPressure(speciesPtr, massPtr, count, temperatureK, volumeM3);
				}
				catch (EntryPointNotFoundException)
				{
					// A Try* with a defined false, unlike the pure functions below -- it already
					// has to answer false for a zero-mole mixture, so it has somewhere to put
					// "no answer" without inventing a pressure.
					MarkUnavailable("SIM_ComputeGasPressure");
					return false;
				}
				catch (DllNotFoundException e)
				{
					ReportMissingLibrary(e);
					return false;
				}
				if (result < 0f)
				{
					return false;
				}
				pressurePa = result;
				return true;
			}
		}

		/// <summary>
		/// Real pressure (Pa) of the gas sitting in a connected pipe segment at
		/// <paramref name="cell"/> -- a thin wrapper over <see cref="TryComputePressure"/> that
		/// reads the pipe's own real mass/element/temperature (vanilla's <c>ConduitFlow</c> --
		/// state that correctly stays managed, matching real vanilla's own design; see
		/// <c>ConduitTemperatureManager</c>'s own header comment: the sim never sees pipe
		/// contents move) and hands it to that one shared native formula.
		///
		/// Vanilla itself has no concept of pipe pressure at all -- <c>ConduitFlow.ConduitContents</c>
		/// carries only element/mass/temperature/disease.
		///
		/// Gas conduits only (<c>Game.Instance.gasConduitFlow</c>), matching the mixture layer's
		/// gas-only scope. Returns
		/// <c>false</c> for an unconnected or empty segment, same "0 Pa is not a usable no-data
		/// sentinel" collapse every other <c>TryGet*</c> here uses.
		/// </summary>
		public static bool TryGetConduitPressure(int cell, out float pressurePa)
		{
			pressurePa = 0f;
			if (!Grid.IsValidCell(cell))
			{
				return false;
			}
			ConduitFlow gasFlow = Game.Instance.gasConduitFlow;
			if (gasFlow == null || !gasFlow.HasConduit(cell))
			{
				return false;
			}
			ConduitFlow.ConduitContents contents = gasFlow.GetContents(cell);
			if (contents.mass <= 0f)
			{
				return false;
			}
			Element element = ElementLoader.FindElementByHash(contents.element);
			if (element == null)
			{
				return false;
			}
			int elementIdx = ElementLoader.elements.IndexOf(element);
			return TryComputePressure(new[] { elementIdx }, new[] { contents.mass }, contents.temperature, GasConduitVolumeM3, out pressurePa);
		}

		[DllImport("SimDLL")]
		private static extern float SIM_CalculateCombinedTemperature(float massA, float tempA, float massB, float tempB);

		/// <summary>
		/// The mass-weighted temperature a container ends up at after receiving
		/// <paramref name="massB"/> kg arriving at <paramref name="tempB"/> K, on top of
		/// <paramref name="massA"/> kg already sitting at <paramref name="tempA"/> K -- clamped
		/// to the two input temperatures, never overshooting either one. This is Klei's own real
		/// <c>CalculateCombinedTemperature</c> rule (<c>sim/emitters.h</c>), exposed here so a mod's
		/// own container blends temperature the same way vanilla's own emitters/consumers do,
		/// without hand-copying the formula.
		/// </summary>
		public static float CombineTemperature(float massA, float tempA, float massB, float tempB)
		{
			if (unavailable)
			{
				throw NoExport("CombineTemperature");
			}
			try
			{
				return SIM_CalculateCombinedTemperature(massA, tempA, massB, tempB);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_CalculateCombinedTemperature");
				throw NoExport("CombineTemperature");
			}
		}

		[DllImport("SimDLL")]
		private static extern float SIM_AdiabaticFillTemperature(float gammaMix, float massA, float tempA, float massB, float tempB);

		/// <summary>
		/// Default mixture-wide heat-capacity ratio (Cp/Cv) used by <see cref="AdiabaticFillTemperature"/>
		/// for a caller with no single species in hand: Stationeers' triatomic bucket, into which
		/// nearly every simple gas in its per-species table (O2, N2, CO2, CH4, H2O, N2O, H2) falls.
		///
		/// Prefer the per-species <see cref="MaterialPropertyRegistry.TryGetHeatCapacityRatio"/>
		/// wherever the species is known. This constant exists because a MIXTURE genuinely has no single species to look up and still needs one gamma -- and
		/// because every substance seeded in that registry today lands in this same triatomic
		/// bucket, so the two agree at present anyway (they will not once a monatomic or
		/// polyatomic substance is registered).
		/// </summary>
		public const float DefaultGasHeatCapacityRatio = 1.333f;

		/// <summary>
		/// The real compression-heating temperature a container ends up at after receiving
		/// <paramref name="massB"/> kg arriving at <paramref name="tempB"/> K, on top of
		/// <paramref name="massA"/> kg already sitting at <paramref name="tempA"/> K -- UNLIKE
		/// <see cref="CombineTemperature"/>, this can push the result above BOTH input
		/// temperatures, because the incoming gas is being forced into an existing store rather
		/// than merely mixed at the same pressure. Real open-system tank-filling energy balance
		/// (<c>SIM_AdiabaticFillTemperature</c>, <c>sim/gas_mixture.h</c> -- see its own doc
		/// comment for the full derivation). Reduces to <see cref="CombineTemperature"/>
		/// exactly when <paramref name="gammaMix"/> is 1.0 (a free/open-valve mix, no compression
		/// work) -- pass <see cref="DefaultGasHeatCapacityRatio"/> for an active compressor.
		/// </summary>
		public static float AdiabaticFillTemperature(float gammaMix, float massA, float tempA, float massB, float tempB)
		{
			if (unavailable)
			{
				throw NoExport("AdiabaticFillTemperature");
			}
			try
			{
				return SIM_AdiabaticFillTemperature(gammaMix, massA, tempA, massB, tempB);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_AdiabaticFillTemperature");
				throw NoExport("AdiabaticFillTemperature");
			}
		}

		[DllImport("SimDLL")]
		private static extern float SIM_EqualizeSingleSpeciesMass(float molarMass, float massA, float tempA, float volumeA, float massB, float tempB, float volumeB, float rate);

		/// <summary>
		/// How much mass of ONE shared species should move from container B into container A
		/// this step, to equalize their partial pressures -- positive means A gains (from B),
		/// negative means A loses (to B). Same physics as the native per-cell mixing kernel's
		/// own equalization step (<c>gas::MixPair</c>, <c>sim/gas_mixture.h</c>), generalized off
		/// two cells sharing one fixed volume to two independent containers with their own
		/// volumes/temperatures -- e.g. a tank plumbed to a pipe with no valve between them,
		/// which should behave as ONE connected system sharing pressure, not an active pump
		/// moving mass at a fixed rate. Directionality belongs in explicit valve buildings, as in
		/// Stationeers, never in a storage tank itself.
		///
		/// <paramref name="rate"/> damps the step the same way the native mixing kernel's own
		/// rate parameter does -- <c>MixPair</c> carries a fixed extra *0.5 on top of it, so even
		/// <c>rate=1.0</c> only closes HALF the pressure gap in one call, converging
		/// geometrically over repeated calls rather than snapping to equilibrium instantly (a
		/// caller polling once a second converges over a few real seconds --
		/// verified in <c>vftest.cpp</c>). Pure function -- no simulation state involved at all,
		/// not even the element table (molarMass is a direct parameter), so this needs no native
		/// rendezvous either.
		/// </summary>
		public static float EqualizeSingleSpeciesMass(float molarMass, float massA, float tempA, float volumeA, float massB, float tempB, float volumeB, float rate)
		{
			if (unavailable)
			{
				throw NoExport("EqualizeSingleSpeciesMass");
			}
			try
			{
				return SIM_EqualizeSingleSpeciesMass(molarMass, massA, tempA, volumeA, massB, tempB, volumeB, rate);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_EqualizeSingleSpeciesMass");
				throw NoExport("EqualizeSingleSpeciesMass");
			}
		}

		/// <summary>
		/// The batch counterpart to <see cref="IsRoomOwned"/>/<see cref="TryGetDominant"/>, for
		/// overlay colouring: <c>PropertyTextures.UpdateSolidLiquidGasMass</c> reads
		/// <c>Grid.Element</c>/<c>Grid.Mass</c> for every cell in the active world on an
		/// <c>ISim200ms</c> tick. Doing that one cell at a time through <see cref="IsRoomOwned"/>
		/// would mean one <c>WaitIdle()</c> sim-thread rendezvous PER CELL, tens of thousands of
		/// them every 200ms on a real map -- exactly the per-frame/per-cell misuse
		/// <see cref="IsRoomOwned"/>'s own doc comment already warns against. This does ONE
		/// rendezvous for the whole batch instead.
		///
		/// <paramref name="cells"/>, <paramref name="outOwned"/>, <paramref name="outDominant"/>,
		/// and <paramref name="outMass"/> must all be the same length -- caller-allocated and
		/// reused across calls (e.g. once per texture-chunk-sized batch, not once per call) so a
		/// 200ms-cadence caller doesn't allocate on every tick. No assumption is made about
		/// batch size or cell ordering (not a rect, not a row) -- a caller can match whatever
		/// chunking <c>UpdateTextureThreaded</c> already uses.
		///
		/// For index i: <c>outOwned[i]</c> is true iff that cell's ROOM has been promoted --
		/// not merely "this cell currently holds mixture mass." A promoted room legitimately
		/// sitting at zero real gas still reports owned=true, because that zero is the real
		/// answer a caller must trust over vanilla's stale <c>Grid.Mass</c>. Only where
		/// <c>outOwned[i]</c> is true are <c>outDominant[i]</c>/<c>outMass[i]</c> meaningful;
		/// where it's false the caller's own answer is "fall back to vanilla for this cell,"
		/// same collapse as every other facade method here.
		/// </summary>
		public static unsafe int TryGetBatch(int[] cells, bool[] outOwned, ushort[] outDominant,
			float[] outMass)
		{
			return TryGetBatch(cells, outOwned, outDominant, outMass, cells.Length);
		}

		/// <summary>
		/// As above, but for a caller whose buffers are REUSED and therefore allowed to be larger
		/// than the batch. Only the first <paramref name="count"/> entries are read or written.
		///
		/// This overload exists because the buffers-must-match-exactly rule quietly forced every
		/// caller to allocate a fresh set per call, which is the opposite of what this method's own
		/// doc comment asks for ("caller-allocated and reused across calls"). The overlay texture
		/// hook that finally consumed it was allocating about 110 KB per frame per property as a
		/// result -- see Mod1's OverlayTexturePatch.ScratchBuffers for that measurement.
		/// </summary>
		public static unsafe int TryGetBatch(int[] cells, bool[] outOwned, ushort[] outDominant,
			float[] outMass, int count)
		{
			if (count < 0 || count > cells.Length || count > outOwned.Length
				|| count > outDominant.Length || count > outMass.Length)
			{
				throw new ArgumentException(
					"count must be non-negative and no larger than any of cells/outOwned/"
					+ "outDominant/outMass");
			}
			if (count == 0)
			{
				return 0;
			}

			// Pooled per thread for the same reason the caller pools its own four: this runs once
			// per overlay property per frame, and a fresh byte[] here would put back a fifth of
			// the garbage the caller just stopped producing.
			byte[] ownedBytes = ownedScratch;
			if (ownedBytes == null || ownedBytes.Length < count)
			{
				ownedBytes = new byte[count];
				ownedScratch = ownedBytes;
			}
			else
			{
				// MUST be cleared. `new byte[count]` was zero-filled by the runtime on every call,
				// and the native query is only documented to WRITE the cells it owns -- so a
				// pooled buffer that kept a previous, larger batch's bytes would report cells as
				// owned that this batch never asked about. Pooling the array without this line
				// swaps a garbage problem for a correctness one.
				Array.Clear(ownedBytes, 0, count);
			}
			if (unavailable)
			{
				// Nothing owned, nothing written -- the same answer a world that never activated
				// the mixture layer gets, which every caller already handles.
				for (int i = 0; i < count; i++)
				{
					outOwned[i] = false;
				}
				return 0;
			}
			int written;
			fixed (int* cellsPtr = cells)
			fixed (byte* ownedPtr = ownedBytes)
			fixed (ushort* dominantPtr = outDominant)
			fixed (float* massPtr = outMass)
			{
				try
				{
					written = SIM_GasMassBatchQuery(cellsPtr, count, ownedPtr, dominantPtr, massPtr);
				}
				catch (EntryPointNotFoundException)
				{
					MarkUnavailable("SIM_GasMassBatchQuery");
					written = 0;
				}
				catch (DllNotFoundException e)
				{
					ReportMissingLibrary(e);
					written = 0;
				}
			}
			for (int i = 0; i < count; i++)
			{
				outOwned[i] = ownedBytes[i] == 1;
			}
			return written;
		}

		[ThreadStatic]
		private static byte[] ownedScratch;

		/// <summary>
		/// The total mass, across every species in <paramref name="cell"/>'s gas mixture, that
		/// Klei's own <c>GameTags.Breathable</c> tag would call breathable -- what
		/// <c>GasBreatherFromWorldProvider.GetBreathableCellMass</c> computes for a single vanilla
		/// element, generalized to a multi-species mixture instead of collapsing to whichever
		/// species <see cref="TryGetDominant"/> would report.
		///
		/// This only answers "how much is breathable here". Vanilla breathing reads
		/// <c>Grid.Mass[cell]</c>/<c>Grid.Element[cell]</c>; a mod that wants breathing to follow
		/// the mixture patches <c>GetBreathableCellMass</c> to substitute this answer for a
		/// promoted cell (<see cref="IsRoomOwned"/>) and fall through to vanilla otherwise.
		/// </summary>
		/// <param name="cell">A game cell index, same space as every other per-cell call here.</param>
		/// <param name="isBreathableElement">Callback deciding whether one ElementTable index
		/// counts as breathable. Deliberately not hardcoded to <c>GameTags.Breathable</c> in this
		/// framework layer -- the framework exposes the real mixture data, and the caller
		/// (typically with Klei's own tag) supplies the vanilla-specific semantics, same separation as
		/// every other facade method in this class.</param>
		/// <returns>The summed mass of every species this cell's mixture holds that
		/// <paramref name="isBreathableElement"/> accepts -- zero if the cell holds no
		/// gas-mixture state, or none of its species qualify.</returns>
		public static float GetBreathableMass(int cell, Func<ushort, bool> isBreathableElement)
		{
			GasComponent[] all = TryGetComposition(cell);
			float total = 0f;
			for (int i = 0; i < all.Length; i++)
			{
				if (isBreathableElement(all[i].ElementIdx))
				{
					total += all[i].MassKg;
				}
			}
			return total;
		}

		// Bounds the flood-fill/redistribute below -- protects against a pathological huge
		// network (or a real base-wide pipe grid) from turning one exchange into an unbounded
		// per-tick cost. Far more than any single test scenario needs.
		//
		// `ConduitNetworks` answers network membership from the game's own partition, so these two
		// flood fills are not the usual way a network is resolved -- `PipeNetworkFacade` uses them only as the fallback for the frames between a
		// pipe being placed and `UtilityNetworkManager.Update` rebuilding, plus the equalisers
		// below, plus the rig check that the cache equals the walk. So this cap bounds a rare path
		// rather than every network read; the cached partition has no cap at all, deliberately: a
		// capped walk reports a run of more than 500 tiles as the mass, volume and therefore the
		// PRESSURE of an arbitrary 500-tile subset of itself.
		private const int MaxPipeNetworkTiles = 500;

		/// <summary>
		/// Every gas-conduit cell reachable from <paramref name="startCell"/> by walking
		/// 4-connected neighbors that also have a gas conduit -- a real connected pipe run,
		/// the same shape <see cref="IsRoomOwned"/>'s native room flood-fill uses for open
		/// cells (<c>gas_rooms.h</c>), just walked here in managed code since conduit topology
		/// is <c>Grid.Objects</c>/<c>ObjectLayer.GasConduit</c> data, not anything the native
		/// per-cell world tracks (a pipe is not a cell -- see
		/// <c>GasMixtureFacade.TryGetConduitPressure</c>'s own doc comment). Capped at
		/// <see cref="MaxPipeNetworkTiles"/>; a network larger than that returns exactly that
		/// many cells (an incomplete but still-safe partial fill) rather than growing without
		/// bound.
		/// </summary>
		/// <summary>Neighbour deltas in the order the flood fills walk them: right, left, up, down.</summary>
		private static readonly int[] NeighbourDX = { 1, -1, 0, 0 };

		private static readonly int[] NeighbourDY = { 0, 0, 1, -1 };

		/// <summary>
		/// The connection bit pointing FROM a tile TOWARDS each neighbour, in the same order as
		/// <see cref="NeighbourDX"/>.
		/// </summary>
		private static readonly UtilityConnections[] NeighbourBit =
		{
			UtilityConnections.Right,
			UtilityConnections.Left,
			UtilityConnections.Up,
			UtilityConnections.Down,
		};

		/// <summary>
		/// The bit pointing BACK from the neighbour, same order. A join needs both.
		/// </summary>
		private static readonly UtilityConnections[] ReciprocalBit =
		{
			UtilityConnections.Left,
			UtilityConnections.Right,
			UtilityConnections.Down,
			UtilityConnections.Up,
		};

		/// <summary>
		/// Whether two ADJACENT conduit tiles are actually part of the same network.
		///
		/// Adjacency is not connection, and walking to any adjacent conduit tile is not what ONI
		/// does or what a player sees. Vanilla's own Gas Filter settles it -- it is a 3x1 building whose input (-1,0), output (+1,0) and secondary
		/// output (0,0) sit in a row of three MUTUALLY ADJACENT cells and are three separate
		/// networks, which is the entire mechanism of a filter. Treating adjacency as connection
		/// would merge every pipe that happens to run next to another one.
		///
		/// It matters beyond reporting. <c>PipeNetworkFacade.TryGetNetworkState</c> is built on
		/// these fills, so a machine reading several ports whose pipes run near each other would
		/// see ONE network on all of them, with identical pressures and no differential.
		///
		/// Ground truth is the game's own connection grid,
		/// <c>UtilityNetworkManager.GetConnections(cell, is_physical_building: false)</c>, which
		/// is what <c>SetConnections</c> writes during a stamp and what the player draws by hand.
		/// BOTH tiles must point at each other: ONI's own rebuild treats a one-sided bit as no
		/// connection, and so must this. Falls back to plain adjacency only when the network
		/// manager does not exist yet, which is a state no gameplay code is in.
		/// </summary>
		private static bool ConduitsJoined(int cell, int neighbor, int direction, bool gas)
		{
			IUtilityNetworkMgr manager = Game.Instance != null
				? (gas
					? (IUtilityNetworkMgr)Game.Instance.gasConduitSystem
					: (IUtilityNetworkMgr)Game.Instance.liquidConduitSystem)
				: null;
			if (manager == null)
			{
				return true;
			}
			UtilityConnections from = manager.GetConnections(cell, false);
			UtilityConnections to = manager.GetConnections(neighbor, false);
			return (from & NeighbourBit[direction]) != 0
				&& (to & ReciprocalBit[direction]) != 0;
		}

		public static List<int> FloodFillPipeNetwork(int startCell)
		{
			var result = new List<int>();
			if (!Grid.IsValidCell(startCell) || Grid.Objects[startCell, (int)ObjectLayer.GasConduit] == null)
			{
				return result;
			}

			var visited = new HashSet<int>();
			var queue = new Queue<int>();
			visited.Add(startCell);
			queue.Enqueue(startCell);

			while (queue.Count > 0 && result.Count < MaxPipeNetworkTiles)
			{
				int cell = queue.Dequeue();
				result.Add(cell);

				for (int i = 0; i < 4; i++)
				{
					int neighbor = Grid.OffsetCell(cell, NeighbourDX[i], NeighbourDY[i]);
					if (!Grid.IsValidCell(neighbor) || visited.Contains(neighbor))
					{
						continue;
					}
					if (Grid.Objects[neighbor, (int)ObjectLayer.GasConduit] == null)
					{
						continue;
					}
					if (!ConduitsJoined(cell, neighbor, i, gas: true))
					{
						continue;
					}
					visited.Add(neighbor);
					queue.Enqueue(neighbor);
				}
			}

			return result;
		}

		/// <summary>
		/// STATIONEERS-STYLE NETWORK PRESSURE: vanilla gas conduits are per-TILE objects
		/// (<c>ConduitFlow.RebuildConnections</c> calls <c>soaInfo.AddConduit</c> once per pipe
		/// tile, not once per connected network), so mass only ever moves between immediately
		/// adjacent tiles each tick -- a real, visible "flow travel time" along a pipe run. That
		/// is a vanilla ONI modeling choice, not a law of physics; Stationeers treats an
		/// unbroken pipe run (no valve) as ONE connected network sharing pressure, not a chain of
		/// independent buckets waiting to slowly equalize.
		///
		/// This forces that: floods out from <paramref name="startCell"/>
		/// (<see cref="FloodFillPipeNetwork"/>), sums the real mass every tile in the network
		/// currently holds (in case vanilla's own per-tile flow already left it uneven), and
		/// writes the total back out EVENLY across every tile via <c>ConduitFlow.SetContents</c>
		/// -- so every tile in the run reads the identical, correct, whole-network state
		/// immediately, not "whichever tile mass happens to have reached so far." Call this
		/// after any exchange that touches the network (a pump dispensing, a tank
		/// pulling/pushing) so every other read site (this mod's own tooltip/overlay/debug grid,
		/// and vanilla's own hover text) sees the real, current, network-wide answer without
		/// needing pooled-read logic of their own -- a plain single-tile
		/// <c>ConduitFlow.GetContents</c> already returns the right answer once this has run.
		///
		/// One temperature per network matches Stationeers: its <c>AtmosphericsNetwork</c> holds
		/// ONE <c>Atmosphere</c> per <c>PipeNetwork</c>, and each segment exchanges heat with its
		/// own grid into that one state. The levelling handles three cases:
		///
		///   MIXED SPECIES. A conduit tile holds one element, so ONI cannot hold Stationeers'
		///      mixture in one tile: a network carrying two species is handed back to vanilla's own
		///      per-tile mover, untouched, until it carries one species again. See
		///      <see cref="MixedNetworkReleases"/>.
		///   GERMS. Germs ride the mass: one disease is spread evenly and exactly (integer
		///      remainders to the first tiles); two diseases meeting are folded with Klei's own
		///      <c>SimUtil.CalculateFinalDiseaseInfo</c>, the rule <c>ConduitFlow.UpdateConduit</c>
		///      applies when two packets merge. See <see cref="DiseaseMerges"/>.
		///   RELEASE. A managed cell holds a LEASE of <see cref="ManagedLeaseSeconds"/> of game
		///      time, renewed by every levelling; the prune drops a cell whose lease ran out, and
		///      the run policy this class set on it is withdrawn with it. A consumer must call the
		///      prune periodically for a line nobody levels any more to come back (Mod 1 does, at 1 Hz).
		/// </summary>
		/// <summary>
		/// Every cell <see cref="EqualizePipeNetwork"/> has ever redistributed -- the set a
		/// Harmony patch on vanilla's own <c>ConduitFlow.UpdateConduit</c> checks to skip
		/// vanilla's per-tile mover on pipes this mod manages (see that patch's own doc comment
		/// for why: vanilla's own flow, left running, actively fights this redistribution --
		/// found live, as pipe pressure stuck at exactly half the tank's instead of
		/// converging). Public so a Harmony patch in the flagship mod (a different assembly) can
		/// read it without a second copy of the flood-fill.
		///
		/// Expiry: <see cref="PruneManagedConduitCells"/> removes a cell once its pipe is
		/// actually gone OR its lease (<see cref="ManagedLeaseSeconds"/>) has run out --
		/// nothing has levelled it lately, so nothing manages it and vanilla's mover must have it
		/// back. Called at the top of <see cref="EqualizePipeNetwork"/>; a consumer also calls it
		/// on its own cadence so a line whose last tank is gone is released.
		/// </summary>
		public static readonly HashSet<int> ManagedConduitCells = new HashSet<int>();

		/// <summary>
		/// How long, in seconds of GAME time, a cell stays in <see cref="ManagedConduitCells"/> /
		/// <see cref="ManagedLiquidConduitCells"/> after the last levelling that covered it.
		/// Five seconds is five of Mod 1's 1 s gas-tank ticks and twenty-five of
		/// its 0.2 s liquid-tank ticks, so a line its tank still levels never lapses, and a line
		/// whose tank is gone is back on vanilla's mover within ~6 s (lease plus one 1 Hz prune).
		/// A clock that went BACKWARDS (a save loaded) lapses every lease.
		/// </summary>
		public static float ManagedLeaseSeconds = 5f;

		/// <summary>Networks a levelling found carrying more than one element and handed back to
		/// vanilla's own mover instead of levelling. Cumulative for the
		/// session.</summary>
		public static int MixedNetworkReleases { get; private set; }

		/// <summary>Times a levelling met two different diseases on one network and folded them
		/// with Klei's <c>SimUtil.CalculateFinalDiseaseInfo</c> -- the one
		/// place the germ count is not conserved exactly, by vanilla's own merge rule. Cumulative
		/// for the session.</summary>
		public static int DiseaseMerges { get; private set; }

		/// <summary>Managed cells the prune released because their lease ran out,
		/// as opposed to because their conduit was gone. Cumulative for the
		/// session.</summary>
		public static int ManagedLeasesExpired { get; private set; }

		private static readonly Dictionary<int, float> gasLease = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> liquidLease = new Dictionary<int, float>();

		// Start cells this class stored a ManagedRunPolicy on, with the flags it stored, so the
		// prune withdraws exactly those -- and only while the cell still holds what this class put
		// there. SimConduitNetworks keys policies by CELL, so another mod's policy on the same cell
		// is indistinguishable by key alone: compared, never assumed.
		private static readonly Dictionary<int, ConduitNetworkPolicy> gasPolicyCells =
			new Dictionary<int, ConduitNetworkPolicy>();
		private static readonly Dictionary<int, ConduitNetworkPolicy> liquidPolicyCells =
			new Dictionary<int, ConduitNetworkPolicy>();

		/// <summary>
		/// What the sim should do, of its own accord, to every run under this framework's
		/// managed-pipe regime -- the runs <see cref="EqualizePipeNetwork"/> and
		/// <see cref="EqualizeLiquidNetwork"/> take over. <see cref="ConduitNetworkPolicy.None"/>
		/// (the default) leaves them to Klei's arithmetic, so the framework itself changes
		/// nothing; a consumer opts in at load. Applied through
		/// <see cref="SimConduitNetworks.SetPolicy"/> keyed on each equalise call's start cell, so
		/// it follows the run through every rebuild and costs nothing when it is unchanged.
		///
		/// <see cref="ConduitNetworkPolicy.Phase"/> is only half an opt-in: the sim decides, and
		/// <see cref="SimConduitNetworks.Install"/> is what carries the decisions out.
		/// <see cref="ConduitNetworkPolicy.Mix"/> exchanges heat between neighbouring conduits only,
		/// so it is safe on a run that crosses both rooms of a heat pump; its doc says why it is not
		/// Stationeers' whole-network mix.
		/// </summary>
		public static ConduitNetworkPolicy ManagedRunPolicy = ConduitNetworkPolicy.None;

		/// <summary>The coupling <see cref="ManagedRunPolicy"/> uses when it includes
		/// <see cref="ConduitNetworkPolicy.Mix"/>: in (0, <see cref="SimConduitNetworks.MaxMixFraction"/>],
		/// and a value outside that is refused by <see cref="SimConduitNetworks.SetPolicy"/>, so the
		/// run gets no policy at all.</summary>
		public static float ManagedRunMixFraction = SimConduitNetworks.MaxMixFraction;

		private static void ApplyManagedRunPolicy(int startCell, PipeContentType contentType)
		{
			if (ManagedRunPolicy == ConduitNetworkPolicy.None)
			{
				return;
			}
			// Never overwrite a policy someone else stored on this exact cell (SetPolicy replaces
			// the cell's entry). Their run still gets their flags, and SetPolicy ORs every cell of a
			// run, so this class's flags still apply wherever another of its start cells sits.
			Dictionary<int, ConduitNetworkPolicy> ours =
				contentType == PipeContentType.Liquid ? liquidPolicyCells : gasPolicyCells;
			ConduitNetworkPolicy stored = SimConduitNetworks.PolicyStoredAt(startCell, contentType);
			ConduitNetworkPolicy mine;
			bool isMine = ours.TryGetValue(startCell, out mine) && mine == stored;
			if (stored != ConduitNetworkPolicy.None && !isMine)
			{
				ours.Remove(startCell);
				ForeignPolicyCellsSkipped++;
				return;
			}
			if (SimConduitNetworks.SetPolicy(startCell, contentType, ManagedRunPolicy, ManagedRunMixFraction))
			{
				ours[startCell] = ManagedRunPolicy;
			}
		}

		/// <summary>Times <see cref="ApplyManagedRunPolicy"/> found a policy it did not store on its
		/// start cell and left it alone. Cumulative for the session.</summary>
		public static int ForeignPolicyCellsSkipped { get; private set; }

		/// <summary>Withdraws the run policy this class stored on <paramref name="cell"/>, if the
		/// cell still holds exactly that; a policy another caller has since stored there stays.</summary>
		private static void WithdrawOurPolicy(Dictionary<int, ConduitNetworkPolicy> ours, int cell,
			PipeContentType type)
		{
			ConduitNetworkPolicy mine;
			if (!ours.TryGetValue(cell, out mine))
			{
				return;
			}
			ours.Remove(cell);
			if (SimConduitNetworks.PolicyStoredAt(cell, type) == mine)
			{
				SimConduitNetworks.ClearPolicy(cell, type);
			}
		}

		/// <summary>
		/// Removes every cell from <see cref="ManagedConduitCells"/> that no longer actually has
		/// a gas conduit -- the pipe was deconstructed since this cell was last flagged managed.
		/// A hygiene pass (bounded memory, an accurate set): vanilla's
		/// <c>ConduitFlow.UpdateConduit</c> is only ever invoked for a conduit that still exists,
		/// so a stale entry is dead weight rather than a wrong skip. No separate timer: called from
		/// <see cref="EqualizePipeNetwork"/> itself, so the set self-cleans every time any managed
		/// network actually gets touched.
		/// </summary>
		public static void PruneManagedConduitCells()
		{
			PruneManaged(gas: true);
		}

		public static void EqualizePipeNetwork(int startCell)
		{
			LevelNetwork(startCell, gas: true);
		}

		[DllImport("SimDLL")]
		private static extern float SIM_LiquidVolumeFromMass(float massKg, float densityKgM3);

		/// <summary>
		/// Volume (m^3) that <paramref name="massKg"/> of a liquid with density
		/// <paramref name="densityKgM3"/> (kg/m^3 -- <c>Element.density</c>, already real vanilla
		/// per-element data, no new table needed) occupies. 0 for a non-positive density.
		/// See <c>sim/liquid_mixture.h</c>'s <c>VolumeFromMass</c> for the full reasoning: liquid
		/// is tracked by volume, not by the ideal-gas pressure <see cref="TryComputePressure"/>
		/// uses, as in Stationeers' own liquid model.
		/// </summary>
		public static float LiquidVolumeFromMass(float massKg, float densityKgM3)
		{
			if (unavailable)
			{
				throw NoExport("LiquidVolumeFromMass");
			}
			try
			{
				return SIM_LiquidVolumeFromMass(massKg, densityKgM3);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_LiquidVolumeFromMass");
				throw NoExport("LiquidVolumeFromMass");
			}
		}

		/// <summary>
		/// Liquid counterpart to <see cref="TryGetConduitPressure"/>: fill fraction (0..1, can
		/// exceed 1 for an over-capacity segment -- not clamped, same "report the real number"
		/// policy as the pressure reading) of the liquid sitting in a connected pipe segment at
		/// <paramref name="cell"/>, instead of a pressure -- liquids are volume-tracked, not
		/// ideal-gas, per this class's own <c>EqualizeLiquidVolumeMass</c> doc comment. Density
		/// and conduit capacity are caller-supplied rather than fixed constants here (unlike
		/// <see cref="TryGetConduitPressure"/>'s own <see cref="GasConduitVolumeM3"/>): real per-species
		/// density belongs to <see cref="MaterialPropertyRegistry"/>, so the caller passes whatever
		/// value it already uses for its own tank rather than this method inventing a second,
		/// possibly inconsistent one (the overload below resolves it from the registry).
		/// Liquid conduits only (<c>Game.Instance.liquidConduitFlow</c>). Returns <c>false</c> for
		/// an unconnected or empty segment.
		/// </summary>
		public static bool TryGetLiquidConduitFillFraction(int cell, float densityKgM3, float conduitCapacityM3, out float fraction)
		{
			fraction = 0f;
			if (!Grid.IsValidCell(cell) || conduitCapacityM3 <= 0f)
			{
				return false;
			}
			ConduitFlow liquidFlow = Game.Instance.liquidConduitFlow;
			if (liquidFlow == null || !liquidFlow.HasConduit(cell))
			{
				return false;
			}
			ConduitFlow.ConduitContents contents = liquidFlow.GetContents(cell);
			if (contents.mass <= 0f)
			{
				return false;
			}
			fraction = LiquidVolumeFromMass(contents.mass, densityKgM3) / conduitCapacityM3;
			return true;
		}

		/// <summary>
		/// <see cref="TryGetLiquidConduitFillFraction(int,float,float,out float)"/> with the
		/// density resolved per species from <see cref="MaterialPropertyRegistry"/> instead of
		/// supplied by the caller, falling back to <paramref name="fallbackDensityKgM3"/> for a
		/// substance the registry has no record for.
		///
		/// Prefer this overload. A conduit already knows what it is carrying
		/// (<c>ConduitContents.element</c>), so a caller passing one fixed density for every
		/// liquid in the game is discarding information it already had, reading every liquid as
		/// though it were water. The explicit-density overload remains for a caller that genuinely wants to
		/// impose one (a comparison readout, or a container whose contents are not a real ONI
		/// element).
		/// </summary>
		public static bool TryGetLiquidConduitFillFractionForSpecies(int cell, float conduitCapacityM3,
			float fallbackDensityKgM3, out float fraction)
		{
			fraction = 0f;
			if (!Grid.IsValidCell(cell) || conduitCapacityM3 <= 0f)
			{
				return false;
			}
			ConduitFlow liquidFlow = Game.Instance.liquidConduitFlow;
			if (liquidFlow == null || !liquidFlow.HasConduit(cell))
			{
				return false;
			}
			ConduitFlow.ConduitContents contents = liquidFlow.GetContents(cell);
			if (contents.mass <= 0f)
			{
				return false;
			}
			float densityKgM3 = MaterialPropertyRegistry.TryGetLiquidDensityKgPerM3(
				contents.element, out float registryDensityKgM3)
				? registryDensityKgM3
				: fallbackDensityKgM3;
			fraction = LiquidVolumeFromMass(contents.mass, densityKgM3) / conduitCapacityM3;
			return true;
		}

		[DllImport("SimDLL")]
		private static extern float SIM_EqualizeLiquidVolumeMass(float densityKgM3, float massA, float capacityA_m3, float massB, float capacityB_m3, float rate);

		/// <summary>
		/// How much mass of ONE shared liquid species should move from container B into
		/// container A this step, to equalize their FILL FRACTION (volume / capacity) -- the
		/// liquid counterpart to <see cref="EqualizeSingleSpeciesMass"/>, built on
		/// <c>sim/liquid_mixture.h</c>'s <c>EqualizeLiquidVolume</c> instead of
		/// <c>gas::EqualizeSingleSpecies</c>. Same physics motivation as the gas version (a tank
		/// plumbed to a pipe with no valve between them is one connected system, not an active
		/// pump), different underlying model because liquids and gases are not the same kind of
		/// object physically: real Stationeers equalizes liquid networks by volume ratio
		/// (<c>RemoveLiquidToEqualize</c>), never by partial pressure. Positive means A gains
		/// (from B), negative means A loses (to B). Same <c>rate</c>/damping contract as
		/// <see cref="EqualizeSingleSpeciesMass"/> -- carries the same extra *0.5 on top of
		/// <paramref name="rate"/>, converging geometrically over repeated calls.
		/// </summary>
		public static float EqualizeLiquidVolumeMass(float densityKgM3, float massA, float capacityA_m3, float massB, float capacityB_m3, float rate)
		{
			if (unavailable)
			{
				throw NoExport("EqualizeLiquidVolumeMass");
			}
			try
			{
				return SIM_EqualizeLiquidVolumeMass(densityKgM3, massA, capacityA_m3, massB, capacityB_m3, rate);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_EqualizeLiquidVolumeMass");
				throw NoExport("EqualizeLiquidVolumeMass");
			}
		}

		/// <summary>
		/// Liquid counterpart to <see cref="ManagedConduitCells"/> -- a SEPARATE set, not shared
		/// with the gas one, because a single cell can legitimately host both a gas conduit and a
		/// liquid conduit at once (two different <c>ObjectLayer</c>s over the same tile); a
		/// shared set keyed on cell alone would let managing one conduit type wrongly suppress
		/// vanilla's own mover for the OTHER type on the same tile. Pruned by
		/// <see cref="PruneManagedLiquidConduitCells"/>, called automatically by
		/// <see cref="EqualizeLiquidNetwork"/>.
		/// </summary>
		public static readonly HashSet<int> ManagedLiquidConduitCells = new HashSet<int>();

		/// <summary>
		/// Liquid counterpart to <see cref="PruneManagedConduitCells"/> -- removes any cell whose
		/// liquid conduit is gone or whose lease has run out.
		/// </summary>
		public static void PruneManagedLiquidConduitCells()
		{
			PruneManaged(gas: false);
		}

		/// <summary>
		/// Liquid counterpart to <see cref="FloodFillPipeNetwork"/> -- walks
		/// <c>ObjectLayer.LiquidConduit</c> instead of <c>ObjectLayer.GasConduit</c>. Same
		/// per-tile-conduit shape and same <see cref="MaxPipeNetworkTiles"/> cap.
		/// </summary>
		public static List<int> FloodFillLiquidNetwork(int startCell)
		{
			var result = new List<int>();
			if (!Grid.IsValidCell(startCell) || Grid.Objects[startCell, (int)ObjectLayer.LiquidConduit] == null)
			{
				return result;
			}

			var visited = new HashSet<int>();
			var queue = new Queue<int>();
			visited.Add(startCell);
			queue.Enqueue(startCell);

			while (queue.Count > 0 && result.Count < MaxPipeNetworkTiles)
			{
				int cell = queue.Dequeue();
				result.Add(cell);

				for (int i = 0; i < 4; i++)
				{
					int neighbor = Grid.OffsetCell(cell, NeighbourDX[i], NeighbourDY[i]);
					if (!Grid.IsValidCell(neighbor) || visited.Contains(neighbor))
					{
						continue;
					}
					if (Grid.Objects[neighbor, (int)ObjectLayer.LiquidConduit] == null)
					{
						continue;
					}
					if (!ConduitsJoined(cell, neighbor, i, gas: false))
					{
						continue;
					}
					visited.Add(neighbor);
					queue.Enqueue(neighbor);
				}
			}

			return result;
		}

		/// <summary>
		/// Liquid counterpart to <see cref="EqualizePipeNetwork"/> -- same fix for the same real
		/// bug (vanilla's own per-tile <c>ConduitFlow.UpdateConduit</c> mover fighting a
		/// network-wide redistribution), applied to <c>Game.Instance.liquidConduitFlow</c>
		/// instead of the gas flow. See that method's own doc comment for the full mechanism;
		/// not re-explained here.
		/// </summary>
		/// <summary>
		/// Below this per-tile share, an equalisation writes the network's whole remaining mass
		/// into a SINGLE tile and empties the rest, instead of smearing a sub-milligram share
		/// across every tile.
		///
		/// Without it, a Water Sieve can sit permanently on vanilla's "Pipe Blocked" status with
		/// its output tile holding <c>massKg: 1.027761E-24</c> -- float dust, left by dividing a
		/// nearly-drained network evenly across its cells. `ConduitFlow.IsConduitEmpty` is literally
		/// `contents.mass &lt;= 0f`, and 1e-24 is not &lt;= 0, so
		/// `RequireOutputs` read the pipe as occupied forever and pulled the sieve's
		/// `pipesHaveRoom` Operational Requirement flag false.
		///
		/// The dust is worse than one stuck status item: a conduit tile holds exactly ONE element
		/// (`ConduitFlow.AddElement` returns 0 outright for a different element), so a 1e-24 kg
		/// ghost of the last species to pass through locks that tile against every other species
		/// indefinitely.
		///
		/// CONJURED VALUE -- vanilla has no epsilon of its own to borrow here (`ConduitFlow` carries
		/// MAX_LIQUID_MASS = 10f and MAX_GAS_MASS = 1f and nothing at the bottom of the range).
		/// 1e-6 kg is one milligram: six orders of magnitude under a single full gas tile, eighteen
		/// orders above the dust shown above, and far below anything a player or a test can
		/// see.
		///
		/// Consolidating rather than deleting is deliberate: MATTER IS CONSERVED is a project rule,
		/// and dropping the remainder -- however small -- would be this mod quietly doing the magic
		/// deletion it exists to remove. The surviving tile also keeps the network's mass-weighted
		/// average temperature, so the heat capacity travels with the mass and enthalpy balances
		/// too.
		/// </summary>
		private const float NegligibleTileMassKg = 1e-6f;

		public static void EqualizeLiquidNetwork(int startCell)
		{
			LevelNetwork(startCell, gas: false);
		}

		/// <summary>
		/// The one levelling both <see cref="EqualizePipeNetwork"/> and
		/// <see cref="EqualizeLiquidNetwork"/> perform (one copy, so each fix is written once):
		/// flood the network out from
		/// <paramref name="startCell"/>, and unless it carries more than one element, write every
		/// tile the network's mean mass, its mass-weighted temperature and an even share of its
		/// germs. The liquid side also moves Layer E1's dissolved cargo with the mass, and both
		/// check that the levelling conserved mass.
		/// </summary>
		private static void LevelNetwork(int startCell, bool gas)
		{
			HashSet<int> managed = gas ? ManagedConduitCells : ManagedLiquidConduitCells;
			PruneManaged(gas);
			List<int> cells = gas ? FloodFillPipeNetwork(startCell) : FloodFillLiquidNetwork(startCell);
			if (cells.Count == 0)
			{
				return;
			}

			ConduitFlow flow = gas ? Game.Instance.gasConduitFlow : Game.Instance.liquidConduitFlow;

			float totalMass = 0f;
			float weightedTempSum = 0f;
			SimHashes element = SimHashes.Vacuum;
			byte diseaseIdx = byte.MaxValue;
			long diseaseCount = 0;
			bool merged = false;

			for (int i = 0; i < cells.Count; i++)
			{
				ConduitFlow.ConduitContents contents = flow.GetContents(cells[i]);
				if (contents.mass <= 0f)
				{
					continue;
				}
				if (element == SimHashes.Vacuum)
				{
					element = contents.element;
				}
				else if (contents.element != element)
				{
					// A second species on a GAS run: level it as one mixture, species by tile (fw
					// 0.107, LevelGasRun). Only a run with more species than tiles cannot be.
					if (gas && LevelGasRun(cells, flow, startCell, SimHashes.Vacuum, 0f, 0f, 0f, null, out float unused))
					{
						return;
					}
					// D1. A second species: hand the whole network back to vanilla untouched.
					ReleaseNetwork(cells, gas);
					MixedNetworkReleases++;
					if (!reportedMixedRelease)
					{
						reportedMixedRelease = true;
						FrameworkLog.Info(string.Format(
							"GasMixtureFacade: a managed {0} network ({1} cell(s), from cell {2}) carries "
							+ "both {3} and {4}; levelling it would convert one into the other, so it is "
							+ "left to vanilla's per-tile mover until it carries one element. Reported once "
							+ "per session; MixedNetworkReleases counts every time.",
							gas ? "gas" : "liquid", cells.Count, startCell, element, contents.element));
					}
					return;
				}
				totalMass += contents.mass;
				weightedTempSum += contents.mass * contents.temperature;
				merged |= FoldDisease(ref diseaseIdx, ref diseaseCount, contents.diseaseIdx, contents.diseaseCount);
			}

			float now = GameClock.Instance != null ? GameClock.Instance.GetTime() : -1f;
			Dictionary<int, float> lease = gas ? gasLease : liquidLease;
			for (int i = 0; i < cells.Count; i++)
			{
				managed.Add(cells[i]);
				lease[cells[i]] = now;
			}
			ApplyManagedRunPolicy(startCell, gas ? PipeContentType.Gas : PipeContentType.Liquid);

			if (totalMass <= 0f)
			{
				return;
			}
			if (diseaseCount <= 0)
			{
				diseaseIdx = byte.MaxValue;
				diseaseCount = 0;
			}

			float avgTemp = weightedTempSum / totalMass;
			float perTile = totalMass / cells.Count;

			// See NegligibleTileMassKg -- the case that found the bug: a Water Sieve's output tile
			// left holding 1.027761E-24 kg. Park the whole remainder, and every germ on it, on one
			// tile -- nothing is destroyed -- and leave the others genuinely empty.
			if (perTile < NegligibleTileMassKg)
			{
				flow.SetContents(cells[0], new ConduitFlow.ConduitContents(element, totalMass, avgTemp,
					diseaseIdx, (int)System.Math.Min(diseaseCount, int.MaxValue)));
				for (int i = 1; i < cells.Count; i++)
				{
					flow.SetContents(cells[i], ConduitFlow.ConduitContents.Empty);
				}

				// Dissolved cargo rides the mass, so it goes where the mass just went. Without this the
				// network's whole liquid ends up on one tile and its dissolved gas stays spread
				// over tiles that are now empty -- where the next thing to touch them releases it.
				if (!gas)
				{
					DissolvedCargo.ConduitConsolidate(cells, cells[0]);
					LevelTrappedStore(cells, startCell);
				}
				return;
			}

			for (int i = 0; i < cells.Count; i++)
			{
				flow.SetContents(cells[i], new ConduitFlow.ConduitContents(element, perTile, avgTemp,
					diseaseIdx, DiseaseShare(diseaseCount, cells.Count, i)));
			}

			// Same reason as the consolidate branch above, and the same rule: equal masses carry
			// equal cargo. This method levels a network in one pass rather than moving tile to
			// tile, so there are no pairwise moves for the dissolved-cargo transfer patches to mirror -- it
			// has to be told. Inert when nothing dissolved is in the network.
			if (!gas)
			{
				DissolvedCargo.ConduitSpreadEven(cells);
				LevelTrappedStore(cells, startCell);
			}

			// INVARIANT CHECK. "Spreading a network's mass evenly over its tiles does not change
			// the total" is a real invariant and cheap to check, and because a silent violation
			// here would surface far downstream as physics. It covers the gas side
			// and the germs too (exact unless two diseases were folded, which is vanilla's own
			// lossy merge rule). It reports ONCE per session: this runs per network per tick, so a
			// persistent violation would otherwise write thousands of identical lines and bury
			// whatever else the log was going to say.
			float after = 0f;
			long germsAfter = 0;
			for (int i = 0; i < cells.Count; i++)
			{
				ConduitFlow.ConduitContents written = flow.GetContents(cells[i]);
				after += written.mass;
				germsAfter += written.diseaseCount;
			}
			bool massLost = System.Math.Abs(after - totalMass) > 1e-3f;
			bool germsLost = !merged && diseaseCount <= int.MaxValue && germsAfter != diseaseCount;
			if ((massLost || germsLost) && !reportedEqualizeLoss)
			{
				reportedEqualizeLoss = true;
				FrameworkLog.Error(string.Format(
					"{0} LOST {1} IN PLACE: {2} cell(s), {3:F4} kg in, {4:F4} kg out, delta {5:F4} kg, "
					+ "perTile {6:F6}, element {7}, avgTemp {8:F2} K, germs {9} in, {10} out. Reported "
					+ "once per session.",
					gas ? "EqualizePipeNetwork" : "EqualizeLiquidNetwork", massLost ? "MASS" : "GERMS",
					cells.Count, totalMass, after, after - totalMass, perTile, element, avgTemp,
					diseaseCount, germsAfter));
			}
		}

		// ------------------------------------------------------------------ mixed gas runs

		/// <summary>One species taken out of, or described in, a gas run.</summary>
		public struct GasParcel
		{
			public SimHashes Element;
			public float MassKg;
			public float TemperatureK;
		}

		/// <summary>Gas runs levelled as a mixture of more than one species. Cumulative
		/// for the session.</summary>
		public static int MixedRunsLevelled { get; private set; }

		/// <summary>
		/// Puts <paramref name="massKg"/> of <paramref name="element"/> into the gas run through
		/// <paramref name="cell"/> and levels the run as ONE ATMOSPHERE, whatever else it carries:
		/// Stationeers' <c>Atmosphere.Add</c> into a network's one <c>GasMixture</c>. Returns the mass
		/// accepted, which a full run (every tile at the conduit cap) limits. Unlike
		/// <c>ConduitFlow.AddElement</c> it never refuses a species because the tile under the port
		/// holds another. Makes the run managed, as <see cref="EqualizePipeNetwork"/> does, and counts
		/// as port traffic at <paramref name="cell"/> for <see cref="PipeFlowField"/>.
		/// </summary>
		public static float AddToGasRun(int cell, SimHashes element, float massKg, float temperatureK)
		{
			if (RefuseNonFinite("AddToGasRun", cell, massKg, temperatureK))
			{
				return 0f;
			}
			if (massKg <= 0f || temperatureK <= 0f || Game.Instance == null)
			{
				return 0f;
			}
			List<int> cells = FloodFillPipeNetwork(cell);
			if (cells.Count == 0)
			{
				return 0f;
			}
			PruneManaged(true);
			LevelGasRun(cells, Game.Instance.gasConduitFlow, cell, element, massKg, temperatureK, 0f, null,
				out float accepted);
			return accepted;
		}

		/// <summary>
		/// Takes <paramref name="moles"/> out of the gas run through <paramref name="cell"/> IN
		/// PROPORTION TO ITS COMPOSITION, at the run's one temperature, and levels what is left:
		/// Stationeers' <c>GasMixture.Remove(MoleQuantity, MatterState)</c>. What came out is
		/// appended to <paramref name="removed"/>, one parcel per species. Returns the moles removed
		/// (less than asked when the run holds less). Counts as port traffic at <paramref name="cell"/>.
		/// </summary>
		public static float RemoveFromGasRun(int cell, float moles, List<GasParcel> removed)
		{
			if (RefuseNonFinite("RemoveFromGasRun", cell, moles, 1f))
			{
				return 0f;
			}
			if (moles <= 0f || removed == null || Game.Instance == null)
			{
				return 0f;
			}
			List<int> cells = FloodFillPipeNetwork(cell);
			if (cells.Count == 0)
			{
				return 0f;
			}
			PruneManaged(true);
			ConduitFlow flow = Game.Instance.gasConduitFlow;
			float totalMoles = 0f;
			for (int i = 0; i < cells.Count; i++)
			{
				ConduitFlow.ConduitContents c = flow.GetContents(cells[i]);
				if (c.mass > 0f)
				{
					int idx = ElementLoader.GetElementIndex(c.element);
					if (idx >= 0)
					{
						totalMoles += PipeNetworkFacade.MolesOf(idx, c.mass);
					}
				}
			}
			if (totalMoles <= 0f)
			{
				return 0f;
			}
			float fraction = Mathf.Min(1f, moles / totalMoles);
			int before = removed.Count;
			if (!LevelGasRun(cells, flow, cell, SimHashes.Vacuum, 0f, 0f, fraction, removed, out float unused))
			{
				return 0f;
			}
			return removed.Count > before ? fraction * totalMoles : 0f;
		}

		private static readonly List<SimHashes> runSpecies = new List<SimHashes>();
		private static readonly List<float> runMass = new List<float>();
		private static readonly List<float> runHeat = new List<float>();
		private static int[] runTiles = new int[0];
		private static float[] runWeight = new float[0];
		private static int[] runOrder = new int[0];
		private static int runRotation;
		private static Func<ConduitFlow, float> maxMassOf;

		private static float ConduitMaxMass(ConduitFlow flow)
		{
			if (maxMassOf == null)
			{
				AccessTools.FieldRef<ConduitFlow, float> field = AccessTools.FieldRefAccess<ConduitFlow, float>("MaxMass");
				maxMassOf = f => field(f);
			}
			return maxMassOf(flow);
		}

		private static int SpeciesSlot(SimHashes element)
		{
			int slot = runSpecies.IndexOf(element);
			if (slot < 0)
			{
				runSpecies.Add(element);
				runMass.Add(0f);
				runHeat.Add(0f);
				slot = runSpecies.Count - 1;
			}
			return slot;
		}

		/// <summary>
		/// ONE ATMOSPHERE PER GAS RUN, SPECIES BY TILE (an airlock's pipe carries real air, so it has
		/// to stay promoted as a mixture).
		///
		/// Stationeers holds a pipe network as ONE <c>GasMixture</c> at one temperature
		/// (<c>AtmosphericsNetwork</c>). An ONI conduit tile holds one element, so the mixture is
		/// written across the run's tiles instead: each species gets tiles in proportion to its
		/// mass (at least one each), every tile of a species holds an equal share of it, and every
		/// tile is at the run's one temperature (heat-capacity weighted, so energy is conserved).
		/// The tiles are interleaved (smooth weighted round robin), and the pattern turns by one
		/// tile per levelling, so a VANILLA consumer drawing from a fixed tile takes each species
		/// over time in proportion to the run's composition, as Stationeers' proportional
		/// <c>Remove</c> would. Totals per species are exact, and the readers that already
		/// aggregate a run (<see cref="PipeNetworkFacade.TryReadNetwork"/>, the native run
		/// aggregate) see the whole mixture. Vanilla saves the tiles, so the mixture saves with
		/// no new serialized state.
		///
		/// Optionally adds one parcel (<paramref name="addElement"/>, capped by the run's room)
		/// and removes <paramref name="removeFraction"/> of every species into
		/// <paramref name="removed"/>, before writing. Returns false, writing nothing, when the
		/// run would carry more species than it has tiles.
		/// </summary>
		private static bool LevelGasRun(List<int> cells, ConduitFlow flow, int startCell, SimHashes addElement,
			float addKg, float addTemperatureK, float removeFraction, List<GasParcel> removed, out float accepted)
		{
			accepted = 0f;
			int n = cells.Count;
			runSpecies.Clear();
			runMass.Clear();
			runHeat.Clear();
			byte diseaseIdx = byte.MaxValue;
			long diseaseCount = 0;
			bool merged = false;
			float totalBefore = 0f;
			for (int i = 0; i < n; i++)
			{
				ConduitFlow.ConduitContents c = flow.GetContents(cells[i]);
				if (c.mass <= 0f)
				{
					continue;
				}
				Element el = ElementLoader.FindElementByHash(c.element);
				float cp = el != null ? el.specificHeatCapacity : 1f;
				int slot = SpeciesSlot(c.element);
				runMass[slot] += c.mass;
				runHeat[slot] += c.mass * cp * c.temperature;
				totalBefore += c.mass;
				merged |= FoldDisease(ref diseaseIdx, ref diseaseCount, c.diseaseIdx, c.diseaseCount);
			}

			if (addKg > 0f && addElement != SimHashes.Vacuum)
			{
				bool newSpecies = runSpecies.IndexOf(addElement) < 0;
				int speciesAfter = runSpecies.Count + (newSpecies ? 1 : 0);
				// Room left: a species' tiles are at most its share rounded down, so leave one
				// tile's worth per species for the rounding.
				float room = ConduitMaxMass(flow) * Mathf.Max(0, n - speciesAfter) - totalBefore;
				if (speciesAfter <= n && room > 0f)
				{
					accepted = Mathf.Min(addKg, room);
					Element el = ElementLoader.FindElementByHash(addElement);
					float cp = el != null ? el.specificHeatCapacity : 1f;
					int slot = SpeciesSlot(addElement);
					runMass[slot] += accepted;
					runHeat[slot] += accepted * cp * addTemperatureK;
				}
			}

			int species = runSpecies.Count;
			if (species > n)
			{
				return false;
			}

			float totalMass = 0f;
			float heat = 0f;
			float heatCapacity = 0f;
			for (int s = 0; s < species; s++)
			{
				Element el = ElementLoader.FindElementByHash(runSpecies[s]);
				float cp = el != null ? el.specificHeatCapacity : 1f;
				totalMass += runMass[s];
				heat += runHeat[s];
				heatCapacity += runMass[s] * cp;
			}
			float temperatureK = heatCapacity > 0f ? heat / heatCapacity : addTemperatureK;
			temperatureK = Mathf.Max(temperatureK, 1f);

			if (removeFraction > 0f && removed != null)
			{
				float removedKg = 0f;
				for (int s = 0; s < species; s++)
				{
					float kg = runMass[s] * removeFraction;
					if (kg <= 0f)
					{
						continue;
					}
					runMass[s] -= kg;
					removedKg += kg;
					removed.Add(new GasParcel { Element = runSpecies[s], MassKg = kg, TemperatureK = temperatureK });
				}
				if (removedKg > 0f && totalMass > 0f)
				{
					long germsOut = (long)(diseaseCount * (double)(removedKg / totalMass));
					diseaseCount -= germsOut;
				}
				totalMass -= removedKg;
				PipeFlowField.RecordPortTraffic(flow, startCell, -removedKg, species > 0 ? runSpecies[0] : SimHashes.Vacuum);
			}
			if (accepted > 0f)
			{
				PipeFlowField.RecordPortTraffic(flow, startCell, accepted, addElement);
			}

			// Tiles per species: largest remainder of the mass share, at least one each.
			if (runTiles.Length < species)
			{
				runTiles = new int[species];
				runWeight = new float[species];
			}
			int live = 0;
			for (int s = 0; s < species; s++)
			{
				live += runMass[s] > 0f ? 1 : 0;
			}
			int given = 0;
			for (int s = 0; s < species; s++)
			{
				if (runMass[s] <= 0f)
				{
					runTiles[s] = 0;
					runWeight[s] = 0f;
					continue;
				}
				float exact = totalMass > 0f ? n * runMass[s] / totalMass : 0f;
				runTiles[s] = Mathf.Max(1, Mathf.FloorToInt(exact));
				runWeight[s] = exact - Mathf.FloorToInt(exact);
				given += runTiles[s];
			}
			while (live > 0 && given < n)
			{
				int best = -1;
				for (int s = 0; s < species; s++)
				{
					if (runMass[s] > 0f && (best < 0 || runWeight[s] > runWeight[best]))
					{
						best = s;
					}
				}
				runTiles[best]++;
				runWeight[best] -= 1f;
				given++;
			}
			while (given > n)
			{
				int most = 0;
				for (int s = 1; s < species; s++)
				{
					if (runTiles[s] > runTiles[most])
					{
						most = s;
					}
				}
				runTiles[most]--;
				given--;
			}

			// Interleave (smooth weighted round robin), then turn the pattern one tile.
			if (runOrder.Length < n)
			{
				runOrder = new int[n];
			}
			for (int s = 0; s < species; s++)
			{
				runWeight[s] = 0f;
			}
			for (int k = 0; k < n; k++)
			{
				int pick = -1;
				for (int s = 0; s < species; s++)
				{
					if (runTiles[s] <= 0)
					{
						continue;
					}
					runWeight[s] += runTiles[s];
					if (pick < 0 || runWeight[s] > runWeight[pick])
					{
						pick = s;
					}
				}
				if (pick >= 0)
				{
					runWeight[pick] -= n;
				}
				runOrder[k] = pick;
			}
			runRotation = (runRotation + 1) & 0x3fffffff;
			int turn = runRotation % n;

			if (diseaseCount <= 0)
			{
				diseaseIdx = byte.MaxValue;
				diseaseCount = 0;
			}
			float after = 0f;
			for (int k = 0; k < n; k++)
			{
				int s = runOrder[(k + turn) % n];
				ConduitFlow.ConduitContents written = ConduitFlow.ConduitContents.Empty;
				if (s >= 0 && runTiles[s] > 0 && runMass[s] > 0f)
				{
					written = new ConduitFlow.ConduitContents(runSpecies[s], runMass[s] / runTiles[s], temperatureK,
						diseaseIdx, DiseaseShare(diseaseCount, n, k));
				}
				flow.SetContents(cells[k], written);
				after += written.mass;
			}

			HashSet<int> managed = ManagedConduitCells;
			float now = GameClock.Instance != null ? GameClock.Instance.GetTime() : -1f;
			for (int i = 0; i < n; i++)
			{
				managed.Add(cells[i]);
				gasLease[cells[i]] = now;
			}
			ApplyManagedRunPolicy(startCell, PipeContentType.Gas);
			if (live > 1)
			{
				MixedRunsLevelled++;
			}

			if (System.Math.Abs(after - totalMass) > 1e-3f && !reportedEqualizeLoss)
			{
				reportedEqualizeLoss = true;
				FrameworkLog.Error(string.Format(
					"LevelGasRun LOST MASS IN PLACE: {0} cell(s), {1} species, {2:F4} kg expected, {3:F4} kg written. "
					+ "Reported once per session.", n, species, totalMass, after));
			}
			return true;
		}

		/// <summary>Liquid runs levelled by <see cref="LevelTrappedStore"/> (internal: no new public surface).</summary>
		internal static long TrappedLevelRuns;
		/// <summary>Liquid runs whose trapped store held more than one species, left alone.</summary>
		internal static long TrappedLevelSkippedMixed;
		/// <summary>Liquid runs whose one trapped species was not a gas (standing liquid or solid), left alone.</summary>
		internal static long TrappedLevelSkippedNotGas;
		/// <summary>Liquid runs whose even share would be under <see cref="NegligibleTileMassKg"/>, left alone.</summary>
		internal static long TrappedLevelSkippedNegligible;
		private static bool reportedTrappedMixed;
		private static bool reportedTrappedLoss;
		private static int[] trappedIdxScratch = new int[0];
		private static float[] trappedMassScratch = new float[0];
		private static float[] trappedTempScratch = new float[0];
		private static float[] trappedShareScratch = new float[0];
		private static readonly Func<int, bool> IsGasElement = idx => ElementLoader.elements[idx].IsGas;

		/// <summary>
		/// Levels a managed liquid run's TRAPPED store the way this class levels its contents: every tile
		/// an equal share of the run's headspace vapour, at one heat-capacity-weighted temperature, mass and
		/// sum(C*T) conserved (<see cref="TrappedLevelling"/> has the arithmetic and the reason). Written
		/// through <see cref="PipeMatterFacade.Set"/>, so the native mirror (MirrorTrapped) follows.
		///
		/// Left alone, and counted: a store holding more than one species (one species per tile is the
		/// store's shape, so a mixed run cannot be levelled without converting one into another, the same
		/// rule as the contents'), a store whose species is not a gas (standing liquid or solid is not
		/// headspace vapour), and a share under <see cref="NegligibleTileMassKg"/> (it would dust every
		/// tile with an entry that then claims the tile for its species).
		///
		/// Liquid runs only. A gas run's trapped store (liquid standing in a gas line) is NOT levelled:
		/// open item, no evidence yet.
		/// </summary>
		private static void LevelTrappedStore(List<int> cells, int startCell)
		{
			int n = cells.Count;
			if (trappedIdxScratch.Length < n)
			{
				trappedIdxScratch = new int[n];
				trappedMassScratch = new float[n];
				trappedTempScratch = new float[n];
				trappedShareScratch = new float[n];
			}
			for (int i = 0; i < n; i++)
			{
				if (PipeMatterFacade.TryGet(false, cells[i], out PipeMatterFacade.TrappedMatter m) && m.MassKg > 0f)
				{
					trappedIdxScratch[i] = m.ElementIdx;
					trappedMassScratch[i] = m.MassKg;
					trappedTempScratch[i] = m.TemperatureK;
				}
				else
				{
					trappedIdxScratch[i] = -1;
					trappedMassScratch[i] = 0f;
					trappedTempScratch[i] = 0f;
				}
			}

			TrappedLevelling.Outcome outcome = TrappedLevelling.Compute(trappedIdxScratch, trappedMassScratch,
				trappedTempScratch, n, IsGasElement, NegligibleTileMassKg, trappedShareScratch,
				out int species, out float levelK, out double massBeforeKg, out double massTempBefore);
			switch (outcome)
			{
				case TrappedLevelling.Outcome.Nothing:
					return;
				case TrappedLevelling.Outcome.SkippedMixed:
					TrappedLevelSkippedMixed++;
					if (!reportedTrappedMixed)
					{
						reportedTrappedMixed = true;
						FrameworkLog.Info(string.Format(
							"GasMixtureFacade: a managed liquid network ({0} cell(s), from cell {1}) holds more than "
							+ "one trapped species; its trapped store is left per tile until it holds one. Reported "
							+ "once per session.", n, startCell));
					}
					return;
				case TrappedLevelling.Outcome.SkippedNotGas:
					TrappedLevelSkippedNotGas++;
					return;
				case TrappedLevelling.Outcome.SkippedNegligible:
					TrappedLevelSkippedNegligible++;
					return;
			}

			for (int i = 0; i < n; i++)
			{
				if (trappedIdxScratch[i] == species && trappedMassScratch[i] == trappedShareScratch[i]
					&& trappedTempScratch[i] == levelK)
				{
					continue;
				}
				PipeMatterFacade.Set(false, cells[i], new PipeMatterFacade.TrappedMatter
				{
					ElementIdx = species,
					MassKg = trappedShareScratch[i],
					TemperatureK = levelK,
				});
			}
			TrappedLevelRuns++;

			// The same once-per-session invariant check as the contents' below: what was written must add
			// back to what was read, mass and sum(m*T) (one species, so sum(C*T) up to its constant c).
			double massAfterKg = 0.0;
			double massTempAfter = 0.0;
			for (int i = 0; i < n; i++)
			{
				if (PipeMatterFacade.TryGet(false, cells[i], out PipeMatterFacade.TrappedMatter w) && w.MassKg > 0f)
				{
					massAfterKg += w.MassKg;
					massTempAfter += (double)w.MassKg * w.TemperatureK;
				}
			}
			double massTolKg = System.Math.Max(1e-9, massBeforeKg * 1e-6);
			double massTempTol = System.Math.Max(1e-6, massTempBefore * 1e-6);
			if ((System.Math.Abs(massAfterKg - massBeforeKg) > massTolKg
					|| System.Math.Abs(massTempAfter - massTempBefore) > massTempTol)
				&& !reportedTrappedLoss)
			{
				reportedTrappedLoss = true;
				FrameworkLog.Error(string.Format(
					"LevelTrappedStore did not conserve: {0} cell(s) from cell {1}, element {2}, mass {3:G9} -> {4:G9} kg, "
					+ "sum(m*T) {5:G9} -> {6:G9} kg*K, level {7:F4} K. Reported once per session.",
					n, startCell, species, massBeforeKg, massAfterKg, massTempBefore, massTempAfter, levelK));
			}
		}

		/// <summary>
		/// Adds one tile's germs to the network's running total. One disease sums exactly; a
		/// second, different disease is folded with Klei's own merge rule
		/// (<c>SimUtil.CalculateFinalDiseaseInfo</c>: the stronger by strength x count survives,
		/// less what the weaker cancels), exactly what <c>ConduitFlow.UpdateConduit</c> does when
		/// two packets carrying different germs merge in one tile. Returns true when it folded.
		/// </summary>
		private static bool FoldDisease(ref byte idx, ref long count, byte addIdx, int addCount)
		{
			if (addIdx == byte.MaxValue || addCount <= 0)
			{
				return false;
			}
			if (idx == byte.MaxValue || count <= 0)
			{
				idx = addIdx;
				count = addCount;
				return false;
			}
			if (addIdx == idx)
			{
				count += addCount;
				return false;
			}
			Klei.SimUtil.DiseaseInfo folded = Klei.SimUtil.CalculateFinalDiseaseInfo(idx,
				(int)System.Math.Min(count, int.MaxValue), addIdx, addCount);
			idx = folded.idx;
			count = folded.count;
			DiseaseMerges++;
			return true;
		}

		/// <summary>Tile <paramref name="i"/>'s share of <paramref name="total"/> germs spread over
		/// <paramref name="n"/> tiles: the integer quotient, plus one for each of the first
		/// <c>total mod n</c> tiles, so the shares sum to exactly <paramref name="total"/>.</summary>
		private static int DiseaseShare(long total, int n, int i)
		{
			if (total <= 0 || n <= 0)
			{
				return 0;
			}
			long share = total / n + (i < total % n ? 1 : 0);
			return (int)System.Math.Min(share, int.MaxValue);
		}

		/// <summary>
		/// Takes every cell of a mixed network out of the managed set, so vanilla's own mover
		/// runs it again, and withdraws the run policy this class stored on any of them.
		/// </summary>
		private static void ReleaseNetwork(List<int> cells, bool gas)
		{
			HashSet<int> managed = gas ? ManagedConduitCells : ManagedLiquidConduitCells;
			Dictionary<int, float> lease = gas ? gasLease : liquidLease;
			Dictionary<int, ConduitNetworkPolicy> policyCells = gas ? gasPolicyCells : liquidPolicyCells;
			PipeContentType type = gas ? PipeContentType.Gas : PipeContentType.Liquid;
			for (int i = 0; i < cells.Count; i++)
			{
				managed.Remove(cells[i]);
				lease.Remove(cells[i]);
				WithdrawOurPolicy(policyCells, cells[i], type);
			}
		}

		/// <summary>
		/// The prune both public Prune methods run. A managed cell goes when its
		/// conduit is gone or its lease (<see cref="ManagedLeaseSeconds"/> of game time since the
		/// last levelling that covered it) has run out: the tank that levelled it was
		/// removed, or the pipe was cut and this part no longer reaches one. A run policy this
		/// class stored goes with its cell.
		/// </summary>
		private static void PruneManaged(bool gas)
		{
			HashSet<int> managed = gas ? ManagedConduitCells : ManagedLiquidConduitCells;
			Dictionary<int, float> lease = gas ? gasLease : liquidLease;
			Dictionary<int, ConduitNetworkPolicy> policyCells = gas ? gasPolicyCells : liquidPolicyCells;
			int layer = gas ? (int)ObjectLayer.GasConduit : (int)ObjectLayer.LiquidConduit;
			PipeContentType type = gas ? PipeContentType.Gas : PipeContentType.Liquid;
			float now = GameClock.Instance != null ? GameClock.Instance.GetTime() : -1f;

			if (managed.Count > 0)
			{
				List<int> stale = null;
				foreach (int cell in managed)
				{
					bool gone = !Grid.IsValidCell(cell) || Grid.Objects[cell, layer] == null;
					if (gone || LeaseExpired(lease, cell, now))
					{
						(stale ?? (stale = new List<int>())).Add(cell);
						if (!gone)
						{
							ManagedLeasesExpired++;
						}
					}
				}
				if (stale != null)
				{
					for (int i = 0; i < stale.Count; i++)
					{
						managed.Remove(stale[i]);
						lease.Remove(stale[i]);
					}
				}
			}

			if (policyCells.Count > 0)
			{
				List<int> drop = null;
				foreach (int cell in policyCells.Keys)
				{
					if (!managed.Contains(cell))
					{
						(drop ?? (drop = new List<int>())).Add(cell);
					}
				}
				if (drop != null)
				{
					for (int i = 0; i < drop.Count; i++)
					{
						WithdrawOurPolicy(policyCells, drop[i], type);
					}
				}
			}
		}

		/// <summary>True when <paramref name="cell"/>'s lease has run out. Never with no game
		/// clock (nothing to measure against); always when the clock went backwards (a save was
		/// loaded) or the cell has no lease at all.</summary>
		private static bool LeaseExpired(Dictionary<int, float> lease, int cell, float now)
		{
			if (now < 0f)
			{
				return false;
			}
			float stamp;
			if (!lease.TryGetValue(cell, out stamp) || stamp < 0f)
			{
				return true;
			}
			float age = now - stamp;
			return age < 0f || age > ManagedLeaseSeconds;
		}

		/// <summary>Set once the conservation check in <see cref="LevelNetwork"/> has reported, so
		/// a persistent violation states itself rather than repeating per network per tick.</summary>
		private static bool reportedEqualizeLoss;

		/// <summary>Set once a mixed-network release has been logged.</summary>
		private static bool reportedMixedRelease;

		[DllImport("SimDLL")]
		private static extern void SIM_ComputePhaseChangeStep(float massKg, float temperatureK, float thresholdK,
			float latentHeatJPerKg, float specificHeatCapacity, float dtSeconds, float conversionRatePerSecond,
			float lowBoundKg, out float outConvertedMassKg, out float outRemainingTemperatureK);

		/// <summary>
		/// One step's worth of real, latent-heat-conserving phase change for
		/// <paramref name="massKg"/> kg of a single species sitting at <paramref name="temperatureK"/>,
		/// crossing <paramref name="thresholdK"/> -- <c>sim/phase_change.h</c>'s
		/// <c>ComputePhaseChangeStep</c>. See that header's own doc comment for the derivation:
		/// vanilla ONI phase change (<c>TransitionCell</c>) does not conserve energy at all
		/// (neither the native <c>Element</c> struct nor the managed <c>Element</c> class carries
		/// a latent-heat field), so this follows the energy accounting of Stationeers' state
		/// change instead.
		///
		/// Returns <paramref name="convertedMassKg"/>, the mass to move to the OTHER phase this
		/// step (0 if nothing should convert), and <paramref name="remainingTemperatureK"/>, the
		/// SOURCE mass's own temperature after paying (or being warmed by) the latent-heat cost --
		/// always clamped so a single call can never cross back past <paramref name="thresholdK"/>.
		/// Pure function -- no simulation state touched, safe to call every tick for every species
		/// a tank holds.
		///
		/// The rate is Stationeers' own: <paramref name="conversionRatePerSecond"/> is the tick ratio per
		/// second (0.2 = <c>Mole.ChangeState</c>'s 0.1 per 0.5 s tick), compounded to
		/// <paramref name="dtSeconds"/>, and <paramref name="lowBoundKg"/> is
		/// <c>Mole.LowStateChangeQuantityBound</c> (0.1 mol) as a mass
		/// (<see cref="PhaseVessel.PhaseLowBoundKg"/>): when what the energy pays for is under it,
		/// the tick ratio is 0.5.
		/// </summary>
		public static void ComputePhaseChangeStep(float massKg, float temperatureK, float thresholdK,
			float latentHeatJPerKg, float specificHeatCapacity, float dtSeconds, float conversionRatePerSecond,
			float lowBoundKg, out float convertedMassKg, out float remainingTemperatureK)
		{
			if (unavailable)
			{
				throw NoExport("ComputePhaseChangeStep");
			}
			try
			{
				SIM_ComputePhaseChangeStep(massKg, temperatureK, thresholdK, latentHeatJPerKg, specificHeatCapacity,
					dtSeconds, conversionRatePerSecond, lowBoundKg, out convertedMassKg, out remainingTemperatureK);
			}
			catch (EntryPointNotFoundException)
			{
				MarkUnavailable("SIM_ComputePhaseChangeStep");
				throw NoExport("ComputePhaseChangeStep");
			}
		}
		// ------------------------------------------------------------------------------------
		// Per-substance material properties: FORWARDERS ONLY.
		//
		// The tables live in MaterialPropertyRegistry, where a third-party mod can read and
		// extend them. These methods forward there because the queries are gas-mixture-adjacent
		// and existing callers use them. New code should call MaterialPropertyRegistry directly.
		// ------------------------------------------------------------------------------------

		/// <summary>
		/// Liquid&lt;-&gt;gas latent heat (J/kg) for <paramref name="id"/>. Forwards to
		/// <see cref="MaterialPropertyRegistry.TryGetLatentHeatOfVaporizationJPerKg"/> -- see that
		/// method for the provenance of the values and for why the mol-to-kg conversion uses the
		/// registry's own molecular mass rather than Klei's <c>Element.molarMass</c>.
		/// </summary>
		public static bool TryGetLatentHeatJPerKg(SimHashes id, out float latentHeatJPerKg)
		{
			return MaterialPropertyRegistry.TryGetLatentHeatOfVaporizationJPerKg(id,
				out latentHeatJPerKg);
		}

		/// <summary>
		/// Melting/freezing (solid&lt;-&gt;liquid) latent heat for <paramref name="id"/>, the
		/// counterpart to <see cref="TryGetLatentHeatJPerKg"/>'s boiling/condensation
		/// (liquid&lt;-&gt;gas) value. A caller running a solid&lt;-&gt;liquid transition must use
		/// THIS one, not the vaporization value, or it overcharges the energy cost fivefold.
		/// Forwards to <see cref="MaterialPropertyRegistry.TryGetLatentHeatOfFusionJPerKg"/>.
		/// </summary>
		public static bool TryGetLatentHeatOfFusionJPerKg(SimHashes id, out float latentHeatJPerKg)
		{
			return MaterialPropertyRegistry.TryGetLatentHeatOfFusionJPerKg(id,
				out latentHeatJPerKg);
		}

		/// <summary>
		/// Sublimation/deposition (solid&lt;-&gt;gas) latent heat for <paramref name="id"/>:
		/// vaporization plus fusion, since the substance crosses both phase boundaries at once.
		/// Forwards to <see cref="MaterialPropertyRegistry.TryGetLatentHeatOfSublimationJPerKg"/>.
		/// </summary>
		public static bool TryGetLatentHeatOfSublimationJPerKg(SimHashes id, out float latentHeatJPerKg)
		{
			return MaterialPropertyRegistry.TryGetLatentHeatOfSublimationJPerKg(id,
				out latentHeatJPerKg);
		}

		/// <summary>
		/// The RAW pressure-dependent evaporation/condensation point (K) at
		/// <paramref name="pressurePa"/>. Forwards to
		/// <see cref="MaterialPropertyRegistry.TryGetEvaporationTemperatureK"/>.
		///
		/// Prefer <see cref="TryGetEvaporationTemperatureClampedK"/> at essentially every call
		/// site -- a power-law fit is only meaningful inside its fitted range, and this one
		/// returns 89.28 K for Water at 1 Pa.
		/// </summary>
		public static bool TryGetEvaporationTemperatureK(SimHashes id, float pressurePa, out float temperatureK)
		{
			return MaterialPropertyRegistry.TryGetEvaporationTemperatureK(id, pressurePa, out temperatureK);
		}

		/// <summary>
		/// The temperature below which <paramref name="id"/> has no liquid phase -- the LOWER
		/// bound of <see cref="TryGetEvaporationTemperatureClampedK"/>. Forwards to
		/// <see cref="MaterialPropertyRegistry.TryGetFreezingTemperatureK"/>.
		/// </summary>
		public static bool TryGetFreezingTemperatureK(SimHashes id, out float temperatureK)
		{
			return MaterialPropertyRegistry.TryGetFreezingTemperatureK(id, out temperatureK);
		}

		/// <summary>
		/// The temperature above which <paramref name="id"/> has no liquid phase -- the UPPER
		/// bound of <see cref="TryGetEvaporationTemperatureClampedK"/>. Forwards to
		/// <see cref="MaterialPropertyRegistry.TryGetCriticalTemperatureK"/>.
		/// </summary>
		public static bool TryGetCriticalTemperatureK(SimHashes id, out float temperatureK)
		{
			return MaterialPropertyRegistry.TryGetCriticalTemperatureK(id, out temperatureK);
		}

		/// <summary>
		/// <see cref="TryGetEvaporationTemperatureK"/> bounded to the range over which a liquid
		/// phase actually exists -- Stationeers' clamped evaporation temperature, the form every
		/// one of its own state-change call sites uses.
		///
		/// ALWAYS PREFER THIS over the raw curve for a phase-change threshold. Concretely, for
		/// Water the raw fit returns 89.28 K at 1 Pa, an unphysical number from evaluating the
		/// curve far outside its valid range. The clamp resolves that same case to water's
		/// freezing point (Klei's 272.5 K): real liquid water pulled down to its freezing point stops boiling and
		/// freezes. This also removes any need for a caller-side "near vacuum" floor pressure.
		///
		/// Applies to the LIQUID&lt;-&gt;GAS transition only -- melting/freezing is a different
		/// boundary and is very nearly pressure-independent. Forwards to
		/// <see cref="MaterialPropertyRegistry.TryGetEvaporationTemperatureClampedK"/>.
		/// </summary>
		public static bool TryGetEvaporationTemperatureClampedK(SimHashes id, float pressurePa, out float temperatureK)
		{
			return MaterialPropertyRegistry.TryGetEvaporationTemperatureClampedK(id, pressurePa, out temperatureK);
		}

		/// <summary>
		/// The saturation (vapor) pressure in pascals at <paramref name="temperatureK"/> -- the
		/// forward direction of the curve <see cref="TryGetEvaporationTemperatureClampedK"/>
		/// inverts. Forwards to
		/// <see cref="MaterialPropertyRegistry.TryGetSaturationPressurePa"/>, which carries the
		/// derivation and the live failure that motivated it.
		///
		/// This is the accessor to reach for when sizing a charge, a tank fill or a set point:
		/// it answers "what pressure does this fluid want to sit at, at this temperature", so a
		/// caller can put a system into a state its own vapor curve agrees with instead of
		/// picking a number and hoping.
		/// </summary>
		public static bool TryGetSaturationPressurePa(SimHashes id, float temperatureK,
			out float pressurePa)
		{
			return MaterialPropertyRegistry.TryGetSaturationPressurePa(id, temperatureK,
				out pressurePa);
		}
	}
}
